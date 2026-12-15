using System.IO;
using System.Text;
using System.Diagnostics;
using System.Windows.Markup;

namespace WayPoint.App;

/// <summary>Writes redacted diagnostic metadata only; exception messages and stacks are deliberately omitted.</summary>
public static class DiagnosticLog
{
    public static void WriteCode(string category, int code, string? directory = null)
    {
        try
        {
            var safeCategory = new string((category ?? "Event code").Where(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '-' or '_').Take(64).ToArray());
            var path = directory ?? WorkspacePaths.File("logs");
            Directory.CreateDirectory(path);
            var file = Path.Combine(path, $"waypoint-{DateTimeOffset.UtcNow:yyyy-MM-dd}.log");
            File.AppendAllText(file, $"{DateTimeOffset.UtcNow:O} | {safeCategory} | Code {code}{Environment.NewLine}", Encoding.UTF8);
        }
        catch (Exception) { /* Diagnostics must never replace the original operation. */ }
    }

    public static void WriteTiming(string category, TimeSpan elapsed, string? directory = null)
    {
        try
        {
            var safeCategory = new string((category ?? "Operation").Where(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '-' or '_').Take(64).ToArray());
            var path = directory ?? WorkspacePaths.File("logs");
            Directory.CreateDirectory(path);
            var file = Path.Combine(path, $"waypoint-{DateTimeOffset.UtcNow:yyyy-MM-dd}.log");
            File.AppendAllText(file, $"{DateTimeOffset.UtcNow:O} | {safeCategory} | Duration {Math.Max(0, elapsed.TotalMilliseconds):F0} ms{Environment.NewLine}", Encoding.UTF8);
        }
        catch (Exception) { /* Diagnostics must never replace the original operation. */ }
    }

    public static string Write(string category, Exception exception, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string reference = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        try
        {
            var safeCategory = new string((category ?? "Application error").Where(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '-' or '_').Take(64).ToArray());
            var path = directory ?? WorkspacePaths.File("logs");
            Directory.CreateDirectory(path);
            var file = Path.Combine(path, $"waypoint-{DateTimeOffset.UtcNow:yyyy-MM-dd}.log");
            string detail = "";
            if (exception is XamlParseException xaml)
            {
                detail = $" | XAML line {xaml.LineNumber}, position {xaml.LinePosition}";
                string resource = xaml.BaseUri?.Segments.LastOrDefault() ?? "";
                resource = new string(resource.Where(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_').Take(80).ToArray());
                if (resource.Length > 0) detail += $" | Resource {resource}";

                string frames = string.Join(" <- ", new StackTrace(exception, false).GetFrames()?
                    .Select(frame => frame.GetMethod())
                    .Where(method => method?.DeclaringType?.Namespace is string space && !space.StartsWith("System", StringComparison.Ordinal) && !space.StartsWith("Microsoft", StringComparison.Ordinal))
                    .Take(4)
                    .Select(method => method is null ? "" : $"{method.DeclaringType!.Name}.{method.Name}") ?? []);
                frames = new string(frames.Where(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '<' or '-' or '_' or ' ').Take(320).ToArray());
                if (frames.Length > 0) detail += $" | Call sites {frames}";
            }
            if (exception.InnerException is Exception inner)
                detail += $" | Inner {inner.GetType().Name} | HRESULT 0x{inner.HResult:X8}";
            var entry = $"{DateTimeOffset.UtcNow:O} | {safeCategory} | Ref {reference} | {exception.GetType().Name} | HRESULT 0x{exception.HResult:X8}{detail}{Environment.NewLine}";
            File.AppendAllText(file, entry, Encoding.UTF8);
            return reference;
        }
        catch (Exception) { /* Diagnostics must never replace the original failure. */ return ""; }
    }
}

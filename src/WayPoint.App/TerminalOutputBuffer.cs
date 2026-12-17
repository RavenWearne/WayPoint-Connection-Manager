using System.Text;
using System.Windows.Threading;

namespace WayPoint.App;

/// <summary>Retains a bounded tail of terminal output, trimming old complete lines when possible.</summary>
internal sealed class TerminalOutputBuffer(int maxCharacters = 512_000)
{
    private readonly StringBuilder buffer = new();

    public string Text => buffer.ToString();

    public void Replace(string? value)
    {
        buffer.Clear();
        if (string.IsNullOrEmpty(value)) return;
        int start = Math.Max(0, value.Length - maxCharacters);
        start = AvoidLeadingLowSurrogate(value, start);
        buffer.Append(value, start, value.Length - start);
    }

    public void Clear() => buffer.Clear();

    public void Append(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (value.Length >= maxCharacters)
        {
            Replace(value);
            return;
        }
        buffer.Append(value);
        if (buffer.Length <= maxCharacters) return;

        int excess = buffer.Length - maxCharacters;
        int newline = -1;
        for (int i = excess; i < buffer.Length; i++)
            if (buffer[i] == '\n') { newline = i; break; }
        int remove = newline >= 0 ? newline + 1 : excess;
        if (remove < buffer.Length && char.IsLowSurrogate(buffer[remove]) && char.IsHighSurrogate(buffer[remove - 1])) remove++;
        buffer.Remove(0, remove);
    }

    private static int AvoidLeadingLowSurrogate(string value, int start)
        => start > 0 && start < value.Length && char.IsLowSurrogate(value[start]) && char.IsHighSurrogate(value[start - 1])
            ? start + 1
            : start;
}

/// <summary>Coalesces background terminal chunks into one bounded dispatcher callback.</summary>
internal sealed class TerminalOutputPump(Action<string> appendOnUi, Dispatcher dispatcher, int maxPendingCharacters = 65_536) : IDisposable
{
    private static readonly TimeSpan MinimumDrainInterval = TimeSpan.FromMilliseconds(50);
    private readonly object gate = new();
    private readonly StringBuilder pending = new();
    private bool scheduled;
    private bool disposed;

    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        bool schedule = false;
        lock (gate)
        {
            if (disposed) return;
            if (text.Length >= maxPendingCharacters)
            {
                pending.Clear();
                int start = text.Length - maxPendingCharacters;
                if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1])) start++;
                pending.Append(text, start, text.Length - start);
            }
            else
            {
                pending.Append(text);
                if (pending.Length > maxPendingCharacters)
                {
                    int excess = pending.Length - maxPendingCharacters;
                    int newline = -1;
                    for (int index = excess; index < pending.Length; index++)
                        if (pending[index] == '\n') { newline = index; break; }
                    int remove = newline >= 0 ? newline + 1 : excess;
                    if (remove < pending.Length && char.IsLowSurrogate(pending[remove]) && char.IsHighSurrogate(pending[remove - 1])) remove++;
                    pending.Remove(0, remove);
                }
            }
            if (!scheduled) { scheduled = true; schedule = true; }
        }
        if (schedule) _ = ScheduleDrainAsync();
    }

    private async Task ScheduleDrainAsync()
    {
        try { await Task.Delay(MinimumDrainInterval).ConfigureAwait(false); }
        catch (OperationCanceledException) { Dispose(); return; }
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            Dispose();
            return;
        }
        try
        {
            var operation = dispatcher.BeginInvoke(new Action(Drain), DispatcherPriority.Background);
            if (operation.Status == DispatcherOperationStatus.Aborted) Dispose();
        }
        catch (InvalidOperationException) { Dispose(); }
    }

    private void Drain()
    {
        string chunk;
        lock (gate)
        {
            if (disposed) { scheduled = false; return; }
            chunk = pending.ToString();
            pending.Clear();
        }
        try { if (chunk.Length > 0) appendOnUi(chunk); }
        finally
        {
            bool schedule = false;
            lock (gate)
            {
                if (disposed || pending.Length == 0) scheduled = false;
                else schedule = true;
            }
            if (schedule) _ = ScheduleDrainAsync();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            pending.Clear();
        }
    }
}

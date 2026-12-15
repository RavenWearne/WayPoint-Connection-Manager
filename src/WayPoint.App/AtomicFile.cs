using System.IO;
using System.Threading;

namespace WayPoint.App;

/// <summary>Replaces same-directory files atomically, retrying brief Windows sharing conflicts.</summary>
internal static class AtomicFile
{
    private static readonly int[] RetryDelaysMilliseconds = [20, 50, 100];

    public static void Replace(string sourcePath, string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < RetryDelaysMilliseconds.Length && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(RetryDelaysMilliseconds[attempt]);
            }
        }
    }
}

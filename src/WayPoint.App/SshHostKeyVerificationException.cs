namespace WayPoint.App;

internal sealed class SshHostKeyVerificationException : Exception
{
    internal SshHostKeyVerificationException(string message, bool userDeclined, Exception? innerException = null)
        : base(message, innerException)
    {
        UserDeclined = userDeclined;
    }

    internal bool UserDeclined { get; }
}

namespace Pen.Proxy.Platform;

/// <summary>An open failed because the process or the system has no descriptor left (EMFILE or ENFILE).</summary>
internal sealed class TooManyOpenFilesException : IOException
{
    /// <summary>Creates the exception with a message naming the open that failed.</summary>
    /// <param name="message">The open that failed and its errno.</param>
    public TooManyOpenFilesException(string message)
        : base(message)
    {
    }
}

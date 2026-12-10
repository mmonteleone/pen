namespace Pen.Proxy.Hosting;

/// <summary>A <see cref="ProxyService"/> ended on its own, for a reason its readiness keeps reporting until the
/// process exits, as the reply to <c>status</c> and the log show it.</summary>
internal sealed class ServiceEndedException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="detail">The readiness detail: why, in a few words.</param>
    /// <param name="message">What happened, for the log.</param>
    public ServiceEndedException(string detail, string message)
        : base(message) => Detail = detail;

    /// <summary>Gets the readiness detail.</summary>
    public string Detail { get; }
}

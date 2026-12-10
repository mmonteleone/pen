namespace Pen.Shared.Control;

/// <summary>The exit statuses of pen-proxy's server that pen tells apart, as Docker's <c>die</c> events show them.
/// </summary>
/// <remarks>Docker restarts the session's proxy after any status but 0 (<c>restart: on-failure</c>).</remarks>
internal static class ProxyExitCodes
{
    /// <summary>A stop asked for once its target had gone, or by a server without one.</summary>
    public const int Stopped = 0;

    /// <summary>A failure, or a stop asked for while its target runs, which only something in the sandbox does.
    /// </summary>
    public const int Failed = 1;

    /// <summary>The git filter lost an export's mount, or found an export it hadn't mounted a directory again, so
    /// start.sh is to mount it again: host Git did that, not the agent.</summary>
    public const int Remount = 3;
}

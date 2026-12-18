using System.ComponentModel.DataAnnotations;

namespace Pen.Proxy.Configuration;

/// <summary>How the egress proxy holds a request no rule allows while a connection answers asks, and its limits.
/// </summary>
/// <remarks><c>ProxyOptionsLoader</c> checks what an attribute can't: the time span, and that held connections stay
/// below <see cref="EgressOptions.MaxConnections"/>.</remarks>
internal sealed class EgressAskOptions
{
    /// <summary>Gets or sets how long an ask waits for an answer or a policy before it refuses what it holds,
    /// counted from when it opened.</summary>
    /// <remarks>Clients give up on a proxy that hasn't answered after a while of their own: Go's module fetch at 60 s,
    /// so the default stays below it.</remarks>
    public TimeSpan HoldTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Gets or sets how many connections may wait on asks at once, below
    /// <see cref="EgressOptions.MaxConnections"/> so held requests can't crowd out allowed ones; past it a request is
    /// refused at once. 0 holds none.</summary>
    [Range(0, 65535)]
    public int MaxHeldConnections { get; set; } = 128;

    /// <summary>Gets or sets how many asks (distinct hosts and ports) may be open at once; past it a request for
    /// another is refused at once.</summary>
    [Range(1, 4096)]
    public int MaxAsks { get; set; } = 32;
}

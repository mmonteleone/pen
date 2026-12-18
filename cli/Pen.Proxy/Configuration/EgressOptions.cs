using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Pen.Shared.Control;

namespace Pen.Proxy.Configuration;

/// <summary>Where the egress proxy listens, and the limits it holds each client to.</summary>
/// <remarks><c>ProxyOptionsLoader</c> checks what an attribute can't: the address, each timeout, and the held
/// connections' limit against <see cref="MaxConnections"/>.</remarks>
internal sealed class EgressOptions
{
    /// <summary>The longest timeout allowed.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(24);

    /// <summary>Gets or sets the IP address to listen on, or <see cref="ProxyConfigFile.InternalNetwork"/>, the
    /// default: the address of the container's one network interface without a gateway, the session's internal
    /// network.</summary>
    /// <remarks>A session's proxy container is also on the network it reaches the internet through, which the host
    /// can reach; it serves only the network it shares with the agent.</remarks>
    [Required]
    public string ListenAddress { get; set; } = ProxyConfigFile.InternalNetwork;

    /// <summary>Gets or sets the TCP port to listen on; 0 picks a free one.</summary>
    [Range(0, 65535)]
    public int Port { get; set; } = 3128;

    /// <summary>Gets or sets how many clients the proxy serves at once; it answers any more with a 503 and closes
    /// them, never queuing them.</summary>
    [Range(1, 65536)]
    public int MaxConnections { get; set; } = 512;

    /// <summary>Gets or sets the longest request head (request line and headers), in bytes; a longer one gets a 431.
    /// </summary>
    [Range(1024, 1024 * 1024)]
    public int MaxRequestHeaderBytes { get; set; } = 64 * 1024;

    /// <summary>Gets or sets the longest response head a destination may send for a plain HTTP request; past it the
    /// client gets a 502. A chunked body's trailer has the same limit.</summary>
    [Range(1024, 1024 * 1024)]
    public int MaxResponseHeaderBytes { get; set; } = 64 * 1024;

    /// <summary>Gets or sets how long a client has, once connected, to send its whole request head; a slower one
    /// gets a 408.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets how long resolving an allowed host and connecting to it may take, together; past it the
    /// client gets a 503.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets how long a tunnel may carry nothing in either direction before it's closed.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets or sets how requests no rule allows are held while someone can answer.</summary>
    [ValidateObjectMembers]
    public EgressAskOptions Ask { get; set; } = new();
}

using System.ComponentModel.DataAnnotations;

namespace Pen.Proxy.Configuration;

/// <summary>Where and how the control channel listens.</summary>
internal sealed class ControlOptions
{
    /// <summary>The control socket's default path, in a tmpfs only the proxy container sees.</summary>
    public const string DefaultSocketPath = "/run/pen-proxy/control.sock";

    /// <summary>The longest <see cref="SocketPath"/>, in UTF-8 bytes: Linux's <c>sun_path</c> holds 108, with the
    /// terminating NUL.</summary>
    public const int MaxSocketPathBytes = 107;

    /// <summary>The longest <see cref="HandshakeTimeout"/> allowed.</summary>
    public static readonly TimeSpan MaxHandshakeTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets the control socket's path: absolute, and at most <see cref="MaxSocketPathBytes"/>
    /// bytes, which <c>ProxyOptionsLoader</c> checks. Its directory must be the server's user's own, or one it can
    /// create.</summary>
    /// <remarks><c>pen-proxy control</c> reads no proxy.json and connects to <see cref="DefaultSocketPath"/>, so
    /// another path suits only a server its tests reach directly.</remarks>
    [Required]
    public string SocketPath { get; set; } = DefaultSocketPath;

    /// <summary>Gets or sets how many connections the control channel serves at once; it closes any more.</summary>
    [Range(1, 1024)]
    public int MaxConnections { get; set; } = 16;

    /// <summary>Gets or sets how long a new connection has to send its hello before it's closed.</summary>
    /// <remarks>More than zero and at most <see cref="MaxHandshakeTimeout"/>, which <c>ProxyOptionsLoader</c>
    /// checks.</remarks>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

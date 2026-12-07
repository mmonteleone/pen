using System.ComponentModel.DataAnnotations;

namespace Pen.Proxy.Configuration;

/// <summary>Where the control channel listens, and where <c>pen-proxy control</c> connects.</summary>
internal sealed class ControlOptions
{
    /// <summary>The control socket's default path, in a tmpfs only the proxy container sees.</summary>
    public const string DefaultSocketPath = "/run/pen-proxy/control.sock";

    /// <summary>The longest <see cref="SocketPath"/>, in UTF-8 bytes: Linux's <c>sun_path</c> holds 108, with the
    /// terminating NUL.</summary>
    public const int MaxSocketPathBytes = 107;

    /// <summary>Gets or sets the control socket's path: absolute, and at most <see cref="MaxSocketPathBytes"/>
    /// bytes, which <c>ProxyOptionsLoader</c> checks.</summary>
    [Required]
    public string SocketPath { get; set; } = DefaultSocketPath;
}

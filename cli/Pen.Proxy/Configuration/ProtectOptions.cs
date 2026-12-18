namespace Pen.Proxy.Configuration;

/// <summary>What start.sh protects in the target's mount namespace with pen-mount before it mounts the git filter: the
/// directories it binds over themselves and the files and directories it makes read-only.</summary>
/// <remarks>start.sh makes the mounts; <c>pen-proxy check</c> gives it the paths (<see cref="Hosting.MountTargets"/>),
/// and pen-proxy watches that they stay (<c>Protection.ProtectService</c>). <c>ProxyOptionsLoader</c> checks them.
/// </remarks>
internal sealed class ProtectOptions
{
    /// <summary>The shortest <see cref="CheckInterval"/> allowed.</summary>
    public static readonly TimeSpan MinCheckInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets or sets the paths, in the order start.sh protects them: each directory bound over itself before
    /// anything in it, and nothing in a path made read-only.</summary>
    public IReadOnlyList<ProtectedPath> Paths { get; set; } = [];

    /// <summary>Gets or sets how often pen-proxy looks at the mount on top at each path in its target's mount
    /// namespace, and at each path no mount protects. Once a path's mount isn't on top any more, pen-proxy publishes
    /// the loss; once there's something start.sh protects at a path no mount protects, pen-proxy fails, so Docker
    /// restarts it and start.sh protects the path again.</summary>
    /// <remarks>From <see cref="MinCheckInterval"/> to <see cref="GitFilterOptions.MaxTimeSpan"/>, which
    /// <c>ProxyOptionsLoader</c> checks.</remarks>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(1);
}

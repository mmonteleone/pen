using Microsoft.Extensions.Options;

namespace Pen.Proxy.Configuration;

/// <summary>The settings in proxy.json, with defaults for everything a session may leave out.</summary>
/// <remarks>
/// Binding refuses keys these classes don't declare, so each feature's settings are a property here (a nested
/// options class marked <see cref="ValidateObjectMembersAttribute"/>), never a section bound on its own.
/// </remarks>
internal sealed class ProxyOptions
{
    /// <summary>Gets or sets the names of the features to run (see <c>ProxyFeatures</c>).</summary>
    public IReadOnlyList<string> Features { get; set; } = [];

    /// <summary>The longest <see cref="ShutdownTimeout"/> allowed.</summary>
    public static readonly TimeSpan MaxShutdownTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets how long services get to drain after SIGTERM before the process exits anyway.</summary>
    /// <remarks>From zero to <see cref="MaxShutdownTimeout"/>, which <c>ProxyOptionsLoader</c> checks: a
    /// <c>TimeSpan</c> range attribute isn't trim-safe.</remarks>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the control channel's settings.</summary>
    [ValidateObjectMembers]
    public ControlOptions Control { get; set; } = new();

    /// <summary>Gets or sets the egress proxy's settings.</summary>
    [ValidateObjectMembers]
    public EgressOptions Egress { get; set; } = new();

    /// <summary>Gets or sets the git filter's settings.</summary>
    [ValidateObjectMembers]
    public GitFilterOptions GitFilter { get; set; } = new();

    /// <summary>Gets or sets what start.sh protects in the target's mount namespace.</summary>
    /// <remarks>Its settings have no data annotations: <c>ProxyOptionsLoader</c> checks them all.</remarks>
    public ProtectOptions Protect { get; set; } = new();

    /// <summary>Gets or sets the working-tree watcher's settings.</summary>
    [ValidateObjectMembers]
    public WatcherOptions Watcher { get; set; } = new();

    /// <summary>Gets or sets the event publisher's settings.</summary>
    [ValidateObjectMembers]
    public EventOptions Events { get; set; } = new();

    /// <summary>Gets or sets the egress policy to start with.</summary>
    [ValidateObjectMembers]
    public PolicyOptions Policy { get; set; } = new();
}

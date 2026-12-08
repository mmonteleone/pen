using Pen.Shared.Egress;

namespace Pen.Shared.Control;

/// <summary>The proxy.json pen writes for a session's pen-proxy: the settings it binds its options from.</summary>
/// <remarks>
/// <para>pen keeps it current, rewriting the policy whenever it changes one, so a restarted pen-proxy starts from the
/// policy last applied. Serialized by <see cref="ProxyConfigJson"/>, with the names pen-proxy's options use.</para>
/// <para>Each setting pen leaves out keeps pen-proxy's default.</para>
/// </remarks>
/// <param name="Features">The features to run (<see cref="SessionFeatures"/>).</param>
/// <param name="Egress">Where the egress proxy listens.</param>
/// <param name="Events">Where the event log writes.</param>
/// <param name="Policy">The egress policy to start with.</param>
internal sealed record ProxyConfigFile(
    IReadOnlyList<string> Features,
    ProxyConfigFile.EgressSettings Egress,
    ProxyConfigFile.EventSettings Events,
    ProxyConfigFile.PolicySettings Policy)
{
    /// <summary>The control channel's feature name.</summary>
    public const string ControlFeature = "control";

    /// <summary>The egress proxy's feature name.</summary>
    public const string EgressFeature = "egress";

    /// <summary>The listen address that means the container's internal network: its one interface with no gateway.
    /// </summary>
    /// <remarks>A session's proxy container is on two networks: the internal one it shares with the agent, which has
    /// no route out, and the one it reaches the internet through. Docker gives it a gateway only on the second.
    /// </remarks>
    public const string InternalNetwork = "internal";

    /// <summary>Gets the features a session's pen-proxy runs.</summary>
    public static IReadOnlyList<string> SessionFeatures { get; } = [ControlFeature, EgressFeature];

    /// <summary>Makes a session's proxy.json.</summary>
    /// <param name="eventsDirectory">The event log's directory, as pen-proxy's container sees it.</param>
    /// <param name="policy">The egress policy.</param>
    /// <param name="revision">The policy's revision.</param>
    public static ProxyConfigFile ForSession(string eventsDirectory, EgressPolicy policy, long revision) =>
        new(SessionFeatures, new(InternalNetwork), new(eventsDirectory), PolicySettings.From(policy, revision));

    /// <summary>Where the egress proxy listens.</summary>
    /// <param name="ListenAddress">An IP address, or <see cref="InternalNetwork"/>.</param>
    internal sealed record EgressSettings(string ListenAddress);

    /// <summary>Where the event log writes.</summary>
    /// <param name="Directory">The directory, an absolute path in pen-proxy's container.</param>
    internal sealed record EventSettings(string Directory);

    /// <summary>An egress policy and its revision.</summary>
    /// <param name="Revision">The revision: each policy pen sets has a higher one.</param>
    /// <param name="NamedAllow">The domains allowed by name.</param>
    /// <param name="Open">Whether open egress is on.</param>
    /// <param name="Deny">The denied domains.</param>
    /// <param name="ToolDomains">The tools' domains merged into the allow list.</param>
    internal sealed record PolicySettings(
        long Revision,
        IReadOnlyList<string> NamedAllow,
        bool Open,
        IReadOnlyList<string> Deny,
        IReadOnlyList<string> ToolDomains)
    {
        /// <summary>Describes <paramref name="policy"/> as <paramref name="revision"/>.</summary>
        public static PolicySettings From(EgressPolicy policy, long revision) =>
            new(revision, policy.NamedAllow, policy.IsOpen, policy.Deny, policy.ToolDomains);

        /// <summary>Makes the policy this describes.</summary>
        /// <exception cref="ArgumentException">An entry of <see cref="NamedAllow"/> or <see cref="Deny"/> isn't a
        /// lowercase domain or .domain wildcard, or a list holds a null.</exception>
        public EgressPolicy ToPolicy()
        {
            var data = new PolicyData(NamedAllow, Open, Deny, ToolDomains);
            if (data.FindInvalidEntry() is { } invalid)
                throw new ArgumentException($"'{invalid}' isn't a lowercase domain or .domain wildcard");
            return data.ToPolicy();
        }
    }
}

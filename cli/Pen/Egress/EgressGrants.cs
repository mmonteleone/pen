using Pen.Shared.Egress;

namespace Pen.Egress;

/// <summary>The hosts a running session alone allows or denies, as pen watch's answers granted them
/// (<see cref="Sessions.SessionDir.EgressGrantsFile"/>).</summary>
/// <remarks>Each entry is one exact host name (<see cref="IsGrantable"/>): never a .domain wildcard or
/// <see cref="EgressDomains.AnyDomain"/>, which only pen allow and pen deny write.</remarks>
/// <param name="Allow">The hosts allowed, in the order granted.</param>
/// <param name="Deny">The hosts denied, in the order granted.</param>
internal sealed record EgressGrants(IReadOnlyList<string> Allow, IReadOnlyList<string> Deny)
{
    /// <summary>Gets the grants of a session that has none.</summary>
    public static EgressGrants None { get; } = new([], []);

    /// <summary>Tells whether <paramref name="host"/> can be granted: one valid, lowercase domain name, not a
    /// wildcard and not <see cref="EgressDomains.AnyDomain"/>.</summary>
    /// <param name="host">The host; null, as a damaged egress-grants may hold despite the type, is never one.</param>
    public static bool IsGrantable(string? host) =>
        host is not null && !host.StartsWith('.') && EgressDomains.IsValidDomain(host);

    /// <summary>Gets the hosts granted as <paramref name="kind"/>.</summary>
    public IReadOnlyList<string> Of(GrantKind kind) => kind == GrantKind.Allow ? Allow : Deny;

    /// <summary>Adds <paramref name="host"/> as <paramref name="kind"/>, unless it's there already.</summary>
    /// <returns>The grants with it.</returns>
    public EgressGrants With(string host, GrantKind kind)
    {
        if (Of(kind).Contains(host, StringComparer.Ordinal))
            return this;
        return kind == GrantKind.Allow ? this with { Allow = [.. Allow, host] } : this with { Deny = [.. Deny, host] };
    }

    /// <summary>Keeps only the entries <see cref="IsGrantable"/> takes, once each.</summary>
    /// <returns>The grants as a session's policy may take them.</returns>
    public EgressGrants Validated() => new(
        [.. Allow.Where(IsGrantable).Distinct(StringComparer.Ordinal)],
        [.. Deny.Where(IsGrantable).Distinct(StringComparer.Ordinal)]);
}

/// <summary>Which list of a session's grants a host goes in.</summary>
internal enum GrantKind
{
    /// <summary>The session allows the host.</summary>
    Allow,

    /// <summary>The session denies the host, over every allow.</summary>
    Deny,
}

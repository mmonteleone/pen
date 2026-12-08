namespace Pen.Shared.Egress;

/// <summary>
/// What a session's proxy allows and denies: an immutable value the CLI lists and the proxy enforces.
/// </summary>
/// <remarks>
/// Deny beats every allow. A domain allowed by name reaches any address; open egress (allow has
/// <see cref="EgressDomains.AnyDomain"/>) reaches only names that resolve to public addresses, which the proxy
/// checks. Raw IPs are never allowed.
/// </remarks>
internal sealed class EgressPolicy
{
    private readonly DomainSet _named;
    private readonly DomainSet _denied;

    /// <summary>Makes a policy of merged lists.</summary>
    /// <param name="namedAllow">The domains allowed by name, without <see cref="EgressDomains.AnyDomain"/>.</param>
    /// <param name="open">Whether allow has <see cref="EgressDomains.AnyDomain"/>.</param>
    /// <param name="deny">The denied domains.</param>
    /// <param name="toolDomains">The tools' domains that were merged into the allow list.</param>
    /// <exception cref="ArgumentException">
    /// An entry of <paramref name="namedAllow"/> or <paramref name="deny"/> isn't a lowercase domain or wildcard.
    /// </exception>
    public EgressPolicy(
        IReadOnlyList<string> namedAllow,
        bool open,
        IReadOnlyList<string> deny,
        IReadOnlyList<string> toolDomains)
    {
        NamedAllow = [.. namedAllow];
        IsOpen = open;
        Deny = [.. deny];
        ToolDomains = [.. toolDomains];
        Allow = open ? [EgressDomains.AnyDomain] : NamedAllow;
        _named = new(NamedAllow);
        _denied = new(Deny);
    }

    /// <summary>The merged allow list: just <see cref="EgressDomains.AnyDomain"/> in open egress.</summary>
    public IReadOnlyList<string> Allow { get; }

    /// <summary>
    /// The domains allowed by name, without <see cref="EgressDomains.AnyDomain"/>: they reach a private address even
    /// in open egress.
    /// </summary>
    public IReadOnlyList<string> NamedAllow { get; }

    /// <summary>Whether allow has <see cref="EgressDomains.AnyDomain"/>: any name that resolves publicly.</summary>
    public bool IsOpen { get; }

    /// <summary>The denied domains, which beat every allow.</summary>
    public IReadOnlyList<string> Deny { get; }

    /// <summary>The tools' domains that were merged into the allow list.</summary>
    public IReadOnlyList<string> ToolDomains { get; }

    /// <summary>Decides on <paramref name="host"/>, the name the agent asked for, as the proxy does.</summary>
    /// <remarks>Normalizes it on the stack (<see cref="EgressHost.Normalize"/>); allocates nothing.</remarks>
    public EgressDecision Decide(ReadOnlySpan<char> host)
    {
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        return EgressHost.Normalize(host, name, out var length) switch
        {
            HostForm.Name => DecideName(name[..length]),
            HostForm.IpLiteral => EgressDecision.IpLiteral,
            _ => EgressDecision.InvalidName,
        };
    }

    /// <summary>
    /// Decides on <paramref name="name"/>, which <see cref="EgressHost.Normalize"/> returned as a name.
    /// </summary>
    /// <returns>Denied, AllowedByName, AllowedByOpenEgress or NotAllowed, in that order of precedence.</returns>
    public EgressDecision DecideName(ReadOnlySpan<char> name)
    {
        if (_denied.Covers(name))
            return EgressDecision.Denied;
        if (_named.Covers(name))
            return EgressDecision.AllowedByName;
        return IsOpen ? EgressDecision.AllowedByOpenEgress : EgressDecision.NotAllowed;
    }
}

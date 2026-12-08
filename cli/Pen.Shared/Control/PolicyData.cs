using Pen.Shared.Egress;

namespace Pen.Shared.Control;

/// <summary>An <see cref="EgressPolicy"/> as the control channel carries it.</summary>
/// <param name="NamedAllow">The domains allowed by name (<see cref="EgressPolicy.NamedAllow"/>).</param>
/// <param name="Open">Whether open egress is on (<see cref="EgressPolicy.IsOpen"/>).</param>
/// <param name="Deny">The denied domains.</param>
/// <param name="ToolDomains">The tools' domains merged into the allow list.</param>
internal sealed record PolicyData(
    IReadOnlyList<string> NamedAllow, bool Open, IReadOnlyList<string> Deny, IReadOnlyList<string> ToolDomains)
{
    /// <summary>Describes <paramref name="policy"/>.</summary>
    public static PolicyData From(EgressPolicy policy) =>
        new(policy.NamedAllow, policy.IsOpen, policy.Deny, policy.ToolDomains);

    /// <summary>Makes the policy this describes.</summary>
    /// <exception cref="ArgumentException">An entry of <see cref="NamedAllow"/> or <see cref="Deny"/> isn't a
    /// lowercase domain or .domain wildcard.</exception>
    public EgressPolicy ToPolicy() => new(NamedAllow, Open, Deny, ToolDomains);

    /// <summary>Tells whether <paramref name="other"/> has the same lists, entry by entry, and open setting.</summary>
    /// <remarks>Not record equality, which would compare the lists by reference.</remarks>
    public bool HasSameEntries(PolicyData other) =>
        Open == other.Open
            && NamedAllow.SequenceEqual(other.NamedAllow, StringComparer.Ordinal)
            && Deny.SequenceEqual(other.Deny, StringComparer.Ordinal)
            && ToolDomains.SequenceEqual(other.ToolDomains, StringComparer.Ordinal);

    /// <summary>Finds an entry that <see cref="ToPolicy"/> would refuse, or that's missing.</summary>
    /// <returns>The first entry of <see cref="NamedAllow"/> or <see cref="Deny"/> that isn't a lowercase domain or
    /// .domain wildcard, or "null" for a null entry in any list (JSON can carry one); otherwise null.</returns>
    public string? FindInvalidEntry()
    {
        foreach (var entry in NamedAllow.Concat(Deny))
        {
            if (entry is null)
                return "null";
            if (!EgressDomains.IsValidDomain(entry))
                return entry;
        }
        foreach (var entry in ToolDomains)
        {
            if (entry is null)
                return "null";
        }
        return null;
    }
}

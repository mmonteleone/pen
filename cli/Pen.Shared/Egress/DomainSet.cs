using System.Collections.Frozen;

namespace Pen.Shared.Egress;

/// <summary>Allow or deny entries, matched against a name without allocating.</summary>
/// <remarks>
/// A plain entry covers that name; a .domain wildcard covers the domain, its subdomains, and wildcards at or under
/// it. A name is a normalized host (<see cref="EgressHost.Normalize"/>) or an entry, matched as it is: lowercase,
/// with no trailing dot.
/// </remarks>
internal sealed class DomainSet
{
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _names;

    /// <summary>The wildcards, each without its leading dot.</summary>
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _wildcards;

    /// <summary>Holds <paramref name="entries"/>.</summary>
    /// <exception cref="ArgumentException">
    /// An entry isn't a lowercase domain or .domain wildcard (<see cref="EgressDomains.IsValidDomain"/>), so it could
    /// never match as written: <see cref="EgressDomains.AnyDomain"/> is the policy's, not a set's.
    /// </exception>
    public DomainSet(IEnumerable<string> entries)
    {
        var names = new List<string>();
        var wildcards = new List<string>();
        foreach (var entry in entries)
        {
            if (!EgressDomains.IsValidDomain(entry))
            {
                throw new ArgumentException($"\"{entry}\" isn't a lowercase domain or .domain wildcard.",
                    nameof(entries));
            }
            if (entry.StartsWith('.'))
                wildcards.Add(entry[1..]);
            else
                names.Add(entry);
        }
        _names = names.ToFrozenSet(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
        _wildcards = wildcards.ToFrozenSet(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>Tells whether an entry covers <paramref name="name"/>, a normalized host or an entry.</summary>
    /// <remarks>Walks the name's parent domains by slicing: a.b.x.com checks b.x.com, x.com and com.</remarks>
    public bool Covers(ReadOnlySpan<char> name)
    {
        // A wildcard is covered only by a wildcard at or over it: example.com doesn't cover .example.com.
        if (name.StartsWith('.'))
            name = name[1..];
        else if (_names.Contains(name))
            return true;
        while (true)
        {
            if (_wildcards.Contains(name))
                return true;
            var dot = name.IndexOf('.');
            if (dot < 0)
                return false;
            name = name[(dot + 1)..];
        }
    }
}

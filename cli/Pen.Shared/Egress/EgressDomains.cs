using System.Text.RegularExpressions;

namespace Pen.Shared.Egress;

/// <summary>Validates, merges and compares allow and deny entries: domains, .domain wildcards and the star.</summary>
internal static partial class EgressDomains
{
    /// <summary>The allow entry for any domain name. It never covers a raw IP.</summary>
    public const string AnyDomain = "*";

    /// <summary>
    /// Tells whether <paramref name="domain"/> is a plain domain or a .domain wildcard, lowercase, with at least two
    /// labels, and a name the proxy could match: no longer than <see cref="EgressHost.MaxLength"/> without the
    /// wildcard's dot, and not an IP address in any form (<see cref="EgressHost.IsIpLiteral"/>).
    /// </summary>
    public static bool IsValidDomain(string domain)
    {
        var name = domain.AsSpan(domain.StartsWith('.') ? 1 : 0);
        return name.Length <= EgressHost.MaxLength && DomainRegex().IsMatch(domain) && !EgressHost.IsIpLiteral(name);
    }

    /// <summary>
    /// Tells whether <paramref name="entry"/> is valid in allow: a domain or <see cref="AnyDomain"/>.
    /// </summary>
    public static bool IsValidAllowEntry(string entry) => entry == AnyDomain || IsValidDomain(entry);

    [GeneratedRegex(@"^\.?(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex DomainRegex();

    /// <summary>Merges the sources in order, dropping duplicates and entries a wildcard already covers.</summary>
    /// <returns>The merged list, lowercased; just <see cref="AnyDomain"/> when any source has it.</returns>
    /// <remarks>
    /// ".github.com" covers "github.com" and "api.github.com"; Squid complains about overlapping dstdomain entries.
    /// <see cref="AnyDomain"/> covers every other entry.
    /// </remarks>
    public static IReadOnlyList<string> Merge(params IEnumerable<string>[] sources)
    {
        var all = sources.SelectMany(source => source)
            .Select(domain => domain.Trim().ToLowerInvariant())
            .Where(domain => domain.Length > 0)
            .ToList();
        if (all.Contains(AnyDomain))
            return [AnyDomain];
        var wildcards = all.Where(domain => domain.StartsWith('.')).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var domain in all)
        {
            if (!seen.Add(domain))
                continue;
            if (ListWildcardsOver(domain).Any(wildcard => wildcard != domain && wildcards.Contains(wildcard)))
                continue;
            result.Add(domain);
        }
        return result;
    }

    /// <summary>Merges the sources as <see cref="Merge"/> does, leaving out <see cref="AnyDomain"/>.</summary>
    /// <returns>The domains the sources allow by name, which the proxy allows in open egress too.</returns>
    public static IReadOnlyList<string> MergeNamed(params IEnumerable<string>[] sources) =>
        Merge([.. sources.Select(source => source.Where(domain => domain.Trim() != AnyDomain))]);

    /// <summary>Lists the wildcards that match <paramref name="domain"/>, a domain or a wildcard.</summary>
    /// <remarks>
    /// a.x.com is under .a.x.com, .x.com and .com. A few per name, so a list of any length is merged in time
    /// proportional to it.
    /// </remarks>
    private static IEnumerable<string> ListWildcardsOver(string domain)
    {
        var bare = domain.TrimStart('.');
        for (var at = 0; ; at = bare.IndexOf('.', at) + 1)
        {
            yield return "." + bare[at..];
            if (bare.IndexOf('.', at) < 0)
                yield break;
        }
    }

    /// <summary>
    /// Tells how much of the allowed <paramref name="domain"/> the deny entry <paramref name="denied"/> takes.
    /// </summary>
    /// <returns>
    /// All when the entry covers the domain (the same, or a wildcard over it), Part when it's under the domain's
    /// wildcard (or the domain is <see cref="AnyDomain"/>), otherwise None.
    /// </returns>
    public static DenyCoverage FindDenyCoverage(string denied, string domain)
    {
        if (Covers(denied, domain))
            return DenyCoverage.All;
        if (domain == AnyDomain || Covers(domain, denied))
            return DenyCoverage.Part;
        return DenyCoverage.None;
    }

    /// <summary>
    /// Tells whether the entry <paramref name="entry"/> covers <paramref name="name"/>, a name or another entry, as
    /// <see cref="DomainSet.Covers"/> does for a set holding just it.
    /// </summary>
    private static bool Covers(string entry, string name)
    {
        if (entry == name)
            return true;
        if (!entry.StartsWith('.'))
            return false;
        var bare = name.AsSpan().TrimStart('.');
        return bare.SequenceEqual(entry.AsSpan(1)) || bare.EndsWith(entry, StringComparison.Ordinal);
    }
}

using Pen.Sessions;
using Pen.Shared.Egress;

namespace Pen.Egress;

/// <summary>
/// Finds the hosts a project's sessions had blocked, in the proxies' event logs kept in its runtime dir, and groups
/// them by why a policy blocks them now.
/// </summary>
internal static class BlockedDomainQuery
{
    /// <summary>
    /// Finds the hosts blocked in the event logs of the sessions in the project's <paramref name="runtimeDir"/>, and
    /// groups them by what <paramref name="policy"/>, a session started now, would do with them.
    /// </summary>
    /// <returns>Each group newest last denial first; hosts the policy allows by name are left out.</returns>
    public static BlockedHosts Find(string projectKey, string runtimeDir, EgressPolicy policy)
    {
        var refusals = Directory.EnumerateDirectories(Path.Combine(runtimeDir, "sessions"))
            .SelectMany(dir => ProxyEvents.FindBlocked(new SessionDir(projectKey, dir).ReadEventLines()));
        // Grouped as the session-end lines are: deny beats every allow, "*" included, and in open egress a name it
        // blocked anyway (one resolving privately, say) is grouped apart, to be listed with no pen allow line.
        var groups = FindLatest(refusals)
            .ToLookup(entry => Allowlist.ClassifyBlocked(entry.Host, policy));
        return new(
            NotAllowed: [.. groups[BlockedAs.NotAllowed]],
            Unreachable: [.. groups[BlockedAs.Unreachable]],
            Denied: [.. groups[BlockedAs.Denied]],
            Open: policy.IsOpen);
    }

    /// <summary>Finds when each host in <paramref name="refusals"/> was last refused.</summary>
    /// <returns>Each host once, newest last denial first.</returns>
    internal static IReadOnlyList<BlockedHost> FindLatest(IEnumerable<BlockedHost> refusals)
    {
        var last = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var refusal in refusals)
        {
            if (!last.TryGetValue(refusal.Host, out var seen) || refusal.Last > seen)
                last[refusal.Host] = refusal.Last;
        }
        return [.. last.Select(entry => new BlockedHost(entry.Key, entry.Value))
            .OrderByDescending(blocked => blocked.Last)
            .ThenBy(blocked => blocked.Host, StringComparer.Ordinal)];
    }
}

/// <summary>A blocked host and when it was last blocked.</summary>
/// <param name="Host">The host the proxy denied.</param>
/// <param name="Last">When it last denied it.</param>
internal sealed record BlockedHost(string Host, DateTimeOffset Last);

/// <summary>What <see cref="BlockedDomainQuery.Find"/> found, grouped by <see cref="BlockedAs"/>.</summary>
/// <param name="NotAllowed">What nothing allows: pen allow would let them through.</param>
/// <param name="Unreachable">
/// The raw IPs, and in open egress every other name not allowed by name: pen allow wouldn't let them through.
/// </param>
/// <param name="Denied">What deny covers now.</param>
/// <param name="Open">Whether the policy has <see cref="EgressDomains.AnyDomain"/>.</param>
internal sealed record BlockedHosts(
    IReadOnlyList<BlockedHost> NotAllowed,
    IReadOnlyList<BlockedHost> Unreachable,
    IReadOnlyList<BlockedHost> Denied,
    bool Open);

using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Egress;

/// <summary>Reads what a session's proxy refused, what its watcher moved aside, and which protected paths lost their
/// protection, from its event log.</summary>
/// <remarks>
/// Each line is a <see cref="ControlReply"/> as pen-proxy writes it (<see cref="EventLogFiles"/>). Hosts and paths are
/// the agent's, so whoever prints them escapes them.
/// </remarks>
internal static class ProxyEvents
{
    /// <summary>Finds the requests the policy refused in <paramref name="lines"/>.</summary>
    /// <returns>Each refusal's host and time, in the log's order.</returns>
    /// <remarks>
    /// Requests refused before the policy saw them (malformed or unsupported) name no host, only what was sent, so
    /// they're left out, as are lines that aren't events.
    /// </remarks>
    public static IEnumerable<BlockedHost> FindBlocked(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (ParseRefusal(line) is { } refused)
                yield return new(refused.Host, refused.Time);
        }
    }

    /// <summary>Finds the hosts the policy refused in <paramref name="lines"/>.</summary>
    /// <returns>Each host once, in first-refused order.</returns>
    public static IReadOnlyList<string> FindBlockedHosts(IEnumerable<string> lines) =>
        [.. FindBlocked(lines).Select(refused => refused.Host).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Finds the .git entries, and the HEADs of directories laid out as git dirs, that the watcher moved aside in
    /// <paramref name="lines"/>, and those it couldn't move and didn't move later.
    /// </summary>
    /// <returns>Each move, in the log's order, and each that couldn't be made, once, where it was last reported.
    /// </returns>
    /// <remarks>
    /// One the watcher couldn't move is left out once a later event says it moved what was at that path: the watcher
    /// keeps trying, and reports a failure only the first time. Whatever is still there is the session-end check's to
    /// move or report.
    /// </remarks>
    public static IReadOnlyList<MovedAside> FindMovedAside(IEnumerable<string> lines)
    {
        List<MovedAside> found = [];
        foreach (var line in lines)
        {
            if (Parse(line) is ControlReply.Event { Body: var body })
            {
                if (body is GitMovedAside moved)
                    found.Add(new(moved.Tree, moved.Path, moved.MovedTo, Reason: null, moved.DirectoryMoved));
                else if (body is GitNotMovedAside notMoved)
                    found.Add(new(notMoved.Tree, notMoved.Path, MovedTo: null, notMoved.Reason));
            }
        }
        // From the end, so a failure is kept only where nothing later names its path.
        HashSet<(string Tree, string Path)> laterNamed = [];
        List<MovedAside> kept = [];
        for (var i = found.Count - 1; i >= 0; i--)
        {
            var move = found[i];
            if (laterNamed.Add((move.Tree, move.Path)) || move.MovedTo is not null)
                kept.Add(move);
        }
        kept.Reverse();
        return kept;
    }

    /// <summary>Finds the protected paths whose protection the proxy found lost in <paramref name="lines"/>.</summary>
    /// <returns>Each path and reason once, in first-found order.</returns>
    /// <remarks>The proxy reports a path once in a session, but once in each of its runs where it couldn't keep its
    /// record across a restart, so a path may be reported again, for the same reason or another.</remarks>
    public static IReadOnlyList<LostProtection> FindProtectLost(IEnumerable<string> lines)
    {
        List<LostProtection> found = [];
        HashSet<LostProtection> seen = [];
        foreach (var line in lines)
        {
            if (Parse(line) is not ControlReply.Event { Body: ProtectLost lost })
                continue;
            LostProtection protection = new(lost.Tree, lost.Path, lost.Reason);
            if (seen.Add(protection))
                found.Add(protection);
        }
        return found;
    }

    /// <summary>Parses <paramref name="line"/> as an event of a refusal the policy made.</summary>
    /// <returns>The refusal, or null for any other line.</returns>
    internal static EgressDecided? ParseRefusal(string line) =>
        Parse(line) is ControlReply.Event { Body: EgressDecided decided }
            && decided.Decision == EgressOutcome.Refused
            && decided.Reason is not (EgressReason.Malformed or EgressReason.Unsupported)
            && decided.Host.Length > 0
                ? decided
                : null;

    /// <summary>Parses <paramref name="line"/> as a reply.</summary>
    /// <returns>The reply, or null for a line that isn't one.</returns>
    private static ControlReply? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, ControlJson.Default.ControlReply);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return null;
        }
    }
}

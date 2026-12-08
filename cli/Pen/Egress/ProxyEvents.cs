using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Egress;

/// <summary>Reads what a session's proxy refused from its event log.</summary>
/// <remarks>
/// Each line is a <see cref="ControlReply"/> as pen-proxy writes it (<see cref="EventLogFiles"/>). Hosts are the
/// agent's, so whoever prints them escapes them.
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

    /// <summary>Parses <paramref name="line"/> as an event of a refusal the policy made.</summary>
    /// <returns>The refusal, or null for any other line.</returns>
    internal static EgressDecided? ParseRefusal(string line)
    {
        ControlReply? reply;
        try
        {
            reply = JsonSerializer.Deserialize(line, ControlJson.Default.ControlReply);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return null;
        }
        return reply is ControlReply.Event { Body: EgressDecided decided }
            && decided.Decision == EgressOutcome.Refused
            && decided.Reason is not (EgressReason.Malformed or EgressReason.Unsupported)
            && decided.Host.Length > 0
                ? decided
                : null;
    }
}

using System.Text.Json;

namespace Pen.IntegrationTests.Harness;

/// <summary>Reads a session's proxy event log: the JSON lines pen-proxy writes to events.jsonl.1 and events.jsonl in
/// the session dir's events/.</summary>
internal static class ProxyEventLog
{
    /// <summary>Reads the events in a session's event log, oldest first.</summary>
    /// <param name="sessionDir">The session dir.</param>
    /// <returns>Each event's body (the "event" of a line whose type is "event"); other lines are left out.</returns>
    public static IReadOnlyList<JsonElement> ReadEvents(string sessionDir)
    {
        List<JsonElement> events = [];
        foreach (var name in (string[])["events.jsonl.1", "events.jsonl"])
        {
            var path = Path.Combine(sessionDir, "events", name);
            if (!File.Exists(path))
                continue;
            foreach (var line in File.ReadLines(path))
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.GetProperty("type").GetString() == "event")
                    events.Add(root.GetProperty("event").Clone());
            }
        }
        return events;
    }

    /// <summary>Reads the egress proxy's decisions in a session's event log, oldest first.</summary>
    /// <param name="sessionDir">The session dir.</param>
    /// <returns>The decisions.</returns>
    public static IReadOnlyList<EgressEvent> ReadEgress(string sessionDir) =>
        [.. ReadEvents(sessionDir)
            .Where(body => body.GetProperty("kind").GetString() == "egress")
            .Select(body => new EgressEvent(
                body.GetProperty("method").GetString() ?? "",
                body.GetProperty("host").GetString() ?? "",
                body.GetProperty("port").GetInt32(),
                body.GetProperty("decision").GetString() ?? "",
                body.GetProperty("reason").GetString() ?? ""))];

    /// <summary>Counts the policy-applied events in a session's event log: one for each live update its proxy put in
    /// force.</summary>
    /// <param name="sessionDir">The session dir.</param>
    /// <returns>How many there are.</returns>
    public static int CountPoliciesApplied(string sessionDir) =>
        ReadEvents(sessionDir).Count(body => body.GetProperty("kind").GetString() == "policy-applied");
}

/// <summary>One decision of the egress proxy, as its event log has it.</summary>
/// <param name="Method">The request's method, such as CONNECT or GET.</param>
/// <param name="Host">The host asked for.</param>
/// <param name="Port">The port asked for, or 0 when it isn't known.</param>
/// <param name="Decision">allowed, refused or unreachable.</param>
/// <param name="Reason">Why, such as not-allowed or named-allow.</param>
internal sealed record EgressEvent(string Method, string Host, int Port, string Decision, string Reason)
{
    public override string ToString() => $"{Method} {Host}:{Port} {Decision} ({Reason})";
}

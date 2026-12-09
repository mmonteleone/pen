using System.Globalization;
using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>Writes the files a session's proxy has: proxy.json, and its event log as pen-proxy writes it.</summary>
internal static class ProxyTestFiles
{
    /// <summary>The wiring of a session whose project has no git dir the filter serves.</summary>
    public static ProxyFileWiring NoFilter { get; } = new(new("/p", null, null, []), "/run/s1/git-closed");

    /// <summary>Writes <paramref name="session"/>'s proxy.json as a session's start does.</summary>
    /// <param name="session">The session.</param>
    /// <param name="policy">The policy; none allows or denies nothing.</param>
    /// <param name="revision">Its revision.</param>
    public static void WriteConfig(SessionDir session, EgressPolicy? policy = null, long revision = 1)
    {
        Directory.CreateDirectory(session.ProxyConfigDir);
        session.WriteProxyConfig(ProxyConfigFile.ForSession(
            SessionFiles.ProxyEventsDir, policy ?? new([], open: false, deny: [], toolDomains: []), revision,
            new("/p", "/p/.git", []), new([new("/p/.git")])));
    }

    /// <summary>Makes an event log line of a request the proxy decided on.</summary>
    /// <param name="time">When, as an ISO 8601 UTC time.</param>
    /// <param name="host">The host asked for.</param>
    /// <param name="reason">Why it decided as it did.</param>
    /// <param name="decision">What it decided.</param>
    /// <param name="port">The port asked for.</param>
    public static string Event(
        string time, string host, EgressReason reason, EgressOutcome decision = EgressOutcome.Refused,
        int port = 443) =>
        JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Event(new EgressDecided(
                DateTimeOffset.Parse(time, CultureInfo.InvariantCulture), "172.18.0.3",
                port == 443 ? "CONNECT" : "GET", host, port, decision, reason)),
            ControlJson.Default.ControlReply);

    /// <summary>Writes <paramref name="lines"/> as the session's current event log file, events.jsonl.</summary>
    public static void WriteEvents(SessionDir session, params string[] lines) =>
        WriteEventFile(session, EventLogFiles.Current, lines);

    /// <summary>Writes <paramref name="lines"/> as the event log file <paramref name="name"/>.</summary>
    public static void WriteEventFile(SessionDir session, string name, params string[] lines)
    {
        Directory.CreateDirectory(session.EventsDir);
        File.WriteAllText(Path.Combine(session.EventsDir, name), string.Concat(lines.Select(line => line + "\n")));
    }
}

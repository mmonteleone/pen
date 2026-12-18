using System.Globalization;
using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>Writes the files a session's proxy has: proxy.json, and its event log as pen-proxy writes it.</summary>
internal static class ProxyTestFiles
{
    /// <summary>The wiring of a session whose project has no git dir the filter serves.</summary>
    public static ProxyFileWiring NoFilter { get; } = new(new("/p", null, null, []));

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

    /// <summary>Makes an event log line of a .git the watcher moved aside.</summary>
    /// <param name="tree">The tree it watched.</param>
    /// <param name="path">Where the .git was, relative to the tree.</param>
    /// <param name="movedTo">Where it is now, relative to the tree.</param>
    /// <param name="directoryMoved">Whether its directory had been moved where the watcher couldn't name.</param>
    public static string Moved(string tree, string path, string movedTo, bool directoryMoved = false) =>
        JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Event(new GitMovedAside(DateTimeOffset.UnixEpoch, tree, path, movedTo, directoryMoved)),
            ControlJson.Default.ControlReply);

    /// <summary>Makes an event log line of a protected path whose protection the proxy found lost.</summary>
    /// <param name="tree">The project dir.</param>
    /// <param name="path">The path, relative to the project dir.</param>
    /// <param name="reason">What the proxy found there.</param>
    public static string ProtectLost(string tree, string path, ProtectLoss reason) =>
        JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Event(new Shared.Control.ProtectLost(DateTimeOffset.UnixEpoch, tree, path, reason)),
            ControlJson.Default.ControlReply);

    /// <summary>Makes an event log line of a .git the watcher couldn't move aside.</summary>
    /// <param name="tree">The tree it watched.</param>
    /// <param name="path">Where the .git is, relative to the tree.</param>
    /// <param name="reason">Why it couldn't.</param>
    public static string NotMoved(string tree, string path, string reason) =>
        JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Event(new GitNotMovedAside(DateTimeOffset.UnixEpoch, tree, path, reason)),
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

using System.Globalization;
using System.Text.Json;
using Pen.Platform;
using Pen.Shared.Control;

namespace Pen.Commands;

/// <summary>What pen watch writes: a line per decision, and each ask with what its answers do.</summary>
/// <remarks>Every host, method and client comes from the agent through the proxy, so each is escaped with
/// <see cref="Out.Field"/>; nothing here writes.</remarks>
internal static class WatchLines
{
    /// <summary>Formats a request the proxy decided on, as one line for stdout.</summary>
    /// <param name="session">The session, as pen watch names it (<see cref="WatchedSession.Label"/>).</param>
    /// <param name="decided">The decision.</param>
    /// <returns>The time, session, method, host and port, outcome and reason, and how long it was held, if it was;
    /// without a newline.</returns>
    public static string FormatDecision(string session, EgressDecided decided)
    {
        var line = $"{FormatTime(decided.Time)}  {session}  {Out.Field(decided.Method)} " +
            $"{FormatDestination(decided.Host, decided.Port)}  {Name(decided.Decision)} ({Name(decided.Reason)})";
        if (decided.HeldMilliseconds > 0)
        {
            line += string.Create(CultureInfo.InvariantCulture,
                $", held {decided.HeldMilliseconds / 1000.0:0.0} s");
        }
        return line;
    }

    /// <summary>Whether pen watch shows <paramref name="decided"/> without --verbose: every request but one a rule let
    /// through without holding it.</summary>
    public static bool IsWorthShowing(EgressDecided decided) =>
        decided.Decision != EgressOutcome.Allowed || decided.HeldMilliseconds > 0
        || decided.Reason == EgressReason.AllowedOnce;

    /// <summary>Formats a request held for an answer, as one line for stdout, when pen watch only shows.</summary>
    public static string FormatHeld(string session, EgressAsked asked) =>
        $"{FormatTime(asked.Time)}  {session}  {Out.Field(asked.Method)} " +
        $"{FormatDestination(asked.Host, asked.Port)}  held until {FormatTime(asked.Deadline)} for an answer";

    /// <summary>Formats the end of an ask, as one line for stdout, when pen watch only shows.</summary>
    public static string FormatAskEnded(string session, EgressAsked asked, EgressAskEnded ended) =>
        $"{FormatTime(ended.Time)}  {session}  {Out.Field(asked.Method)} " +
        $"{FormatDestination(asked.Host, asked.Port)}  ask ended ({Name(ended.Outcome)})";

    /// <summary>Formats the request an ask holds: its method, host and port.</summary>
    public static string FormatRequest(EgressAsked asked) =>
        $"{Out.Field(asked.Method)} {FormatDestination(asked.Host, asked.Port)}";

    /// <summary>Formats a host and port, escaped; the host alone when the port isn't known.</summary>
    public static string FormatDestination(string host, int port) =>
        port > 0 ? string.Create(CultureInfo.InvariantCulture, $"{Out.Field(host)}:{port}") : Out.Field(host);

    /// <summary>Formats a time of the proxy's as the local time of day.</summary>
    public static string FormatTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Says how an ask ended, worded to follow the request.</summary>
    /// <param name="outcome">What ended it; null when the connection to the proxy ended under it.</param>
    public static string DescribeEnd(AskOutcome? outcome) => outcome switch
    {
        AskOutcome.Allowed => "a policy now allows it, so it went on",
        AskOutcome.Denied => "a policy now denies it, so it was refused",
        AskOutcome.Once => "answered elsewhere: let through once",
        AskOutcome.Refused => "answered elsewhere: refused",
        AskOutcome.Timeout => "nobody answered in time, so it was refused",
        AskOutcome.NoAskers => "no pen watch was asking any more, so it was refused",
        AskOutcome.Stopping => "the proxy is stopping, so it was refused",
        _ => "the connection to the session's proxy ended, so it's no longer held",
    };

    /// <summary>Formats the choices for an ask, each saying where it writes. The host and the session's project are
    /// on the lines above, so no choice repeats them and each fits a narrow terminal.</summary>
    /// <param name="grantable">Whether the host is one pen allow takes, so that the choices that save a rule apply.
    /// </param>
    /// <param name="hasProject">Whether the asking session's project dir is known, for its .pen/config.toml.</param>
    /// <param name="userConfig">The user's config.toml, as shown.</param>
    /// <returns>A line per choice.</returns>
    public static IReadOnlyList<string> FormatChoices(bool grantable, bool hasProject, string userConfig)
    {
        List<string> lines = ["[o] let this request through once"];
        if (grantable)
        {
            lines.Add("[s] allow this host in this session");
            if (hasProject)
                lines.Add("[p] allow it in this project's .pen/config.toml");
            lines.Add($"[g] allow it in {userConfig}, for every project");
            lines.Add("[d] deny this host in this session");
        }
        lines.Add("[⏎] refuse this request");
        if (!grantable)
            lines.Add("(no rule can name this host: let it through once or refuse it)");
        return lines;
    }

    /// <summary>Gets the name the control protocol gives <paramref name="value"/>, as in not-allowed.</summary>
    private static string Name(EgressReason value) =>
        JsonSerializer.Serialize(value, ControlJson.Default.EgressReason).Trim('"');

    private static string Name(EgressOutcome value) =>
        JsonSerializer.Serialize(value, ControlJson.Default.EgressOutcome).Trim('"');

    private static string Name(AskOutcome value) =>
        JsonSerializer.Serialize(value, ControlJson.Default.AskOutcome).Trim('"');
}

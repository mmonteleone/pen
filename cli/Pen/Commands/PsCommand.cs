using System.Text.RegularExpressions;
using Pen.GitProtection;
using Pen.Platform;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>Runs pen ps: lists every project's running sessions.</summary>
internal sealed partial class PsCommand(HostEnv host, TimeProvider clock)
{
    private const int MaxCommand = 80;

    /// <summary>The table's column names.</summary>
    internal static readonly IReadOnlyList<string> Header =
        ["PROJECT", "SESSION", "DOCKER", "EGRESS", "PORTS", "TOOLS", "AGE", "COMMAND"];

    /// <summary>
    /// Writes the table of running sessions to stdout, or a note that there are none, then a warning for each session
    /// whose check at its end is pending.
    /// </summary>
    /// <param name="showHeader">Whether the table starts with its header row: false for --no-header.</param>
    /// <returns>0.</returns>
    public int Run(bool showHeader)
    {
        var sessions = SessionRegistry.FindRunningEverywhere(host);
        if (sessions.Count == 0)
            Out.WriteLine("no sessions running");
        else
            Out.WriteTable(Header, ListRows(host, sessions, clock.GetUtcNow().UtcDateTime), showHeader);
        foreach (var pending in SessionRegistry.FindEndCheckPendingEverywhere(host))
            Out.Warning(DescribePendingCheck(host, pending));
        return 0;
    }

    /// <summary>
    /// Words the warning for <paramref name="session"/>, whose end check couldn't finish, so it's kept open for the
    /// next pen command in its project to check again (<see cref="SessionDir.EndCheckPendingMarker"/>): its check of
    /// the working tree, or a docker session's check of Git.
    /// </summary>
    /// <remarks>
    /// A session whose project dir isn't there any more can't be checked again, so the hint names how to end it.
    /// </remarks>
    private static MessageParts DescribePendingCheck(HostEnv host, SessionDir session)
    {
        var dir = session.ReadEnv().GetValueOrDefault("PROJECT_DIR");
        var project = dir is null ? "?" : Out.Field(host.Display(dir));
        var hint = GitCheckWording.GoneProjectWayOut(session, dir)
            ?? $"run {GitCheckWording.RetryCommand} there to see what it couldn't check";
        if (session.NeedsFullCheck)
        {
            List<string> details =
            [
                "Git run there could run code the sandbox planted where the check couldn't look. The next pen " +
                    "command there checks again, and no session starts there until that check finishes.",
            ];
            if (session.ReadServedCommonDirs().Count > 0)
                details.Add(GitCheckWording.RecheckMovesOutsideHooks);
            return new($"session {Out.Field(session.Id)} ended, but pen couldn't finish checking Git in {project}",
                details, hint);
        }
        return new(
            $"session {Out.Field(session.Id)} ended, but pen couldn't check all of {project} for repos its " +
                "sandbox made",
            [
                "Git run there could use a repo the sandbox planted where the check couldn't look. The next pen " +
                    "command there checks again, and no session starts there until that check finishes.",
            ],
            hint);
    }

    /// <summary>One session's row, and what the rows are sorted by.</summary>
    /// <param name="Project">The project dir the session started in, as shown.</param>
    /// <param name="Started">When the session started, if that's known.</param>
    /// <param name="Cells">The row's cells after the project's.</param>
    private sealed record Row(string Project, DateTime? Started, string[] Cells);

    /// <summary>Lists the table's rows: one per session, by project, oldest first.</summary>
    /// <returns>The rows, each with a cell per column of <see cref="Header"/>.</returns>
    internal static IReadOnlyList<IReadOnlyList<string>> ListRows(
        HostEnv host, IEnumerable<SessionDir> sessions, DateTime now) =>
        [
            .. sessions
                .Select(session => DescribeRow(host, session, now))
                .OrderBy(row => row.Project, StringComparer.Ordinal)
                .ThenBy(row => row.Started ?? DateTime.MaxValue)
                .Select(row => (IReadOnlyList<string>)[row.Project, .. row.Cells]),
        ];

    /// <summary>Describes <paramref name="session"/>'s row, from the files its Pen recorded.</summary>
    /// <remarks>
    /// A session whose agent is paused (<see cref="IsPaused"/>) is marked "(paused)", and one with pen attaches
    /// running "(N attached)"; one with both, "(paused, N attached)". The marks follow the ID so the columns stay as
    /// they are.
    /// </remarks>
    private static Row DescribeRow(HostEnv host, SessionDir session, DateTime now)
    {
        var started = session.ReadStarted();
        var project = session.ReadEnv().TryGetValue("PROJECT_DIR", out var dir) ? Out.Field(host.Display(dir)) : "?";
        string[] cells =
        [
            Out.Field(session.Id) + Mark(IsPaused(session), AttachFile.CountHeld(session)),
            File.Exists(session.DockerMarker) ? "docker" : "",
            session.ReadEgress().IsOpen ? "open" : "",
            string.Join(',', session.ReadPorts()),
            string.Join(',', session.ReadTools().Select(Out.Field)),
            started is { } time ? FormatAge(now - time) : "?",
            Describe(session.ReadCommand()),
        ];
        return new(project, started, cells);
    }

    /// <summary>Marks a session's ID with its state: " (paused)", " (2 attached)", both, or nothing.</summary>
    private static string Mark(bool paused, int attached) => (paused, attached) switch
    {
        (true, > 0) => $" (paused, {attached} attached)",
        (true, _) => " (paused)",
        (false, > 0) => $" ({attached} attached)",
        _ => "",
    };

    /// <summary>
    /// Tells whether <paramref name="session"/>'s agent is paused: its project's paused file lists it, or its own pen
    /// has paused it while its proxy isn't ready (<see cref="SessionDir.ProxyPausedMarker"/>), and Docker says it is,
    /// so a crash before the pause doesn't mark a running session.
    /// </summary>
    /// <remarks>
    /// When Docker can't be asked, nothing is marked: a missing mark is safer to read than one that may be wrong, and
    /// pen ps still lists the session.
    /// </remarks>
    private static bool IsPaused(SessionDir session)
    {
        if (!File.Exists(session.ProxyPausedMarker)
            && (SessionPause.ReadNames(SessionPause.GetPausedFile(session.RuntimeDir)) is not { } names
                || !names.Contains(session.Container, StringComparer.Ordinal)))
        {
            return false;
        }
        try
        {
            return Docker.IsPaused(session.Container);
        }
        catch (PenException)
        {
            return false;
        }
    }

    /// <summary>Formats how long ago: 45s, 12m, 3h05m, 2d04h.</summary>
    internal static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero)
            age = TimeSpan.Zero;
        if (age.TotalMinutes < 1)
            return $"{(int)age.TotalSeconds}s";
        if (age.TotalHours < 1)
            return $"{(int)age.TotalMinutes}m";
        if (age.TotalDays < 1)
            return $"{(int)age.TotalHours}h{age.Minutes:00}m";
        return $"{(int)age.TotalDays}d{age.Hours:00}h";
    }

    /// <summary>Describes the command on one line, shell-quoted where needed.</summary>
    /// <returns>
    /// The line, cut at <see cref="MaxCommand"/> characters; "(shell)" when it's empty, "?" when the session didn't
    /// record it.
    /// </returns>
    internal static string Describe(string[]? command)
    {
        if (command is null)
            return "?";
        if (command.Length == 0)
            return "(shell)";
        var line = string.Join(' ', command.Select(Quote));
        line = Out.Field(Whitespace().Replace(line, " "));
        return line.Length <= MaxCommand ? line : line[..(MaxCommand - 1)] + "…";
    }

    /// <summary>Quotes <paramref name="argument"/> for a shell, unless it needs none.</summary>
    private static string Quote(string argument) =>
        argument.Length > 0 && Plain().IsMatch(argument) ? argument : "'" + argument.Replace("'", "'\\''") + "'";

    [GeneratedRegex(@"^[A-Za-z0-9_@%+=:,./-]+$")]
    private static partial Regex Plain();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

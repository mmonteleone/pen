using System.Text.RegularExpressions;
using Pen.GitProtection;
using Pen.Platform;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>Runs pen ps: lists every project's open sessions.</summary>
internal sealed partial class PsCommand(HostEnv host, TimeProvider clock)
{
    private const int MaxCommand = 80;

    /// <summary>The table's column names.</summary>
    internal static readonly IReadOnlyList<string> Header =
        ["PROJECT", "SESSION", "DOCKER", "EGRESS", "PORTS", "TOOLS", "AGE", "COMMAND"];

    /// <summary>
    /// Writes the table of open sessions that are running or whose Pen has exited to stdout, or a note that no session
    /// is open, then a warning for each whose Pen has exited and nothing has ended, each whose check at its end is
    /// pending, and each kept open for its protected copies.
    /// </summary>
    /// <param name="showHeader">Whether the table starts with its header row: false for --no-header.</param>
    /// <returns>0.</returns>
    /// <remarks>
    /// A session whose end check is pending, or that's kept for its copies, has ended: its containers are gone, so it
    /// isn't in the table unless it's running, as while a pen command ends it again.
    /// </remarks>
    public int Run(bool showHeader)
    {
        var open = SessionRegistry.FindOpenEverywhere(host).ToList();
        List<SessionDir> listed = [];
        List<SessionDir> exited = [];
        List<(SessionDir Session, IReadOnlyList<string> Replaced)> kept = [];
        foreach (var session in open)
        {
            var running = SessionRegistry.IsRunning(session);
            if (running)
                listed.Add(session);
            if (running || File.Exists(session.EndCheckPendingMarker))
                continue;
            if (session.ReadKeptForCopies() is { Count: > 0 } replaced)
                kept.Add((session, replaced));
            else
                exited.Add(session);
        }
        listed.AddRange(exited);
        if (open.Count == 0)
            Out.WriteLine("no sessions running");
        else if (listed.Count > 0)
            Out.WriteTable(Header, ListRows(host, listed, clock.GetUtcNow().UtcDateTime), showHeader);
        foreach (var session in exited)
            Out.Warning(DescribeExited(host, session));
        // A running session whose last end left its check pending is being ended again: it's warned of too.
        foreach (var session in open.Where(session => File.Exists(session.EndCheckPendingMarker)))
            Out.Warning(DescribePendingCheck(host, session));
        foreach (var (session, replaced) in kept)
            Out.Warning(DescribeKeptForCopies(host, session, replaced));
        return 0;
    }

    /// <summary>
    /// Words the warning for <paramref name="session"/>, whose Pen has exited with no shells attached, and which no pen
    /// command has ended yet: its containers may still be running, with nothing checking its proxy, until a pen command
    /// in its project ends it.
    /// </summary>
    /// <remarks>
    /// Recovery ends a project's sessions from any of its dirs, so the hint names the main checkout, as recovery's own
    /// advice does. Where that isn't there any more, no pen command reaches it there, and pen clean --stale lists how
    /// to end it.
    /// </remarks>
    private static MessageParts DescribeExited(HostEnv host, SessionDir session)
    {
        var dir = session.ReadRepoDir() ?? session.ReadEnv().GetValueOrDefault("PROJECT_DIR");
        var shown = dir is null ? "?" : Out.Field(host.Display(dir));
        var hint = dir is not null && Directory.Exists(dir)
            ? $"run {GitCheckWording.RetryCommand} in {shown} to end it"
            : $"{shown} isn't there any more, so no pen command there ends it: pen clean --stale lists how to";
        return new($"session {Out.Field(session.Id)}'s pen has exited: its containers may still be running, with " +
            "nothing checking its proxy, until a pen command in its project ends it", [], hint);
    }

    /// <summary>
    /// Words the warning for <paramref name="session"/>, a docker session whose end kept it open for the copies of
    /// protected files it couldn't put back because <paramref name="replaced"/> aren't the directories it pinned any
    /// more, with the advice its end gave (<see cref="GitCheckWording.KeptCopiesGoneAdvice"/>), which each pen command
    /// in its project repeats.
    /// </summary>
    private static MessageParts DescribeKeptForCopies(
        HostEnv host, SessionDir session, IReadOnlyList<string> replaced)
    {
        var dir = session.ReadEnv().GetValueOrDefault("PROJECT_DIR");
        var project = dir is null ? "?" : Out.Field(host.Display(dir));
        var advice = GitCheckWording.KeptCopiesGoneAdvice(session, replaced);
        return new($"session {Out.Field(session.Id)} in {project} ended, but stays open for the copies of its " +
            "protected files", [advice.Headline, .. advice.Details], advice.Hint);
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
    /// A session whose agent is paused (<see cref="IsPaused"/>) is marked "(paused)", one whose own Pen has exited
    /// "(pen exited)", and one with pen attaches running "(N attached)"; one with several, "(paused, pen exited, N
    /// attached)". The marks follow the ID so the columns stay as they are.
    /// </remarks>
    private static Row DescribeRow(HostEnv host, SessionDir session, DateTime now)
    {
        var started = session.ReadStarted();
        var project = session.ReadEnv().TryGetValue("PROJECT_DIR", out var dir) ? Out.Field(host.Display(dir)) : "?";
        string[] cells =
        [
            Out.Field(session.Id) + Mark(IsPaused(session), !SessionRegistry.IsOwned(session),
                AttachFile.CountHeld(session)),
            File.Exists(session.DockerMarker) ? "docker" : "",
            session.ReadEgress().IsOpen ? "open" : "",
            string.Join(',', session.ReadPorts()),
            string.Join(',', session.ReadTools().Select(Out.Field)),
            started is { } time ? FormatAge(now - time) : "?",
            Describe(session.ReadCommand()),
        ];
        return new(project, started, cells);
    }

    /// <summary>
    /// Marks a session's ID with its state: " (paused)", " (pen exited)", " (2 attached)", several of those in one,
    /// or nothing.
    /// </summary>
    private static string Mark(bool paused, bool exited, int attached)
    {
        List<string> marks = [];
        if (paused)
            marks.Add("paused");
        if (exited)
            marks.Add("pen exited");
        if (attached > 0)
            marks.Add($"{attached} attached");
        return marks.Count == 0 ? "" : $" ({string.Join(", ", marks)})";
    }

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

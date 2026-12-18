using System.Diagnostics;
using Pen.Egress;
using Pen.Masking;
using Pen.Platform;
using Pen.Sessions;
using Pen.Shared.Control;

namespace Pen.GitProtection;

/// <summary>
/// Words the .git check's warnings: what it moved aside and how to put it back, what to do about a session that kept
/// its copies, and that a directory wasn't checked. Each is a headline and details, without "pen: " on any line.
/// </summary>
internal static class GitCheckWording
{
    /// <summary>
    /// Starts a session that does nothing, which first finishes any session left unfinished, or refuses.
    /// </summary>
    internal const string RetryCommand = "pen true";

    /// <summary>
    /// Says that checking a docker session's Git again also moves aside the hooks new since its start in the repos
    /// outside the project it served, which the user may have added since.
    /// </summary>
    internal const string RecheckMovesOutsideHooks = "Checking again also moves aside the hooks that are new since " +
        "the session started in the repos outside the project it served, any you've added since included, naming " +
        "each.";

    /// <summary>Says how to clear what stops a rename the check couldn't make.</summary>
    private const string ClearWhatStopsTheRename = "clear what stops the rename, such as a file flag (chflags on " +
        "macOS, chattr on Linux), a deny delete ACL (chmod -N on macOS) or a mount";

    /// <summary>
    /// Says what the check of a project dir that was moved or replaced during a session leaves for the user to do,
    /// after "find where it went, and": the agent may have reached the real git dirs below it once it was moved, and
    /// none of them was checked.
    /// </summary>
    internal const string MovedProjectAdvice = "check the config and hooks of its git dirs (its own .git, and those " +
        "of the repos nested in it and of its submodules) before running git in them: none of them was checked, and " +
        "the sandbox may have reached them once the project was moved";

    /// <summary>
    /// Warns that the project dir <paramref name="dir"/> is a symlink to the project, moved during a session without
    /// Docker-in-Docker, whose working tree its end check reached through it, but not its git dirs.
    /// </summary>
    public static MessageParts ProjectThroughLinkWarning(string dir) =>
        new($"{Out.Field(dir)} is a symlink to the project dir, which was moved during the session.",
            ["pen checked its working tree for repos the sandbox made through the symlink, but not its git dirs."],
            $"The project is where the symlink leads: {MovedProjectAdvice}.");

    /// <summary>The indent of an item nested under a detail line.</summary>
    private const string Nested = "  ";

    /// <summary>
    /// Says the check removed the deny delete ACL entry Docker Desktop for Mac leaves from <paramref name="path"/>, and
    /// whether it then moved it aside (<paramref name="movedAside"/>): something else, a file flag say, can still stop
    /// the rename. The path is shown relative to <paramref name="dir"/>, the directory checked.
    /// </summary>
    public static string AclRemoved(string dir, string path, bool movedAside) =>
        $"removed a deny delete ACL (Docker Desktop leaves one) from {PathChecks.FormatPath(dir, path)} " +
        (movedAside ? "so it could be moved aside" : "to move it aside, but it still couldn't be moved");

    /// <summary>How many of the repos the proxy's watcher moved aside its warning lists.</summary>
    internal const int MaxWatcherMovesListed = 20;

    /// <summary>
    /// Says that a repo made on this machine while a session ran can't be told from one its sandbox made, and so is
    /// moved aside too.
    /// </summary>
    private const string HostReposMovedToo = "pen can't tell a repo made on this machine while the session ran (by " +
        "git init or git clone in the project, or git worktree add of a repo whose worktrees the session didn't " +
        "serve) from one the sandbox made, so it moves those aside too.";

    /// <summary>
    /// Words the warning about what moved or was removed, why, and how to put it back. Paths are shown relative to the
    /// project dir.
    /// </summary>
    /// <param name="dir">The directory checked.</param>
    /// <param name="moved">What the check moved aside, removed, or couldn't.</param>
    /// <param name="afterSession">
    /// Whether a session just ended there, rather than a command checking before it runs git.
    /// </param>
    public static MessageParts Warning(string dir, IReadOnlyList<Quarantined> moved, bool afterSession)
    {
        var headline = (afterSession ? "this session left git files" : "this repo has git files") +
            " that would make git on this machine run code from the sandbox.";
        List<string> details = [DescribeMoves(moved)];
        foreach (var quarantined in moved)
        {
            var line = Nested + PathChecks.FormatPath(dir, quarantined.From);
            switch (quarantined)
            {
                case Quarantined.LinkRemoved removed:
                    line += $" (a symlink to {Out.Field(removed.LinkTarget)}) removed";
                    break;
                case Quarantined.Moved renamed:
                    line += " → " + PathChecks.FormatPath(dir, renamed.To);
                    break;
                case Quarantined.Failed:
                    break;
                default:
                    throw new UnreachableException();
            }
            details.Add(line);
            details.Add(Nested + Nested + quarantined.Why);
        }
        var restorable = moved.Where(quarantined => quarantined is not Quarantined.Failed).ToList();
        if (restorable.Count > 0)
        {
            details.Add("Inspect each one before putting it back (a hook or a " +
                "core.* setting in its config runs on this machine). To restore one:");
            foreach (var quarantined in restorable)
            {
                switch (quarantined)
                {
                    case Quarantined.LinkRemoved removed:
                        details.Add(Nested + FormatRemakeCommand(removed));
                        break;
                    case Quarantined.Moved renamed:
                        details.Add(Nested + FormatMoveBackCommand(renamed));
                        break;
                    case Quarantined.Failed:
                        break;
                    default:
                        throw new UnreachableException();
                }
            }
        }
        return new(headline, details);
    }

    /// <summary>Words the line above the list of what moved: what happened to them, which each entry details.
    /// </summary>
    private static string DescribeMoves(IReadOnlyList<Quarantined> moved)
    {
        var failed = moved.Count(quarantined => quarantined is Quarantined.Failed);
        if (failed > 0 && failed == moved.Count)
            return "pen couldn't move them out of git's way:";
        var how = moved.Any(quarantined => quarantined is Quarantined.LinkRemoved)
            ? "moved out of git's way, or removed"
            : "moved out of git's way";
        return failed == 0 ? $"They've been {how}:" : $"Some have been {how}; the rest say why pen couldn't:";
    }

    /// <summary>
    /// Words the warning about what the check of the working tree alone, at the end of a session without
    /// Docker-in-Docker, moved or removed (<see cref="GitCheck.RunOnTreeAtSessionEnd"/>): as <see cref="Warning"/>
    /// does, adding that a repo made on this machine during the session is moved aside too.
    /// </summary>
    public static MessageParts TreeWarning(string dir, IReadOnlyList<Quarantined> moved)
    {
        var warning = Warning(dir, moved, afterSession: true);
        var anyMoved = moved.Any(quarantined => quarantined is not Quarantined.Failed);
        return warning with
        {
            Details =
            [
                .. warning.Details,
                HostReposMovedToo + (anyMoved ? " If one is yours, inspect it, then put it back as above." : ""),
            ],
        };
    }

    /// <summary>
    /// Words the warning about the repos the proxy's watcher moved aside while a session ran, and those it couldn't
    /// move: from where, to where, and how to put each back, the first <see cref="MaxWatcherMovesListed"/> of them.
    /// </summary>
    /// <param name="moves">What the watcher moved or couldn't move (<see cref="ProxyEvents.FindMovedAside"/>).</param>
    /// <param name="logRotated">
    /// Whether the proxy's event log has rotated, so the earliest moves may be missing from <paramref name="moves"/>.
    /// </param>
    /// <remarks>Paths are shown in full, and escaped: the agent chose their names.</remarks>
    public static MessageParts WatcherWarning(IReadOnlyList<MovedAside> moves, bool logRotated)
    {
        var listed = moves.Take(MaxWatcherMovesListed).ToList();
        // An agent that recreates a .git again and again is moved aside each time: count each path once.
        var paths = moves.Select(move => (move.Tree, move.Path)).Distinct().Count();
        var count = paths == 1 ? "1 repo" : $"{paths} repos";
        List<string> details = [];
        foreach (var move in listed)
        {
            var from = Out.Field(JoinTree(move.Tree, move.Path));
            var line = move.MovedTo is { } movedTo
                ? $"{from} → {Out.Field(JoinTree(move.Tree, movedTo))}"
                : $"{from} couldn't be moved: {Out.Field(move.Reason ?? "")}";
            if (move.IsGitDirLayout)
                line += " (its directory was laid out as a git dir: with its HEAD moved, git doesn't take it for one)";
            if (move.DirectoryMoved)
            {
                line += " (where it was found: its directory couldn't be found at that path as the proxy moved it, " +
                    "since it was moved, removed or shut)";
            }
            details.Add(Nested + line);
        }
        if (moves.Count > listed.Count)
            details.Add($"{Nested}… and {moves.Count - listed.Count} more");
        if (logRotated)
        {
            details.Add("The proxy's event log rotated during the session, so moves from early in it may be missing " +
                "here: look for ….pen-quarantine names in the project.");
        }
        if (listed.Any(move => move.MovedTo is null))
            details.Add("The check at the session's end moves aside what couldn't be moved, or says why it can't.");
        var restorable = listed.Where(move => move.MovedTo is not null).ToList();
        if (restorable.Count > 0)
        {
            details.Add("Inspect each one before putting it back (a hook or a core.* setting in its config runs on " +
                "this machine). To restore one listed above:");
            details.AddRange(restorable.Select(move => Nested + FormatMoveBackCommand(move)));
            if (restorable.Any(move => !move.IsGitDirLayout))
            {
                details.Add("The proxy also renames the HEAD in a .git directory it moves to HEAD.pen-quarantine: " +
                    "rename that back too.");
            }
        }
        details.Add(HostReposMovedToo + (restorable.Count > 0 ? " If one is yours, inspect it, then put it back as " +
            "above." : ""));
        var headline = moves.All(move => move.MovedTo is not null)
            ? $"while the session ran, the proxy moved aside {count} the sandbox made in the project, so git on this " +
                "machine doesn't use them."
            : $"while the session ran, the proxy found {count} the sandbox made in the project, and moved aside " +
                "those it could, so git on this machine doesn't use them.";
        return new(headline, details);
    }

    /// <summary>The most paths the end's report of protected paths names, a line each; the rest are counted.</summary>
    internal const int MaxProtectedListed = 20;

    /// <summary>
    /// Words the end's report of the paths the session protected (<see cref="ProtectReport"/>), a warning each: the
    /// paths that lost their protection, why it can't tell which did where it can't, then the protected paths that
    /// aren't what they were, the files that were made, and those that couldn't be looked at, the first
    /// <see cref="MaxProtectedListed"/> paths in all.
    /// </summary>
    /// <remarks>
    /// No path is named twice. A path that plainly lost its protection (replaced, removed or unprotectable) is named
    /// by its loss alone, whatever else the end found of it. A path whose loss is only unverified, as every path still
    /// mounted is after a restart on a kernel without unique mount IDs, is named by what the end found of it instead,
    /// where it's another file or directory, gone, changed or made, since that's known; and a path that couldn't be
    /// looked at is named as such only where neither loss is listed. Paths are relative to the project dir and escaped,
    /// as the end's other paths are, with a '/' after a directory's.
    /// </remarks>
    public static IReadOnlyList<string> ProtectWarnings(ProtectReport report)
    {
        var found = report.Paths
            .Where(path => path.Change is not ProtectedPathChange.NotChecked)
            .Select(path => path.RelativePath)
            .ToHashSet(StringComparer.Ordinal);
        var lost = report.Lost
            .Where(path => path.Reason is not ProtectLoss.Unverified || !found.Contains(path.RelativePath))
            .ToList();
        var named = lost.Select(path => path.RelativePath).ToHashSet(StringComparer.Ordinal);
        List<string> lines =
        [
            .. lost.Select(LostLine),
            .. report.Paths.Where(path => !named.Contains(path.RelativePath)).Select(PathLine),
        ];
        List<string> warnings = [.. lines.Take(MaxProtectedListed)];
        var more = lines.Count - warnings.Count;
        if (more > 0)
            warnings.Add($"… and {more} more path{(more == 1 ? "" : "s")} you protect to review");
        if (report.Doubt is { } doubt)
        {
            var which = report.Lost.Count > 0 ? "whether other protected paths" : "which protected paths";
            warnings.Add($"couldn't tell {which} lost their protection during the session: {DescribeDoubt(doubt)}, " +
                "so the agent may have changed any of them; review what you protect");
        }
        if (report.PathsNotChecked is { } reason)
            warnings.Add($"couldn't check the paths you protect for changes: {reason}; review them");
        return warnings;
    }

    /// <summary>Warns that the end couldn't report on the protected paths, as the session's own records of them
    /// couldn't be read.</summary>
    public static string ProtectNotReported(Exception error)
    {
        var why = error is UnauthorizedAccessException denied
            ? Out.DescribePermissionDenied(denied)
            : Out.Field(error.Message);
        return "couldn't tell what became of the paths you protect, as the session's records of them can't be " +
            $"read: {why}; review what you protect";
    }

    /// <summary>Words the line for a protected path that lost its protection.</summary>
    private static string LostLine(LostProtectedPath lost)
    {
        var path = Out.Field(lost.RelativePath) + (lost.IsDirectory ? "/" : "");
        return lost.Reason switch
        {
            ProtectLoss.Removed => $"{path}, which you protect, was removed or renamed on the host during the " +
                "session, and the agent may have changed it, or what took its place, until the session ended; " +
                "review it",
            ProtectLoss.Unprotectable => $"{path}, which you protect, became something Pen won't protect during the " +
                "session (a symlink, say), so the agent may have changed it until the session ended; review it",
            ProtectLoss.Unverified => $"couldn't confirm that {path}, which you protect, stayed protected while the " +
                "session's proxy restarted, so the agent may have changed it; review it",
            _ => $"{path}, which you protect, was replaced on the host during the session, and the agent may have " +
                "changed it until the session ended; review it",
        };
    }

    /// <summary>Words the line for a protected path that isn't what it was, a file that was made, or a path that
    /// couldn't be looked at.</summary>
    private static string PathLine(ProtectedPathFinding found)
    {
        var path = Out.Field(found.RelativePath) + (found.IsDirectory ? "/" : "");
        return found.Change switch
        {
            ProtectedPathChange.Created =>
                $"the session created {path}, which you protect; review it before your tools use it",
            ProtectedPathChange.Replaced => $"{path}, which you protect, was replaced during the session (on the " +
                "host or through another spelling), and the agent may have changed it until the session ended; " +
                "review it",
            ProtectedPathChange.Gone => $"{path}, which you protect, was removed or renamed during the session (on " +
                "the host or through another spelling), and the agent may have changed it, or what took its place, " +
                "until the session ended; review it",
            ProtectedPathChange.Changed => $"{path}, which you protect, changed during the session, and the agent " +
                "can write it through another name for it (another spelling, or a hard link); review it, even if you " +
                "changed it yourself",
            _ => $"couldn't check {path}, which you protect, for changes: {found.Reason}; review it",
        };
    }

    /// <summary>Words why the end can't tell which protected paths lost their protection, to follow a colon.
    /// </summary>
    private static string DescribeDoubt(ProtectRecordDoubt doubt) => doubt switch
    {
        ProtectRecordDoubt.Missing => "the proxy left no record of them",
        ProtectRecordDoubt.Unreadable => "the proxy's record of them can't be read",
        ProtectRecordDoubt.Damaged => "the proxy's record of them is damaged",
        ProtectRecordDoubt.Incomplete => "the proxy found a loss it couldn't record",
        ProtectRecordDoubt.NeverLooked => "the proxy stopped before it first looked at them",
        ProtectRecordDoubt.Stale => "the proxy restarted after it last recorded them, and stopped before it looked " +
            "again",
        _ => "pen couldn't read when the proxy last started",
    };

    /// <summary>Joins a path the watcher reported to the tree it's relative to.</summary>
    private static string JoinTree(string tree, string path) => tree.TrimEnd('/') + "/" + path;

    /// <summary>Formats the line that puts back what the watcher moved, or says why there's none.</summary>
    private static string FormatMoveBackCommand(MovedAside move)
    {
        var from = JoinTree(move.Tree, move.Path);
        if (move.DirectoryMoved)
        {
            return $"pen can't write a command for {Out.Field(from)}, since its directory couldn't be found at that " +
                "path as the proxy moved it (moved, removed or shut): find it by its ….pen-quarantine name and " +
                "rename it back by hand";
        }
        if (move.IsQuoted)
        {
            return $"pen can't write a command for {Out.Field(from)}, since its path is shown quoted, as git " +
                "quotes one that isn't UTF-8: rename it back by hand";
        }
        // Command substitution drops trailing newlines, so no quoting that works in every shell can name this one.
        if (from.EndsWith('\n'))
        {
            return $"pen can't write a command for {Out.Field(from)}, since the name ends in a newline: rename it " +
                "back by hand";
        }
        // -n: a file may be at the old path by now, which mv would replace. A directory there takes the repo inside
        // it, -n or not.
        return $"mv -n {Shell.Quote(JoinTree(move.Tree, move.MovedTo!))} {Shell.Quote(from)}";
    }

    /// <summary>
    /// Words the warning for a check of the working tree alone, at the end of a session without Docker-in-Docker,
    /// that couldn't finish (<see cref="GitCheck.RunOnTreeAtSessionEnd"/>).
    /// </summary>
    /// <param name="dir">The project dir.</param>
    /// <param name="why">Why it couldn't finish.</param>
    /// <param name="rerun">
    /// Whether the session stays open for the next pen command to check again, which no session start passes until
    /// the check finishes; false when the project dir isn't the directory the session started in any more.
    /// </param>
    public static MessageParts TreeNotCheckedWarning(string dir, string why, bool rerun) =>
        new($"pen couldn't check all of {Out.Field(dir)} for repos the sandbox made.",
            [
                "The check for repos that would make git on this machine run code from the sandbox couldn't " +
                    "finish: " + why,
                "Git run in a directory named above, or below one, could use a repo the sandbox planted there.",
            ],
            rerun
                ? "Don't run git in or below those directories yet. Fix what's named above (chmod u+rwx a directory " +
                    "pen can't enter, list or rename in; rename a name that isn't UTF-8; for a repo pen couldn't " +
                    "move, " + ClearWhatStopsTheRename + ", or delete the repo): the next pen command here checks " +
                    "again, and no session starts here until that check finishes."
                : "Inspect those directories by hand before running git in them.");

    /// <summary>Formats the line that makes <paramref name="removed"/> again, or says why there's none.</summary>
    private static string FormatRemakeCommand(Quarantined.LinkRemoved removed)
    {
        // Command substitution drops trailing newlines, so no quoting that works in every shell can name this one.
        if (removed.From.EndsWith('\n') || removed.LinkTarget.EndsWith('\n'))
        {
            return $"pen can't write a command for {Out.Field(removed.From)}, " +
                "since its name or what it held ends in a newline: make it again by hand";
        }
        if (removed.LinkTargetEscaped)
        {
            return $"pen can't write a command for {Out.Field(removed.From)}, " +
                "since what it held isn't valid UTF-8 (shown above with octal escapes): make it again by hand";
        }
        return $"ln -s {Shell.Quote(removed.LinkTarget)} {Shell.Quote(removed.From)}";
    }

    /// <summary>Formats the line that puts <paramref name="renamed"/> back, or says why there's none.</summary>
    private static string FormatMoveBackCommand(Quarantined.Moved renamed)
    {
        // Command substitution drops trailing newlines, so no quoting that works in every shell can name this one.
        if (renamed.From.EndsWith('\n'))
        {
            return $"pen can't write a command for {Out.Field(renamed.From)}, " +
                "since the name ends in a newline: rename it back by hand";
        }
        // A directory moved aside from a protected file's path can't be renamed over the original written back
        // there, so the command removes that file first. rm -f fails on a directory, and then nothing moves.
        if (renamed is { OriginalWrittenBack: true, ToIsDirectory: true })
        {
            return $"rm -f {Shell.Quote(renamed.From)} && " +
                $"mv -n {Shell.Quote(renamed.To)} {Shell.Quote(renamed.From)}";
        }
        // A protected file's original was written back at the old path, which putting the changed version back is
        // meant to replace. Anything else left the old path empty: -n, as for what the watcher moved, so a file there
        // by now isn't replaced. A directory there takes the moved one inside it, -n or not.
        var flag = renamed.OriginalWrittenBack ? "" : "-n ";
        var command = $"mv {flag}{Shell.Quote(renamed.To)} {Shell.Quote(renamed.From)}";
        if (renamed.Inner is { } inner)
        {
            command += $" && mv -n {Shell.Quote(Path.Combine(renamed.From, Path.GetFileName(inner.To)))} " +
                Shell.Quote(Path.Combine(renamed.From, Path.GetFileName(inner.From)));
        }
        return command;
    }

    /// <summary>
    /// Words what to do about a session whose protected files couldn't all be put back and which keeps its copies.
    /// <paramref name="blocked"/> is the directories whose modes stopped the restore, or null if none are known.
    /// </summary>
    /// <remarks>
    /// First the way that uses the copies, in one command so that nothing (a shell prompt) runs git between it and
    /// Pen's retry. Only then the way that gives them up.
    /// </remarks>
    public static MessageParts KeptCopiesAdvice(SessionDir session, IReadOnlyList<string>? blocked)
    {
        // A linked worktree's key is its main checkout's, and only there is Pen sure to find this session.
        var repoDir = session.ReadRepoDir();
        var retry = (repoDir is null ? "" : $"cd {Shell.Quote(repoDir)} && ") + RetryCommand;
        var fix = blocked is { Count: > 0 }
            ? $"chmod u+rwx {string.Join(' ', blocked.Select(Shell.Quote))} && {retry}"
            : $"deal with what's named above, then: {retry}";
        return new($"To restore the good copies pen kept, run this, as one line: {fix}",
        [
            $"Only if that can't work: rm -r {Shell.Quote(session.Path)} discards them and accepts what's on disk. " +
                $"Compare first with the copies in {Shell.Quote(session.ProtectedDir)} (manifest.json lists them).",
        ]);
    }

    /// <summary>
    /// Words the way out of a session whose protected files weren't compared because its record of its project is
    /// damaged: no pen command can check it again, so it pends until its files are deleted.
    /// </summary>
    public static MessageParts KeptCopiesDamagedAdvice(SessionDir session) =>
        new($"Once you've dealt with the copies pen kept, end the session with rm -r {Shell.Quote(session.Path)}.",
        [
            $"Compare the copies in {Shell.Quote(session.ProtectedDir)} (manifest.json lists them) with what's on " +
                "disk, and put back by hand any you want to keep.",
        ]);

    /// <summary>
    /// Words the way out of a session whose protected files couldn't all be put back because
    /// <paramref name="replaced"/>, the project dir or the git dir it started with outside it, isn't the directory the
    /// session pinned any more: checking again would meet the same, so the session stays open until its files are
    /// deleted.
    /// </summary>
    /// <remarks>
    /// The copies are the only record of what the files held at the start, so they stay until the user has dealt with
    /// them.
    /// </remarks>
    public static MessageParts KeptCopiesGoneAdvice(SessionDir session, IReadOnlyList<string> replaced)
    {
        var dirs = replaced.Select(Shell.Quote).ToList();
        var named = dirs.Count <= 1
            ? string.Concat(dirs)
            : $"{string.Join(", ", dirs[..^1])} and {dirs[^1]}";
        var isnt = dirs.Count == 1 ? "that isn't the directory" : "those aren't the directories";
        return new($"pen couldn't put back the protected files it saved in {named}, since {isnt} the " +
                $"session started with any more. The session stays open until you end it with " +
                $"rm -r {Shell.Quote(session.Path)}, once you've dealt with the copies pen kept.",
        [
            $"Compare the copies in {Shell.Quote(session.ProtectedDir)} (manifest.json lists them) with what's on " +
                "disk, and put back by hand any you want to keep.",
        ]);
    }

    /// <summary>
    /// Words, on one line, the way out of <paramref name="session"/>, kept open for the copies of protected files its
    /// end couldn't put back (<see cref="KeptCopiesGoneAdvice"/>).
    /// </summary>
    public static string KeptCopiesWayOut(SessionDir session) =>
        $"compare the copies in {Shell.Quote(session.ProtectedDir)} (manifest.json lists them) with what's on disk, " +
        $"put back by hand any you want to keep, then end the session with rm -r {Shell.Quote(session.Path)}";

    /// <summary>
    /// Words the way out of <paramref name="session"/>, whose Pen has exited with no shells attached and which no pen
    /// command has ended yet: its containers may still be running, so a pen command in its project ends it, or, where
    /// that's gone, pen clean --stale, which removes them before its files.
    /// </summary>
    /// <remarks>
    /// Recovery ends a project's sessions from any of its dirs, so it names the main checkout, as recovery's own
    /// advice does. Deleting the session's files alone would leave its containers running with nothing to end them.
    /// </remarks>
    public static string ExitedWayOut(HostEnv host, SessionDir session)
    {
        var dir = session.ReadRepoDir() ?? session.ReadEnv().GetValueOrDefault("PROJECT_DIR");
        var shown = dir is null ? "?" : Out.Field(host.Display(dir));
        return dir is not null && Directory.Exists(dir)
            ? $"run {RetryCommand} in {shown} to end it"
            : $"{shown} isn't there any more, so no pen command there ends it: pen clean --stale lists how to";
    }

    /// <summary>
    /// Words the warning for repos outside the project that a docker session served (linked worktrees' common dirs)
    /// whose git dirs have what can make git run a program and wasn't there at the session's start, or that couldn't
    /// be checked: each repo named, with what was found in it, and to keep git out of all its worktrees.
    /// </summary>
    /// <param name="repos">The repos, each with what was found, which is left where it is.</param>
    public static MessageParts OutsideReposWarning(IReadOnlyList<OutsideRepo> repos)
    {
        var one = repos.Count == 1;
        List<string> details = [];
        foreach (var repo in repos)
        {
            details.Add($"{Out.Field(NameRepo(repo.GitDir))} (its git dir {Out.Field(repo.GitDir)}):");
            details.AddRange(CappedList.FormatLines(repo.Findings, RepoGuard.MaxListed, finding => Nested + finding));
        }
        details.Add("A privileged container in Docker-in-Docker could have changed what git on this machine runs " +
            "there. Pen can't take a setting out of a config file without the rest of it, so it leaves what's named " +
            "above in place, and git runs it in any worktree of the repo: keep your shell prompt, IDE and scripts " +
            "out of all of them until it's gone.");
        return new(one
                ? "don't run git in this repo outside the project, or in any of its worktrees."
                : $"don't run git in these {repos.Count} repos outside the project, or in any of their worktrees.",
            details,
            "Inspect each one's config, its config.worktree files and what they include, and remove the lines you " +
                "didn't add.");
    }

    /// <summary>Names a repo by its git dir: the directory holding a .git, or the git dir itself.</summary>
    private static string NameRepo(string gitDir) =>
        Path.GetFileName(gitDir) == ".git" ? Paths.GetParent(gitDir) : gitDir;

    /// <summary>
    /// Words the way out for <paramref name="session"/>, whose end check is pending, when the project dir it started
    /// in, <paramref name="projectDir"/>, isn't there (or the session's record doesn't name it): no pen command can
    /// check it again then, so it's ended by deleting its files.
    /// </summary>
    /// <returns>The way out, or null if the project dir is there.</returns>
    /// <remarks>
    /// A pending check ran after the session's containers were removed, so only its files are left.
    /// </remarks>
    public static string? GoneProjectWayOut(SessionDir session, string? projectDir)
    {
        if (projectDir is not null && Directory.Exists(projectDir))
            return null;
        var where = projectDir is null ? "the session's record doesn't name its project" :
            $"{Out.Field(projectDir)} isn't there any more";
        return $"{where}, so no pen command checks it again: if the project was moved, inspect its .git and any " +
            $"repos nested in it by hand, then end the session with rm -r {Shell.Quote(session.Path)}";
    }

    /// <summary>Words the warning for a check that couldn't vouch for <paramref name="dir"/>.</summary>
    /// <param name="dir">The directory checked.</param>
    /// <param name="why">Why the check couldn't finish.</param>
    /// <param name="failedMoves">Whether the check couldn't move, remove or restore something it named.</param>
    public static MessageParts NotCheckedWarning(string dir, string why, bool failedMoves = false) =>
        new($"git wasn't checked: don't run git here ({Out.Field(dir)}).",
            [
                "The check for files that make git on this machine run code from the sandbox couldn't finish: " + why,
                "Your shell prompt and IDE may run git too, so keep them out of this directory.",
            ],
            "Inspect its .git (config, hooks, modules, rebase-merge, rebase-apply, sequencer) and any repos " +
                "nested in it by hand first." +
                (failedMoves ? " For what pen couldn't move, " + ClearWhatStopsTheRename + "." : ""));
}

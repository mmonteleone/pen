using System.Diagnostics;
using Pen.Platform;
using Pen.Sessions;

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

    /// <summary>The indent of an item nested under a detail line.</summary>
    private const string Nested = "  ";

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
                "pen can't tell a repo made on this machine while the session ran (by git init or git clone in " +
                    "the project, or git worktree add of a repo whose worktrees the session didn't serve) from one " +
                    "the sandbox made, so it moves those aside too." +
                    (anyMoved ? " If one is yours, inspect it, then put it back as above." : ""),
            ],
        };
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
                    "move, clear what stops the rename, such as a file flag (chflags on macOS, chattr on Linux) or a " +
                    "mount, or delete the repo): the next pen command here checks again, and no session starts here " +
                    "until that check finishes."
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
        var command = $"mv {Shell.Quote(renamed.To)} {Shell.Quote(renamed.From)}";
        if (renamed.Inner is { } inner)
        {
            command += $" && mv {Shell.Quote(Path.Combine(renamed.From, Path.GetFileName(inner.To)))} " +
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

    /// <summary>Words the warning for a check that couldn't vouch for <paramref name="dir"/>.</summary>
    public static MessageParts NotCheckedWarning(string dir, string why) =>
        new($"git wasn't checked: don't run git here ({Out.Field(dir)}).",
            [
                "The check for files that make git on this machine run code from the sandbox couldn't finish: " + why,
                "Your shell prompt and IDE may run git too, so keep them out of this directory.",
            ],
            "Inspect its .git (config, hooks, modules, rebase-merge, rebase-apply, sequencer) and any repos " +
                "nested in it by hand first.");
}

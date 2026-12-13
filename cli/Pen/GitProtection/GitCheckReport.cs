using Pen.Platform;

namespace Pen.GitProtection;

/// <summary>Prints what a run of the .git check found and changed.</summary>
internal static class GitCheckReport
{
    /// <summary>
    /// Prints what a check found: first what it renamed, put back and made listable, then any paused operations,
    /// then that it didn't finish, then what it left in repos outside the directory. Paths are shown relative to the
    /// directory checked, or in those repos, to their git dirs.
    /// </summary>
    /// <param name="dir">The directory checked.</param>
    /// <param name="check">What the check found and changed.</param>
    /// <param name="afterSession">
    /// Whether a session just ended there, rather than a command checking before it runs git.
    /// </param>
    public static void Print(string dir, CheckResult check, bool afterSession)
    {
        if (check.Moved.Count > 0)
            Out.Warning(GitCheckWording.Warning(dir, check.Moved, afterSession));
        foreach (var restored in check.Restored)
            Out.WriteLine($"{PathChecks.FormatPath(dir, restored.Path)}: {restored.What}");
        PrintModeChanges(dir, check);
        if (check.Paused.Count > 0)
            Out.Warning(PausedGit.Warning(dir, check.Paused));
        if (check.Failure is not null)
        {
            var failedMoves = check.Moved.Any(quarantined => quarantined is Quarantined.Failed);
            Out.Warning(GitCheckWording.NotCheckedWarning(dir, check.Failure, failedMoves));
        }
        if (check.OutsideRepos.Count > 0)
            Out.Warning(GitCheckWording.OutsideReposWarning(check.OutsideRepos));
    }

    /// <summary>
    /// Prints the directories a check made listable, and kept that way, and those it removed Docker Desktop's deny
    /// delete ACL entry from.
    /// </summary>
    public static void PrintModeChanges(string dir, CheckResult check)
    {
        foreach (var change in check.ModeChanges)
        {
            Out.WriteLine(
                $"changed {PathChecks.FormatPath(dir, change.Path)} from mode {FileModes.Octal(change.Was)} " +
                $"to {FileModes.Octal(change.Now)} so it could be checked, and left it that way");
        }
        foreach (var removal in check.AclRemovals)
        {
            var movedAside = check.Moved.Any(moved => moved is Quarantined.Moved { From: var from }
                && from == removal.Path);
            Out.WriteLine(GitCheckWording.AclRemoved(dir, removal.Path, movedAside));
        }
    }
}

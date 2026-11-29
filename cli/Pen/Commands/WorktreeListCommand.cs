using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>
/// Runs pen worktree list: prints the repo's main checkout and linked worktrees, each with its branch and whether a
/// session runs there.
/// </summary>
/// <remarks>
/// It reads the common git dir's files (<see cref="WorktreeListing"/>) and never runs Git, takes no lock and writes
/// nothing, so it's safe while sessions run and works whatever state the user or project config is in. From a linked
/// worktree it lists the same repo as from the main checkout.
/// </remarks>
internal sealed class WorktreeListCommand(HostEnv host, Project project)
{
    /// <summary>Writes one line per worktree to stdout: path, branch and state, separated by tabs.</summary>
    /// <returns>0, or 1 when the worktrees dir couldn't be listed (the main checkout is still printed).</returns>
    /// <exception cref="PenException">The directory isn't a repo, or is a worktree of a bare repo.</exception>
    public int Run()
    {
        var common = RequireRepo(project, "pen worktree list");
        var listed = WorktreeListing.Read(common, project.RepoDir);
        var running = FindRunningDirs();
        foreach (var worktree in listed.Worktrees)
            Out.WriteStdout(FormatLine(worktree, IsRunning(running, worktree)) + "\n");
        var worktrees = Out.Field(Path.Combine(common, "worktrees"));
        if (listed.Truncated)
            Out.WriteLine($"{worktrees} has more than {WorktreeListing.MaxEntries} entries: only that many were read");
        if (listed.Listable)
            return 0;
        Out.WriteLine($"{worktrees} isn't a directory pen can list, so only the main checkout is shown");
        return 1;
    }

    /// <summary>Formats one line of the listing: path, branch and state, with agent-written text escaped.</summary>
    /// <remarks>
    /// <see cref="Out.Field"/> escapes tabs and newlines, so neither the path nor the branch can add a field or a
    /// line.
    /// </remarks>
    internal static string FormatLine(ListedWorktree worktree, bool running)
    {
        var state = running ? "running" : worktree.State switch
        {
            ListedWorktreeState.Present => "idle",
            ListedWorktreeState.Prunable => "prunable",
            _ => "unreadable",
        };
        return $"{Out.Field(worktree.Path)}\t{Out.Field(worktree.Head)}\t{state}";
    }

    /// <summary>Finds the common git dir of the repo <paramref name="project"/> is a checkout of.</summary>
    /// <param name="project">The project.</param>
    /// <param name="command">The command, such as "pen worktree list", which messages start with.</param>
    /// <returns>The main checkout's .git.</returns>
    /// <exception cref="PenException">The directory isn't a repo, or is a worktree of a bare repo.</exception>
    internal static string RequireRepo(Project project, string command)
    {
        if (!project.IsRepo)
        {
            throw new PenException(File.Exists(project.GitDir)
                ? $"{command}: {Out.Field(project.Dir)}/.git is a file that isn't a valid linked worktree: " +
                    "git worktree repair in the main checkout may fix it"
                : $"{command}: {Out.Field(project.Dir)} isn't a git repo: run it in a repo's main checkout " +
                    "or one of its worktrees");
        }
        if (project.IsWorktree && !RepoGuard.IsMainCheckoutGitDir(project.CommonGitDir))
        {
            throw new PenException($"{command}: this is a worktree of the bare repo " +
                $"{Out.Field(project.CommonGitDir)}, which pen doesn't support");
        }
        return project.CommonGitDir;
    }

    /// <summary>Reads the dirs the project's running sessions started in, from one snapshot of the sessions.</summary>
    /// <returns>Their PROJECT_DIRs, as sessions record them (real paths), compared case-sensitively.</returns>
    private HashSet<string> FindRunningDirs()
    {
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in SessionRegistry.FindRunning(project.Key, host.GetRuntimeDir(project.Key)))
        {
            if (session.ReadEnv().TryGetValue("PROJECT_DIR", out var started))
                dirs.Add(started);
        }
        return dirs;
    }

    /// <summary>Whether a session runs in <paramref name="worktree"/>, by real path, as sessions record it.</summary>
    private static bool IsRunning(HashSet<string> runningDirs, ListedWorktree worktree) =>
        worktree.State != ListedWorktreeState.Unreadable
            && runningDirs.Contains(Native.RealPath(worktree.Path) ?? worktree.Path);
}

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
    /// <summary>The table's column names.</summary>
    internal static readonly IReadOnlyList<string> Header = ["PATH", "BRANCH", "STATE"];

    /// <summary>
    /// Writes a table to stdout: a header row, then one row per worktree with its path, branch and state, in aligned
    /// columns on a terminal and separated by tabs otherwise, so piped lines split cleanly.
    /// </summary>
    /// <param name="showHeader">Whether the table starts with its header row: false for --no-header.</param>
    /// <returns>0, or 1 when the worktrees dir couldn't be listed (the main checkout is still printed).</returns>
    /// <exception cref="PenException">The directory isn't a repo, or is a worktree of a bare repo.</exception>
    public int Run(bool showHeader)
    {
        var common = RequireRepo(project);
        var listed = WorktreeListing.Read(common, project.RepoDir);
        var running = FindRunningDirs();
        Out.WriteTable(
            Header,
            [.. listed.Worktrees.Select(worktree => DescribeRow(worktree, IsRunning(running, worktree)))],
            Out.StdoutIsTerminal ? "  " : "\t",
            showHeader);
        var worktrees = Out.Field(Path.Combine(common, "worktrees"));
        if (listed.Truncated)
            Out.Warning($"{worktrees} has more than {WorktreeListing.MaxEntries} entries: only that many were read");
        if (listed.Listable)
            return 0;
        Out.Error($"{worktrees} isn't a directory pen can list, so only the main checkout is shown");
        return 1;
    }

    /// <summary>Describes one row of the table: path, branch and state, with agent-written text escaped.</summary>
    /// <remarks>
    /// <see cref="Out.Field"/> escapes tabs and newlines, so neither the path nor the branch can add a field or a
    /// line.
    /// </remarks>
    internal static IReadOnlyList<string> DescribeRow(ListedWorktree worktree, bool running)
    {
        var state = running ? "running" : worktree.State switch
        {
            ListedWorktreeState.Present => "idle",
            ListedWorktreeState.Prunable => "prunable",
            _ => "unreadable",
        };
        return [Out.Field(worktree.Path), Out.Field(worktree.Head), state];
    }

    /// <summary>Finds the common git dir of the repo <paramref name="project"/> is a checkout of.</summary>
    /// <param name="project">The project.</param>
    /// <returns>The main checkout's .git.</returns>
    /// <exception cref="PenException">The directory isn't a repo, or is a worktree of a bare repo.</exception>
    internal static string RequireRepo(Project project)
    {
        if (!project.IsRepo)
        {
            throw new PenException(File.Exists(project.GitDir)
                ? $"{Out.Field(project.Dir)}/.git is a file that isn't a valid linked worktree: " +
                    "git worktree repair in the main checkout may fix it"
                : $"{Out.Field(project.Dir)} isn't a git repo: run it in a repo's main checkout " +
                    "or one of its worktrees");
        }
        if (project.IsWorktree && !RepoGuard.IsMainCheckoutGitDir(project.CommonGitDir))
        {
            throw new PenException($"this is a worktree of the bare repo " +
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

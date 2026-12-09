using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Control;

namespace Pen.Sessions;

/// <summary>
/// What a session's proxy does with the project's files: the working tree its watcher keeps free of planted repos,
/// and the git dir its git filter serves in the agent's container.
/// </summary>
/// <param name="Tree">The project dir, which the proxy's container binds at the same path.</param>
/// <param name="GitDir">The repo's common git dir, or null outside a repo.</param>
/// <param name="FilterRoot">
/// The git dir the git filter serves and mounts over in the agent's container, where an empty read-only directory is
/// mounted over it first: a main checkout's .git. Null for a linked worktree, whose common dir keeps the mounts
/// <see cref="MountPlanner"/> plans, since the filter's rules have no place for a worktree's own entry in it; and
/// outside a repo.
/// </param>
/// <param name="Kept">The .git entries in the tree the watcher leaves where they are (<see cref="For"/>).</param>
internal sealed record ProxyFilePlan(string Tree, string? GitDir, string? FilterRoot, IReadOnlyList<string> Kept)
{
    /// <summary>The variable that tells the agent's entrypoint where to wait for the git filter's mount.</summary>
    public const string GitFilterVariable = "PEN_GIT_FILTER";

    /// <summary>Plans what the proxy watches and serves of <paramref name="project"/>.</summary>
    /// <remarks>
    /// The watcher keeps no .git entry by path: <see cref="RepoGuard.CheckAtStart"/> refuses any repo in the project
    /// (a nested clone, or a submodule with a .git dir of its own) before a session starts, and the .git files of the
    /// repo's own submodules and worktrees are kept by what they point at.
    /// </remarks>
    public static ProxyFilePlan For(Project project) =>
        new(project.Dir, project.CommonGitDir, project.IsRepo && !project.IsWorktree ? project.GitDir : null, []);

    /// <summary>
    /// Gets the git dir when it's outside the tree, as a linked worktree's common dir is: the proxy's container binds
    /// it read-only at the same path, so the watcher can follow the worktree's .git file into it.
    /// </summary>
    public string? GitDirOutsideTree => GitDir is { } gitDir && !PathChecks.IsInside(Tree, gitDir) ? gitDir : null;

    /// <summary>Describes the watcher's settings for proxy.json.</summary>
    public ProxyConfigFile.WatcherSettings ToWatcherSettings() => new(Tree, GitDir, Kept);

    /// <summary>Describes the git filter's settings for proxy.json, or null when it doesn't run.</summary>
    public ProxyConfigFile.GitFilterSettings? ToGitFilterSettings() =>
        FilterRoot is { } root ? new([new(root)]) : null;
}

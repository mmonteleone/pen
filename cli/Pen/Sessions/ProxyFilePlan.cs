using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Control;

namespace Pen.Sessions;

/// <summary>
/// What a session's proxy does with the project's files: the working tree its watcher keeps free of planted repos,
/// and the git dirs and submodule checkouts its git filter serves in the agent's container.
/// </summary>
/// <param name="Tree">The project dir, which the proxy's container binds at the same path.</param>
/// <param name="GitDir">The repo's common git dir, or null outside a repo.</param>
/// <param name="FilterRoot">
/// The git dir the git filter serves and mounts over in the agent's container, where an empty read-only directory is
/// mounted over it first: a main checkout's .git. Null for a linked worktree, whose common dir keeps the mounts
/// <see cref="MountPlanner"/> plans, since the filter's rules have no place for a worktree's own entry in it; and
/// outside a repo.
/// </param>
/// <param name="Kept">
/// The .git entries in the tree the watcher leaves where they are, relative to <see cref="Tree"/>: the nested clones'
/// (<see cref="For"/>), each served by the git filter as a pinned export.
/// </param>
internal sealed record ProxyFilePlan(string Tree, string? GitDir, string? FilterRoot, IReadOnlyList<string> Kept)
{
    /// <summary>
    /// The most directories a session's git filter serves, its .git, submodule checkouts and nested clones' .git
    /// together: each export holds up to <c>GitFilter:MaxOpenFiles</c> and <c>GitFilter:MaxKeptDescriptors</c>
    /// descriptors in the proxy, and this many fit under a 512Ki descriptor limit.
    /// </summary>
    public const int MaxExports = ProxyConfigFile.MaxExports;

    /// <summary>
    /// The variable that tells the agent's entrypoint where to wait for the git filter's mounts: each of
    /// <see cref="FilterRoots"/>, a line each.
    /// </summary>
    public const string GitFilterVariable = "PEN_GIT_FILTER";

    /// <summary>
    /// Gets the submodule checkouts the git filter also serves, with the working-tree rule, and the directories on the
    /// way to them, which pen-mount binds over themselves. None without <see cref="FilterRoot"/>.
    /// </summary>
    public SubmoduleExports Submodules { get; init; } = SubmoduleExports.None;

    /// <summary>
    /// Gets the .git of each repo cloned inside the project that the git filter also serves, with the git dir rules,
    /// pinned: pen-mount mounts the filter over one only while it's the directory the session started with, and the
    /// watcher keeps it only while it is.
    /// </summary>
    public NestedExports Nested { get; init; } = NestedExports.None;

    /// <summary>
    /// Gets each directory the git filter serves and mounts over in the agent's container, where an empty read-only
    /// directory is mounted over it first: <see cref="FilterRoot"/>, the submodules' checkouts, then the nested
    /// clones' .git. Each is a mount point there, and none is inside another.
    /// </summary>
    public IReadOnlyList<string> FilterRoots => FilterRoot is { } root ? [root, .. ServedInTree] : ServedInTree;

    /// <summary>
    /// Gets the directories the git filter serves other than the project's own .git: the submodules' checkouts and the
    /// nested clones' .git, where nothing else may be hidden or mounted.
    /// </summary>
    public IReadOnlyList<string> ServedInTree =>
        [.. Submodules.Checkouts.Select(checkout => checkout.Path), .. Nested.GitDirs.Select(gitDir => gitDir.Path)];

    /// <summary>Plans what the proxy watches and serves of <paramref name="project"/>.</summary>
    /// <remarks>
    /// The watcher keeps the nested clones' .git entries by path, while each is the directory the session started
    /// with; <see cref="RepoGuard.CheckAtStart"/> refuses any other repo in the project before a session starts, and
    /// the .git files of the repo's own submodules and worktrees are kept by what they point at.
    /// </remarks>
    /// <param name="project">The project.</param>
    /// <param name="submodules">
    /// The submodule checkouts to serve as well (<see cref="SubmoduleExports.Plan(string, string)"/>), for a main
    /// checkout only.
    /// </param>
    /// <param name="nested">The nested clones to serve as well (<see cref="NestedExports.Plan"/>).</param>
    public static ProxyFilePlan For(Project project, SubmoduleExports? submodules = null, NestedExports? nested = null)
    {
        var filterRoot = project.IsRepo && !project.IsWorktree ? project.GitDir : null;
        nested ??= NestedExports.None;
        return new(project.Dir, project.CommonGitDir, filterRoot,
            [.. nested.GitDirs.Select(gitDir => gitDir.RelativePath)])
        {
            Submodules = filterRoot is null ? SubmoduleExports.None : submodules ?? SubmoduleExports.None,
            Nested = nested,
        };
    }

    /// <summary>
    /// Refuses a session that would serve more than <see cref="MaxExports"/> directories, before anything is made for
    /// any of them.
    /// </summary>
    /// <param name="projectDir">The project dir, for the message.</param>
    /// <param name="servesGitDir">Whether the filter serves the project's own .git.</param>
    /// <param name="submodules">How many submodules its index lists.</param>
    /// <param name="nested">How many repos are cloned inside it.</param>
    /// <exception cref="PenException">They're too many.</exception>
    public static void RequireWithinCap(string projectDir, bool servesGitDir, int submodules, int nested)
    {
        var total = (servesGitDir ? 1 : 0) + submodules + nested;
        if (total <= MaxExports)
            return;
        List<string> parts = [];
        if (servesGitDir)
            parts.Add("its .git");
        if (submodules > 0)
            parts.Add($"{submodules} submodules");
        if (nested > 0)
            parts.Add($"{nested} repos cloned inside it");
        throw new PenException($"refusing to run in {Out.Field(projectDir)}: pen would serve {total} git dirs and " +
            $"submodule checkouts ({string.Join(", ", parts)}), and it serves at most {MaxExports}",
            hint: "run pen in a directory with fewer repos");
    }

    /// <summary>
    /// Gets the git dir when it's outside the tree, as a linked worktree's common dir is: the proxy's container binds
    /// it read-only at the same path, so the watcher can follow the worktree's .git file into it.
    /// </summary>
    public string? GitDirOutsideTree => GitDir is { } gitDir && !PathChecks.IsInside(Tree, gitDir) ? gitDir : null;

    /// <summary>Describes the watcher's settings for proxy.json.</summary>
    public ProxyConfigFile.WatcherSettings ToWatcherSettings() => new(Tree, GitDir, Kept);

    /// <summary>Describes the git filter's settings for proxy.json, or null when it doesn't run: the exports in
    /// <see cref="FilterRoots"/>' order.</summary>
    public ProxyConfigFile.GitFilterSettings? ToGitFilterSettings()
    {
        if (FilterRoots.Count == 0)
            return null;
        List<ProxyConfigFile.ExportSettings> exports = [];
        if (FilterRoot is { } root)
            exports.Add(new(root));
        exports.AddRange(Submodules.Checkouts.Select(checkout =>
            new ProxyConfigFile.ExportSettings(checkout.Path, ProxyConfigFile.WorkingTreeKind)));
        exports.AddRange(Nested.GitDirs.Select(gitDir =>
            new ProxyConfigFile.ExportSettings(gitDir.Path, Pinned: true)));
        return new(exports);
    }
}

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
/// mounted over it first: a main checkout's .git. Null for a linked worktree, whose common dir is served as one of
/// <see cref="Worktrees"/>' common dirs; and outside a repo.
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
    /// Gets the names of the entries in <see cref="FilterRoot"/>'s worktrees/ that may change: those of the linked
    /// worktrees inside the project (<see cref="FindEntriesInside"/>). Every other entry is read-only.
    /// </summary>
    public IReadOnlyList<string> Entries { get; init; } = [];

    /// <summary>
    /// Gets the linked worktrees whose common dirs, outside the project, the git filter also serves: the project
    /// itself when it's a linked worktree, and those inside it of repos outside it.
    /// </summary>
    public WorktreeExports Worktrees { get; init; } = WorktreeExports.None;

    /// <summary>
    /// Gets where a linked worktree host Git adds to the tree while the session runs may lead for the watcher to keep
    /// its .git file: none in a docker session, whose end check moves it.
    /// </summary>
    public HostWorktreeDirs HostWorktrees { get; init; } = HostWorktreeDirs.None;

    /// <summary>
    /// Gets each directory the git filter serves and mounts over in the agent's container, where an empty read-only
    /// directory is mounted over it first: <see cref="FilterRoot"/>, the submodules' checkouts, the nested clones'
    /// .git, then the common dirs outside the project. Each is a mount point there, and none is inside another.
    /// </summary>
    public IReadOnlyList<string> FilterRoots =>
    [
        .. FilterRoot is { } root ? [root] : Array.Empty<string>(),
        .. ServedInTree,
        .. Worktrees.CommonDirs.Select(common => common.Dir.Path),
    ];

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
    /// <param name="worktrees">
    /// The linked worktrees whose common dirs outside the project to serve as well
    /// (<see cref="WorktreeExports.Plan"/>).
    /// </param>
    /// <param name="entries">
    /// The names of the entries in a main checkout's .git/worktrees/ that may change (<see cref="FindEntriesInside"/>).
    /// </param>
    public static ProxyFilePlan For(
        Project project,
        SubmoduleExports? submodules = null,
        NestedExports? nested = null,
        WorktreeExports? worktrees = null,
        IReadOnlyList<string>? entries = null)
    {
        var filterRoot = project.IsRepo && !project.IsWorktree ? project.GitDir : null;
        nested ??= NestedExports.None;
        worktrees ??= WorktreeExports.None;
        var servesRepo = filterRoot is not null || (project.IsWorktree && worktrees.CommonDirs.Count > 0);
        return new(project.Dir, project.CommonGitDir, filterRoot,
            [.. nested.GitDirs.Select(gitDir => gitDir.RelativePath)])
        {
            Submodules = servesRepo ? submodules ?? SubmoduleExports.None : SubmoduleExports.None,
            Nested = nested,
            Entries = filterRoot is null ? [] : entries ?? [],
            Worktrees = worktrees,
        };
    }

    /// <summary>
    /// Finds the entries in <paramref name="common"/>'s worktrees/ whose linked worktrees are inside
    /// <paramref name="projectDir"/>: each one's gitdir file names a .git file there that leads back to it
    /// (<see cref="RepoScan.ResolveLinkedWorktree"/>).
    /// </summary>
    /// <param name="projectDir">The project dir, a real path.</param>
    /// <param name="common">The git dir.</param>
    /// <returns>Each entry's name and its worktree's directory, in ordinal order of the names.</returns>
    /// <remarks>
    /// An entry whose worktree is gone, or elsewhere, stays read-only: no worktree in the project is its. Reads the
    /// files directly and never runs git.
    /// </remarks>
    public static IReadOnlyList<(string Name, string Dir)> FindEntriesInside(string projectDir, string common)
    {
        var worktrees = Path.Combine(common, "worktrees");
        if (PathChecks.IsLink(worktrees) || !Directory.Exists(worktrees))
            return [];
        List<(string Name, string Dir)> found = [];
        foreach (var entry in Directory.EnumerateDirectories(worktrees).Order(StringComparer.Ordinal))
        {
            if (PathChecks.IsLink(entry) || !RepoScan.IsWorktreeInside(projectDir, entry))
                continue;
            if (RepoScan.ReadPathFile(Path.Combine(entry, "gitdir"), "") is not { } gitFile
                || !Path.IsPathRooted(gitFile))
            {
                continue;
            }
            if (RepoScan.ResolveLinkedWorktree(gitFile, projectDir) is { } worktree
                && worktree.Entry == entry && worktree.CommonDir == common
                && PathChecks.IsInside(projectDir, worktree.GitFile))
            {
                found.Add((Path.GetFileName(entry), worktree.Dir));
            }
        }
        return found;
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
    /// <param name="commonDirs">How many git dirs of linked worktrees it serves outside it.</param>
    public static void RequireWithinCap(
        string projectDir, bool servesGitDir, int submodules, int nested, int commonDirs = 0)
    {
        var total = (servesGitDir ? 1 : 0) + submodules + nested + commonDirs;
        if (total <= MaxExports)
            return;
        List<string> parts = [];
        if (servesGitDir)
            parts.Add("its .git");
        if (submodules > 0)
            parts.Add($"{submodules} submodules");
        if (nested > 0)
            parts.Add($"{nested} repos cloned inside it");
        if (commonDirs > 0)
            parts.Add($"the git dirs of {commonDirs} repos with linked worktrees in it");
        throw new PenException($"refusing to run in {Out.Field(projectDir)}: pen would serve {total} git dirs and " +
            $"submodule checkouts ({string.Join(", ", parts)}), and it serves at most {MaxExports}",
            hint: "run pen in a directory with fewer repos");
    }

    /// <summary>
    /// Gets what the proxy's container binds outside the project, each at the same path: the common dirs the git filter
    /// serves, read-write; the git dir when it's outside the tree and not served, read-only, so the watcher can follow
    /// the worktree's .git file into it; and the host's directories of symlinks in <see cref="HostWorktrees"/>,
    /// read-only, so it can follow a .git file host Git writes through one.
    /// </summary>
    public IReadOnlyList<Mount> ProxyMounts
    {
        get
        {
            List<Mount> mounts =
                [.. Worktrees.CommonDirs.Select(common => new Mount(common.Dir.Path, ReadOnly: false))];
            if (GitDir is { } gitDir && !PathChecks.IsInside(Tree, gitDir) && mounts.All(mount => mount.Path != gitDir))
                mounts.Add(new(gitDir, ReadOnly: true));
            mounts.AddRange(HostWorktrees.LinkDirs.Select(linkDir => new Mount(linkDir, ReadOnly: true)));
            return mounts;
        }
    }

    /// <summary>
    /// Gets the linked worktrees' .git files the watcher keeps while each holds just what it held at the start,
    /// relative to <see cref="Tree"/>, with what each held.
    /// </summary>
    public IReadOnlyList<ProxyConfigFile.KeptFileSettings> KeptFiles =>
        [.. Worktrees.Worktrees.Select(worktree => new ProxyConfigFile.KeptFileSettings(
            worktree.RelativeGitFile, worktree.Content))];

    /// <summary>Describes the watcher's settings for proxy.json.</summary>
    public ProxyConfigFile.WatcherSettings ToWatcherSettings() =>
        new(Tree, GitDir, Kept, KeptFiles is { Count: > 0 } keptFiles ? keptFiles : null,
            HostWorktrees.CommonDirs is { Count: > 0 } commonDirs ? commonDirs : null,
            HostWorktrees.LinkDirs is { Count: > 0 } linkDirs ? linkDirs : null);

    /// <summary>Describes the git filter's settings for proxy.json, or null when it doesn't run: the exports in
    /// <see cref="FilterRoots"/>' order.</summary>
    /// <param name="forDind">Whether they're proxy-dind's, which serves the common dirs outside the project read-only:
    /// containers in dind can trace it, and so reach what its container binds, which for those dirs is read-only too.
    /// </param>
    public ProxyConfigFile.GitFilterSettings? ToGitFilterSettings(bool forDind = false) =>
        ToGitFilterSettings(forDind, OperatingSystem.IsMacOS());

    /// <summary>Describes the git filter's settings for proxy.json, as <see cref="ToGitFilterSettings(bool)"/> does,
    /// for a host that's macOS or not (<paramref name="macOS"/>).</summary>
    /// <remarks>
    /// Only on macOS may a pinned export's root go without a birth time in the proxy's container: Docker runs in a VM
    /// there, sharing a macOS file system, which (APFS or HFS+) never gives a new directory a removed one's inode
    /// number, and OrbStack's file sharing records no birth time. A project on exFAT or a network share may reuse one;
    /// the session's end, which pins by the birth time the host sees, still moves aside what took a served clone's
    /// place. On Linux the proxy's container sees the host's file system,
    /// which may (ext4 does at once), so pen-proxy refuses a pinned export without one; Docker Desktop's VM on Linux
    /// shares such a file system too.
    /// </remarks>
    internal ProxyConfigFile.GitFilterSettings? ToGitFilterSettings(bool forDind, bool macOS)
    {
        if (FilterRoots.Count == 0)
            return null;
        List<ProxyConfigFile.ExportSettings> exports = [];
        if (FilterRoot is { } root)
            exports.Add(new(root, Worktrees: Entries.Count > 0 ? Entries : null));
        exports.AddRange(Submodules.Checkouts.Select(checkout =>
            new ProxyConfigFile.ExportSettings(checkout.Path, ProxyConfigFile.WorkingTreeKind)));
        exports.AddRange(Nested.GitDirs.Select(gitDir =>
            new ProxyConfigFile.ExportSettings(gitDir.Path, Pinned: true)));
        // Pinned: a common dir outside the project is never mounted over anew, only over the fail-closed mount the
        // session started with.
        exports.AddRange(Worktrees.CommonDirs.Select(common =>
            new ProxyConfigFile.ExportSettings(common.Dir.Path, Pinned: true, Worktrees: common.Entries,
                MainWorktree: false, ReadOnly: forDind ? true : null)));
        return new(exports, RequireBirthTime: macOS ? false : null);
    }
}

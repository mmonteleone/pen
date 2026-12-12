using Pen.GitProtection;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>
/// The linked worktrees a session serves whose common dirs are outside the project: the project itself when it's a
/// linked worktree, and the linked worktrees inside it of repos outside it (a folder of worktrees). The git filter
/// serves each common dir at its own path, with only what its worktrees share and the session's own worktrees'
/// entries writable.
/// </summary>
/// <remarks>
/// <para>
/// A common dir outside the project is bound read-write in the proxy's container and served through the filter in the
/// agent's, over an empty read-only mount at its path (fail closed). Its main worktree's own state and every other
/// worktree's entry are read-only there, so the agent can't add, move, lock or prune a worktree, or touch the main
/// checkout's HEAD and index.
/// </para>
/// <para>
/// Each worktree's .git file stays read-only in the agent's container, and the watcher keeps it only while it holds
/// exactly what it held at the start. One whose gitdir goes through a symlink outside the project (as workspace tools
/// make) finds that symlink in the agent's container as a copy the session makes, mounted read-only where the
/// directory holding it is: the agent never sees, and can't change, the host's.
/// </para>
/// <para>Everything here reads files directly and never runs git, since the agent may have planted git config.</para>
/// </remarks>
internal sealed class WorktreeExports
{
    private WorktreeExports(IReadOnlyList<ServedWorktree> worktrees, IReadOnlyList<ServedCommonDir> commonDirs)
    {
        Worktrees = worktrees;
        CommonDirs = commonDirs;
    }

    /// <summary>Gets a plan with nothing to serve.</summary>
    public static WorktreeExports None { get; } = new([], []);

    /// <summary>Gets the worktrees, in ordinal order of their .git files.</summary>
    public IReadOnlyList<ServedWorktree> Worktrees { get; }

    /// <summary>Gets their common dirs, each once, in ordinal order of their paths.</summary>
    public IReadOnlyList<ServedCommonDir> CommonDirs { get; }

    /// <summary>
    /// Gets the directories holding the symlinks the worktrees' gitdirs go through, each with the symlinks in it the
    /// session copies: what the agent's container finds at that path, read-only.
    /// </summary>
    public IReadOnlyList<WorktreeLinkDir> LinkDirs =>
    [
        .. Worktrees.Where(worktree => worktree.Link is not null)
            .GroupBy(worktree => Paths.GetParent(worktree.Link!), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new WorktreeLinkDir(group.Key,
                [.. group.Select(worktree => new WorktreeLink(Path.GetFileName(worktree.Link!), worktree.Entry))
                    .OrderBy(link => link.Name, StringComparer.Ordinal)])),
    ];

    /// <summary>
    /// Gets the common dirs and the directories holding the symlinks to their entries, where a linked worktree that
    /// host Git adds to the project while the session runs may lead (<see cref="HostWorktreeDirs"/>).
    /// </summary>
    public HostWorktreeDirs HostWorktreeDirs =>
        new([.. CommonDirs.Select(common => common.Dir.Path)], [.. LinkDirs.Select(linkDir => linkDir.Path)]);

    /// <summary>Plans the exports of the common dirs of <paramref name="own"/> and <paramref name="nested"/>.</summary>
    /// <param name="projectDir">The project dir, a real path.</param>
    /// <param name="own">The project itself, when it's a linked worktree; otherwise null.</param>
    /// <param name="nested">
    /// The linked worktrees inside the project of repos outside it (<see cref="RepoGuard.IsOutsideWorktree"/>).
    /// </param>
    /// <param name="gitlinks">The gitlinks in the project's own index, where no worktree may be.</param>
    /// <param name="isOnOverlay">
    /// Tells whether a directory is on an overlay file system, null when that can't be found out
    /// (<see cref="Native.IsOnOverlay"/> unless a test gives another).
    /// </param>
    /// <returns>The plan.</returns>
    /// <exception cref="PenException">A worktree or its common dir isn't one the git filter can serve.</exception>
    public static WorktreeExports Plan(
        string projectDir,
        LinkedWorktree? own,
        IReadOnlyList<LinkedWorktree> nested,
        IReadOnlySet<string> gitlinks,
        Func<string, bool?>? isOnOverlay = null)
    {
        if (own is null && nested.Count == 0)
            return None;
        if (!Native.CanStat)
            throw new PenException("pen can't protect linked worktrees of repos outside the project on this platform");
        List<ServedWorktree> worktrees = [];
        if (own is not null)
            worktrees.Add(Check(projectDir, own, isOwn: true, gitlinks));
        worktrees.AddRange(nested.OrderBy(worktree => worktree.GitFile, StringComparer.Ordinal)
            .Select(worktree => Check(projectDir, worktree, isOwn: false, gitlinks)));
        var commonDirs = worktrees.GroupBy(worktree => worktree.CommonDir, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => CheckCommonDir(projectDir, group.Key, group.First().RelativeGitFile,
                [.. group.Select(worktree => worktree.EntryName).Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)], isOnOverlay ?? Native.IsOnOverlay))
            .ToList();
        var plan = new WorktreeExports(worktrees, commonDirs);
        foreach (var linkDir in plan.LinkDirs)
            CheckLinkDir(projectDir, linkDir, commonDirs);
        return plan;
    }

    /// <summary>
    /// Refuses a common dir under a directory the agent's container has of its own (<see cref="FindContainerDir"/>),
    /// where pen-mount can't serve it.
    /// </summary>
    /// <param name="projectDir">The project dir, for the message.</param>
    /// <exception cref="PenException">One is.</exception>
    public void RefuseInContainerDirs(string projectDir)
    {
        foreach (var common in CommonDirs)
        {
            if (FindContainerDir(common.Dir.Path) is not { } mounted)
                continue;
            throw new PenException($"refusing to run in {Out.Field(projectDir)}: the git dir " +
                $"{Out.Field(common.Dir.Path)} of a linked worktree's repo is under {mounted}, where the sandbox's " +
                "container has a directory of its own, so pen can't serve it there",
                hint: "move the repo elsewhere, then try again");
        }
    }

    /// <summary>
    /// Finds the directory the agent's container has of its own, not the host's, that <paramref name="path"/> is at or
    /// under, if any: pen-mount serves a common dir outside the project only through directories on the container's
    /// root file system.
    /// </summary>
    /// <returns>The directory, or null.</returns>
    public static string? FindContainerDir(string path) =>
        ContainerDirs.FirstOrDefault(container => PathChecks.IsInside(container, path));

    /// <summary>
    /// Refuses to start if a common dir isn't the directory it was when the plan was made, or a worktree's .git file
    /// no longer holds what it did or leads elsewhere.
    /// </summary>
    /// <remarks>
    /// The plan is made before the image, which can take minutes: Docker would bind whatever is at a common dir's path
    /// by then, and the watcher keeps a .git file only while it holds what it held at the plan.
    /// </remarks>
    /// <exception cref="PenException">One isn't.</exception>
    public void ThrowIfChanged()
    {
        foreach (var common in CommonDirs)
        {
            var pinned = common.Dir;
            if (Native.Stat(pinned.Path, follow: false) is not { IsDirectory: true, IsSymlink: false } now
                || !pinned.IsSame(now) || Native.RealPath(pinned.Path) != pinned.Path)
            {
                throw new PenException($"not starting: {Out.Field(pinned.Path)}, the git dir this session serves " +
                    "for a linked worktree, changed while the session was being prepared, so run pen again");
            }
        }
        foreach (var worktree in Worktrees)
        {
            var now = RepoScan.ResolveLinkedWorktree(worktree.GitFile, worktree.ProjectDir);
            if (now is null || now.Entry != worktree.Entry || now.Content != worktree.Content
                || now.Link != worktree.Link
                || Native.Stat(worktree.Entry, follow: false) is not { IsDirectory: true } entry
                || !worktree.EntryPin.IsSame(entry))
            {
                throw new PenException($"not starting: {Out.Field(worktree.RelativeGitFile)}, the .git file of a " +
                    "linked worktree this session serves, changed while the session was being prepared, so run pen " +
                    "again");
            }
        }
    }

    /// <summary>Checks one worktree, refusing one the git filter can't serve.</summary>
    private static ServedWorktree Check(
        string projectDir, LinkedWorktree worktree, bool isOwn, IReadOnlySet<string> gitlinks)
    {
        var relative = isOwn ? ".git" : Path.GetRelativePath(projectDir, worktree.GitFile);
        var relativeDir = isOwn ? "." : Path.GetRelativePath(projectDir, worktree.Dir);
        if (relative.Any(char.IsControl) || worktree.CommonDir.Any(char.IsControl))
        {
            throw Refuse(projectDir, relativeDir,
                "has a control character in its path or its repo's, which pen can't serve");
        }
        if (!isOwn)
        {
            if (relative.Split('/')[0].Equals(".pen", StringComparison.OrdinalIgnoreCase))
                throw Refuse(projectDir, relativeDir, "is in .pen", "move it out of .pen");
            if (gitlinks.FirstOrDefault(gitlink => PathChecks.IsInside(gitlink, relativeDir)) is { } outer)
            {
                throw Refuse(projectDir, relativeDir, $"is inside the submodule {Out.Field(outer)}'s checkout, " +
                    "where pen can't serve a worktree", "move it out of the submodule's checkout");
            }
            var modules = RepoScan.ScanModules(worktree.CommonDir).Repos
                .Any(repo => PathChecks.IsInside(Path.Combine(worktree.Entry, "modules"), repo));
            if (modules || SubmoduleExports.ReadGitlinks(projectDir, worktree.Entry, worktree.CommonDir).Count > 0)
            {
                throw Refuse(projectDir, relativeDir, "has submodules, which pen serves only in a linked worktree " +
                    "that's the project itself", "run pen in that worktree instead");
            }
        }
        if (System.Text.Encoding.UTF8.GetByteCount(worktree.Content) > MaxGitFileBytes)
            throw Refuse(projectDir, relativeDir, "has a .git file longer than pen keeps", FixHint);
        if (Native.Stat(worktree.Entry, follow: false) is not { IsDirectory: true, IsSymlink: false } entry)
            throw Refuse(projectDir, relativeDir, "has an entry in its repo's worktrees/ pen can't look at", FixHint);
        return new ServedWorktree(projectDir, worktree.GitFile, relative, worktree.Content, worktree.CommonDir,
            worktree.Entry, worktree.Link,
            new PinnedDir(worktree.Entry, worktree.Entry, entry.Device, entry.Inode, entry.BirthTime));
    }

    /// <summary>Checks a common dir served for the worktrees whose entries are <paramref name="entries"/>.</summary>
    /// <param name="projectDir">The project dir, for messages.</param>
    /// <param name="common">The common dir, a real path outside the project.</param>
    /// <param name="forWorktree">The .git file of a worktree of it, relative to the project, for messages.</param>
    /// <param name="entries">The names of the session's worktrees' entries in it.</param>
    /// <param name="isOnOverlay">Tells whether a directory is on an overlay file system, null when that can't be
    /// found out.</param>
    /// <returns>It, pinned, with the entries.</returns>
    /// <exception cref="PenException">It can't be served.</exception>
    private static ServedCommonDir CheckCommonDir(string projectDir, string common, string forWorktree,
        IReadOnlyList<string> entries, Func<string, bool?> isOnOverlay)
    {
        var at = Path.GetDirectoryName(forWorktree) is { Length: > 0 } dir ? dir : ".";
        if (Native.Stat(common, follow: false) is not { IsDirectory: true, IsSymlink: false } found
            || Native.RealPath(common) != common)
        {
            throw Refuse(projectDir, at, $"has its repo's git dir at {Out.Field(common)}, which isn't a directory " +
                "reached by its own path", FixHint);
        }
        if (!Native.CanList(common))
            throw Refuse(projectDir, at, $"has a repo whose git dir {Out.Field(common)} pen can't read", FixHint);
        // The proxy serves it pinned, and without one a directory made in its place once it's removed could pass for
        // it (ext4 reuses inodes at once): pen-proxy refuses it where the file system may.
        if (found.BirthTime is null)
        {
            throw Refuse(projectDir, at, $"has a repo whose git dir {Out.Field(common)} is on a file system that " +
                "doesn't record when it was made, so pen can't tell it from another made in its place",
                OwnCheckoutHint);
        }
        // Copying a directory up from an overlay's lower layer gives it another birth time, so the pin would stop
        // matching mid-session, and the watcher and the session-end check would move the repo's git dir aside.
        switch (isOnOverlay(common))
        {
            case true:
                throw Refuse(projectDir, at, $"has a repo whose git dir {Out.Field(common)} is on an overlay file " +
                    "system, where copying a directory up changes when it was made, so pen can't keep serving it",
                    OwnCheckoutHint);
            case null:
                throw Refuse(projectDir, at, $"has a repo whose git dir {Out.Field(common)} pen can't tell isn't on " +
                    "an overlay file system, where copying a directory up changes when it was made, so pen can't " +
                    "keep serving it", OwnCheckoutHint);
        }
        if (PathChecks.ExistsOrIsLink(Path.Combine(common, "commondir")))
        {
            throw Refuse(projectDir, at, $"has a repo whose git dir {Out.Field(common)} holds a commondir, which a " +
                "normal repo never has: it makes git read config and hooks from another directory", FixHint);
        }
        var modules = RepoScan.ScanModules(common);
        if (modules.UnreadableDirs.Count > 0 || modules.BadNames.Count > 0)
        {
            throw Refuse(projectDir, at, $"has a repo whose git dir {Out.Field(common)} has directories where git " +
                "keeps submodule repos that pen can't read", FixHint);
        }
        var inGitDir = RepoScan.ScanGitDir(common, modules.Repos, tryMakeListable: null);
        if (inGitDir.UnlistableDirs.Count > 0 || inGitDir.BadNames.Count > 0)
        {
            throw Refuse(projectDir, at, $"has a repo whose git dir {Out.Field(common)} has directories pen can't " +
                "list, or names that aren't valid UTF-8", FixHint);
        }
        if (inGitDir.Repos.Count > 0)
        {
            throw Refuse(projectDir, at, $"has a repo whose git dir {Out.Field(common)} has repos in it where git " +
                "keeps none, whose config and hooks pen can't protect", "inspect them and remove them, then try again");
        }
        return new(new PinnedDir(common, common, found.Device, found.Inode, found.BirthTime), entries);
    }

    /// <summary>
    /// Refuses a directory of symlinks the agent's container would get a copy of where it can't be mounted: in or
    /// around a common dir the git filter serves, whose fail-closed mount is read-only.
    /// </summary>
    private static void CheckLinkDir(string projectDir, WorktreeLinkDir linkDir, IReadOnlyList<ServedCommonDir> served)
    {
        if (linkDir.Path.Any(char.IsControl))
        {
            throw new PenException($"refusing to run in {Out.Field(projectDir)}: a linked worktree's .git file " +
                "goes through a symlink in a directory with a control character in its path, which pen can't serve");
        }
        if (served.FirstOrDefault(common => PathChecks.IsInside(common.Dir.Path, linkDir.Path)
            || PathChecks.IsInside(linkDir.Path, common.Dir.Path)) is { } common)
        {
            throw new PenException($"refusing to run in {Out.Field(projectDir)}: a linked worktree's .git file goes " +
                $"through a symlink in {Out.Field(linkDir.Path)}, in or around the git dir " +
                $"{Out.Field(common.Dir.Path)} " +
                "that pen serves", hint: "keep the symlinks outside every repo's .git, then try again");
        }
    }

    /// <summary>
    /// The directories the agent's container has of its own, not the host's, under which pen-mount can't serve a
    /// common dir: it serves one outside the project only through directories on the container's root file system.
    /// </summary>
    private static readonly string[] ContainerDirs =
        ["/tmp", "/var/tmp", "/run", "/proc", "/sys", "/dev", "/home/agent", "/etc/pen", "/var/lib/pen"];

    /// <summary>The longest .git file kept, as the watcher's own limit.</summary>
    private const int MaxGitFileBytes = 4096;

    private const string FixHint = "inspect it and fix it on the host, then try again";

    private const string OwnCheckoutHint = "run pen in that repo's own checkout instead";

    /// <summary>Refuses the session over the linked worktree at <paramref name="relativeDir"/>.</summary>
    private static PenException Refuse(string projectDir, string relativeDir, string why, string? hint = null) =>
        new(relativeDir == "."
            ? $"refusing to run in {Out.Field(projectDir)}: this linked worktree {why}"
            : $"refusing to run in {Out.Field(projectDir)}: the linked worktree {Out.Field(relativeDir)} {why}",
            hint: hint);
}

/// <summary>A linked worktree whose common dir the git filter serves, as it was when the session planned it.</summary>
/// <param name="ProjectDir">The project dir it's in.</param>
/// <param name="GitFile">Its .git file.</param>
/// <param name="RelativeGitFile">Its .git file relative to the project, /-separated.</param>
/// <param name="Content">What its .git file held.</param>
/// <param name="CommonDir">Its common dir.</param>
/// <param name="Entry">Its entry in the common dir's worktrees/, by its real path.</param>
/// <param name="Link">The symlink outside the project its .git file's gitdir goes through, or null.</param>
/// <param name="EntryPin">Its entry, pinned.</param>
internal sealed record ServedWorktree(
    string ProjectDir,
    string GitFile,
    string RelativeGitFile,
    string Content,
    string CommonDir,
    string Entry,
    string? Link,
    PinnedDir EntryPin)
{
    /// <summary>Gets the entry's name in the common dir's worktrees/.</summary>
    public string EntryName => Path.GetFileName(Entry);
}

/// <summary>A common dir outside the project the git filter serves.</summary>
/// <param name="Dir">The common dir, pinned.</param>
/// <param name="Entries">The names of the entries in its worktrees/ that may change: the session's worktrees'.</param>
internal sealed record ServedCommonDir(PinnedDir Dir, IReadOnlyList<string> Entries);

/// <summary>A directory holding the symlinks worktrees' gitdirs go through, as the agent's container gets it.</summary>
/// <param name="Path">The directory's path, outside the project, the same in the agent's container.</param>
/// <param name="Links">The symlinks the session copies there.</param>
internal sealed record WorktreeLinkDir(string Path, IReadOnlyList<WorktreeLink> Links);

/// <summary>A symlink a worktree's gitdir goes through, as the session copies it.</summary>
/// <param name="Name">Its name in its directory.</param>
/// <param name="Target">Where it leads: the worktree's entry, by its real path.</param>
internal sealed record WorktreeLink(string Name, string Target);

/// <summary>
/// Where a linked worktree that host Git adds to the project while a session runs (with <c>git worktree add</c>, or a
/// workspace script that runs it) may lead for the watcher and the session-end check to keep its .git file: an entry in
/// the worktrees/ of one of the common dirs outside the project the session serves, named directly or through a symlink
/// in one of the directories whose symlinks the agent's container has as the session's read-only copy.
/// </summary>
/// <param name="CommonDirs">The common dirs, real paths.</param>
/// <param name="LinkDirs">The directories holding the symlinks, real paths.</param>
/// <remarks>
/// The agent can't make such a worktree: the git filter refuses a new entry in a served git dir and changes to an
/// entry's gitdir and commondir files, and the agent can't reach the host's directories of symlinks.
/// </remarks>
internal sealed record HostWorktreeDirs(IReadOnlyList<string> CommonDirs, IReadOnlyList<string> LinkDirs)
{
    /// <summary>Gets none.</summary>
    public static HostWorktreeDirs None { get; } = new([], []);
}

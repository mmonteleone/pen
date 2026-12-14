using Pen.GitProtection;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>
/// The repos cloned inside the project that a session's git filter serves: each plain clone's .git, served with the
/// git dir rules as an export of its own, pinned by its device, inode and birth time.
/// </summary>
/// <remarks>
/// A plain clone is a .git directory, by that name, outside every submodule's checkout, with no submodules of its own
/// (no gitlink in its index and no repo in its modules/). It gets the start checks the project's own .git gets: no
/// commondir, nothing where Git keeps submodule repos, no repo in it where Git keeps none, an index Pen can read (not
/// split or sparse), and reached by its own path, with no symlink on the way. The watcher keeps each served .git only
/// while it's the directory the session started with, and pen-mount never mounts the filter over another
/// (<see cref="ProxyFilePlan.Kept"/>), so a clone the host replaces mid-session is moved aside rather than served.
/// </remarks>
internal sealed class NestedExports
{
    private NestedExports(IReadOnlyList<PinnedDir> gitDirs) => GitDirs = gitDirs;

    /// <summary>Gets a plan with nothing to serve.</summary>
    public static NestedExports None { get; } = new([]);

    /// <summary>Gets each clone's .git, in ordinal order of their paths.</summary>
    public IReadOnlyList<PinnedDir> GitDirs { get; }

    /// <summary>Plans the exports of the nested clones <see cref="RepoGuard.CheckAtStart"/> left to the git filter.
    /// </summary>
    /// <param name="projectDir">The project dir, a real path.</param>
    /// <param name="clones">The nested .git directories to serve.</param>
    /// <param name="gitlinks">The gitlinks in the project's own index (none outside a main checkout).</param>
    /// <param name="isOnOverlay">
    /// Tells whether a directory is on an overlay file system, null when that can't be found out
    /// (<see cref="Native.IsOnOverlay"/> unless a test gives another).
    /// </param>
    /// <returns>The plan.</returns>
    /// <exception cref="PenException">A clone isn't one the git filter can serve.</exception>
    public static NestedExports Plan(string projectDir, IReadOnlyList<NestedRepo> clones,
        IReadOnlySet<string> gitlinks, Func<string, bool?>? isOnOverlay = null)
    {
        if (clones.Count == 0)
            return None;
        if (!Native.CanStat)
            throw new PenException("pen can't protect repos cloned inside the project on this platform");
        var onOverlay = isOnOverlay ?? Native.IsOnOverlay;
        return new([.. clones.OrderBy(clone => clone.Path, StringComparer.Ordinal)
            .Select(clone => Check(projectDir, clone, gitlinks, onOverlay))]);
    }

    /// <summary>
    /// Makes the choice of what becomes of each nested repo in a check of the tree that runs with no session in it:
    /// one the git filter would serve now stays, as does any other .git dir by that name (the user's own clone,
    /// most likely), which fails the check rather than be moved aside, and a linked worktree's .git file that leads to
    /// a repo outside the project (<see cref="RepoGuard.IsOutsideWorktree"/>); anything else is moved aside.
    /// </summary>
    /// <param name="projectDir">The project dir, a real path.</param>
    /// <param name="gitDir">Its own .git when it's a main checkout, whose index lists the submodules; otherwise null.
    /// </param>
    /// <param name="isOnOverlay">As for <see cref="Plan"/>.</param>
    /// <returns>The choice; when the project's index can't be read, it keeps no clone, but leaves each.</returns>
    /// <remarks>
    /// The sandbox can't change what a served clone's .git holds, but it can make a session stop serving one: a
    /// .gitmodules entry naming it is enough. Moving the clone's .git aside then would take the user's repo from them.
    /// </remarks>
    public static Func<NestedRepo, NestedChoice> ChooseIn(
        string projectDir, string? gitDir, Func<string, bool?>? isOnOverlay = null)
    {
        var onOverlay = isOnOverlay ?? Native.IsOnOverlay;
        IReadOnlySet<string>? gitlinks;
        try
        {
            gitlinks = gitDir is null ? new HashSet<string>() : SubmoduleExports.ReadGitlinks(projectDir, gitDir);
        }
        catch (PenException)
        {
            gitlinks = null;
        }
        return repo =>
        {
            // A linked worktree of a repo outside the project, which a session would serve, is the host's.
            if (repo.Kind == NestedKind.GitFile)
            {
                return RepoGuard.IsOutsideWorktree(projectDir, repo, []) is null
                    ? NestedChoice.Move
                    : NestedChoice.Keep;
            }
            if (!RepoGuard.IsCloneShape(projectDir, repo))
                return NestedChoice.Move;
            if (gitlinks is null || !RepoGuard.IsServableShape(projectDir, repo))
                return NestedChoice.Leave;
            try
            {
                Check(projectDir, repo, gitlinks, onOverlay);
                return NestedChoice.Keep;
            }
            catch (PenException)
            {
                return NestedChoice.Leave;
            }
        };
    }

    /// <summary>
    /// Warns once if a clone's config includes a file, mounted read-only alone (<see cref="MountPlanner"/>), where the
    /// file system may fold case, by <paramref name="probe"/> (<see cref="PathChecks.MayFoldCase(string)"/> in
    /// production) in <paramref name="probeDir"/>, the project's .pen.
    /// </summary>
    /// <remarks>
    /// Only a docker session has such a mount: any other refuses the include. The agent could change such a file by
    /// writing another case of its name, past its single-file mount, until the session-end check puts it back. This
    /// warns on every such session and blocks nothing.
    /// </remarks>
    /// <param name="projectDir">The project dir, for the message.</param>
    /// <param name="probeDir">Where to probe: a directory in the project the session already made.</param>
    /// <param name="included">The files the clones' config includes (<see cref="MountPlanner.CloneIncludes"/>).</param>
    /// <param name="warn">What gives the warning.</param>
    /// <param name="probe">Tells whether a directory may fold case.</param>
    public static void WarnIfIncludesMayFold(
        string projectDir,
        string probeDir,
        IReadOnlyList<string> included,
        Action<string> warn,
        Func<string, bool> probe)
    {
        if (included.Count == 0 || !probe(probeDir))
            return;
        var names = included.Select(path => PathChecks.FormatPath(projectDir, path)).ToList();
        warn($"{CappedList.Join(names, RepoGuard.MaxListed)}, which the config of a nested repo includes, " +
            $"{(names.Count == 1 ? "is" : "are")} protected by single-file read-only mounts, and this project's " +
            "file system isn't known to be case-sensitive: the agent could change one by writing another case of its " +
            "name. Don't run git in those repos on this machine until the session ends");
    }

    /// <summary>Refuses to start if a served .git isn't the directory it was when the plan was made.</summary>
    /// <remarks>
    /// The plan is made before the image, which can take minutes, and the mounts are made only when the session
    /// starts: a directory swapped for a symlink meanwhile would have the mounts land wherever that leads.
    /// </remarks>
    /// <exception cref="PenException">One isn't.</exception>
    public void ThrowIfChanged()
    {
        foreach (var pinned in GitDirs)
        {
            var status = Native.Stat(pinned.Path, follow: false);
            string change;
            if (status is not { } now)
                change = "is gone";
            else if (now.IsSymlink)
                change = "is a symlink now";
            else if (!now.IsDirectory)
                change = "is no longer a directory";
            else if (!pinned.IsSame(now))
                change = "is another directory now";
            else if (Native.RealPath(pinned.Path) == pinned.Path)
                continue;
            else
                change = "is reached by another path now";
            throw new PenException($"not starting: {Out.Field(pinned.RelativePath)}, which this session serves for " +
                $"a nested repo, {change}: the project changed while the session was being prepared, so run pen " +
                "again");
        }
    }

    /// <summary>Checks one clone, refusing one the git filter can't serve.</summary>
    /// <returns>Its .git, pinned.</returns>
    /// <exception cref="PenException">It can't be served.</exception>
    private static PinnedDir Check(
        string projectDir, NestedRepo clone, IReadOnlySet<string> gitlinks, Func<string, bool?> isOnOverlay)
    {
        var gitDir = clone.Path;
        var repo = Path.GetRelativePath(projectDir, clone.RepoDir);
        var relative = Path.GetRelativePath(projectDir, gitDir);
        if (gitlinks.Contains(repo))
        {
            throw Refuse(projectDir, repo, "is a submodule's checkout with a .git dir of its own",
                "run git submodule absorbgitdirs here on this machine: it moves the submodule's .git dir into this " +
                "repo's, where pen can protect it");
        }
        if (gitlinks.FirstOrDefault(gitlink => repo.StartsWith(gitlink + "/", StringComparison.Ordinal)) is { } outer)
        {
            throw Refuse(projectDir, repo, $"is inside the submodule {Out.Field(outer)}'s checkout, where pen can't " +
                "serve a repo of its own", "move it out of the submodule's checkout, or run pen in it instead");
        }
        // The entrypoint takes the served directories a line each.
        if (relative.Any(char.IsControl))
            throw Refuse(projectDir, repo, "has a control character in its path, which pen can't serve", RenameHint);
        // The top-level .pen is mounted read-only (in any case, where the file system folds it).
        if (relative.Split('/')[0].Equals(".pen", StringComparison.OrdinalIgnoreCase))
            throw Refuse(projectDir, repo, "is in .pen", "move it out of .pen");
        if (Path.GetFileName(gitDir) != ".git")
        {
            throw Refuse(projectDir, repo, $"has its git dir at {Out.Field(Path.GetFileName(gitDir))}, which pen " +
                "serves only as .git", RenameHint);
        }

        var status = Native.Stat(gitDir, follow: false);
        if (status is not { IsDirectory: true, IsSymlink: false } found)
            throw Refuse(projectDir, repo, "has a .git that isn't a directory pen can look at", FixHint);
        // A .git reached through a symlink, or by another spelling on a file system that folds case, would be
        // mounted somewhere other than where the proxy serves it.
        if (Native.RealPath(gitDir) != gitDir)
        {
            throw Refuse(projectDir, repo, "isn't reached by its own path (a symlink is on the way, or it's spelled " +
                "another way)", FixHint);
        }
        if (!Native.CanList(gitDir))
            throw Refuse(projectDir, repo, "has a .git pen can't read", "fix its permissions, then try again");
        // Without one, a .git made in its place once it's removed could pass for it (ext4 reuses inodes at once).
        if (found.BirthTime is null)
        {
            throw Refuse(projectDir, repo, "is on a file system that doesn't record when its .git was made, so pen " +
                "can't tell it from another made in its place", OwnSessionHint);
        }
        // Copying a directory up from an overlay's lower layer gives it another birth time, so the pin would stop
        // matching mid-session, and the watcher and the session-end check would move the user's .git aside.
        switch (isOnOverlay(gitDir))
        {
            case true:
                throw Refuse(projectDir, repo, "has its .git on an overlay file system, where copying a directory " +
                    "up changes when it was made, so pen can't keep serving it", OwnSessionHint);
            case null:
                throw Refuse(projectDir, repo, "has a .git pen can't tell isn't on an overlay file system, where " +
                    "copying a directory up changes when it was made, so pen can't keep serving it", OwnSessionHint);
        }
        if (PathChecks.ExistsOrIsLink(Path.Combine(gitDir, "commondir")))
        {
            throw Refuse(projectDir, repo, "has a commondir in its .git, which a normal repo never has: it makes " +
                "git read config and hooks from another directory", FixHint);
        }

        var modules = RepoScan.ScanModules(gitDir);
        if (modules.UnreadableDirs.Count > 0 || modules.BadNames.Count > 0)
        {
            throw Refuse(projectDir, repo, "has directories where git keeps submodule repos that pen can't read",
                FixHint);
        }
        if (modules.Repos.Count > 0 || SubmoduleExports.ReadGitlinks(projectDir, gitDir).Count > 0)
            throw Refuse(projectDir, repo, "has submodules of its own, which pen doesn't serve", OwnSessionHint);

        var inGitDir = RepoScan.ScanGitDir(gitDir, [], tryMakeListable: null);
        if (inGitDir.UnlistableDirs.Count > 0 || inGitDir.BadNames.Count > 0)
        {
            throw Refuse(projectDir, repo, "has directories in its .git that pen can't list, or names there that " +
                "aren't valid UTF-8", FixHint);
        }
        if (inGitDir.Repos.Count > 0)
        {
            throw Refuse(projectDir, repo, "has repos in its .git where git keeps none, whose config and hooks pen " +
                "can't protect", "inspect them and remove them, then try again");
        }
        return new(gitDir, relative, found.Device, found.Inode, found.BirthTime);
    }

    private const string FixHint = "inspect it and fix it on the host, then try again";

    private const string RenameHint = "rename it on the host, then try again";

    private const string OwnSessionHint = "run pen in that repo instead";

    /// <summary>Refuses the session over the nested repo at <paramref name="repo"/>.</summary>
    private static PenException Refuse(string projectDir, string repo, string why, string hint) =>
        new($"refusing to run in {Out.Field(projectDir)}: the nested repo {Out.Field(repo)} {why}", hint: hint);
}

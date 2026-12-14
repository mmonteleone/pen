using Pen.GitProtection;
using Pen.Platform;
using Pen.Shared.Git;

namespace Pen.Sessions;

/// <summary>
/// The submodule checkouts a session's git filter serves with the working-tree rule, where nothing may be named .git,
/// and the directories on the way to them, which pen-mount binds over themselves in the agent's container.
/// </summary>
/// <remarks>
/// <para>
/// Each submodule (gitlink) in the main checkout's index at the start is served at its path, checked out or not: host
/// Git looks inside the checkout of each gitlink it finds there, and would run the config and hooks of a repo planted
/// in one. A nested submodule (a submodule's own) is inside its superproject's checkout, where the same rule holds at
/// any depth, so it needs no export of its own. Every submodule's repo, nested ones included, is under .git/modules,
/// which the git dir's export serves.
/// </para>
/// <para>
/// The proxy finds each export by its path, so the path must keep naming the same directory: were a directory above a
/// checkout renamed, the export would serve whatever the agent then put at the old path. In the agent's container
/// every directory from the project to an export's root is a mount point (the project's, the binds pen-mount makes of
/// the directories in between before it mounts the filter, and the export's own mounts), and Linux refuses to rename a
/// mount point (EBUSY). Host Git that removes or recreates one takes the mounts there away; the proxy's restart puts
/// them back (pen-mount binds such a directory over itself again).
/// </para>
/// <para>
/// A missing checkout, or a missing directory on the way to one, is created, as git checkout would: the filter needs
/// a directory to be mounted over. Everything here reads files directly and never runs git, since the agent may have
/// planted git config and hooks.
/// </para>
/// </remarks>
internal sealed class SubmoduleExports
{
    /// <summary>
    /// The most submodules a session serves: each export holds descriptors of its own in the proxy, and the main
    /// checkout's .git is one too (<see cref="ProxyFilePlan.MaxExports"/>).
    /// </summary>
    public const int MaxCheckouts = ProxyFilePlan.MaxExports - 1;

    /// <summary>The largest index read, as the git filter's own limit.</summary>
    private const int MaxIndexSize = 1 << 28;

    private SubmoduleExports(IReadOnlyList<PinnedDir> checkouts, IReadOnlyList<PinnedDir> parents)
    {
        Checkouts = checkouts;
        Parents = parents;
    }

    /// <summary>Gets a plan with nothing to serve.</summary>
    public static SubmoduleExports None { get; } = new([], []);

    /// <summary>Gets the submodules' checkouts, in ordinal order of their paths.</summary>
    public IReadOnlyList<PinnedDir> Checkouts { get; }

    /// <summary>Gets the directories strictly between the project and a checkout, outermost first.</summary>
    public IReadOnlyList<PinnedDir> Parents { get; }

    /// <summary>Plans the exports of the submodules in a main checkout's index.</summary>
    /// <param name="projectDir">The project dir, a real path.</param>
    /// <param name="gitDir">Its .git directory.</param>
    /// <returns>The plan, with the checkouts and the directories on the way to them made where missing.</returns>
    /// <exception cref="PenException">
    /// The index or config can't be read, or lists a path Git wouldn't check out, one inside .pen or another
    /// submodule, or more than <see cref="MaxCheckouts"/>; or a checkout or a directory on the way to it is a symlink,
    /// isn't a directory, can't be made, or is reached by another spelling.
    /// </exception>
    public static SubmoduleExports Plan(string projectDir, string gitDir) =>
        Plan(projectDir, ReadGitlinks(projectDir, gitDir));

    /// <summary>Plans the exports of the submodules at <paramref name="gitlinks"/>, as <see cref="Plan(string,
    /// string)"/> does once it has read them.</summary>
    /// <param name="projectDir">The project dir, a real path.</param>
    /// <param name="gitlinks">The gitlinks in its index (<see cref="ReadGitlinks"/>).</param>
    /// <returns>The plan, with the checkouts and the directories on the way to them made where missing.</returns>
    /// <exception cref="PenException">As for <see cref="Plan(string, string)"/>, but for reading the index.
    /// </exception>
    public static SubmoduleExports Plan(string projectDir, IReadOnlySet<string> gitlinks)
    {
        if (gitlinks.Count == 0)
            return None;
        if (gitlinks.Count > MaxCheckouts)
        {
            throw new PenException($"refusing to run in {Out.Field(projectDir)}: its index lists {gitlinks.Count} " +
                $"submodules, and pen serves at most {MaxCheckouts}");
        }
        if (!Native.CanStat)
            throw new PenException("pen can't protect submodules on this platform");

        // Every path is checked before anything is made for any.
        var ordered = gitlinks.Order(StringComparer.Ordinal)
            .Select(gitlink => (Gitlink: gitlink, Parts: SplitChecked(projectDir, gitlink)))
            .ToList();
        foreach (var (gitlink, _) in ordered)
        {
            if (ordered.Any(other => gitlink.StartsWith(other.Gitlink + "/", StringComparison.Ordinal)))
                throw Refuse(projectDir, gitlink, "is inside another submodule's checkout in the index");
        }
        List<PinnedDir> checkouts = [];
        Dictionary<string, PinnedDir> parents = new(StringComparer.Ordinal);
        foreach (var (gitlink, parts) in ordered)
        {
            var path = projectDir;
            for (var i = 0; i < parts.Length; i++)
            {
                path = Path.Join(path, parts[i]);
                var relative = string.Join('/', parts[..(i + 1)]);
                if (i == parts.Length - 1)
                    checkouts.Add(Ensure(projectDir, path, relative, gitlink));
                else if (!parents.ContainsKey(path))
                    parents[path] = Ensure(projectDir, path, relative, gitlink);
            }
        }
        // A checkout or a directory reached through a symlink, or by another spelling on a file system that folds
        // case, would be mounted somewhere other than where the proxy serves it.
        foreach (var pinned in parents.Values.Concat(checkouts))
        {
            if (Native.RealPath(pinned.Path) != pinned.Path)
            {
                throw new PenException($"refusing to run in {Out.Field(projectDir)}: " +
                    $"{Out.Field(pinned.RelativePath)}, a submodule's checkout or a directory on the way to one, " +
                    "isn't reached by its own path (a symlink is on the way, or it's spelled another way)");
            }
        }
        return new(checkouts, [.. parents.Values.OrderBy(parent => parent.Path, StringComparer.Ordinal)]);
    }

    /// <summary>
    /// Refuses a git-protection mount in a submodule's checkout: the filter is mounted over the checkout, hiding it,
    /// and the working-tree rule would let the agent write the file it keeps read-only.
    /// </summary>
    /// <param name="projectDir">The project dir, for the message.</param>
    /// <param name="mounts">The mounts <see cref="MountPlanner"/> planned.</param>
    /// <exception cref="PenException">One is in a checkout.</exception>
    public void RefuseMountsInCheckouts(string projectDir, IReadOnlyList<Mount> mounts)
    {
        foreach (var checkout in Checkouts)
        {
            if (mounts.FirstOrDefault(mount => PathChecks.IsInside(checkout.Path, mount.Path)) is { } inside)
            {
                throw new PenException($"refusing to run in {Out.Field(projectDir)}: git's config includes " +
                    $"{PathChecks.FormatPath(projectDir, inside.Path)}, in the submodule " +
                    $"{Out.Field(checkout.RelativePath)}, and pen can't keep it read-only there",
                    hint: "move the included file out of the submodule");
            }
        }
    }

    /// <summary>
    /// Refuses to start if a checkout or a directory on the way to one isn't the directory it was when the plan was
    /// made.
    /// </summary>
    /// <remarks>
    /// The plan is made before the image, which can take minutes, and the mounts are made only when the session
    /// starts: a directory swapped for a symlink meanwhile would have the mounts land wherever that leads.
    /// </remarks>
    /// <exception cref="PenException">One isn't.</exception>
    public void ThrowIfChanged()
    {
        foreach (var pinned in Parents.Concat(Checkouts))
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
            throw new PenException($"not starting: {Out.Field(pinned.RelativePath)}, which this session serves " +
                $"or binds for a submodule, {change}: the project changed while the session was being prepared, " +
                "so run pen again");
        }
    }

    /// <summary>Reads the paths of the gitlinks in the index of <paramref name="gitDir"/>.</summary>
    /// <param name="projectDir">The project dir, for messages.</param>
    /// <param name="gitDir">The git dir: the project's own, a nested clone's, or a linked worktree's entry.</param>
    /// <param name="configDir">
    /// The git dir whose config gives the object format: a linked worktree's common dir for its entry, which has no
    /// config of its own; null for <paramref name="gitDir"/> itself.
    /// </param>
    /// <returns>The paths, as Git stores them; none when there's no index.</returns>
    /// <exception cref="PenException">The index or config can't be read, or the index is split or sparse.</exception>
    internal static IReadOnlySet<string> ReadGitlinks(string projectDir, string gitDir, string? configDir = null)
    {
        var index = Path.Combine(gitDir, "index");
        var bytes = ReadGitDirFile(projectDir, index, MaxIndexSize);
        if (bytes is null)
            return new HashSet<string>();
        var config = Path.Combine(configDir ?? gitDir, "config");
        var format = ObjectFormat.Sha1;
        if (ReadGitDirFile(projectDir, config, maxLength: 1024 * 1024) is { } configBytes
            && !ObjectFormat.TryParse(configBytes, config, out format, out var formatError))
        {
            throw new PenException($"refusing to run in {Out.Field(projectDir)}: pen can't tell the repo's object " +
                $"format, which it needs to read the submodules in its index: {formatError}");
        }
        if (!IndexFile.TryReadGitlinks(bytes, format, out var gitlinks, out var failure))
        {
            throw new PenException($"refusing to run in {Out.Field(projectDir)}: pen can't read the submodules in " +
                $"{PathChecks.FormatPath(projectDir, index)} ({failure}), so it can't protect their checkouts",
                hint: "run git status on the host to check the index (pen can't read a split or sparse one: set " +
                    "core.splitIndex and index.sparse to false), then try again");
        }
        return gitlinks;
    }

    /// <summary>Reads a regular file in the git dir, never through a symlink at its name.</summary>
    /// <returns>The bytes, or null when nothing is there.</returns>
    /// <exception cref="PenException">Something else is there, it's too large, or it can't be read.</exception>
    private static byte[]? ReadGitDirFile(string projectDir, string path, int maxLength)
    {
        try
        {
            return Native.ReadRegularNoFollow(path, maxLength)
                ?? throw new PenException($"refusing to run in {Out.Field(projectDir)}: " +
                    $"{PathChecks.FormatPath(projectDir, path)} isn't a regular file pen can read whole");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PenException($"refusing to run in {Out.Field(projectDir)}: pen can't read " +
                $"{PathChecks.FormatPath(projectDir, path)}: {Out.Field(ex.Message)}");
        }
    }

    /// <summary>Splits a gitlink's path into its names, refusing one Git wouldn't check out or Pen can't serve.
    /// </summary>
    private static string[] SplitChecked(string projectDir, string gitlink)
    {
        var parts = gitlink.Split('/');
        foreach (var part in parts)
        {
            if (part is "" or "." or ".." || DotGit.IsDotGit(part))
                throw Refuse(projectDir, gitlink, "isn't a path git checks out");
            // The entrypoint takes the served directories a line each.
            if (part.Any(char.IsControl))
                throw Refuse(projectDir, gitlink, "has a control character in its path, which pen can't serve");
        }
        // The top-level .pen is mounted read-only (in any case, where the file system folds it).
        if (parts[0].Equals(".pen", StringComparison.OrdinalIgnoreCase))
            throw Refuse(projectDir, gitlink, "is in .pen");
        return parts;
    }

    /// <summary>Makes sure a directory is at <paramref name="path"/>, making it if nothing is there.</summary>
    /// <param name="projectDir">The project dir.</param>
    /// <param name="path">The directory, whose parent was checked before it.</param>
    /// <param name="relative">Its path in the project.</param>
    /// <param name="gitlink">The submodule's path, for messages.</param>
    private static PinnedDir Ensure(string projectDir, string path, string relative, string gitlink)
    {
        var status = Native.Stat(path, follow: false, out var missing);
        if (status is null && missing)
        {
            try
            {
                Directory.CreateDirectory(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Refuse(projectDir, gitlink, $"has no checkout, and pen can't make {Out.Field(relative)}: " +
                    Out.Field(ex.Message));
            }
            status = Native.Stat(path, follow: false);
        }
        var what = relative == gitlink ? "its checkout" : Out.Field(relative);
        return status switch
        {
            null => throw Refuse(projectDir, gitlink, $"can't be served: pen can't look at {what}"),
            { IsSymlink: true } => throw Refuse(projectDir, gitlink, $"can't be served: {what} is a symlink"),
            { IsDirectory: false } => throw Refuse(projectDir, gitlink, $"can't be served: {what} isn't a directory"),
            { } found => new(path, relative, found.Device, found.Inode, found.BirthTime),
        };
    }

    /// <summary>Refuses the session over the submodule at <paramref name="gitlink"/>.</summary>
    private static PenException Refuse(string projectDir, string gitlink, string why) =>
        new($"refusing to run in {Out.Field(projectDir)}: the submodule {Out.Field(gitlink)} {why}",
            hint: "fix the submodule's checkout on the host (git submodule update, or remove it), then try again");
}

/// <summary>A directory in the project a session mounts over, as it was when the session planned it.</summary>
/// <param name="Path">Its absolute host path, also its path in the containers.</param>
/// <param name="RelativePath">Its path in the project, /-separated, for messages.</param>
/// <param name="Device">Its device.</param>
/// <param name="Inode">Its inode.</param>
/// <param name="BirthTime">
/// When it was created (<see cref="FileStatus.BirthTime"/>), or null where the file system doesn't say.
/// </param>
internal sealed record PinnedDir(string Path, string RelativePath, ulong Device, ulong Inode, long? BirthTime)
{
    /// <summary>Tells whether <paramref name="now"/> is this directory: the same device, inode and birth time.
    /// </summary>
    /// <remarks>
    /// ext4 hands a directory made right after another is removed the removed one's inode, so the birth time tells
    /// them apart; a pin without one is compared by device and inode alone.
    /// </remarks>
    public bool IsSame(FileStatus now) =>
        now.Device == Device && now.Inode == Inode && now.BirthTime == BirthTime;

    /// <summary>
    /// Tells whether <paramref name="now"/> is this directory, pinned as one a session's end may change things in
    /// (<see cref="SessionDir.ReadTrustedRoots"/>): as <see cref="IsSame"/> does, but on macOS by device and inode
    /// alone.
    /// </summary>
    /// <remarks>
    /// On macOS whoever can set a directory's times can set its birth time: utimes(2) with a modification time before
    /// the birth time moves the birth time back to it, and the agent can do that to the project dir through Docker's
    /// file sharing. A pinned directory that no longer matched would be taken for one put in its place, which the end
    /// checks nothing in. APFS and HFS+ never give a new directory a removed one's inode number; where a file system
    /// does (exFAT, a network share), a birth time that can be set back to the pinned one wouldn't tell them apart
    /// either. On Linux nothing sets a birth time, so it still tells the pinned directory from one made after it was
    /// removed, which ext4 gives the same inode number at once.
    /// </remarks>
    public bool IsSameRoot(FileStatus now) => IsSameRoot(now, OperatingSystem.IsMacOS());

    /// <summary>Tells whether <paramref name="now"/> is this directory as <see cref="IsSameRoot(FileStatus)"/> does,
    /// on a host that's macOS or not (<paramref name="macOS"/>).</summary>
    internal bool IsSameRoot(FileStatus now, bool macOS) =>
        macOS ? now.Device == Device && now.Inode == Inode : IsSame(now);
}

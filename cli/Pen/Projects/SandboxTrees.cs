using Pen.Platform;

namespace Pen.Projects;

/// <summary>
/// The host directories a sandbox can write or has written: every runtime dir's recorded sandbox dirs and main
/// checkout, the state root (the sandbox homes) and the cache root.
/// </summary>
/// <remarks>
/// <para>
/// A symlink a sandbox makes in one of them resolves on the host, so Pen never follows a link into them on the host's
/// behalf, and never puts a new worktree in one. Each is matched by device and inode, so a path that spells it
/// another way (case on a case-insensitive volume, a firmlink, a symlink) still matches.
/// </para>
/// <para>
/// A recorded dir matches both as what's at its path now and by the device and inode recorded with it, so a project
/// or worktree that's been moved is still one. A recorded path is looked up one component at a time from / with
/// lstat, and a symlink at it or on the way to it isn't followed: a sandbox in an enclosing repo could put one there,
/// to a stalled mount say, and the dir the path named is known by its recorded identity.
/// </para>
/// </remarks>
internal sealed class SandboxTrees
{
    private readonly HashSet<(ulong Device, ulong Inode)> _roots = [];

    private SandboxTrees(IReadOnlyList<string> ownRoots, IReadOnlyList<RecordedDir> recorded,
        IReadOnlyList<string> unreadable)
    {
        Dirs = [.. ownRoots.Concat(recorded.Select(dir => dir.Path)).Distinct(StringComparer.Ordinal)];
        Unreadable = unreadable;
        // No sandbox can write where these are, so a symlink at one (a cache moved to another volume) is followed.
        foreach (var path in ownRoots)
            AddRoot(Native.Stat(path, follow: true));
        foreach (var dir in recorded)
        {
            if (dir.Identity is { } identity)
                _roots.Add(identity);
            AddRoot(StatWithoutLinks(dir.Path));
        }
    }

    /// <summary>Gets each tree's path, as recorded, once each.</summary>
    public IReadOnlyList<string> Dirs { get; }

    /// <summary>Gets the records that exist but couldn't be read, so the trees they name aren't known.</summary>
    public IReadOnlyList<string> Unreadable { get; }

    /// <summary>Gets whether every record was read, so <see cref="Dirs"/> holds every tree.</summary>
    public bool IsComplete => Unreadable.Count == 0;

    /// <summary>Finds the trees from every runtime dir's records under the host's state root.</summary>
    /// <remarks>
    /// Only Pen writes the state root and the runtime dirs themselves (the sandbox home inside each is a dir below
    /// them), so their records are Pen's own. A record is still opened without blocking, so nothing put in its place
    /// can stall a start. Only ENOENT counts as nothing there: a state root, runtime dir or record that can't be
    /// looked up or read for any other reason (EACCES, say) is unreadable, so the trees aren't complete.
    /// </remarks>
    public static SandboxTrees Find(HostEnv host) => FindSkipping(host, skippedKey: null);

    /// <summary>
    /// Finds the trees as <see cref="Find(HostEnv)"/> does, but from every runtime dir's records except
    /// <paramref name="ownKey"/>'s: the trees other repos' sandboxes write, and the state and cache roots.
    /// </summary>
    /// <remarks>For a command that pauses <paramref name="ownKey"/>'s sessions, so only the others can write.</remarks>
    public static SandboxTrees FindOthers(HostEnv host, string ownKey) => FindSkipping(host, ownKey);

    private static SandboxTrees FindSkipping(HostEnv host, string? skippedKey)
    {
        List<RecordedDir> recorded = [];
        List<string> unreadable = [];
        foreach (var runtimeDir in ListRuntimeDirs(host.StateRoot, unreadable))
        {
            if (Path.GetFileName(runtimeDir) == skippedKey)
                continue;
            foreach (var name in new[] { ProjectRuntime.ProjectDirFile, ProjectRuntime.SandboxDirsFile })
            {
                var record = Path.Combine(runtimeDir, name);
                if (ProjectRuntime.ReadRecordLines(record) is not { } lines)
                {
                    unreadable.Add(record);
                    continue;
                }
                foreach (var line in lines)
                {
                    if (ProjectRuntime.ParseRecordedDir(line) is { } dir)
                        recorded.Add(dir);
                }
            }
        }
        return new([host.StateRoot, host.CacheRoot], recorded, unreadable);
    }

    /// <summary>Lists the runtime dirs in <paramref name="stateRoot"/>, by name alone and then with lstat.</summary>
    /// <param name="stateRoot">The state root, followed if it's a symlink (it's Pen's own).</param>
    /// <param name="unreadable">Gets the state root, or each entry in it, that can't be looked up or listed.</param>
    /// <returns>The runtime dirs: the entries that are directories, not symlinks.</returns>
    /// <remarks>
    /// A symlink there is unreadable, not skipped: sessions still use a runtime dir through one, so its records name
    /// trees Pen can't vouch for without following it. Other entries that aren't directories (a stray file, say) hold
    /// no records, so they're ignored.
    /// </remarks>
    private static List<string> ListRuntimeDirs(string stateRoot, List<string> unreadable)
    {
        List<string> runtimeDirs = [];
        if (Native.Stat(stateRoot, follow: true, out var missing) is null)
        {
            if (!missing)
                unreadable.Add(stateRoot);
            return runtimeDirs;
        }
        if (Native.ListNames(stateRoot, int.MaxValue) is not { } names)
        {
            unreadable.Add(stateRoot);
            return runtimeDirs;
        }
        foreach (var name in names)
        {
            var runtimeDir = Path.Combine(stateRoot, name);
            // A name that isn't valid UTF-8 can't be looked up by the name the listing gives.
            if (name.Contains('\uFFFD'))
            {
                unreadable.Add(runtimeDir);
                continue;
            }
            var status = Native.Stat(runtimeDir, follow: false, out var gone);
            if (status is { IsDirectory: true })
                runtimeDirs.Add(runtimeDir);
            else if (status is { IsSymlink: true } || (status is null && !gone))
                unreadable.Add(runtimeDir);
        }
        return runtimeDirs;
    }

    /// <summary>Whether <paramref name="status"/> is one of the trees themselves, by device and inode.</summary>
    public bool IsRoot(FileStatus status) => _roots.Contains((status.Device, status.Inode));

    /// <summary>
    /// Whether <paramref name="path"/> or a directory holding it is one of the trees, following symlinks at each.
    /// </summary>
    /// <remarks>
    /// Parts of the path that don't exist are passed over, so a path yet to be made can be checked. Where Pen can't
    /// stat, every path counts as inside, so a refusal that rests on this fails closed.
    /// </remarks>
    public bool Contains(string path)
    {
        if (!Native.CanStat)
            return true;
        foreach (var candidate in Paths.EnumerateAncestors(path).Prepend(path))
        {
            if (Native.Stat(candidate, follow: true) is { } status && IsRoot(status))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="realPath"/> or a directory holding it is one of the trees, looking each up with lstat,
    /// so that no symlink a sandbox put on the way since the path was resolved is followed.
    /// </summary>
    /// <param name="realPath">A real path, whose last components may not exist yet.</param>
    /// <remarks>
    /// Parts of the path that don't exist are passed over, and where Pen can't stat, every path counts as inside, as
    /// for <see cref="Contains"/>.
    /// </remarks>
    public bool ContainsWithoutFollowing(string realPath)
    {
        if (!Native.CanStat)
            return true;
        foreach (var candidate in Paths.EnumerateAncestors(realPath).Prepend(realPath))
        {
            if (Native.Stat(candidate, follow: false) is { } status && IsRoot(status))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Gets what's at <paramref name="path"/>, an absolute path, if no component of it is a symlink, looking each up
    /// with lstat from / down so that no symlink on the way is followed.
    /// </summary>
    /// <returns>
    /// What's there; null if a component is a symlink, isn't there or can't be looked up, a component on the way isn't
    /// a directory, or the path is relative or holds "." or "..".
    /// </returns>
    private static FileStatus? StatWithoutLinks(string path)
    {
        if (!path.StartsWith('/'))
            return null;
        var at = "";
        FileStatus? status = null;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || status is { IsDirectory: false })
                return null;
            at += "/" + part;
            status = Native.Stat(at, follow: false);
            if (status is null or { IsSymlink: true })
                return null;
        }
        return status;
    }

    /// <summary>Adds what's at a tree's path, if it's a directory.</summary>
    private void AddRoot(FileStatus? status)
    {
        if (status is { IsDirectory: true } directory)
            _roots.Add((directory.Device, directory.Inode));
    }
}

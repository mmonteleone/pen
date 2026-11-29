using System.IO.Enumeration;

namespace Pen.Platform;

/// <summary>Removes a directory tree that may hold agent-written content, without following a symlink in it.</summary>
/// <remarks>
/// <para>
/// Every caller names the directory it owns that the tree is in, and the root must be strictly inside it, by its
/// text and by its parent's real path, or nothing is changed: a caller's bug can't reach outside what it owns. The
/// breadth guard (not /, nor near it, nor a home or an ancestor of one, nor a mount point) holds as well.
/// </para>
/// <para>
/// Precondition: nothing else writes in the tree while it runs. Callers must hold locks that exclude sessions there
/// or, like a test harness, run only after those sessions have ended, so an entry can't turn into a symlink between
/// being listed and being acted on. That's why it needs no openat walk like <see cref="Native.RemoveSymlink"/>'s.
/// </para>
/// <para>
/// It goes depth-first, by the type the listing reports for each entry, which is based on lstat of its path. Only
/// a real directory is entered: it's given u+rwx first, so a 0500 or 0000 one can be listed and emptied, then it's
/// removed. Anything else (a file, a symlink to a file or a directory, a FIFO, a socket) is unlinked with
/// <see cref="File.Delete"/>, which opens nothing and leaves a link's target alone. A file's own mode is never
/// changed, since it may be a hard link to a file outside the tree, and unlinking it only needs the directory's
/// write permission.
/// </para>
/// <para>
/// Nothing is entered, opened or changed through a symlink. Links are followed only to read: for a symlink in the
/// tree the listing also stats its target to report the directory flag, which is never used to enter it, and the
/// guards stat the homes and the root's parent, resolve the real paths (realpath) of the homes, the base and the
/// root's parent, and check the root's parent with access(2). The calls that would follow a symlink at the path
/// they're given (getting and setting the mode, and listing) only ever get the root, once lstat has found a real
/// directory there, or an entry the listing typed as a real directory. Neither ends in a slash, which would resolve
/// a link at the end.
/// </para>
/// <para>
/// Before it enters any directory, root included, it lstats it again. A directory with the identity (device and
/// inode) of a home or of one of the home's ancestors is not entered and is reported, so the walk can't reach a home
/// by another route, such as a bind mount's source. A directory on another device from the root's is not entered
/// either, as with rm --one-file-system. Both keep the directories above them.
/// </para>
/// <para>
/// The walk keeps its own stack, so an agent's deep tree can't overflow the thread's. A path longer than the
/// platform allows (PATH_MAX) can't be named, so that part of the tree stays and is reported.
/// </para>
/// </remarks>
internal static class TreeRemover
{
    private const UnixFileMode UserAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The fewest components a root may have, so /Users/name and /private/tmp are refused.</summary>
    private const int MinRootComponents = 3;

    /// <summary>Where macOS mounts the data volume, where its firmlinks (/Users, /private) lead.</summary>
    private const string MacDataVolume = "/System/Volumes/Data";

    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0, // dot files are "hidden" on Unix
        IgnoreInaccessible = false, // a directory that can't be listed can't be emptied, so it's a failure
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>Removes <paramref name="root"/>, which must be strictly inside <paramref name="within"/>.</summary>
    /// <param name="root">
    /// An absolute path with at least three components, no trailing slash and no ., .. or empty component in it. Its
    /// ancestors are trusted and resolved as given; a symlink at the root itself is unlinked, never entered, and so is
    /// any other root that isn't a real directory.
    /// </param>
    /// <param name="within">
    /// The directory the caller owns that holds the root, written the same way (and so never /). The root must start
    /// with it and a slash, and the real path of the root's parent must be its real path or inside it; the root's own
    /// name is never resolved. Either may name a directory that doesn't exist, which then resolves through its
    /// deepest existing ancestor.
    /// </param>
    /// <param name="home">
    /// The host user's home directory (<see cref="HostEnv.Home"/>), which the root must not be or hold. The home the
    /// user database records for the user (<see cref="Native.GetAccountHome"/>) is guarded the same way.
    /// </param>
    /// <returns>
    /// What couldn't be removed and why, in the order found; empty once the root is gone, or if there was nothing
    /// there. A failure stops the directories above it from being removed, and only its own cause is listed. The paths
    /// hold agent-written names, so print them with <see cref="Out.Field"/>. If the guard can't be checked (the user
    /// database can't be read, or a home or the root's parent can't be looked at), the root is the one failure and
    /// nothing has been changed.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="root"/> isn't such a path, isn't strictly inside <paramref name="within"/> (by its text or by
    /// its parent's real path), or is too broad: fewer than three components, by its text or by its parent's real
    /// path; a home or one of its ancestors; or a directory where a file system is mounted. Or
    /// <paramref name="within"/> isn't such a path, or <paramref name="home"/> isn't absolute. Nothing has been
    /// changed.
    /// </exception>
    /// <remarks>
    /// The containment and breadth guards are defense in depth against a caller's bug, not a substitute for the
    /// caller's own checks of what it removes.
    /// </remarks>
    public static IReadOnlyList<TreeRemovalFailure> Remove(string root, string within, string home) =>
        Remove(root, within, GuardHomes(home));

    /// <summary>Removes <paramref name="root"/> as the public overload does, with the account home given.</summary>
    /// <param name="root">As for <see cref="Remove(string, string, string)"/>.</param>
    /// <param name="within">As for <see cref="Remove(string, string, string)"/>.</param>
    /// <param name="home">As for <see cref="Remove(string, string, string)"/>.</param>
    /// <param name="accountHome">
    /// What stands in for <see cref="Native.GetAccountHome"/>'s lookup, so a test's own home is the one at stake. A
    /// found home that isn't absolute is ignored.
    /// </param>
    /// <returns>As for <see cref="Remove(string, string, string)"/>.</returns>
    /// <exception cref="ArgumentException">As for <see cref="Remove(string, string, string)"/>.</exception>
    internal static IReadOnlyList<TreeRemovalFailure> RemoveForTest(
        string root, string within, string home, AccountHomeLookup accountHome) =>
        Remove(root, within, GuardHomes(home, accountHome));

    /// <summary>Gets why a removal was refused, as its message says, without the parameter's name.</summary>
    /// <param name="refused">What <see cref="Remove(string, string, string)"/> threw.</param>
    /// <remarks>
    /// .NET appends the parameter's name to the message, and the AOT build (UseSystemResourceKeys) words that as a
    /// resource key, so it's cut off by comparing with what it appends to an empty message.
    /// </remarks>
    internal static string DescribeRefusal(ArgumentException refused)
    {
        var appended = new ArgumentException("", refused.ParamName).Message;
        return refused.Message.EndsWith(appended, StringComparison.Ordinal)
            ? refused.Message[..^appended.Length]
            : refused.Message;
    }

    /// <summary>Lists the homes the public overload guards: the one given and the account's.</summary>
    /// <exception cref="ArgumentException"><paramref name="home"/> isn't absolute.</exception>
    internal static GuardedHomes GuardHomes(string home) => GuardHomes(home, Native.GetAccountHome());

    /// <summary>Lists the homes to guard: the one given, and the account's if it's found and absolute.</summary>
    /// <exception cref="ArgumentException"><paramref name="home"/> isn't absolute.</exception>
    private static GuardedHomes GuardHomes(string home, AccountHomeLookup accountHome)
    {
        if (!Path.IsPathFullyQualified(home))
            throw new ArgumentException($"{Out.Field(home)} isn't an absolute path", nameof(home));
        List<string> homes = [home];
        string? lookupFailure = null;
        if (accountHome is AccountHomeLookup.Found { Home: var found } && Path.IsPathFullyQualified(found))
            homes.Add(found);
        else if (accountHome is AccountHomeLookup.Failed { Problem: var problem })
            lookupFailure = problem;
        return new(homes, lookupFailure);
    }

    /// <summary>Removes <paramref name="root"/> from inside <paramref name="within"/>, guarding the homes.</summary>
    private static IReadOnlyList<TreeRemovalFailure> Remove(string root, string within, GuardedHomes homes)
    {
        RefuseByText(root, homes.Homes);
        RefuseOutsideByText(root, within);
        // The root's own name isn't resolved, so a link there is never followed.
        var realParent = PathChecks.ResolveExisting(Path.GetDirectoryName(root)!);
        RefuseOutsideByRealPath(root, realParent, within);
        RefuseTooNear(root, Path.Join(realParent, Path.GetFileName(root)));
        if (homes.LookupFailure is { } problem)
            return [new(root, new IOException($"pen can't check that this isn't the home directory: {problem}"))];
        if (!Native.CanStat)
            return [new(root, new IOException("pen can't check what it is on this platform"))];
        // lstat: a symlink at the root is the link, never what it points to.
        if (Native.Stat(root, follow: false) is not { } found)
            return Native.IsMissing(root) ? [] : [new(root, new IOException("it can't be looked at"))];
        if (RefuseHomeOrAncestor(root, found, homes.Homes, out var guarded) is { } undone)
            return [undone];
        try
        {
            if (!found.IsDirectory)
            {
                File.Delete(root);
                return [];
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [new(root, error)];
        }
        if (RefuseMountPoint(root, found) is { } unverified)
            return [unverified];
        return RunWalk(root, guarded, found.Device);
    }

    /// <summary>Walks <paramref name="root"/> as the removal does, without the root's own checks.</summary>
    /// <remarks>
    /// Only for tests of the walk: it skips the containment and breadth guards, so production code calls
    /// <see cref="Remove(string, string, string)"/>.
    /// </remarks>
    /// <param name="root">A path lstat found to be a real directory, in a test's own temp dir.</param>
    /// <param name="guarded">As for <see cref="RunWalk"/>.</param>
    /// <param name="rootDevice">As for <see cref="RunWalk"/>.</param>
    /// <returns>As for <see cref="RunWalk"/>.</returns>
    internal static IReadOnlyList<TreeRemovalFailure> RemoveWalkForTest(
        string root, IReadOnlySet<(ulong Device, ulong Inode)> guarded, ulong rootDevice) =>
        RunWalk(root, guarded, rootDevice);

    /// <summary>Walks the real directory <paramref name="root"/>, entering only what passes the checks.</summary>
    /// <param name="root">A path lstat found to be a real directory, which the guards have passed.</param>
    /// <param name="guarded">The identities of the homes and their ancestors, which are never entered.</param>
    /// <param name="rootDevice">The device the root is on; a directory on another one is not entered.</param>
    /// <returns>What couldn't be removed and why, in the order found.</returns>
    private static IReadOnlyList<TreeRemovalFailure> RunWalk(
        string root, IReadOnlySet<(ulong Device, ulong Inode)> guarded, ulong rootDevice)
    {
        var walk = new Walk(guarded, rootDevice);
        walk.Run(root);
        return walk.Failures;
    }

    /// <summary>
    /// Refuses a root, by its text alone, that could be resolved through a symlink at it or is plainly too broad.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A trailing slash, ., .. or empty component would have the system resolve the root through whatever is there,
    /// a symlink at the root included, so the walk would enter and empty the link's target. Callers build their paths
    /// themselves, so one of those is a caller's bug and is refused rather than trimmed.
    /// </para>
    /// <para>
    /// Nothing is read, so a root refused here is refused before anything is looked at. The comparison with each home
    /// as written, normalized by its text and ignoring case, only refuses early and with a plain message: the
    /// homes' identities, checked once the root is found, are what decide.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">The root is refused.</exception>
    private static void RefuseByText(string root, IReadOnlyList<string> homes)
    {
        if (!Path.IsPathFullyQualified(root) || root.EndsWith('/') || Path.GetFullPath(root) != root)
        {
            throw new ArgumentException(
                $"{Out.Field(root)} isn't a normalized absolute path without a trailing slash", nameof(root));
        }
        RefuseTooNear(root, root);
        foreach (var home in homes)
        {
            var written = Path.GetFullPath(home).TrimEnd('/');
            if (string.Equals(written, root, StringComparison.OrdinalIgnoreCase)
                || written.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                throw HomeOrAncestor(root);
            }
        }
    }

    /// <summary>Refuses a root that isn't strictly inside <paramref name="within"/> by its text.</summary>
    /// <param name="root">The root, which <see cref="RefuseByText"/> has found normalized.</param>
    /// <param name="within">The directory the caller owns.</param>
    /// <remarks>
    /// The comparison is ordinal: a root spelled in another case from its base is refused, even where the file system
    /// folds case, which only ever refuses more.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="within"/> isn't a normalized absolute path without a trailing slash, or the root doesn't start
    /// with it and a slash.
    /// </exception>
    private static void RefuseOutsideByText(string root, string within)
    {
        if (!Path.IsPathFullyQualified(within) || within.EndsWith('/') || Path.GetFullPath(within) != within)
        {
            throw new ArgumentException(
                $"{Out.Field(within)} isn't a normalized absolute path without a trailing slash", nameof(within));
        }
        if (!root.StartsWith(within + "/", StringComparison.Ordinal))
            throw NotInside(root, within);
    }

    /// <summary>
    /// Refuses a root whose parent's real path isn't <paramref name="within"/>'s real path or inside it, as when a
    /// symlink in the root's parent leads out of the base.
    /// </summary>
    /// <param name="root">The root as given, for the message.</param>
    /// <param name="realParent">The real path of the root's parent (<see cref="PathChecks.ResolveExisting"/>).</param>
    /// <param name="within">The directory the caller owns, which may itself be reached through a symlink.</param>
    /// <exception cref="ArgumentException">The root's parent resolves outside <paramref name="within"/>.</exception>
    private static void RefuseOutsideByRealPath(string root, string realParent, string within)
    {
        var realWithin = PathChecks.ResolveExisting(within);
        if (realParent != realWithin && !realParent.StartsWith(realWithin + "/", StringComparison.Ordinal))
            throw NotInside(root, within);
    }

    private static ArgumentException NotInside(string root, string within) =>
        new($"pen never removes {Out.Field(root)}: it isn't inside {Out.Field(within)}", nameof(root));

    /// <summary>Refuses <paramref name="root"/> if <paramref name="candidate"/>, a form of it, is too near /.</summary>
    /// <param name="root">The root as given, for the message.</param>
    /// <param name="candidate">The root as given or by its parent's real path, with no trailing slash.</param>
    /// <exception cref="ArgumentException">It has fewer than three components.</exception>
    private static void RefuseTooNear(string root, string candidate)
    {
        if (candidate.Split('/', StringSplitOptions.RemoveEmptyEntries).Length < MinRootComponents)
            throw new ArgumentException($"pen never removes {Out.Field(root)}: it's too near /", nameof(root));
    }

    /// <summary>Refuses a root that is, by identity, one of the homes or one of their ancestors.</summary>
    /// <param name="root">The root as given, for the messages.</param>
    /// <param name="found">The root's own status, from lstat.</param>
    /// <param name="homes">The homes to guard, each absolute.</param>
    /// <param name="guarded">The identities of every guarded path that could be stat'ed, for the walk to check.</param>
    /// <returns>Why the check couldn't be done, or null once it has passed.</returns>
    /// <remarks>
    /// <para>
    /// Device and inode name one directory however it's spelled, so this covers what comparing paths can't: a home
    /// given with .. after a symlink, a name spelled in another Unicode form and a Linux bind mount. On macOS the
    /// data-volume paths <see cref="ListGuardedPaths"/> adds cover a firmlink too. The root's own identity is checked
    /// here; the walk checks every directory it enters against the same identities, which covers a home reached
    /// through a directory below the root, as when the home's ancestor is a bind mount's source.
    /// </para>
    /// <para>
    /// Each path <see cref="ListGuardedPaths"/> lists is stat'ed, following links as the system does when it's used.
    /// One that can't be stat'ed although something may be there leaves the check undone, and nothing is removed.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">The root is a home or one of their ancestors.</exception>
    private static TreeRemovalFailure? RefuseHomeOrAncestor(
        string root, FileStatus found, IReadOnlyList<string> homes,
        out IReadOnlySet<(ulong Device, ulong Inode)> guarded)
    {
        var identities = new HashSet<(ulong Device, ulong Inode)>();
        guarded = identities;
        foreach (var home in homes)
        {
            foreach (var path in ListGuardedPaths(home, PathChecks.ResolveExisting(home), OperatingSystem.IsMacOS()))
            {
                if (Native.Stat(path, follow: true) is { } status)
                {
                    if (status.Device == found.Device && status.Inode == found.Inode)
                        throw HomeOrAncestor(root);
                    identities.Add((status.Device, status.Inode));
                }
                else if (!Native.IsMissing(path))
                {
                    return new(root, new IOException(
                        $"pen can't look at {Out.Field(path)} to check that this isn't a home directory or holds it"));
                }
            }
        }
        return null;
    }

    /// <summary>Lists the paths whose identities stand for one home and its ancestors.</summary>
    /// <param name="home">The home as given, absolute.</param>
    /// <param name="realHome">
    /// Its real path, or for a home that doesn't exist, its deepest existing ancestor's real path with the rest as
    /// written (<see cref="PathChecks.ResolveExisting"/>), so its existing ancestors are still guarded.
    /// </param>
    /// <param name="macOS">Whether to add the same directories on macOS's data volume.</param>
    /// <returns>
    /// The home as given, then each directory from <paramref name="realHome"/> up to /; on macOS, unless
    /// <paramref name="realHome"/> is already on the data volume, then each from that path under
    /// /System/Volumes/Data up to /System/Volumes/Data.
    /// </returns>
    /// <remarks>
    /// realpath leaves a macOS firmlink as written, and the data volume's root, /System/Volumes/Data, is a directory
    /// of its own, on the same device as / (APFS gives a volume group one st_dev): its Users is /Users, but it is
    /// neither / nor an ancestor of /Users. Removing it would remove /Users through it, so it and the home's other
    /// ancestors there are guarded by their own paths. One that isn't a firmlink's target is missing or a directory
    /// that holds no home, and guarding it is harmless.
    /// </remarks>
    internal static IReadOnlyList<string> ListGuardedPaths(string home, string realHome, bool macOS)
    {
        List<string> guarded = [home];
        for (var dir = realHome; dir is not null; dir = Path.GetDirectoryName(dir))
            guarded.Add(dir);
        if (!macOS
            || string.Equals(realHome, MacDataVolume, StringComparison.OrdinalIgnoreCase)
            || realHome.StartsWith(MacDataVolume + "/", StringComparison.OrdinalIgnoreCase))
        {
            return guarded;
        }
        var onData = realHome == "/" ? MacDataVolume : MacDataVolume + realHome;
        for (var dir = onData; dir is not null && dir.StartsWith(MacDataVolume, StringComparison.Ordinal);
             dir = Path.GetDirectoryName(dir))
        {
            guarded.Add(dir);
        }
        return guarded;
    }

    /// <summary>
    /// Refuses a real directory root that's on another device from the directory holding it, which makes it where a
    /// file system is mounted: removing it would empty that file system.
    /// </summary>
    /// <param name="root">The root, which lstat found to be a real directory.</param>
    /// <param name="found">The root's own status, from lstat.</param>
    /// <returns>Why the check couldn't be done, or null once it has passed.</returns>
    /// <remarks>
    /// The parent is stat'ed through any link in its path, which is where the root's name is looked up. It doesn't
    /// catch an APFS volume in the same volume group as its parent, such as macOS's data volume, which shares the
    /// system volume's st_dev; <see cref="ListGuardedPaths"/> guards that one.
    /// </remarks>
    /// <exception cref="ArgumentException">The root is where a file system is mounted.</exception>
    internal static TreeRemovalFailure? RefuseMountPoint(string root, FileStatus found)
    {
        if (Native.Stat(Path.GetDirectoryName(root)!, follow: true) is not { } parent)
        {
            return new(root, new IOException(
                "pen can't look at the directory holding it to check that it isn't where a file system is mounted"));
        }
        if (parent.Device != found.Device)
        {
            throw new ArgumentException(
                $"pen never removes {Out.Field(root)}: it's where a file system is mounted", nameof(root));
        }
        return null;
    }

    private static ArgumentException HomeOrAncestor(string root) =>
        new($"pen never removes {Out.Field(root)}: it's the home directory or holds it", nameof(root));

    /// <summary>The homes a removal guards, and why the user database's is unknown if it is.</summary>
    /// <param name="Homes">The homes, each absolute.</param>
    /// <param name="LookupFailure">
    /// Why the user database's home couldn't be looked up, or null; with one, nothing is removed.
    /// </param>
    internal sealed record GuardedHomes(IReadOnlyList<string> Homes, string? LookupFailure);

    /// <summary>One removal, with the directories entered but not yet removed.</summary>
    private sealed class Walk(IReadOnlySet<(ulong Device, ulong Inode)> guarded, ulong rootDevice)
    {
        private readonly List<TreeRemovalFailure> _failures = [];
        private readonly Stack<PendingDirectory> _pending = new();

        /// <summary>Gets a snapshot of the failures so far.</summary>
        public IReadOnlyList<TreeRemovalFailure> Failures => [.. _failures];

        /// <summary>Removes the real directory <paramref name="root"/> and everything in it.</summary>
        public void Run(string root)
        {
            Enter(root);
            while (_pending.TryPeek(out var dir))
            {
                if (dir.TryTakeNext(out var entry))
                {
                    var path = Path.Join(dir.Path, entry.Name);
                    if (entry.IsRealDirectory)
                        Enter(path);
                    else
                        Unlink(path);
                    continue;
                }
                _pending.Pop();
                if (dir.HoldsFailure)
                    MarkParentFailed();
                else
                    RemoveEmpty(dir.Path);
            }
        }

        /// <summary>
        /// Checks the real directory <paramref name="path"/> by lstat, then gives it u+rwx and lists it, putting it on
        /// the stack. A guarded directory, one on another device from the root's, or one that can't be looked at is
        /// not entered and is reported.
        /// </summary>
        /// <remarks>
        /// The mode calls and the listing follow a symlink, but this path is the root, which lstat found to be a real
        /// directory, or one the listing typed as a real directory, and the precondition keeps it so. One that has
        /// gone is skipped: the only way is a name that isn't valid UTF-8, listed under its decoded name, and the
        /// directory holding it then reports itself not empty.
        /// </remarks>
        private void Enter(string path)
        {
            if (Native.Stat(path, follow: false) is not { } status)
            {
                if (!Native.IsMissing(path))
                    Fail(path, new IOException("it can't be looked at, so it isn't entered"));
                return;
            }
            if (guarded.Contains((status.Device, status.Inode)))
            {
                Fail(path, new IOException("it is or holds the home directory, so it isn't entered"));
                return;
            }
            if (status.Device != rootDevice)
            {
                Fail(path, new IOException("it is on another file system, so it isn't entered"));
                return;
            }
            try
            {
                var mode = File.GetUnixFileMode(path);
                if ((mode & UserAll) != UserAll)
                    File.SetUnixFileMode(path, mode | UserAll);
                _pending.Push(new(path, List(path)));
            }
            catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Fail(path, error);
            }
        }

        /// <summary>Unlinks what isn't a real directory, without opening it; a link's target is left alone.</summary>
        private void Unlink(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Fail(path, error);
            }
        }

        /// <summary>Removes an emptied directory with rmdir(2), which fails if anything is left in it.</summary>
        private void RemoveEmpty(string path)
        {
            try
            {
                Directory.Delete(path, recursive: false);
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Fail(path, error);
            }
        }

        /// <summary>Records a failure, which keeps the directory holding <paramref name="path"/> from going.</summary>
        private void Fail(string path, Exception error)
        {
            _failures.Add(new(path, error));
            MarkParentFailed();
        }

        /// <summary>Marks the directory on top of the stack, which holds what failed, as holding a failure.</summary>
        private void MarkParentFailed()
        {
            if (_pending.TryPeek(out var parent))
                parent.HoldsFailure = true;
        }

        /// <summary>Lists <paramref name="dir"/>'s entries, each typed by lstat of its path.</summary>
        /// <remarks>
        /// The type comes from <see cref="FileSystemEntry.Attributes"/>, which on Linux and macOS is based on lstat
        /// of the entry's path: a symlink is a reparse point. For a symlink the listing also stats its target,
        /// read-only, to set the directory flag when it points to a directory; nothing is opened or changed, and an
        /// entry with the flag that's also a reparse point is unlinked, never entered.
        /// <see cref="FileSystemEntry.IsDirectory"/> isn't used: it follows a symlink, and for a name that isn't
        /// valid UTF-8 it's the listed entry's type rather than that of the path the decoded name reaches.
        /// </remarks>
        private static List<ListedChild> List(string dir) =>
            new FileSystemEnumerable<ListedChild>(dir,
                (ref FileSystemEntry entry) => new ListedChild(
                    entry.FileName.ToString(),
                    (entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                        == FileAttributes.Directory),
                Options).ToList();
    }

    /// <summary>A directory that has been entered, with the entries still to remove.</summary>
    private sealed class PendingDirectory(string path, List<ListedChild> entries)
    {
        private int _next;

        /// <summary>Gets the directory's path.</summary>
        public string Path { get; } = path;

        /// <summary>Gets or sets whether something in it couldn't be removed, so it can't be either.</summary>
        public bool HoldsFailure { get; set; }

        /// <summary>Takes the next entry to remove.</summary>
        /// <returns>False once every entry has been taken.</returns>
        public bool TryTakeNext(out ListedChild entry)
        {
            if (_next == entries.Count)
            {
                entry = default;
                return false;
            }
            entry = entries[_next++];
            return true;
        }
    }

    /// <summary>One entry in a listed directory.</summary>
    /// <param name="Name">Its name, as .NET decodes it.</param>
    /// <param name="IsRealDirectory">Whether lstat of its path found a directory, not a symlink to one.</param>
    private readonly record struct ListedChild(string Name, bool IsRealDirectory);
}

/// <summary>Something <see cref="TreeRemover"/> couldn't remove.</summary>
/// <param name="Path">The entry's path, which holds agent-written names.</param>
/// <param name="Error">Why: describe it with <see cref="Out.Describe"/>.</param>
internal readonly record struct TreeRemovalFailure(string Path, Exception Error);

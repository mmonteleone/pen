using System.Collections.Concurrent;
using System.IO.Enumeration;
using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// The names in an export's directories, spelled as they are on disk, cached per directory ID and modification time.
/// </summary>
/// <remarks>
/// <para>
/// A listing serves a directory until its modification time changes. The server's own changes to a directory's
/// entries or times call <see cref="Invalidate"/> as well, since two changes can share a timestamp. Listing a
/// directory again after every change keeps lookups correct; a directory that gets many new entries is listed again
/// for each lookup between them.
/// </para>
/// <para>
/// A listing that an <see cref="Invalidate"/> of its directory overlaps is served but never kept: not every caller
/// holds the directory's stripe while it lists, so a change through the server, a time set back included, can land
/// while the listing reads, and its time alone can't tell. Each directory ID counts its invalidations in one of a
/// fixed set of generations, so two directories that share one only list again more often.
/// </para>
/// <para>
/// Where the file system's stats can't be trusted to show the host's changes
/// (<see cref="FileSystemTypes.TrustsStats"/>), a listing is kept only for a set time from when it began, whatever the
/// directory's time says: Docker Desktop's file sharing keeps a directory's time as a running container first read it
/// while the host adds entries. Callers that must see the host's latest names there list with <see cref="List"/>.
/// </para>
/// <para>
/// A file system stamps times in steps (a second on some, a clock tick on ext4 before Linux 6.13), so the host can
/// add an entry after a listing without changing the directory's time. As Git does with its index, a listing is kept
/// only when the directory's time is older than the moment the listing began, by more than the racy window, which
/// allows for the step and for a clock difference between the server and the file system; a later change then
/// stamps a newer time. A directory changed more recently than that is listed again each time.
/// </para>
/// <para>
/// At most the configured number of directories are cached; past it the cache starts over.
/// </para>
/// </remarks>
/// <param name="time">The clock a listing's start is read from.</param>
/// <param name="capacity">The most directories cached at once, at least 1.</param>
/// <param name="racyWindow">How far a directory's time must be behind its listing's start for the listing to be
/// kept.</param>
/// <param name="trustsTimes">Whether the directories' times show each change to their entries, so that a listing
/// can be kept under its directory's time.</param>
/// <param name="untrustedLifetime">How long a listing is kept where the times can't be trusted; zero keeps none.
/// </param>
internal sealed class DirectoryNames(
    TimeProvider time, int capacity, TimeSpan racyWindow, bool trustsTimes, TimeSpan untrustedLifetime)
{
    // The default options skip "hidden" entries, which on Unix is every name starting with a dot, and pass over a
    // directory that can't be read as if it were empty.
    private static readonly EnumerationOptions ListEverything = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
    };

    /// <summary>How many generations the directory IDs share: a power of two.</summary>
    private const int Generations = 256;

    private readonly ConcurrentDictionary<ulong, Snapshot> _snapshots = new();

    /// <summary>How many times <see cref="Invalidate"/> ran for the directory IDs that share each slot.</summary>
    private readonly long[] _generations = new long[Generations];

    /// <summary>Gets whether the directories' times show each change to their entries.</summary>
    public bool TrustsTimes => trustsTimes;

    /// <summary>Gets or sets what each listing's names, as read from a directory's path, pass through before they're
    /// sorted and kept; a seam for tests, which change the directory meanwhile or leave names out.</summary>
    internal Func<string, string[], string[]>? Listed { get; set; }

    /// <summary>Gets or sets what's called with a directory's ID once its listing has been found to have no
    /// invalidation overlap it, just before it's kept; a seam for tests, which invalidate the directory there.
    /// </summary>
    internal Action<ulong>? Keeping { get; set; }

    /// <summary>Gets a directory's names as of a modification time, listing it unless a kept listing has that time
    /// (and, where the times can't be trusted, is still within its lifetime).</summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="path">Its path, checked by the caller.</param>
    /// <param name="mtime">Its modification time, read before this call.</param>
    /// <param name="snapshot">The names, when the status is <see cref="FsStatus.Ok"/>; empty otherwise.</param>
    public FsStatus Get(ulong directoryId, string path, DateTime mtime, out Snapshot snapshot)
    {
        if (_snapshots.TryGetValue(directoryId, out var cached)
            && cached.MTime == mtime
            && (trustsTimes || time.GetElapsedTime(cached.ListedAt) < untrustedLifetime))
        {
            snapshot = cached;
            return FsStatus.Ok;
        }

        return List(directoryId, path, mtime, out snapshot);
    }

    /// <summary>Lists a directory's names, whatever listing is kept, and keeps the new one in its place where it may.
    /// </summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="path">Its path, checked by the caller.</param>
    /// <param name="mtime">Its modification time, read before this call.</param>
    /// <param name="snapshot">The names, when the status is <see cref="FsStatus.Ok"/>; empty otherwise.</param>
    public FsStatus List(ulong directoryId, string path, DateTime mtime, out Snapshot snapshot)
    {
        snapshot = Snapshot.Empty;
        ref var generation = ref GenerationOf(directoryId);
        var startGeneration = Volatile.Read(ref generation);
        var listedAt = time.GetUtcNow().UtcDateTime;
        var startedAt = time.GetTimestamp();
        string[] names;
        try
        {
            names = [.. new FileSystemEnumerable<string>(
                path, static (ref entry) => entry.FileName.ToString(), ListEverything)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ExportFileSystem.StatusOf(exception);
        }

        if (Listed is { } listed)
            names = listed(path, names);

        // Listed after the time was read, so the names are at least as new as the time they're kept under.
        Array.Sort(names, StringComparer.Ordinal);
        snapshot = new Snapshot(mtime, names, startedAt);
        if (trustsTimes ? listedAt - mtime <= racyWindow : untrustedLifetime <= TimeSpan.Zero)
        {
            // Racy (a change after the listing began may have kept this time), or untrusted times with no lifetime.
            // Serve it once, keep nothing.
            _snapshots.TryRemove(directoryId, out _);
            return FsStatus.Ok;
        }

        // An invalidation since the listing began may stand for a change it missed: serve it once, keep nothing.
        if (Volatile.Read(ref generation) != startGeneration)
            return FsStatus.Ok;
        Keeping?.Invoke(directoryId);
        if (_snapshots.Count >= capacity)
            _snapshots.Clear();
        _snapshots[directoryId] = snapshot;

        // An invalidation between the check and the store either sees the listing kept and drops it, or is seen here.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref generation) != startGeneration)
            _snapshots.TryRemove(KeyValuePair.Create(directoryId, snapshot));
        return FsStatus.Ok;
    }

    /// <summary>Drops a directory's snapshot after the server changed its entries or times, and keeps any listing of
    /// it under way from being kept.</summary>
    public void Invalidate(ulong directoryId)
    {
        // Counted first, so a listing that stores after the removal below sees the count.
        Interlocked.Increment(ref GenerationOf(directoryId));
        _snapshots.TryRemove(directoryId, out _);
    }

    /// <summary>Gets the generation a directory ID counts its invalidations in.</summary>
    private ref long GenerationOf(ulong directoryId) => ref _generations[(int)(directoryId & (Generations - 1))];

    /// <summary>A directory's names at one modification time.</summary>
    internal sealed class Snapshot
    {
        private readonly HashSet<string> _set;

        /// <summary>Creates a snapshot of names sorted in ordinal order.</summary>
        /// <param name="mtime">The directory's modification time the names are kept under.</param>
        /// <param name="sorted">The names.</param>
        /// <param name="listedAt">The <see cref="TimeProvider.GetTimestamp"/> the listing began at.</param>
        public Snapshot(DateTime mtime, string[] sorted, long listedAt)
        {
            MTime = mtime;
            Sorted = sorted;
            ListedAt = listedAt;
            _set = new HashSet<string>(sorted, StringComparer.Ordinal);
        }

        /// <summary>Gets a snapshot with no names.</summary>
        public static Snapshot Empty { get; } = new(default, [], 0);

        /// <summary>Gets the directory's modification time the names are kept under.</summary>
        public DateTime MTime { get; }

        /// <summary>Gets the <see cref="TimeProvider.GetTimestamp"/> the listing began at.</summary>
        public long ListedAt { get; }

        /// <summary>Gets the names in ordinal order.</summary>
        public IReadOnlyList<string> Sorted { get; }

        /// <summary>Whether the directory has an entry spelled exactly so.</summary>
        public bool Contains(string name) => _set.Contains(name);
    }
}

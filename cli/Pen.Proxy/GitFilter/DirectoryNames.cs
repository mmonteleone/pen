using System.Collections.Concurrent;
using System.IO.Enumeration;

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
internal sealed class DirectoryNames(TimeProvider time, int capacity, TimeSpan racyWindow)
{
    // The default options skip "hidden" entries, which on Unix is every name starting with a dot, and pass over a
    // directory that can't be read as if it were empty.
    private static readonly EnumerationOptions ListEverything = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
    };

    private readonly ConcurrentDictionary<ulong, Snapshot> _snapshots = new();

    /// <summary>Gets a directory's names as of a modification time, listing it unless a kept listing has that time.
    /// </summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="path">Its path, checked by the caller.</param>
    /// <param name="mtime">Its modification time, read before this call.</param>
    /// <param name="snapshot">The names, when the status is <see cref="FsStatus.Ok"/>; empty otherwise.</param>
    public FsStatus Get(ulong directoryId, string path, DateTime mtime, out Snapshot snapshot)
    {
        if (_snapshots.TryGetValue(directoryId, out var cached) && cached.MTime == mtime)
        {
            snapshot = cached;
            return FsStatus.Ok;
        }

        snapshot = Snapshot.Empty;
        var listedAt = time.GetUtcNow().UtcDateTime;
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

        // Listed after the time was read, so the names are at least as new as the time they're kept under.
        Array.Sort(names, StringComparer.Ordinal);
        snapshot = new Snapshot(mtime, names);
        if (listedAt - mtime <= racyWindow)
        {
            // Racy: a change after the listing began may have kept this time. Serve it once, keep nothing.
            _snapshots.TryRemove(directoryId, out _);
            return FsStatus.Ok;
        }

        if (_snapshots.Count >= capacity)
            _snapshots.Clear();
        _snapshots[directoryId] = snapshot;
        return FsStatus.Ok;
    }

    /// <summary>Drops a directory's snapshot after the server changed its entries or times.</summary>
    public void Invalidate(ulong directoryId) => _snapshots.TryRemove(directoryId, out _);

    /// <summary>A directory's names at one modification time.</summary>
    internal sealed class Snapshot
    {
        private readonly HashSet<string> _set;

        /// <summary>Creates a snapshot of names sorted in ordinal order.</summary>
        public Snapshot(DateTime mtime, string[] sorted)
        {
            MTime = mtime;
            Sorted = sorted;
            _set = new HashSet<string>(sorted, StringComparer.Ordinal);
        }

        /// <summary>Gets a snapshot with no names.</summary>
        public static Snapshot Empty { get; } = new(default, []);

        /// <summary>Gets the directory's modification time the names are kept under.</summary>
        public DateTime MTime { get; }

        /// <summary>Gets the names in ordinal order.</summary>
        public IReadOnlyList<string> Sorted { get; }

        /// <summary>Whether the directory has an entry spelled exactly so.</summary>
        public bool Contains(string name) => _set.Contains(name);
    }
}

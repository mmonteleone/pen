using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// The names in an export's directories, spelled as they are on disk, cached per directory ID and modification time.
/// </summary>
/// <remarks>
/// <para>
/// A snapshot serves a directory until its modification time changes. The server's own changes to a directory's
/// entries or times call <see cref="Invalidate"/> as well, since two changes can share a timestamp. Listing a
/// directory again after every change keeps lookups correct; a directory that gets many new entries is listed again
/// for each lookup between them.
/// </para>
/// <para>
/// At most <see cref="Capacity"/> directories are cached; past it the cache starts over.
/// </para>
/// </remarks>
internal sealed class DirectoryNames
{
    /// <summary>The most directories cached at once.</summary>
    public const int Capacity = 4096;

    // The default options skip "hidden" entries, which on Unix is every name starting with a dot, and pass over a
    // directory that can't be read as if it were empty.
    private static readonly EnumerationOptions ListEverything = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
    };

    private readonly ConcurrentDictionary<ulong, Snapshot> _snapshots = new();

    /// <summary>Gets a directory's names as of a modification time, listing it if the cached ones are older.</summary>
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
        if (_snapshots.Count >= Capacity)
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

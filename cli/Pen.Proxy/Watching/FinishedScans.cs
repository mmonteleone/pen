namespace Pen.Proxy.Watching;

/// <summary>When the latest scan at each path that finished in full started, so the watcher can skip a new entry's
/// notice that a scan has already answered: one at the entry's path or a directory it's in that started after the
/// notice was queued.</summary>
/// <remarks>
/// <para>A notice is queued once its event has been read, so its event came before it was queued, and a scan that
/// started strictly after that opened each directory on its way from the tree's root by path, and listed what was
/// under its start, after the event. So it scanned whatever was at the entry's path then, as handling the notice
/// would. What it couldn't see as it went (moved there or made there once it had gone by, or moved out of its way
/// before it reached it) changed after it started, in a watched directory or one it hadn't entered yet, so either it
/// listed that later or the change raised a notice of its own, queued after it started, which it doesn't answer. So
/// does whatever is at the entry's path later on but wasn't at its visit. Only a scan that started after a notice was
/// queued answers it, comparing strictly, so stamps that tie never skip.</para>
/// <para>A notice's path can be stale: the watch names an entry from where its directory's watch was last entered by a
/// scan, and the directory may have moved since. Skipping is still safe, as a notice is skipped only for what scanning
/// its path would do, and a stale path leads to whatever is at it now, never to the entry it was named for. The entry
/// itself is answered by the move that took its directory, or one it's in, where it is: that move came before the
/// entry's event, so its notice was queued before the entry's and is read first, and either is handled, scanning the
/// new place, or is skipped for a scan that started after it, which walked the new place. (A move into a directory
/// not yet watched raises none, but that directory's own scan is still to come, and lists the new place.) Each of
/// those enters the directory, so its watch names its entries by the new path from then on, and the entry was either
/// seen by that scan or is named by the new path when its own notice is read. A move of the directory again before
/// either got there raised a notice of its own, read in its turn.</para>
/// <para>Only a scan that started from a fresh walk counts, since a walk that holds directories opened before the
/// scan started could be in one that has moved since; and only one that finished without leaving anything unseen, so a
/// directory it couldn't open (for want of permission, or failing as on an I/O error), list or watch is looked at by
/// its retry before any notice is skipped for it, and a scan that dropped what it had yet to list in a directory it
/// could no longer reach isn't recorded. A scan cut short (cancelled, or out of descriptors) isn't recorded at all.
/// </para>
/// <para>A scan recorded at a path did all a new entry's notice for that path asks, breaking the git dir layout of its
/// directory too where its name is one Git looks for (<see cref="TreeScanner.Handle"/>); a scan recorded at a
/// directory above lists the entry's directory, which breaks that layout as well.</para>
/// <para>A record can answer only notices queued before it started, so one no older than the notice being read
/// answers none read after it, as the queue is read in order: those are dropped once there are many, and all of them
/// once the queue is empty. All of them are dropped too before what they hold would pass <see cref="MaxBytes"/>,
/// which only means notices are handled rather than skipped. Not thread-safe: the watcher's loop alone uses it.</para>
/// </remarks>
internal sealed class FinishedScans
{
    /// <summary>How many bytes the records may take, counting each one's path and <see cref="RecordBytes"/>.
    /// </summary>
    public const int MaxBytes = 1 << 20;

    /// <summary>About what a record takes beside its path's bytes.</summary>
    public const int RecordBytes = 64;

    /// <summary>How many records it holds before it first drops those that can answer nothing more.</summary>
    private const int InitialLimit = 256;

    private readonly Dictionary<byte[], long> _started = new(TreePaths.Comparer);
    private readonly Dictionary<byte[], long>.AlternateLookup<ReadOnlySpan<byte>> _byPath;
    private int _limit = InitialLimit;

    public FinishedScans() => _byPath = _started.GetAlternateLookup<ReadOnlySpan<byte>>();

    /// <summary>Gets how many records it holds.</summary>
    public int Count => _started.Count;

    /// <summary>Gets how many bytes the records take, as <see cref="MaxBytes"/> counts them.</summary>
    public long Bytes { get; private set; }

    /// <summary>Records that a scan at <paramref name="path"/>, which started at <paramref name="started"/>, finished
    /// in full (see the class's remarks for which count).</summary>
    /// <param name="path">Where it started, relative to the tree: empty for the whole tree.</param>
    /// <param name="started">When it started, as a timestamp of the watcher's clock, taken before its walk opened
    /// anything.</param>
    public void Add(ReadOnlySpan<byte> path, long started)
    {
        if (_byPath.TryGetValue(path, out var known))
        {
            if (known < started)
                _byPath[path] = started;
            return;
        }
        var bytes = RecordBytes + path.Length;
        if (Bytes + bytes > MaxBytes)
        {
            Clear();
            if (bytes > MaxBytes)
                return;
        }
        _byPath[path] = started;
        Bytes += bytes;
    }

    /// <summary>Tells whether a scan that finished in full and started strictly after <paramref name="queued"/> was
    /// at <paramref name="path"/> or a directory it's in, dropping what can answer nothing more once there are many.
    /// </summary>
    /// <param name="path">A new entry's path, relative to the tree.</param>
    /// <param name="queued">When its notice was queued.</param>
    public bool Answers(ReadOnlySpan<byte> path, long queued)
    {
        if (_started.Count == 0)
            return false;
        if (_started.Count > _limit)
        {
            ForgetUntil(queued);
            _limit = Math.Max(InitialLimit, _started.Count * 2);
        }
        // Whichever reads fewer bytes: each record's path, compared with this one; or the path's directories and
        // itself, each looked up by its hash, which reads half the path on average.
        var names = path.Count((byte)'/') + 1;
        var onPath = (long)names * (RecordBytes + (path.Length / 2));
        return Bytes <= onPath ? AnyAbove(path, queued) : AnyOnPath(path, queued);
    }

    /// <summary>Drops every record.</summary>
    public void Clear()
    {
        _started.Clear();
        Bytes = 0;
    }

    /// <summary>Drops the records of scans that started no later than <paramref name="queued"/>.</summary>
    private void ForgetUntil(long queued)
    {
        foreach (var (path, started) in _started)
        {
            if (started <= queued && _started.Remove(path))
                Bytes -= RecordBytes + path.Length;
        }
    }

    /// <summary>Looks at each record for one at <paramref name="path"/> or above that started after
    /// <paramref name="queued"/>.</summary>
    private bool AnyAbove(ReadOnlySpan<byte> path, long queued)
    {
        foreach (var (scanned, started) in _started)
        {
            if (started > queued && IsAtOrAbove(scanned, path))
                return true;
        }
        return false;
    }

    /// <summary>Looks up the tree, each directory on <paramref name="path"/> and the path itself for a record that
    /// started after <paramref name="queued"/>.</summary>
    private bool AnyOnPath(ReadOnlySpan<byte> path, long queued)
    {
        if (StartedAfter([], queued))
            return true;
        for (var end = path.IndexOf((byte)'/'); end >= 0; end = IndexOfSlash(path, end + 1))
        {
            if (StartedAfter(path[..end], queued))
                return true;
        }
        return StartedAfter(path, queued);

        static int IndexOfSlash(ReadOnlySpan<byte> path, int from) =>
            path[from..].IndexOf((byte)'/') is var at and >= 0 ? from + at : -1;
    }

    private bool StartedAfter(ReadOnlySpan<byte> path, long queued) =>
        _byPath.TryGetValue(path, out var started) && started > queued;

    /// <summary>Tells whether <paramref name="scanned"/> is <paramref name="path"/>, a directory it's in, or the tree.
    /// </summary>
    private static bool IsAtOrAbove(ReadOnlySpan<byte> scanned, ReadOnlySpan<byte> path) =>
        scanned.IsEmpty
        || (path.StartsWith(scanned) && (path.Length == scanned.Length || path[scanned.Length] == (byte)'/'));
}

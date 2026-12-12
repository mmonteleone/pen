using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;

namespace Pen.Proxy.Watching;

/// <summary>A watch of a tree through an inotify instance of its own, read by a thread of its own, with a canary in
/// the same instance: a directory of its own, outside the tree and out of the agent's reach, where each ping makes a
/// file whose event comes back as the echo.</summary>
/// <remarks>
/// <para>The reader only reads: it waits for the instance to be readable, reads what's there into a buffer of a fixed
/// size, and queues each event in <see cref="TreeNotices"/>, stamped with when it was read, sorting and naming nothing.
/// So the kernel's queue drains as fast as events come, and what waits, waits in <see cref="TreeNotices"/>, where the
/// heartbeat sees it; the canary's event waits in the same queue behind everything read before it, so its round trip
/// measures the whole way to the loop. It's a thread rather than a task because it blocks in <c>poll</c>, which .NET
/// can't await for a descriptor that isn't a socket, and it mustn't wait on the thread pool the loop's scans and the
/// heartbeat's timer use. An eventfd wakes it to stop.</para>
/// <para>The rest runs on the watcher's loop. The scanner hands it each directory as it enters it, open, and it adds a
/// watch through the descriptor (<see cref="Native.AddWatchThrough"/>), so the watch is on the directory the scanner
/// checked, whatever has its name by then. It remembers each watch descriptor's directory as the descriptor of the
/// directory it's in and its name there, so a directory moved within the tree is named right once it's watched
/// again, which the scan of it the move calls for does, whatever is under it; and a deep tree costs a name for each
/// directory, not a path. It names an event's entry from those when the loop reads it, and only when the event can
/// ask something of the scanner: a new directory, or a <c>.git</c> made, moved in or written to.</para>
/// <para>Watching a directory can fail past the user's limit on watches, which the agent, as the same user, can use
/// up: the watch is then not <see cref="Complete"/> until a full scan finds every directory watched. It can also be
/// refused for want of permission, once the directory's mode changed after the scanner opened it: the watch is then
/// not complete until the scanner, trying again, watches that directory, or a full scan finds every directory watched.
/// A directory moved out of the watched tree, as into a <c>.git</c>, keeps its watch until a full scan finds it gone,
/// and its events are named by where it was; the scanner reaches every path from the tree's root, so such a name leads
/// nowhere outside the tree.</para>
/// </remarks>
internal sealed class InotifyTreeWatch : ITreeWatch
{
    /// <summary>What a directory in the tree reports: what can make or reveal a <c>.git</c>, or a directory with one
    /// in it, or rewrite a <c>.git</c> file. Not what an entry unlinked from it does.</summary>
    private const InotifyMask TreeEvents =
        InotifyMask.Create | InotifyMask.MovedTo | InotifyMask.Modify | InotifyMask.ExcludeUnlinked;

    /// <summary>How much one read takes: many events, and at least one whatever its name.</summary>
    private const int ReadBufferBytes = 64 * 1024;

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TreeRules _rules;
    private readonly TreeNotices _notices;
    private readonly TimeProvider _time;
    private readonly int _source;
    private readonly string _canaryDirectory;
    private readonly int _canaryWatch;
    private readonly SafeFileHandle _inotify;
    private readonly SafeFileHandle _wake;
    private readonly Lock _gate = new();

    // The reader's.
    private readonly byte[] _buffer = new byte[ReadBufferBytes];
    private int _stopping;

    // The loop's: each directory watched, by its watch descriptor; the tree's root's; the full scans started; whether
    // one has finished; whether a directory couldn't be watched since the last started; the directories whose watch
    // was refused for want of permission since then, by device and inode, until each is watched; and a path named
    // last.
    private readonly Dictionary<int, WatchedDirectory> _directories = [];
    private readonly HashSet<FileId> _denied = [];
    private int _root;
    private int _scan;
    private bool _scanned;
    private bool _missed;
    private byte[] _path = new byte[256];

    // Whether every directory is watched, and whether those that aren't are only ones whose watch was refused for
    // want of permission, which the heartbeat reads.
    private volatile bool _complete;
    private volatile bool _refused;

    // The canary sent last, and whether the watch is disposed: Ping's and Dispose's.
    private long _lastPing;
    private bool _disposed;

    private InotifyTreeWatch(
        TreeRules rules,
        TreeNotices notices,
        TimeProvider time,
        string canaryDirectory,
        SafeFileHandle inotify,
        SafeFileHandle wake,
        int canaryWatch)
    {
        _rules = rules;
        _notices = notices;
        _time = time;
        _source = notices.NewSource();
        _canaryDirectory = canaryDirectory;
        _inotify = inotify;
        _wake = wake;
        _canaryWatch = canaryWatch;
    }

    public bool Complete => _complete;

    public bool Refused => _refused;

    /// <summary>Starts an inotify instance with the canary's directory, which it makes under
    /// <paramref name="canaryParent"/>, watched, and its reader. Nothing in the tree is watched until the scanner
    /// enters it.</summary>
    /// <param name="rules">The tree and what it keeps.</param>
    /// <param name="canaryParent">Where to make the canary's directory, outside the tree; made if it isn't there.
    /// </param>
    /// <param name="notices">Where to queue.</param>
    /// <param name="time">The clock each read is stamped with.</param>
    /// <returns>The watch.</returns>
    /// <exception cref="IOException">The instance couldn't be opened (as past the user's limit on instances), or the
    /// canary's directory couldn't be made or watched.</exception>
    /// <exception cref="UnauthorizedAccessException">The canary's directory couldn't be made.</exception>
    public static InotifyTreeWatch Start(TreeRules rules, string canaryParent, TreeNotices notices, TimeProvider time)
    {
        Span<byte> suffix = stackalloc byte[8];
        RandomNumberGenerator.Fill(suffix);
        var canaryDirectory = Path.Combine(canaryParent, "watcher-canary-" + Convert.ToHexStringLower(suffix));
        Directory.CreateDirectory(canaryDirectory, OwnerOnly);
        SafeFileHandle? inotify = null;
        SafeFileHandle? wake = null;
        try
        {
            inotify = Native.OpenInotify();
            wake = Native.OpenEventFd();
            var outcome = Native.AddWatch(inotify, canaryDirectory, InotifyMask.Create, out var canaryWatch);
            if (outcome is not AddWatchOutcome.Added)
                throw new IOException($"couldn't watch the canary's directory ({outcome})");
            var watch = new InotifyTreeWatch(rules, notices, time, canaryDirectory, inotify, wake, canaryWatch);
            new Thread(watch.Read) { IsBackground = true, Name = "watcher inotify reader" }.Start();
            return watch;
        }
        catch
        {
            inotify?.Dispose();
            wake?.Dispose();
            DeleteCanaryDirectory(canaryDirectory);
            throw;
        }
    }

    public void Ping(long sequence)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            File.Create(Path.Combine(_canaryDirectory, Name(sequence)), 1, FileOptions.None).Dispose();
            if (_lastPing > 0)
                File.Delete(Path.Combine(_canaryDirectory, Name(_lastPing)));
            _lastPing = sequence;
        }
    }

    public DirectoryWatch WatchDirectory(SafeFileHandle directory, int parent, ReadOnlySpan<byte> name, out int watch)
    {
        watch = 0;
        var root = name.IsEmpty;
        if (!root && parent == 0 && !TryFindParent(directory, out parent))
            return Missed();
        switch (Native.AddWatchThrough(_inotify, directory, parent: false, TreeEvents, out watch))
        {
            case AddWatchOutcome.Added:
                Remember(watch, parent, name);
                if (root)
                    _root = watch;
                if (_denied.Count > 0 && TryGetId(directory, out var id) && _denied.Remove(id))
                    UpdateComplete();
                return DirectoryWatch.Watched;
            case AddWatchOutcome.Denied:
                watch = 0;
                // Unwatched from now until the scanner's next try watches it, not complete meanwhile: what's made
                // in it is reported only by that try's scan.
                if (!TryGetId(directory, out var denied))
                    return Missed();
                _denied.Add(denied);
                UpdateComplete();
                return DirectoryWatch.Denied;
            case AddWatchOutcome.Gone:
                watch = 0;
                return DirectoryWatch.Denied;
            default:
                watch = 0;
                return Missed();
        }
    }

    public void FullScanStarting()
    {
        _scan++;
        _missed = false;
        // The scan enters each again, refused again if it still is.
        _denied.Clear();
    }

    public void FullScanFinished()
    {
        // What the scan didn't enter is no longer in the tree, or is under a .git: its watch only names events by
        // where it was.
        List<int>? gone = null;
        foreach (var (watch, directory) in _directories)
        {
            if (directory.Scan != _scan)
                (gone ??= []).Add(watch);
        }
        foreach (var watch in gone ?? [])
        {
            _directories.Remove(watch);
            Native.RemoveWatch(_inotify, watch);
        }
        _scanned = true;
        UpdateComplete();
    }

    public TreeNotice? Resolve(in TreeEvent change)
    {
        if (change.Source != _source)
            return null;
        var mask = change.Mask;
        if ((mask & InotifyMask.Ignored) != 0)
        {
            Forget(change.Watch);
            return null;
        }
        if (change.Watch == _canaryWatch)
        {
            if ((mask & InotifyMask.Create) != 0
                && long.TryParse(change.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
            {
                _notices.Echoed(sequence);
            }
            return null;
        }
        // Only a .git, a directory that may hold one, or a new entry that may lay its directory out as a git dir asks
        // anything; the rest needs no name.
        var contentChanged = (mask & InotifyMask.Modify) != 0;
        if (!TreePaths.IsDotGit(change.Name)
            && (contentChanged
                || ((mask & InotifyMask.IsDirectory) == 0 && !TreePaths.IsGitDirLayoutName(change.Name))))
        {
            return null;
        }
        return TryPathOf(change.Watch, change.Name, out var path)
            ? _rules.NoticeFor(path, contentChanged, change.Queued)
            : null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Volatile.Write(ref _stopping, 1);
        try
        {
            Native.Signal(_wake);
        }
        catch (ObjectDisposedException)
        {
            // Never: only this disposes it.
        }
        // Each is closed once a call the reader is in returns; the reader stops at its next.
        _inotify.Dispose();
        _wake.Dispose();
        DeleteCanaryDirectory(_canaryDirectory);
    }

    /// <summary>The reader (see the class's remarks).</summary>
    private void Read()
    {
        try
        {
            while (Volatile.Read(ref _stopping) == 0)
            {
                var (readable, woken) = Native.WaitReadable(_inotify, _wake);
                if (woken || Volatile.Read(ref _stopping) != 0)
                    return;
                if (!readable)
                    continue;
                var read = Native.ReadAvailable(_inotify, _buffer);
                if (read > 0)
                    _notices.Offer(_source, _buffer.AsSpan(0, read), _time.GetTimestamp());
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            if (Volatile.Read(ref _stopping) == 0)
                _notices.Failed(exception);
        }
    }

    /// <summary>Finds the watch descriptor of the directory <paramref name="directory"/> is in now, which must be one
    /// the scanner gave.</summary>
    private bool TryFindParent(SafeFileHandle directory, out int parent)
    {
        parent = 0;
        if (Native.AddWatchThrough(_inotify, directory, parent: true, TreeEvents, out var found)
            is not AddWatchOutcome.Added)
        {
            return false;
        }
        if (_directories.ContainsKey(found))
        {
            parent = found;
            return true;
        }
        // Not a directory of the tree's that's watched: watching it isn't wanted.
        if (found != _canaryWatch)
            Native.RemoveWatch(_inotify, found);
        return false;
    }

    /// <summary>Works out whether every directory is watched: a full scan has finished, and no directory entered since
    /// the last started is unwatched; and whether those that aren't are only ones whose watch was refused.</summary>
    private void UpdateComplete()
    {
        _refused = _scanned && !_missed && _denied.Count > 0;
        _complete = _scanned && !_missed && _denied.Count == 0;
    }

    /// <summary>Gets the device and inode of the open directory <paramref name="directory"/>.</summary>
    /// <returns>False when it can't be stat'ed.</returns>
    private static bool TryGetId(SafeFileHandle directory, out FileId id)
    {
        try
        {
            id = Native.FileIdOf(directory);
            return true;
        }
        catch (IOException)
        {
            id = default;
            return false;
        }
    }

    /// <summary>Notes that a directory couldn't be watched.</summary>
    private DirectoryWatch Missed()
    {
        _missed = true;
        UpdateComplete();
        return DirectoryWatch.Unwatched;
    }

    /// <summary>Remembers that <paramref name="watch"/> is the directory <paramref name="name"/> in
    /// <paramref name="parent"/>'s, entered in the latest full scan.</summary>
    private void Remember(int watch, int parent, ReadOnlySpan<byte> name)
    {
        ref var known = ref CollectionsMarshal.GetValueRefOrAddDefault(_directories, watch, out var exists);
        known = exists && known.Parent == parent && known.Name.AsSpan().SequenceEqual(name)
            ? known with { Scan = _scan }
            : new WatchedDirectory(parent, name.ToArray(), _scan);
    }

    /// <summary>Forgets a watch the kernel removed: its directory is gone, or unmounted. The tree's root or the
    /// canary's directory gone is a failure, for the watcher to watch again.</summary>
    private void Forget(int watch)
    {
        _directories.Remove(watch);
        if (watch == _root)
            _notices.Failed(new IOException("the tree's root is no longer watched"));
        else if (watch == _canaryWatch)
            _notices.Failed(new IOException("the canary's directory is no longer watched"));
    }

    /// <summary>Names the entry <paramref name="name"/> in the directory <paramref name="watch"/>, relative to the
    /// tree.</summary>
    /// <param name="watch">The directory's watch descriptor.</param>
    /// <param name="name">The entry's name.</param>
    /// <param name="path">The path, until the next call.</param>
    /// <returns>False when the directory, or one it's in, isn't one the watch knows, or its names don't reach the
    /// root.</returns>
    private bool TryPathOf(int watch, ReadOnlySpan<byte> name, out ReadOnlySpan<byte> path)
    {
        path = default;
        var length = name.Length;
        var steps = 0;
        for (var at = watch; at != _root;)
        {
            if (!_directories.TryGetValue(at, out var directory) || ++steps > _directories.Count)
                return false;
            length += directory.Name.Length + 1;
            at = directory.Parent;
        }
        if (_path.Length < length)
            _path = new byte[Math.Max(length, _path.Length * 2)];
        var end = length;
        name.CopyTo(_path.AsSpan(end - name.Length));
        end -= name.Length;
        for (var at = watch; at != _root;)
        {
            var directory = _directories[at];
            _path[--end] = (byte)'/';
            directory.Name.CopyTo(_path.AsSpan(end - directory.Name.Length));
            end -= directory.Name.Length;
            at = directory.Parent;
        }
        path = _path.AsSpan(0, length);
        return true;
    }

    private static string Name(long sequence) => sequence.ToString(CultureInfo.InvariantCulture);

    private static void DeleteCanaryDirectory(string canaryDirectory)
    {
        try
        {
            Directory.Delete(canaryDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Left behind: a directory of its own, with a file at most.
        }
    }

    /// <summary>A directory watched.</summary>
    /// <param name="Parent">The watch descriptor of the directory it's in; zero for the tree's root.</param>
    /// <param name="Name">Its name there; empty for the tree's root.</param>
    /// <param name="Scan">The full scan it was last entered in.</param>
    private readonly record struct WatchedDirectory(int Parent, byte[] Name, int Scan);
}

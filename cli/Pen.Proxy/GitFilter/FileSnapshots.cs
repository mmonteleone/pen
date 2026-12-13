using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Proxy.Platform;
using Pen.Shared.Control;
using Pen.Shared.Git;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// Serves an export's files that Git replaces by renaming a new one over them (<see cref="Policy.TryGetSnapshotPath"/>)
/// from versions read whole, each with its own ID and its bytes held while anything can still read it.
/// </summary>
/// <remarks>
/// <para>
/// Served by path, such a file changes under its readers when it's replaced: an open index changes size under the
/// kernel's cached pages, and a VM's file sharing can for a moment show the replaced file missing, empty, cut short,
/// or changing under an open descriptor. So a lookup reads the file whole (<see cref="Look"/>), checks that the read
/// looks whole (<see cref="IsWhole"/>), and while it doesn't, or the name of a file it has served is missing, reads
/// again after a delay, up to <see cref="GitFilterOptions.SnapshotPatience"/>. Where stats aren't trusted (below), a
/// new version of a file without a checksum (all but an index that has one) is taken only once two reads in a row
/// find the same bytes, as a VM's file sharing can show a copy cut short at a line's end. When the patience runs out
/// the lookup goes on with what it found and publishes <see cref="SnapshotIncomplete"/>. Each distinct content gets
/// its own ID: a read that differs from the version the path's ID answers for, or taken when no version answers for
/// it, gives the path a new ID (<see cref="NodeIds.TryNewVersion"/>), and the earlier version is superseded; a read
/// that finds the current version's bytes again is that version, with no check or wait. A version never takes an ID
/// the path had, which may have been handed out (by a lookup the host answered, a listing or a change's reply) with
/// no version behind it and be read from the host. Attributes and reads of a version's ID answer from its bytes, so
/// each reader sees one version.
/// </para>
/// <para>
/// A superseded version is held while the kernel may still use its ID (each lookup that returns the ID counts one
/// reference, as does each other reply that hands it out (<see cref="CountReference"/>), and <see cref="Forget"/>
/// takes back those FUSE FORGET gives up) or a handle has it open (from
/// <see cref="Open"/> to <see cref="Release"/>). Then its bytes go and its ID is forgotten
/// (<see cref="NodeIds.ForgetVersion"/>). At most <see cref="GitFilterOptions.MaxSupersededVersions"/> superseded
/// versions are held per path: past it, the path's oldest go, those no handle has open first.
/// </para>
/// <para>
/// All versions' room, and the bytes of the reads under way, every export's together, stay within
/// <see cref="GitFilterOptions.MaxSnapshotBytes"/> (<see cref="SnapshotBudget"/>). A version's room is its bytes, its
/// path, and <see cref="VersionOverhead"/> for its bookkeeping, so many small versions are bounded too. A read is
/// limited by its kind (an index or packed-refs to <see cref="GitFilterOptions.MaxIndexSize"/>, anything else to
/// <see cref="GitDirFiles.MaxLength"/>) and takes room for the file's size before its bytes are allocated.
/// Room is made by letting versions no handle has open go: this export's superseded ones, oldest first, then the other
/// exports' (<see cref="SnapshotBudget.MakeRoom"/>), then this export's current ones, which are only a cache, those no
/// lookup returned first. If nothing that may go here makes room, nothing here goes, the file isn't read, and it's
/// served from its path, as one is that another export's reads take the room from meanwhile. A file over its limit is
/// served from its path too. A path whose current version
/// went for room is remembered (up to <see cref="MaxEvictedPaths"/> of them), so a lookup that then finds it missing
/// still reads it again within the patience, as it would with the version held.
/// </para>
/// <para>
/// A change through the server to a snapshot file (a write, a new size, mode or times, creating or removing it, or a
/// rename of it or onto it) first retires its current version (<see cref="Retire"/>): the ID no longer answers from
/// it, and its bytes stay only for the handles that have it open, and what the path's lookups remembered of it goes. A
/// checked rename onto an index puts the bytes it
/// checked in place as the new version (<see cref="Placed"/>).
/// </para>
/// <para>
/// On a Linux disk or memory file system (<see cref="FileSystemKind.Local"/>), or an overlay of them, a lookup doesn't
/// read the file again when its stat shows the device and inode, size, modification, change and birth times of the
/// read that made the current version, once that read began <see cref="GitFilterOptions.RacyListingWindow"/> after the
/// change time: a file replaced within one tick of the file system's clock can get the replaced one's inode, size and
/// times. On a VM's file sharing, or a file system that isn't known, every lookup reads and checks.
/// </para>
/// <para>
/// Callers hold the export's gate and the path's stripe for <see cref="Look"/>, <see cref="Retire"/> and
/// <see cref="Placed"/>, so those never overlap for one path, and a path's current version changes only through them.
/// This takes neither, and holds its own lock across no I/O. It keeps a caller waiting on no lock but its own, and,
/// while it makes room, other exports' snapshots' locks, one at a time with its own let go. Its lock is taken before
/// <see cref="NodeIds"/>' lock and the budget's, never after.
/// </para>
/// <para>
/// An <see cref="OutOfMemoryException"/> at the heap's limit can cut a mutation under the lock short and leave the
/// room counted here and in the budget off from what's held. Room counted that nothing holds only makes later reads
/// find no room, so their paths are served from the host; bytes held that aren't counted are bounded by the heap's
/// limit. A cut can also leave a path's current version without an entry by ID, which then answers for nothing. It
/// never makes anything unchecked servable: a version is made only from bytes that passed their checks, and answers
/// only for the IDs it was given.
/// </para>
/// </remarks>
internal sealed class FileSnapshots
{
    /// <summary>How long a lookup waits before reading a file again.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(5);

    /// <summary>The room each version takes beyond its bytes and its path, for its bookkeeping.</summary>
    internal const int VersionOverhead = 256;

    /// <summary>The most paths remembered as having had their current version go for room; past it, the oldest go.
    /// </summary>
    internal const int MaxEvictedPaths = 1024;

    /// <summary>The most paths whose last read waits for a second to find the same bytes; past it, all are dropped,
    /// and each lookup under way reads once more.</summary>
    internal const int MaxUnsettled = 1024;

    /// <summary>The size of an index's header: its signature, version and entry count.</summary>
    private const int IndexHeaderSize = 12;

    private readonly string _root;
    private readonly NodeIds _ids;
    private readonly IGitDirFiles _files;
    private readonly TimeProvider _time;
    private readonly EventPublisher _events;
    private readonly TimeSpan _patience;
    private readonly TimeSpan _racyWindow;
    private readonly int _maxIndexSize;
    private readonly int _maxSuperseded;
    private readonly SnapshotBudget _budget;

    /// <summary>Its place in the budget's order of use.</summary>
    private readonly LinkedListNode<FileSnapshots> _place;
    private readonly bool _trustsStats;

    private readonly Lock _lock = new();

    /// <summary>Each path's current version.</summary>
    private readonly Dictionary<string, Version> _current = new(StringComparer.Ordinal);

    /// <summary>The version each ID answers for: every current version, and the superseded ones held.</summary>
    private readonly Dictionary<ulong, Version> _byId = [];

    /// <summary>The kernel's references to the IDs lookups returned, by ID; none listed is none.</summary>
    private readonly Dictionary<ulong, ulong> _lookups = [];

    /// <summary>The version each open handle reads.</summary>
    private readonly Dictionary<ulong, Version> _handles = [];

    /// <summary>The versions held that aren't current, oldest first.</summary>
    private readonly LinkedList<Version> _retired = [];

    /// <summary>How many of <see cref="_retired"/> each path has.</summary>
    private readonly Dictionary<string, int> _retiredPerPath = new(StringComparer.Ordinal);

    /// <summary>
    /// The SHA-256 of the last read of each path that looked whole but waits for a second read to find the same bytes;
    /// each lookup's read takes its path's out, as does a change through the server, and past
    /// <see cref="MaxUnsettled"/> all go.
    /// </summary>
    private readonly Dictionary<string, byte[]> _unsettled = new(StringComparer.Ordinal);

    /// <summary>The paths whose current version went for room, oldest first, so a missing read is still waited out.
    /// </summary>
    private readonly LinkedList<string> _evictedOrder = [];

    /// <summary>Each of <see cref="_evictedOrder"/>, by path.</summary>
    private readonly Dictionary<string, LinkedListNode<string>> _evicted = new(StringComparer.Ordinal);

    /// <summary>The room the versions held take (<see cref="RoomFor"/>), all of it taken in the budget too.</summary>
    private long _heldBytes;

    /// <summary>The bytes the reads under way took room for, all of it taken in the budget too.</summary>
    private long _reservedBytes;
    private ulong _lastHandle;

    /// <summary>Creates the snapshots for an export, holding none.</summary>
    /// <param name="root">The export root, absolute.</param>
    /// <param name="ids">The export's IDs.</param>
    /// <param name="files">What reads and stats the files.</param>
    /// <param name="options">The patience, the limits, and the window after a change in which a stat isn't trusted.
    /// </param>
    /// <param name="time">The clock for the patience, the delays between reads and the stat window.</param>
    /// <param name="events">Where <see cref="SnapshotIncomplete"/> goes.</param>
    /// <param name="budget">The room every export's snapshots share, which these join for the process's life.</param>
    public FileSnapshots(
        string root,
        NodeIds ids,
        IGitDirFiles files,
        GitFilterOptions options,
        TimeProvider time,
        EventPublisher events,
        SnapshotBudget budget)
    {
        _root = root;
        _ids = ids;
        _files = files;
        _time = time;
        _events = events;
        _patience = options.SnapshotPatience;
        _racyWindow = options.RacyListingWindow;
        _maxIndexSize = options.MaxIndexSize;
        _maxSuperseded = options.MaxSupersededVersions;
        _budget = budget;
        _trustsStats = files.KindOf(root) is FileSystemKind.Local or FileSystemKind.Overlay;
        _place = budget.Join(this);
    }

    /// <summary>Gets how many versions are held, current and superseded.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _current.Count + _retired.Count;
        }
    }

    /// <summary>Gets the room all the versions held take (<see cref="RoomFor"/>).</summary>
    public long HeldBytes
    {
        get
        {
            lock (_lock)
                return _heldBytes;
        }
    }

    /// <summary>Gets the room a version of a path takes: its bytes, its path, and <see cref="VersionOverhead"/>.
    /// </summary>
    internal static long RoomFor(string path, long size) => size + VersionOverhead + (long)path.Length * sizeof(char);

    /// <summary>Gets when a lookup starts, for the <c>started</c> of each of its <see cref="Look"/> calls.</summary>
    public long StartLookup() => _time.GetTimestamp();

    /// <summary>Waits before a lookup reads again, after <see cref="Look"/> asks it to.</summary>
    public Task WaitAsync() => Task.Delay(RetryDelay, _time);

    /// <summary>Looks a snapshot file up: its current version, reading it if it may have changed.</summary>
    /// <param name="path">The file's path, absolute; the caller has resolved the directory it's in.</param>
    /// <param name="snapshot">What it is (<see cref="Policy.TryGetSnapshotPath"/>).</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="started">When the lookup started (<see cref="StartLookup"/>).</param>
    /// <returns>
    /// The version's attributes, its ID included, counted as one reference the kernel holds; or that the caller should
    /// wait (<see cref="WaitAsync"/>) and look again with the same start; or that the path is served from the host,
    /// with no version answering for its ID.
    /// </returns>
    public SnapshotLook Look(string path, SnapshotPath snapshot, FsCaller caller, long started)
    {
        _budget.Touch(_place);
        Version? current;
        lock (_lock)
            current = _current.GetValueOrDefault(path);

        if (current is not null && IsUnchanged(current, path))
            return ServedIfPathsId(current, path, caller) ?? Install(path, current.Read, caller);

        byte[]? earlier;
        lock (_lock)
            _unsettled.Remove(path, out earlier);

        // Room for the read's bytes is taken once its size is known, before they're allocated, and given back here
        // unless a version holds them.
        long reserved = 0;
        try
        {
            var readAt = _time.GetUtcNow();
            var read = _files.Read(path, MaxReadLengthOf(snapshot.Kind), size =>
            {
                if (!TryReserve(size))
                    return false;
                reserved = size;
                return true;
            });
            var waited = _time.GetElapsedTime(started);
            var isPatient = waited < _patience;
            if (read.IsRead)
            {
                var fresh = new ReadVersion(read.Bytes, read.Stat, readAt);
                if (current is not null && read.Bytes.AsSpan().SequenceEqual(current.Read.Bytes))
                    return ServedIfPathsId(current, path, caller, fresh) ?? Install(path, fresh, caller, ref reserved);

                byte[]? hash = null;
                var isWhole = IsWhole(snapshot.Kind, read.Bytes, current?.Read.Bytes, FormatOf(snapshot));
                if (!isWhole || !IsSettled(snapshot.Kind, read.Bytes, earlier, out hash))
                {
                    if (isPatient)
                    {
                        if (hash is not null)
                        {
                            lock (_lock)
                            {
                                if (_unsettled.Count >= MaxUnsettled)
                                    _unsettled.Clear();
                                _unsettled[path] = hash;
                            }
                        }
                        return SnapshotLook.Wait;
                    }
                    Publish(path, waited);
                }
                return Install(path, fresh, caller, ref reserved);
            }

            if (read.Status is GitDirFileStatus.TooLarge or GitDirFileStatus.NotAdmitted)
            {
                SupersedeForHost(path);
                return SnapshotLook.FromHost;
            }

            var isTransient = read.Status == GitDirFileStatus.Changed
                || (read.Status == GitDirFileStatus.Missing && (current is not null || WasEvicted(path)));
            if (isTransient && isPatient)
                return SnapshotLook.Wait;
            if (read.Status == GitDirFileStatus.Changed)
                Publish(path, waited);
            Retire(path);
            return SnapshotLook.FromHost;
        }
        finally
        {
            if (reserved > 0)
            {
                lock (_lock)
                    UnreserveLocked(reserved);
            }
        }
    }

    /// <summary>Gets the attributes of the version an ID answers for, if any.</summary>
    /// <param name="id">The ID.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="attributes">The version's attributes, when the result is true.</param>
    public bool TryGetAttributes(ulong id, FsCaller caller, out FsAttributes attributes)
    {
        lock (_lock)
        {
            if (_byId.TryGetValue(id, out var version))
            {
                attributes = version.AttributesFor(caller);
                return true;
            }
        }

        attributes = default;
        return false;
    }

    /// <summary>Gets the attributes of the version a handle has open, or of the one an ID answers for.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="handle">The handle <see cref="Open"/> gave, or 0 for the version the ID answers for.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="result">The attributes, when the result is true.</param>
    /// <returns>
    /// False if the handle is 0 and no version answers for the ID, so the attributes come from the host. A handle
    /// whose version went, or that isn't on the ID, answers <see cref="FsStatus.Stale"/>, as
    /// <see cref="TryRead"/> does.
    /// </returns>
    public bool TryGetAttributes(ulong id, ulong handle, FsCaller caller, out FsResult<FsAttributes> result)
    {
        if (handle == 0)
        {
            var found = TryGetAttributes(id, caller, out var attributes);
            result = new(FsStatus.Ok, attributes);
            return found;
        }

        lock (_lock)
        {
            result = _handles.TryGetValue(handle, out var version) && version.IsHeld && version.Id == id
                ? new(FsStatus.Ok, version.AttributesFor(caller))
                : new(FsStatus.Stale, default);
            return true;
        }
    }

    /// <summary>Tells whether a version answers for an ID.</summary>
    public bool AnswersFor(ulong id)
    {
        lock (_lock)
            return _byId.ContainsKey(id);
    }

    /// <summary>Counts one reference the kernel holds to an ID that a reply other than a lookup's handed out.
    /// </summary>
    /// <param name="id">The ID; <see cref="Forget"/> gives the reference back.</param>
    public void CountReference(ulong id)
    {
        lock (_lock)
            CountLookupLocked(id);
    }

    /// <summary>Opens a handle on the version an ID answers for, which keeps it until <see cref="Release"/>.</summary>
    /// <param name="id">The ID.</param>
    /// <returns>The handle, or 0 if no version answers for the ID.</returns>
    public ulong Open(ulong id)
    {
        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out var version))
                return 0;
            version.Opens++;
            var handle = ++_lastHandle;
            _handles[handle] = version;
            return handle;
        }
    }

    /// <summary>Closes a handle <see cref="Open"/> gave; a version nothing else holds goes.</summary>
    /// <param name="handle">The handle; 0, or one already released, changes nothing.</param>
    public void Release(ulong handle)
    {
        lock (_lock)
        {
            if (!_handles.Remove(handle, out var version))
                return;
            version.Opens--;
            if (!version.IsHeld || version.IsCurrent || IsReferencedLocked(version))
                return;
            FreeLocked(version);
        }
    }

    /// <summary>Takes back references the kernel gave up to an ID (FUSE FORGET), or that a reply didn't deliver.
    /// </summary>
    /// <param name="id">The ID.</param>
    /// <param name="count">How many of the references <see cref="Look"/> counted to give up.</param>
    /// <remarks>
    /// Once none are left, a superseded version no handle has open goes, and a superseded ID no version answers for is
    /// forgotten. An ID no lookup returned changes nothing.
    /// </remarks>
    public void Forget(ulong id, ulong count)
    {
        lock (_lock)
        {
            if (!_lookups.TryGetValue(id, out var references))
                return;
            if (references > count)
            {
                _lookups[id] = references - count;
                return;
            }

            _lookups.Remove(id);
            if (!_byId.TryGetValue(id, out var version))
                _ids.ForgetVersion(id);
            else if (!version.IsCurrent && version.Opens == 0)
                FreeLocked(version);
        }
    }

    /// <summary>Reads part of a version: the one a handle has open, or the one an ID answers for.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="handle">The handle <see cref="Open"/> gave, or 0 to read what the ID answers for.</param>
    /// <param name="offset">Where to start reading, not negative.</param>
    /// <param name="buffer">Where the bytes go.</param>
    /// <param name="result">How the read ended, when the result is true.</param>
    /// <returns>
    /// False if the handle is 0 and no version answers for the ID, so the file is read from the host. A handle whose
    /// version went to keep within the limits reads as <see cref="FsStatus.Stale"/>.
    /// </returns>
    public bool TryRead(ulong id, ulong handle, long offset, Span<byte> buffer, out ReadResult result)
    {
        byte[] bytes;
        lock (_lock)
        {
            Version? version;
            if (handle == 0)
            {
                if (!_byId.TryGetValue(id, out version))
                {
                    result = default;
                    return false;
                }
            }
            else if (!_handles.TryGetValue(handle, out version) || !version.IsHeld || version.Id != id)
            {
                result = new ReadResult(FsStatus.Stale, 0, false);
                return true;
            }

            bytes = version.Read.Bytes;
        }

        // A version's bytes never change, so they're copied without the lock.
        var start = (int)Math.Min(offset, bytes.Length);
        var count = Math.Min(buffer.Length, bytes.Length - start);
        bytes.AsSpan(start, count).CopyTo(buffer);
        result = new ReadResult(FsStatus.Ok, count, start + count >= bytes.Length);
        return true;
    }

    /// <summary>
    /// Retires a path's current version before a change through the server: its ID no longer answers from it, and it's
    /// kept only for the handles that have it open.
    /// </summary>
    /// <param name="path">The path, absolute.</param>
    public void Retire(string path)
    {
        lock (_lock)
        {
            _unsettled.Remove(path);
            ForgetEvictedLocked(path);
            if (_current.TryGetValue(path, out var current))
                RetireLocked(current);
        }
    }

    /// <summary>Takes the version a checked rename put in place, as its path's current version.</summary>
    /// <param name="path">The file's path, absolute.</param>
    /// <param name="id">The ID <see cref="NodeIds.TryNewVersion"/> gave the path for it.</param>
    /// <param name="replacedId">The ID of the file it replaced, now superseded, or null if there was none.</param>
    /// <param name="bytes">The bytes checked, which are what the file holds and no one else's now.</param>
    /// <param name="moved">The attributes of the file moved there, for its mode and times.</param>
    /// <remarks>
    /// The replaced version is superseded, and held while the kernel or a handle may still read it; a replaced ID no
    /// version answers for, and no lookup returned, is forgotten now. The new version is served from its path if it
    /// doesn't fit within the limits.
    /// </remarks>
    public void Placed(string path, ulong id, ulong? replacedId, byte[] bytes, FsAttributes moved)
    {
        var room = RoomFor(path, bytes.Length);
        lock (_lock)
        {
            if (_current.TryGetValue(path, out var current))
            {
                if (current.Id == replacedId)
                    SupersedeLocked(current);
                else
                    RetireLocked(current);
            }
            if (replacedId is { } replaced && !_byId.ContainsKey(replaced) && !_lookups.ContainsKey(replaced))
                _ids.ForgetVersion(replaced);
            if (TryAddPlacedLocked(letCurrentGo: false))
                return;
        }

        // The path's stripe, which the caller holds, keeps the path without a current version while the lock is let
        // go.
        _budget.MakeRoom(this, room);
        lock (_lock)
            TryAddPlacedLocked(letCurrentGo: true);

        bool TryAddPlacedLocked(bool letCurrentGo) =>
            TryAddCurrentLocked(new Version(path, id, new ReadVersion(bytes, null, _time.GetUtcNow()))
            {
                Mode = moved.Mode,
                MTime = moved.MTime,
                ATime = moved.ATime,
            }, letCurrentGo);
    }

    /// <summary>Tells whether a read of a snapshot file looks like a whole version of it.</summary>
    /// <param name="kind">What the file is.</param>
    /// <param name="bytes">What was read.</param>
    /// <param name="previous">The bytes of the version it would replace, or null if there's none.</param>
    /// <param name="format">The repo's object format, or null if it can't be told, when an index's checksum of either
    /// format will do.</param>
    /// <remarks>
    /// An index has its signature and ends in the checksum of the rest, or in zeros where Git was told to skip the
    /// checksum (index.skipHash) and the rest parses whole. A ref, packed-refs and HEAD end in a newline, and a config
    /// does when the version it would replace did. No file is whole empty when the version it would replace wasn't,
    /// and an index never is.
    /// </remarks>
    internal static bool IsWhole(SnapshotKind kind, ReadOnlySpan<byte> bytes, byte[]? previous, ObjectFormat? format)
    {
        if (bytes.IsEmpty)
            return kind != SnapshotKind.Index && previous is null or [];
        return kind switch
        {
            SnapshotKind.Index when format is null =>
                IsWholeIndex(bytes, ObjectFormat.Sha1) || IsWholeIndex(bytes, ObjectFormat.Sha256),
            SnapshotKind.Index => IsWholeIndex(bytes, format),
            SnapshotKind.Ref or SnapshotKind.PackedRefs => bytes[^1] == (byte)'\n',
            SnapshotKind.Config => previous is not [.., (byte)'\n'] || bytes[^1] == (byte)'\n',
            _ => true,
        };
    }

    /// <summary>
    /// Tells whether a read that looks whole can be taken as a new version now: where stats are trusted, or the file
    /// has a checksum, or the read before it found the same bytes.
    /// </summary>
    /// <param name="kind">What the file is.</param>
    /// <param name="bytes">What was read, which looks whole.</param>
    /// <param name="earlier">The SHA-256 of the read of the path before, if it looked whole and wasn't taken.</param>
    /// <param name="hash">The SHA-256 of <paramref name="bytes"/>, for the next read to compare, when the result is
    /// false.</param>
    private bool IsSettled(SnapshotKind kind, byte[] bytes, byte[]? earlier, [NotNullWhen(false)] out byte[]? hash)
    {
        hash = null;
        if (_trustsStats || HasChecksum(kind, bytes))
            return true;
        hash = SHA256.HashData(bytes);
        return earlier is not null && hash.AsSpan().SequenceEqual(earlier);
    }

    /// <summary>Tells whether a whole read of a file ends in a checksum of the rest: an index's, unless Git was told
    /// to skip it, leaving zeros.</summary>
    private static bool HasChecksum(SnapshotKind kind, ReadOnlySpan<byte> bytes) =>
        kind == SnapshotKind.Index && bytes[^SHA1.HashSizeInBytes..].ContainsAnyExcept((byte)0);

    /// <summary>Gets the most bytes a file of a kind is read with; a larger one is served from its path.</summary>
    private int MaxReadLengthOf(SnapshotKind kind) =>
        kind is SnapshotKind.Index or SnapshotKind.PackedRefs ? _maxIndexSize : GitDirFiles.MaxLength;

    private static bool IsWholeIndex(ReadOnlySpan<byte> bytes, ObjectFormat format)
    {
        var hashSize = format.HashSize;
        if (bytes.Length < IndexHeaderSize + hashSize || !bytes.StartsWith("DIRC"u8))
            return false;
        var trailer = bytes[^hashSize..];
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var written = hashSize == SHA1.HashSizeInBytes
            ? SHA1.HashData(bytes[..^hashSize], hash)
            : SHA256.HashData(bytes[..^hashSize], hash);
        if (trailer.SequenceEqual(hash[..written]))
            return true;
        return !trailer.ContainsAnyExcept((byte)0) && IndexFile.TryReadGitlinks(bytes, format, out _, out _);
    }

    /// <summary>Tells whether a stat of the path, without reading it, shows the file the current version was read
    /// from unchanged, on a file system whose stats are trusted.</summary>
    private bool IsUnchanged(Version current, string path) =>
        _trustsStats
        && current.Read is { Stat: { } stat } read
        && read.ReadAt.UtcDateTime - stat.CTime >= _racyWindow
        && _files.TryStat(path, out var now)
        && now.IsUnchangedFrom(stat);

    /// <summary>Gets the object format of a snapshot's git dir, or null if it can't be told.</summary>
    private ObjectFormat? FormatOf(SnapshotPath snapshot)
    {
        if (snapshot.Kind != SnapshotKind.Index)
            return null;
        // A linked worktree's entry takes its object format from its common dir's config.
        var configDir = Policy.ConfigDirOf(snapshot.GitDir);
        var gitDir = configDir.Length == 0 ? _root : Path.Join(_root, configDir);
        return GitDirObjectFormat.TryRead(_files, gitDir, out var format, out _) ? format : null;
    }

    /// <summary>
    /// Serves a path's current version, counting the reference the lookup returns, if it answers for the path's ID.
    /// </summary>
    /// <param name="current">The path's current version.</param>
    /// <param name="path">The path, absolute.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="reread">A read that found the version's bytes again, whose stat and times it takes, or null.
    /// </param>
    /// <returns>Null if the path has another ID now, so the version no longer answers for it, or it's no longer the
    /// path's current version.</returns>
    private SnapshotLook? ServedIfPathsId(Version current, string path, FsCaller caller, ReadVersion? reread = null)
    {
        if (!_ids.TryIdOf(path, FsNodeType.File, out var pathId) || pathId != current.Id)
            return null;
        lock (_lock)
        {
            // Making room for a read may have let it go since.
            if (!current.IsCurrent)
                return null;
            if (reread is not null)
                current.Refresh(reread);
            CountLookupLocked(current.Id);
            return SnapshotLook.Served(current.AttributesFor(caller));
        }
    }

    /// <summary>Makes a read the path's current version, under a new ID.</summary>
    private SnapshotLook Install(string path, ReadVersion read, FsCaller caller)
    {
        long reserved = 0;
        return Install(path, read, caller, ref reserved);
    }

    /// <summary>Makes a read the path's current version, under a new ID.</summary>
    /// <remarks>
    /// The path's ID is superseded: the current version answering for it keeps doing so while it's held. With no
    /// version behind it, the ID may have been handed out and read from the host, so no version ever answers for it;
    /// it's forgotten now unless a lookup returned it.
    /// </remarks>
    /// <param name="path">The path, absolute.</param>
    /// <param name="read">The read.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="reserved">The room <see cref="TryReserve"/> took for the read's bytes, which this gives back,
    /// setting it to zero, before it makes room for them.</param>
    private SnapshotLook Install(string path, ReadVersion read, FsCaller caller, ref long reserved)
    {
        if (!_ids.TryIdOf(path, FsNodeType.File, out var pathId))
        {
            Retire(path);
            return SnapshotLook.FromHost;
        }

        lock (_lock)
        {
            // Another export's read may take the room given back here before it's taken again below; then the read is
            // served from the host.
            UnreserveLocked(reserved);
            reserved = 0;
            if (_current.TryGetValue(path, out var current) && current.Id != pathId)
            {
                RetireLocked(current);
                current = null;
            }
            if (!_ids.TryNewVersion(path, out var id))
            {
                if (current is not null)
                    RetireLocked(current);
                return SnapshotLook.FromHost;
            }
            if (current is not null)
                SupersedeLocked(current);
            else if (!_byId.ContainsKey(pathId) && !_lookups.ContainsKey(pathId))
                _ids.ForgetVersion(pathId);
            var version = new Version(path, id, read);
            if (!TryAddCurrentLocked(version, letCurrentGo: true))
                return SnapshotLook.FromHost;
            CountLookupLocked(id);
            return SnapshotLook.Served(version.AttributesFor(caller));
        }
    }

    /// <summary>Takes room for a read of a size: what's free, then what this export's superseded versions free, then
    /// what the other exports let go of, then what this export's current versions free.</summary>
    /// <returns>False if there's no room for it.</returns>
    private bool TryReserve(long size)
    {
        lock (_lock)
        {
            if (TryReserveLocked(size, letCurrentGo: false))
                return true;
        }

        _budget.MakeRoom(this, size);
        lock (_lock)
            return TryReserveLocked(size, letCurrentGo: true);
    }

    /// <summary>Lets go of the versions no handle has open, superseded ones first, until room of a size is free in
    /// the budget, for another export that needs it.</summary>
    /// <param name="size">The room the other export needs.</param>
    /// <returns>Whether it's free now.</returns>
    /// <remarks>Called holding no export's lock (<see cref="SnapshotBudget.MakeRoom"/>).</remarks>
    public bool LetGoFor(long size)
    {
        lock (_lock)
        {
            FreeRetiredLocked(size);
            FreeCurrentLocked(size, isLookedUp: false);
            FreeCurrentLocked(size, isLookedUp: true);
            return FitsLocked(size);
        }
    }

    /// <summary>Makes room for the bytes of a read under way and takes it (<see cref="TryTakeRoomLocked"/>).</summary>
    /// <returns>False, taking nothing, if there's no room for them.</returns>
    private bool TryReserveLocked(long bytes, bool letCurrentGo)
    {
        if (!TryTakeRoomLocked(bytes, letCurrentGo))
            return false;
        _reservedBytes += bytes;
        return true;
    }

    /// <summary>Gives back room <see cref="TryReserveLocked"/> took.</summary>
    private void UnreserveLocked(long bytes)
    {
        _reservedBytes -= bytes;
        _budget.Release(bytes);
    }

    /// <summary>
    /// Makes room for bytes of a size (<see cref="TryMakeRoomLocked"/>) and takes it in the budget under the same
    /// check, so an export that took room since this one made it can't push the total past the bound: that's no room,
    /// and the caller serves the path from the host.
    /// </summary>
    private bool TryTakeRoomLocked(long size, bool letCurrentGo) =>
        TryMakeRoomLocked(size, letCurrentGo) && _budget.TryTake(size);

    /// <summary>
    /// Before a lookup serves a path from the host for want of room or for its size, gives the path a new ID that no
    /// version answers for: its current version is superseded, still served under its own ID while it's held.
    /// </summary>
    private void SupersedeForHost(string path)
    {
        lock (_lock)
        {
            if (!_current.TryGetValue(path, out var current))
                return;
            if (_ids.TryIdOf(path, FsNodeType.File, out var pathId) && pathId == current.Id
                && _ids.TryNewVersion(path, out _))
            {
                SupersedeLocked(current);
            }
            else
            {
                RetireLocked(current);
            }
        }
    }

    private void Publish(string path, TimeSpan waited) =>
        _events.Publish(new SnapshotIncomplete(
            _time.GetUtcNow(), _root, path[(_root.Length + 1)..], (long)waited.TotalMilliseconds));

    private void CountLookupLocked(ulong id) => _lookups[id] = _lookups.GetValueOrDefault(id) + 1;

    /// <summary>Makes room for a version and takes it (<see cref="TryTakeRoomLocked"/>), then makes it its path's
    /// current version.</summary>
    /// <returns>False, adding nothing, if there's no room for it.</returns>
    private bool TryAddCurrentLocked(Version version, bool letCurrentGo)
    {
        if (!TryTakeRoomLocked(version.Room, letCurrentGo))
            return false;
        _heldBytes += version.Room;
        version.IsCurrent = true;
        version.IsHeld = true;
        _current[version.Path] = version;
        _byId[version.Id] = version;
        ForgetEvictedLocked(version.Path);
        return true;
    }

    private bool WasEvicted(string path)
    {
        lock (_lock)
            return _evicted.ContainsKey(path);
    }

    /// <summary>Remembers that a path's current version went for room, keeping within <see cref="MaxEvictedPaths"/>.
    /// </summary>
    private void AddEvictedLocked(string path)
    {
        ForgetEvictedLocked(path);
        if (_evicted.Count >= MaxEvictedPaths && _evictedOrder.First is { } oldest)
        {
            _evicted.Remove(oldest.Value);
            _evictedOrder.RemoveFirst();
        }
        _evicted[path] = _evictedOrder.AddLast(path);
    }

    private void ForgetEvictedLocked(string path)
    {
        if (_evicted.Remove(path, out var node))
            _evictedOrder.Remove(node);
    }

    /// <summary>Tells whether anything may still read a version that's no longer current.</summary>
    private bool IsReferencedLocked(Version version) =>
        version.Opens > 0 || (_byId.GetValueOrDefault(version.Id) == version && _lookups.ContainsKey(version.Id));

    /// <summary>Makes a path's current version superseded: its ID, now superseded, keeps answering from it.</summary>
    private void SupersedeLocked(Version version)
    {
        version.IsCurrent = false;
        _current.Remove(version.Path);
        if (IsReferencedLocked(version))
            AddRetiredLocked(version);
        else
            FreeLocked(version);
    }

    /// <summary>Makes a version no longer answer for its ID, keeping it only for the handles that have it open.
    /// </summary>
    private void RetireLocked(Version version)
    {
        if (version.IsCurrent)
        {
            RecordFileLocked(version);
            version.IsCurrent = false;
            _current.Remove(version.Path);
        }
        if (_byId.GetValueOrDefault(version.Id) == version)
            _byId.Remove(version.Id);
        if (version.Opens == 0)
            FreeLocked(version);
        else if (version.Retired is null)
            AddRetiredLocked(version);
    }

    /// <summary>Holds a version that's no longer current, and keeps its path within its count of them.</summary>
    private void AddRetiredLocked(Version version)
    {
        version.Retired = _retired.AddLast(version);
        var count = _retiredPerPath.GetValueOrDefault(version.Path) + 1;
        _retiredPerPath[version.Path] = count;
        for (; count > _maxSuperseded; count--)
            FreeLocked(OldestLocked(version.Path));
    }

    /// <summary>Finds the oldest version held for a path that isn't current: one no handle has open if there is one.
    /// </summary>
    private Version OldestLocked(string path)
    {
        Version? oldest = null;
        for (var node = _retired.First; node is not null; node = node.Next)
        {
            if (node.Value.Path != path)
                continue;
            if (node.Value.Opens == 0)
                return node.Value;
            oldest ??= node.Value;
        }
        return oldest ?? throw new InvalidOperationException("the path holds no version that isn't current");
    }

    /// <summary>
    /// Lets this export's versions no handle has open go until bytes of a size fit in the budget with every export's
    /// versions and reads under way: superseded ones, oldest first, then, if <paramref name="letCurrentGo"/>, current
    /// ones, those no lookup returned first.
    /// </summary>
    /// <returns>False if they can't fit even so, having let nothing go unless another export took room meanwhile.
    /// </returns>
    private bool TryMakeRoomLocked(long size, bool letCurrentGo)
    {
        if (FitsLocked(size))
            return true;
        if (size > _budget.MaxBytes)
            return false;
        long freeable = 0;
        foreach (var version in _retired)
            freeable += version.Opens == 0 ? version.Room : 0;
        if (letCurrentGo)
        {
            foreach (var version in _current.Values)
                freeable += version.Opens == 0 ? version.Room : 0;
        }
        if (!FitsLocked(size - freeable))
            return false;

        FreeRetiredLocked(size);
        if (letCurrentGo)
        {
            FreeCurrentLocked(size, isLookedUp: false);
            FreeCurrentLocked(size, isLookedUp: true);
        }
        return FitsLocked(size);
    }

    /// <summary>Lets superseded versions no handle has open go, oldest first, until bytes of a size fit.</summary>
    private void FreeRetiredLocked(long size)
    {
        for (var node = _retired.First; node is not null && !FitsLocked(size);)
        {
            var next = node.Next;
            if (node.Value.Opens == 0)
                FreeLocked(node.Value);
            node = next;
        }
    }

    /// <summary>Lets current versions no handle has open go, of those a lookup returned or not, until bytes of a size
    /// fit.</summary>
    private void FreeCurrentLocked(long size, bool isLookedUp)
    {
        if (FitsLocked(size))
            return;
        List<Version> candidates = [];
        foreach (var version in _current.Values)
        {
            if (version.Opens == 0 && _lookups.ContainsKey(version.Id) == isLookedUp)
                candidates.Add(version);
        }
        foreach (var version in candidates)
        {
            if (FitsLocked(size))
                return;
            FreeLocked(version);
            AddEvictedLocked(version.Path);
        }
    }

    /// <summary>Tells whether bytes of a size fit in the budget, with every export's versions and reads under way.
    /// </summary>
    private bool FitsLocked(long size) => _budget.Fits(size);

    /// <summary>Lets a version go: its bytes, its handles' reads, and its ID if superseded and no lookup holds it.
    /// </summary>
    private void FreeLocked(Version version)
    {
        if (!version.IsHeld)
            return;
        if (version.IsCurrent)
            RecordFileLocked(version);
        version.IsHeld = false;
        version.IsCurrent = false;
        _heldBytes -= version.Room;
        _budget.Release(version.Room);
        if (_current.GetValueOrDefault(version.Path) == version)
            _current.Remove(version.Path);
        if (version.Retired is { } node)
        {
            _retired.Remove(node);
            version.Retired = null;
            var count = _retiredPerPath[version.Path] - 1;
            if (count == 0)
                _retiredPerPath.Remove(version.Path);
            else
                _retiredPerPath[version.Path] = count;
        }
        if (_byId.GetValueOrDefault(version.Id) != version)
            return;
        _byId.Remove(version.Id);
        if (!_lookups.ContainsKey(version.Id))
            _ids.ForgetVersion(version.Id);
    }

    /// <summary>
    /// As a current version stops answering for its ID, which stays its path's, records the file it was read from as
    /// the one the ID names (<see cref="NodeIds.RecordVersionFile"/>): the host then answers for the ID only while
    /// the path holds that file. A version a rename placed has none until a lookup reads it again, as the rename
    /// records the file it moved there itself.
    /// </summary>
    private void RecordFileLocked(Version version)
    {
        if (version.Read.Stat is { } stat)
            _ids.RecordVersionFile(version.Id, version.Path, stat);
    }

    /// <summary>What one read of a file found.</summary>
    /// <param name="Bytes">The whole file, never changed once read.</param>
    /// <param name="Stat">The file's stat as read, or null if it wasn't read from the host.</param>
    /// <param name="ReadAt">When the read began.</param>
    private sealed record ReadVersion(byte[] Bytes, FileStat? Stat, DateTimeOffset ReadAt);

    /// <summary>One version of a file, and what holds it.</summary>
    private sealed class Version(string path, ulong id, ReadVersion read)
    {
        public string Path { get; } = path;

        public ulong Id { get; } = id;

        /// <summary>Gets the read it came from, or a later one that found the same bytes.</summary>
        public ReadVersion Read { get; private set; } = read;

        public uint Mode { get; set; } = read.Stat?.Mode ?? 0;

        public DateTime MTime { get; set; } = read.Stat?.MTime ?? default;

        public DateTime ATime { get; set; } = read.Stat?.ATime ?? default;

        /// <summary>Gets the room it takes (<see cref="RoomFor"/>), which never changes.</summary>
        public long Room => RoomFor(Path, Read.Bytes.Length);

        /// <summary>Gets or sets whether it's its path's current version.</summary>
        public bool IsCurrent { get; set; }

        /// <summary>Gets or sets whether its bytes are still held.</summary>
        public bool IsHeld { get; set; }

        /// <summary>Gets or sets how many handles have it open.</summary>
        public int Opens { get; set; }

        /// <summary>Gets or sets its place among the versions held that aren't current.</summary>
        public LinkedListNode<Version>? Retired { get; set; }

        /// <summary>Takes a later read that found the same bytes: its stat, mode and times.</summary>
        public void Refresh(ReadVersion reread)
        {
            Read = Read with { Stat = reread.Stat, ReadAt = reread.ReadAt };
            if (reread.Stat is { } stat)
                (Mode, MTime, ATime) = (stat.Mode, stat.MTime, stat.ATime);
        }

        public FsAttributes AttributesFor(FsCaller caller) =>
            new(Id, FsNodeType.File, Mode, Read.Bytes.Length, MTime, ATime, caller);
    }
}

/// <summary>How a snapshot lookup (<see cref="FileSnapshots.Look"/>) ended.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Attributes">The version's attributes, when it was served.</param>
internal readonly record struct SnapshotLook(SnapshotOutcome Outcome, FsAttributes Attributes)
{
    /// <summary>Gets the outcome of a lookup to try again after a wait.</summary>
    public static SnapshotLook Wait => new(SnapshotOutcome.Wait, default);

    /// <summary>Gets the outcome of a lookup the host answers, with no version.</summary>
    public static SnapshotLook FromHost => new(SnapshotOutcome.FromHost, default);

    /// <summary>Makes the outcome of a lookup a version answered.</summary>
    public static SnapshotLook Served(FsAttributes attributes) => new(SnapshotOutcome.Served, attributes);
}

/// <summary>How a snapshot lookup ended.</summary>
internal enum SnapshotOutcome
{
    /// <summary>A version answers: its attributes are the lookup's.</summary>
    Served,

    /// <summary>The file didn't look whole, or was missing or changing, and patience remains: wait and look again.
    /// </summary>
    Wait,

    /// <summary>No version answers: the lookup reports what the host has at the path.</summary>
    FromHost,
}

using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// Serves one export, a host directory, to the transports: files named by server IDs, attributes, reads and listings,
/// and the changes its policy allows (in ExportFileSystem.Changes.cs and ExportFileSystem.Rename.cs).
/// </summary>
/// <remarks>
/// <para>
/// The export is a git dir (with <see cref="Policy.ForGitDir"/>) or a submodule's working tree (with
/// <see cref="Policy.ForWorkingTree"/>). The server runs on the host as the user, so it never follows a host symlink
/// below the export root: the root must be a real directory, every directory on the way to a path is checked not to
/// be a symlink each time an ID is used, a symlink is reported as itself (lstat), and a file opened to read is checked
/// to be the regular file that was stat'ed. Lookups and listings go only through IDs that resolved to real
/// directories.
/// </para>
/// <para>
/// A check and the use of what it checked happen under the same locks, so no change through the server comes between
/// them. Each operation takes <see cref="Gate"/> once, then, in one <see cref="PathLocks"/> call, the stripes of the
/// paths it reads, opens or changes, and holds both from reading its IDs' paths until it has opened or changed what's
/// there:
/// </para>
/// <list type="bullet">
/// <item>
/// The gate exclusive to create a symlink, or to rename when the source or the target is a directory or a symlink:
/// swapping a directory on the way takes two renames, which stripes on the leaves don't cover. Git dir exports never do
/// either, so the gate costs them little. The gate shared for everything else.
/// </item>
/// <item>
/// The stripe of the path an ID names: getattr, read, readlink, setattr and write. A listing's directory.
/// </item>
/// <item>
/// For a name in a directory, the stripes of the directory and of the name's path
/// (<see cref="ResolveEntryLockedAsync"/>): lookup, create, mkdir, symlink and remove. For a rename
/// (<see cref="ResolveRenameLockedAsync"/>), the stripes of its source, its target and the target's directory, which
/// is the directory whose index it checks. So a change holds the directory it makes or replaces a name in from
/// checking the name against the entries there (<see cref="CheckNewName"/>) until it has made the change, and two
/// changes can't both find a name free and make it in two spellings.
/// </item>
/// </list>
/// <para>
/// So while the gate is held shared, each directory on the way stays a real directory or goes, and no path becomes a
/// symlink; while a path's stripe is held, nothing is renamed onto it or away. Changes update <see cref="Ids"/> and
/// call <see cref="DirectoryNames.Invalidate"/> for each directory whose entries or times they change, under the same
/// locks. The host user's own changes aren't locked out: reads check what they opened, and otherwise the server only
/// reports what it finds.
/// </para>
/// <para>
/// In a git dir, the files Git replaces by rename (<see cref="Policy.TryGetSnapshotPath"/>) are served from versions
/// read whole (<see cref="Snapshots"/>): a lookup reads and checks the file, waiting without locks between reads,
/// and an ID a version answers for gets its attributes and reads from the version, without the host. An ID none
/// answers for is served from the host as any regular file is, checked to be the file it names. Every change through
/// the server to such a file retires its current version first. An ID that a newer version of its file
/// superseded (<see cref="NodeIds.TryNewVersion"/>) and that no version answers for resolves to
/// <see cref="FsStatus.Superseded"/>, never <see cref="FsStatus.Stale"/>: the path answers only for its current ID.
/// </para>
/// <para>
/// On a file system that treats names differing in case or Unicode normalization as one (<see cref="FoldsNames"/>), a
/// name counts only when spelled as its entry is on disk, compared ordinally: a lookup of another spelling finds
/// nothing, and changes check each name they create or replace with <see cref="CheckNewName"/>. So each file has one
/// path, one ID and one stripe. Whether names fold is told once, for the root (see <see cref="DetectFoldsNames"/>); a
/// directory below it that folds names on its own (Linux casefold) isn't detected.
/// </para>
/// </remarks>
internal sealed partial class ExportFileSystem : IDisposable
{
    /// <summary>The most bytes one read returns.</summary>
    public const int MaxReadCount = 1 << 20;

    /// <summary>The longest name, in bytes of UTF-8.</summary>
    public const int MaxNameBytes = 255;

    /// <summary>The size reported for a directory.</summary>
    private const long DirectorySize = 4096;

    /// <summary>The mode reported for a symlink.</summary>
    private const uint SymlinkMode = 0x1FF;

    /// <summary>
    /// How often to try an ID whose file the server moves as it's resolved, or a file the host changes as it's opened.
    /// </summary>
    private const int MaxAttempts = 3;

    /// <summary>For a pinned export, what its root must be to be served; otherwise null.</summary>
    private readonly RootPin? _pinnedRoot;

    /// <summary>Opens an export.</summary>
    /// <param name="root">The export root: an absolute path in normal form, without a trailing separator.</param>
    /// <param name="policy">The rules for changes to the export.</param>
    /// <param name="options">The limits for the export's caches.</param>
    /// <param name="time">The clock for the descriptor cache's sweeper, the directory listings' times and the
    /// snapshots' patience.</param>
    /// <param name="files">What reads the git dir files decided on by content: snapshots, configs, indexes.</param>
    /// <param name="events">Where the snapshots publish their events.</param>
    /// <param name="snapshotBudget">The room every export's snapshots share.</param>
    /// <param name="pinnedRoot">For a pinned export, what its root must be: while it's another directory, nothing in
    /// it is served (<see cref="FsStatus.Stale"/>).</param>
    /// <exception cref="ArgumentException">The root isn't an absolute path in normal form.</exception>
    /// <exception cref="IOException">The root isn't a directory, or is a symlink.</exception>
    /// <remarks>The baseline of each git dir's index is read here (see <see cref="IndexCheck"/>).</remarks>
    public ExportFileSystem(
        string root,
        Policy policy,
        GitFilterOptions options,
        TimeProvider time,
        IGitDirFiles files,
        EventPublisher events,
        SnapshotBudget snapshotBudget,
        RootPin? pinnedRoot = null)
    {
        if (!Path.IsPathFullyQualified(root) || Path.GetFullPath(root) != root || Path.GetFileName(root).Length == 0)
            throw new ArgumentException($"the export root {root} isn't an absolute path in normal form", nameof(root));
        if (TypeOf(root) != FsNodeType.Directory)
            throw new IOException($"the export root {root} isn't a directory (a symlink isn't served)");
        Root = root;
        _pinnedRoot = pinnedRoot;
        Policy = policy;
        FoldsNames = DetectFoldsNames(root);
        var kind = files.KindOf(root);
        Ids = new NodeIds(root, kind: kind);
        Gate = new ExportGate();
        Locks = new PathLocks();
        Names = new DirectoryNames(
            time,
            options.MaxCachedDirectories,
            options.RacyListingWindow,
            FileSystemTypes.TrustsStats(kind),
            options.UntrustedListingLifetime);
        Descriptors = new WriteDescriptors(time, options.MaxKeptDescriptors, options.KeptDescriptorIdleTimeout);
        Indexes = new IndexCheck(root, policy.GitDirs, files, options.MaxIndexSize);
        Snapshots = new FileSnapshots(root, Ids, files, options, time, events, snapshotBudget);
        _files = files;
        _maxIndexSize = options.MaxIndexSize;
    }

    /// <summary>Gets the export root.</summary>
    public string Root { get; }

    /// <summary>Gets the rules for changes to the export.</summary>
    public Policy Policy { get; }

    /// <summary>
    /// Gets whether the export's file system treats names that differ in case or Unicode normalization as one.
    /// </summary>
    /// <remarks>Tests set it to check spellings on a file system that tells names apart.</remarks>
    public bool FoldsNames { get; internal init; }

    /// <summary>Gets the IDs given to the export's paths.</summary>
    public NodeIds Ids { get; }

    /// <summary>Gets the export-wide gate every operation holds, shared or exclusive.</summary>
    public ExportGate Gate { get; }

    /// <summary>Gets the per-path locks every operation holds under the gate.</summary>
    public PathLocks Locks { get; }

    /// <summary>Gets the names in the export's directories, as spelled on disk.</summary>
    public DirectoryNames Names { get; }

    /// <summary>Gets the write descriptors kept for files the server created.</summary>
    public WriteDescriptors Descriptors { get; }

    /// <summary>Gets the check of new indexes for the export's git dirs.</summary>
    public IndexCheck Indexes { get; }

    /// <summary>Gets the versions the files Git replaces by rename are served from.</summary>
    public FileSnapshots Snapshots { get; }

    /// <summary>Gets a file's attributes.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>The attributes, when the status is <see cref="FsStatus.Ok"/>.</returns>
    public ValueTask<FsResult<FsAttributes>> GetAttrAsync(ulong id, FsCaller caller) => GetAttrAsync(id, 0, caller);

    /// <summary>Gets a file's attributes, through an open handle.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="handle">The handle <see cref="Open"/> gave, or 0.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>The attributes, when the status is <see cref="FsStatus.Ok"/>.</returns>
    /// <remarks>
    /// A handle on a snapshot version answers from that version, even once it's superseded or retired, as
    /// <see cref="ReadAsync(ulong, ulong, long, Memory{byte})"/> reads it. Without one, a version answering for the ID
    /// answers, or else the host's file.
    /// </remarks>
    public async ValueTask<FsResult<FsAttributes>> GetAttrAsync(ulong id, ulong handle, FsCaller caller)
    {
        if (Snapshots.TryGetAttributes(id, handle, caller, out var held))
            return held;
        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveLockedAsync(id, null, caller);
        resolved.Locks.Dispose();
        return new(resolved.Status, resolved.Attributes);
    }

    /// <summary>Looks a name up in a directory.</summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="name">One name: not empty, ".", ".." or holding "/" or NUL.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The entry's attributes, its ID included, when the status is <see cref="FsStatus.Ok"/>; a symlink's own.
    /// </returns>
    /// <remarks>
    /// A lookup that returns the ID of a snapshot version, or of a regular file the host serves, counts one reference
    /// to it, which the transport gives back with <see cref="Forget"/>, also when it can't deliver the reply. A regular
    /// file the host serves, at a snapshot path or elsewhere, that isn't the one its path's ID was given for gets a new
    /// ID (<see cref="NodeIds.TryIdOfFile"/>).
    /// </remarks>
    public async ValueTask<FsResult<FsAttributes>> LookupAsync(ulong directoryId, string name, FsCaller caller)
    {
        var started = Snapshots.StartLookup();
        while (true)
        {
            var (status, entry, isWaiting) = await LookupOnceAsync(directoryId, name, caller, started);
            if (!isWaiting)
                return new(status, entry);
            await Snapshots.WaitAsync();
        }
    }

    /// <summary>Records an open file handle: one on a snapshot version keeps it until <see cref="Release"/>.</summary>
    /// <param name="id">The file's ID.</param>
    /// <returns>The handle to pass to <see cref="ReadAsync(ulong, ulong, long, Memory{byte})"/> and
    /// <see cref="Release"/>, or 0 if no version answers for the ID and reads go to the host.</returns>
    /// <remarks>Nothing is checked: the transport checks the open first.</remarks>
    public ulong Open(ulong id) => Snapshots.Open(id);

    /// <summary>Closes a handle <see cref="Open"/> gave (FUSE RELEASE).</summary>
    /// <param name="handle">The handle; 0 changes nothing.</param>
    public void Release(ulong handle) => Snapshots.Release(handle);

    /// <summary>
    /// Counts one reference the kernel holds to an ID that a change's reply handed out (FUSE CREATE, MKDIR, SYMLINK or
    /// LINK), as <see cref="LookupAsync"/> counts its own, so <see cref="Forget"/> balances.
    /// </summary>
    /// <param name="id">The ID.</param>
    /// <remarks>
    /// Only a regular file is counted, since only its ID can later name a superseded version or file: at a snapshot
    /// path by the snapshots, elsewhere by <see cref="Ids"/>. The transport gives the reference back with
    /// <see cref="Forget"/>, also when it can't deliver the reply.
    /// </remarks>
    public void CountReference(ulong id)
    {
        if (!Ids.TryGetPath(id, out var path, out var type) || type != FsNodeType.File)
            return;
        if (Policy.TryGetSnapshotPath(RelativeOf(path), out _))
            Snapshots.CountReference(id);
        else
            Ids.CountReference(id);
    }

    /// <summary>Gives back references the kernel no longer holds to an ID (FUSE FORGET), or that a lookup's reply
    /// didn't deliver.</summary>
    /// <param name="id">The ID.</param>
    /// <param name="count">How many references to give back.</param>
    public void Forget(ulong id, ulong count)
    {
        Snapshots.Forget(id, count);
        Ids.GiveBack(id, count);
    }

    /// <summary>Reads part of a file into a buffer.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="offset">Where to start reading.</param>
    /// <param name="buffer">Where the bytes go; at most <see cref="MaxReadCount"/> are read.</param>
    /// <remarks>Reads what a snapshot version answering for the ID holds, or the host's file.</remarks>
    public ValueTask<ReadResult> ReadAsync(ulong id, long offset, Memory<byte> buffer) =>
        ReadAsync(id, 0, offset, buffer);

    /// <summary>Reads part of a file into a buffer, through an open handle.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="handle">The handle <see cref="Open"/> gave, or 0.</param>
    /// <param name="offset">Where to start reading.</param>
    /// <param name="buffer">Where the bytes go; at most <see cref="MaxReadCount"/> are read.</param>
    /// <remarks>
    /// A handle on a snapshot version reads that version, even once it's superseded or retired. Without one, a
    /// version answering for the ID is read, or else the host's file.
    /// </remarks>
    public async ValueTask<ReadResult> ReadAsync(ulong id, ulong handle, long offset, Memory<byte> buffer)
    {
        if (offset < 0)
            return new ReadResult(FsStatus.Invalid, 0, false);
        if (Snapshots.TryRead(id, handle, offset, buffer.Span[..Math.Min(buffer.Length, MaxReadCount)], out var held))
            return held;
        var (status, file) = await OpenToReadAsync(id);
        if (file is null)
            return new ReadResult(status, 0, false);

        using (file)
            return ReadFile(file, offset, buffer.Span[..Math.Min(buffer.Length, MaxReadCount)]);
    }

    /// <summary>Reads part of a file <see cref="OpenToReadAsync"/> opened.</summary>
    /// <param name="file">The open file.</param>
    /// <param name="offset">Where to start reading, not negative.</param>
    /// <param name="buffer">Where the bytes go, all of them filled unless the file ends first.</param>
    /// <remarks>
    /// pread can return fewer bytes than asked for before the end (a VM's file sharing does), and a transport takes a
    /// short read as the end of the file, so it's called until the buffer is full or it returns nothing.
    /// </remarks>
    public static ReadResult ReadFile(SafeFileHandle file, long offset, Span<byte> buffer)
    {
        try
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var count = Native.ReadAt(file, buffer[read..], offset + read);
                if (count == 0)
                    return new ReadResult(FsStatus.Ok, read, true);
                read += count;
            }

            return new ReadResult(FsStatus.Ok, read, offset + read >= RandomAccess.GetLength(file));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new ReadResult(StatusOf(exception), 0, false);
        }
    }

    /// <summary>Gets the attributes of a file <see cref="OpenToReadAsync"/> opened, by fstat.</summary>
    /// <param name="file">The open file.</param>
    /// <param name="id">The ID it was opened by, reported as its own.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The attributes of the file opened, even once it's removed or replaced at its path; <see cref="FsStatus.Stale"/>
    /// once it's closed, as a release on another request can close it.
    /// </returns>
    public static FsResult<FsAttributes> GetAttributes(SafeFileHandle file, ulong id, FsCaller caller)
    {
        try
        {
            var stat = Native.StatOf(file);
            return new(FsStatus.Ok, new FsAttributes(id, FsNodeType.File, stat.Mode, stat.Size, stat.MTime, stat.ATime,
                caller));
        }
        catch (ObjectDisposedException)
        {
            return new(FsStatus.Stale, default);
        }
        catch (IOException exception)
        {
            return new(StatusOf(exception), default);
        }
    }

    /// <summary>Reads a symlink's target.</summary>
    /// <param name="id">The symlink's ID.</param>
    /// <returns>The target as stored, never followed; empty unless the status is OK.</returns>
    public async ValueTask<FsResult<string>> ReadLinkAsync(ulong id)
    {
        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveLockedAsync(id, null, default);
        using var locks = resolved.Locks;
        if (resolved.Status != FsStatus.Ok)
            return new(resolved.Status, "");
        if (resolved.Attributes.Type != FsNodeType.Symlink)
            return new(FsStatus.Invalid, "");
        try
        {
            return new FileInfo(resolved.Path).LinkTarget is { } target
                ? new(FsStatus.Ok, target)
                : new(FsStatus.Stale, "");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(StatusOf(exception), "");
        }
    }

    /// <summary>Lists a directory from a cookie, "." and ".." and every dot name included.</summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="cookie">0 to start, or the <see cref="DirEntry.Cookie"/> of the last entry already listed.</param>
    /// <param name="maxCount">The most entries to return, at least 1.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>The entries, when the status is <see cref="FsStatus.Ok"/>.</returns>
    /// <remarks>
    /// Names are listed in ordinal order and a cookie is a position in it, so a change to the directory between calls
    /// can repeat or skip a name. An entry that goes while it's listed is left out.
    /// </remarks>
    public async ValueTask<FsResult<DirListing>> ReadDirAsync(
        ulong directoryId, ulong cookie, int maxCount, FsCaller caller)
    {
        if (maxCount < 1)
            return new(FsStatus.Invalid, DirListing.Empty);

        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveLockedAsync(directoryId, null, caller);
        using var locks = resolved.Locks;
        var status = AsDirectory(resolved);
        if (status != FsStatus.Ok)
            return new(status, DirListing.Empty);
        var directory = resolved.Path;
        // Where the directory's time can't show the host's changes, a listing from the start is made afresh; later
        // pages go on from the one it kept.
        var mtime = resolved.Attributes.MTime;
        status = cookie == 0 && !Names.TrustsTimes
            ? Names.List(directoryId, directory, mtime, out var snapshot)
            : Names.Get(directoryId, directory, mtime, out snapshot);
        if (status != FsStatus.Ok)
            return new(status, DirListing.Empty);

        var names = snapshot.Sorted;
        var total = (ulong)names.Count + 2;
        var position = Math.Min(cookie, total);
        List<DirEntry> entries = [];
        for (; position < total && entries.Count < maxCount; position++)
        {
            if (position == 0)
            {
                entries.Add(new DirEntry(".", 1, resolved.Attributes));
                continue;
            }

            var name = position == 1 ? ".." : names[(int)position - 2];
            var path = position == 1 ? ParentOf(directory) : Path.Join(directory, name);
            // Only the directory's stripe is held, so a file found changed here keeps its ID until a lookup.
            status = TryStat(path, caller, out var attributes, checksFile: false);
            if (status == FsStatus.Ok && Snapshots.TryGetAttributes(attributes.Id, caller, out var held))
                attributes = held;
            if (status == FsStatus.Ok)
                entries.Add(new DirEntry(name, position + 1, attributes));
            else if (status != FsStatus.NotFound)
                return new(status, DirListing.Empty);
        }

        return new(FsStatus.Ok, new DirListing(entries, position == total));
    }

    /// <summary>
    /// Looks a name up once, with the gate and the stripes held; a snapshot file that doesn't look whole yet asks the
    /// caller to wait, with the locks let go, and look again.
    /// </summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="name">The name.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="started">When the lookup started, for the snapshots' patience.</param>
    private async ValueTask<(FsStatus Status, FsAttributes Entry, bool IsWaiting)> LookupOnceAsync(
        ulong directoryId, string name, FsCaller caller, long started)
    {
        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveEntryLockedAsync(directoryId, name, caller);
        using var locks = resolved.Locks;
        var status = resolved.Status;
        if (status == FsStatus.Ok && FoldsNames)
            status = CheckSpelling(resolved, name);
        if (status != FsStatus.Ok)
            return (status, default, false);
        var path = Path.Join(resolved.Path, name);
        if (Policy.TryGetSnapshotPath(RelativeOf(path), out var snapshot))
        {
            var look = Snapshots.Look(path, snapshot, caller, started);
            if (look.Outcome == SnapshotOutcome.Wait)
                return (FsStatus.Ok, default, true);
            if (look.Outcome == SnapshotOutcome.Served)
                return (FsStatus.Ok, look.Attributes, false);
        }

        // Served from the host, a snapshot file is checked to be the one its path's ID names, as any other is.
        status = TryStat(path, caller, out var entry);
        if (status == FsStatus.Ok)
            Ids.CountReference(entry.Id);
        return (status, entry, false);
    }

    /// <summary>Checks a name that a change would create or replace in a directory.</summary>
    /// <param name="directory">The directory's path, resolved under the change's locks.</param>
    /// <param name="directoryAttributes">Its attributes, read as it was resolved.</param>
    /// <param name="name">The name, already checked as one entry's.</param>
    /// <returns>
    /// <see cref="FsStatus.Ok"/> if nothing answers to the name or the entry that does is spelled exactly so;
    /// <see cref="FsStatus.Exists"/> if an entry spelled another way answers to it.
    /// </returns>
    public FsStatus CheckNewName(string directory, FsAttributes directoryAttributes, string name)
    {
        if (!FoldsNames)
            return FsStatus.Ok;
        var status = Names.Get(directoryAttributes.Id, directory, directoryAttributes.MTime, out var snapshot);
        if (status != FsStatus.Ok || snapshot.Contains(name))
            return status;
        try
        {
            if ((int)new FileInfo(Path.Join(directory, name)).Attributes == -1)
                return FsStatus.Ok;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return StatusOf(exception);
        }

        // Something answers to the name, and the listing may be older than it: a new one tells its spelling.
        status = Names.List(directoryAttributes.Id, directory, directoryAttributes.MTime, out snapshot);
        return status == FsStatus.Ok && !snapshot.Contains(name) ? FsStatus.Exists : status;
    }

    /// <summary>
    /// Resolves the directory a name is looked up, made, replaced or removed in, and takes the stripes of the
    /// directory and of the name's path. The caller holds <see cref="Gate"/>.
    /// </summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="name">One name: not empty, ".", ".." or holding "/" or NUL.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The directory's path and attributes, with the stripes held, when the status is <see cref="FsStatus.Ok"/>.
    /// </returns>
    public async ValueTask<Resolved> ResolveEntryLockedAsync(ulong directoryId, string name, FsCaller caller)
    {
        var status = CheckName(name);
        if (status != FsStatus.Ok)
            return Resolved.Failed(status);
        var resolved = await ResolveLockedAsync(directoryId, name, caller);
        status = AsDirectory(resolved);
        if (status == FsStatus.Ok)
            return resolved;
        resolved.Locks.Dispose();
        return Resolved.Failed(status);
    }

    /// <summary>
    /// Resolves a rename's two directories, and takes the stripes of its source, its target and the target's
    /// directory. The caller holds <see cref="Gate"/>.
    /// </summary>
    /// <param name="fromDirectoryId">The source's directory's ID.</param>
    /// <param name="fromName">The source's name in it, one name.</param>
    /// <param name="toDirectoryId">The target's directory's ID.</param>
    /// <param name="toName">The target's name in it, one name.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// Both directories' paths and attributes, with the stripes held, when the status is <see cref="FsStatus.Ok"/>.
    /// </returns>
    public async ValueTask<ResolvedRename> ResolveRenameLockedAsync(
        ulong fromDirectoryId, string fromName, ulong toDirectoryId, string toName, FsCaller caller)
    {
        var status = CheckName(fromName);
        if (status == FsStatus.Ok)
            status = CheckName(toName);
        if (status != FsStatus.Ok)
            return ResolvedRename.Failed(status);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (!Ids.TryGetPath(fromDirectoryId, out var fromPath, out var fromType)
                || !Ids.TryGetPath(toDirectoryId, out var toPath, out var toType))
            {
                return ResolvedRename.Failed(FsStatus.Stale);
            }

            var locks = await Locks.LockAsync(Path.Join(fromPath, fromName), Path.Join(toPath, toName), toPath);
            var from = CheckResolved(fromDirectoryId, fromPath, fromType, caller, out var fromAttributes, out _);
            var toAttributes = default(FsAttributes);
            var to = from == FsStatus.Ok
                ? CheckResolved(toDirectoryId, toPath, toType, caller, out toAttributes, out _)
                : from;
            if (to is not { } checkedStatus)
            {
                locks.Dispose();
                continue;
            }

            // The target's status, checked only once the source's was OK.
            status = checkedStatus;
            if (status == FsStatus.Ok
                && (fromAttributes.Type != FsNodeType.Directory || toAttributes.Type != FsNodeType.Directory))
            {
                status = FsStatus.NotDirectory;
            }

            if (status == FsStatus.Ok)
                return new ResolvedRename(FsStatus.Ok, fromPath, fromAttributes, toPath, toAttributes, locks);
            locks.Dispose();
            return ResolvedRename.Failed(status);
        }

        return ResolvedRename.Failed(FsStatus.Stale);
    }

    /// <summary>
    /// Gets or sets what a read runs, with the gate and its file's stripe held, after it has resolved the file and
    /// before it opens it. Null but in tests, which use it to hold a read there or change the file under it.
    /// </summary>
    internal Func<string, ValueTask>? BeforeOpenToRead { get; set; }

    /// <summary>
    /// Gets or sets what resolving an ID runs with its path, once it has found whether a snapshot version answers for
    /// the ID and before it stats the path. Null but in tests, which use it to let the version go there.
    /// </summary>
    internal Action<string>? BeforeResolvedStat { get; set; }

    /// <summary>
    /// Gets or sets what a sync runs with the descriptor it flushed. Null but in tests, which use it to see which file
    /// was flushed.
    /// </summary>
    internal Action<SafeFileHandle>? AfterSync { get; set; }

    /// <summary>Stops the descriptor cache's sweeper and closes what it kept.</summary>
    public void Dispose() => Descriptors.Dispose();

    /// <summary>Maps a failed host call to a status.</summary>
    internal static FsStatus StatusOf(Exception exception) => exception switch
    {
        FileNotFoundException or DirectoryNotFoundException => FsStatus.NotFound,
        UnauthorizedAccessException => FsStatus.AccessDenied,
        TooManyOpenFilesException => FsStatus.TooManyOpenFiles,
        PathTooLongException => FsStatus.NameTooLong,
        _ => FsStatus.Io,
    };

    /// <summary>Checks a name to look up or list.</summary>
    private static FsStatus CheckName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
            return FsStatus.Invalid;
        return Encoding.UTF8.GetByteCount(name) > MaxNameBytes ? FsStatus.NameTooLong : FsStatus.Ok;
    }

    private static FsStatus AsDirectory(Resolved resolved) =>
        resolved.Status == FsStatus.Ok && resolved.Attributes.Type != FsNodeType.Directory
            ? FsStatus.NotDirectory
            : resolved.Status;

    /// <summary>Finds whether a name in a resolved directory is spelled as its entry is on disk.</summary>
    /// <returns><see cref="FsStatus.NotFound"/> if no entry is spelled exactly so.</returns>
    private FsStatus CheckSpelling(Resolved directory, string name) =>
        CheckSpelling(directory.Path, directory.Attributes, name);

    /// <summary>Finds whether a name in a resolved directory is spelled as its entry is on disk.</summary>
    /// <returns><see cref="FsStatus.NotFound"/> if no entry is spelled exactly so.</returns>
    /// <remarks>
    /// A listing that lacks the name doesn't answer alone: the host can add an entry without the directory's time
    /// changing, so the path is looked up on disk, where nothing in any spelling is a miss, and anything there is
    /// answered by a new listing.
    /// </remarks>
    private FsStatus CheckSpelling(string directory, FsAttributes directoryAttributes, string name)
    {
        var status = Names.Get(directoryAttributes.Id, directory, directoryAttributes.MTime, out var snapshot);
        if (status != FsStatus.Ok || snapshot.Contains(name))
            return status;
        if (TypeOf(Path.Join(directory, name)) is null)
            return FsStatus.NotFound;
        status = Names.List(directoryAttributes.Id, directory, directoryAttributes.MTime, out snapshot);
        return status == FsStatus.Ok && !snapshot.Contains(name) ? FsStatus.NotFound : status;
    }

    /// <summary>
    /// Takes the stripes of the path an ID names, and of a name in it, and checks the path still holds a file of the
    /// type the ID was given for. The caller holds <see cref="Gate"/>.
    /// </summary>
    /// <param name="id">The ID.</param>
    /// <param name="name">A name in the ID's directory whose stripe to take too, or null.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The path and its attributes, with the stripes held, when the status is <see cref="FsStatus.Ok"/>.
    /// </returns>
    private async ValueTask<Resolved> ResolveLockedAsync(ulong id, string? name, FsCaller caller)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (!Ids.TryGetPath(id, out var path, out var type, out var isSuperseded))
                return Resolved.Failed(FsStatus.Stale);
            if (isSuperseded)
                return Resolved.Failed(FsStatus.Superseded);
            var locks = name is null
                ? await Locks.LockAsync(path)
                : await Locks.LockAsync(path, Path.Join(path, name));

            if (CheckResolved(id, path, type, caller, out var attributes, out var file) is not { } status)
            {
                locks.Dispose();
                continue;
            }

            if (status == FsStatus.Ok)
                return new Resolved(FsStatus.Ok, path, attributes, locks, file);
            locks.Dispose();
            return Resolved.Failed(status);
        }

        return Resolved.Failed(FsStatus.Stale);
    }

    /// <summary>
    /// Checks, under the stripes taken for the path an ID had, that the ID still names that path and the path still
    /// holds a file of the type the ID was given for.
    /// </summary>
    /// <param name="id">The ID.</param>
    /// <param name="path">The path it had when the stripes were taken.</param>
    /// <param name="type">The type it was given for.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="attributes">The path's attributes, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="file">The regular file's stat they were read from, when the status is <see cref="FsStatus.Ok"/>
    /// and the host answers for the ID; null for anything else, and where a snapshot version answers for the ID.
    /// </param>
    /// <returns>
    /// Null if a rename through the server moved the file while the stripes were taken: the caller takes the stripes
    /// of where it went.
    /// </returns>
    /// <remarks>
    /// A regular file must be the one the ID names (<see cref="NodeIds.TryIdOfFile"/>), unless a snapshot version
    /// answers for the ID, before and after the path is stat'ed: its attributes and reads come from the version, and a
    /// change through the server retires the version and checks the file then (<see cref="TryGetTarget"/>). One stops
    /// answering only as its path is given another ID, or with a file recorded as the ID's: the one it was read from
    /// (<see cref="NodeIds.RecordVersionFile"/>), or the one a checked rename put in place
    /// (<see cref="RecordChanged"/>).
    /// </remarks>
    private FsStatus? CheckResolved(
        ulong id, string path, FsNodeType type, FsCaller caller, out FsAttributes attributes, out FileStat? file)
    {
        attributes = default;
        file = null;
        if (!Ids.TryGetPath(id, out var now, out _, out var isSuperseded))
            return FsStatus.Stale;
        if (isSuperseded)
            return FsStatus.Superseded;
        if (now != path)
            return null;

        var status = CheckDirectoriesOnTheWay(path);
        if (status != FsStatus.Ok)
            return status;
        var isAnswered = Snapshots.AnswersFor(id);
        BeforeResolvedStat?.Invoke(path);
        status = TryStat(path, caller, out attributes, out file, checksFile: !isAnswered);

        // A version let go since leaves the host to answer for the ID, so the file must be the ID's.
        if (isAnswered && status == FsStatus.Ok && attributes.Type == FsNodeType.File && !Snapshots.AnswersFor(id))
            status = TryStat(path, caller, out attributes, out file);
        if (status == FsStatus.Ok && attributes.Id == id && attributes.Type == type)
            return FsStatus.Ok;
        attributes = default;
        file = null;
        if (status is not (FsStatus.Ok or FsStatus.NotFound))
            return status;

        // The path has another ID now; it may be a newer version's.
        return StaleOrSuperseded(id);
    }

    /// <summary>
    /// Gets how a request through an ID whose path holds another file by now fails: superseded while the kernel holds
    /// the ID, stale once it's forgotten.
    /// </summary>
    private FsStatus StaleOrSuperseded(ulong id) =>
        Ids.TryGetPath(id, out _, out _, out var isSuperseded) && isSuperseded ? FsStatus.Superseded : FsStatus.Stale;

    /// <summary>Opens a file to read, under the locks, and checks it's the regular file the ID resolved to.</summary>
    /// <param name="id">The file's ID.</param>
    /// <returns>
    /// The open file, which the caller owns, when the status is <see cref="FsStatus.Ok"/>;
    /// <see cref="FsStatus.IsDirectory"/> for a directory and <see cref="FsStatus.Invalid"/> for a symlink.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A transport may keep the file open for as long as the agent does and read it with <see cref="ReadFile"/>:
    /// it was checked as it was opened, and reading it changes nothing. It stays the file opened, as POSIX has it,
    /// once it's removed or replaced at its path. Nothing is written through it, as a write checks what's at the path.
    /// </para>
    /// <para>
    /// The open never follows a symlink at the name and never waits, as for a FIFO's writer: anything but a regular
    /// file is refused. What was opened must be the file the resolution stat'ed, unchanged (fstat shows what
    /// <see cref="FileStat.IsUnchangedFrom"/> compares, and the mode), so a directory on the way that the host swapped
    /// for a symlink, or a file it replaced or changed since, is caught. Each refusal resolves the ID again, up to
    /// <see cref="MaxAttempts"/> times.
    /// </para>
    /// </remarks>
    public async ValueTask<(FsStatus Status, SafeFileHandle? File)> OpenToReadAsync(ulong id)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            using var gate = await Gate.SharedAsync();
            var resolved = await ResolveLockedAsync(id, null, default);
            using var locks = resolved.Locks;
            if (resolved.Status != FsStatus.Ok)
                return (resolved.Status, null);
            if (resolved.Attributes.Type != FsNodeType.File)
            {
                var type = resolved.Attributes.Type;
                return (type == FsNodeType.Directory ? FsStatus.IsDirectory : FsStatus.Invalid, null);
            }
            if (resolved.File is not { } stated)
                continue;
            if (BeforeOpenToRead is { } beforeOpen)
                await beforeOpen(resolved.Path);

            SafeFileHandle? file = null;
            try
            {
                file = Native.OpenRegularNoFollow(resolved.Path);
                if (file is not null && IsFileStated(file, stated))
                {
                    var opened = file;
                    file = null;
                    return (FsStatus.Ok, opened);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return (StatusOf(exception), null);
            }
            finally
            {
                file?.Dispose();
            }
        }

        return (FsStatus.Io, null);
    }

    /// <summary>Flushes a file or directory to the host's storage (FUSE FSYNC and FSYNCDIR), by its ID.</summary>
    /// <param name="id">The file's or directory's ID.</param>
    /// <returns><see cref="FsStatus.Invalid"/> for a symlink, which has nothing to flush.</returns>
    /// <remarks>
    /// Writes go to the host's file as they're made, so flushing any descriptor on it flushes them: the one kept since
    /// the server created it, or one opened to read, either checked to be the file the ID resolved to
    /// (<see cref="TryGetTarget"/>).
    /// </remarks>
    public async ValueTask<FsStatus> SyncAsync(ulong id)
    {
        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveLockedAsync(id, null, default);
        using var locks = resolved.Locks;
        if (resolved.Status != FsStatus.Ok)
            return resolved.Status;
        var type = resolved.Attributes.Type;
        if (type == FsNodeType.Symlink)
            return FsStatus.Invalid;
        var targetStatus = TryGetTarget(resolved, out var target);
        if (targetStatus != FsStatus.Ok)
            return targetStatus == FsStatus.NotFound ? FsStatus.Stale : targetStatus;
        if (type == FsNodeType.File && Descriptors.TryLease(id, out var lease))
        {
            using (lease)
                return IsTarget(lease.Handle, target) ? Sync(lease.Handle) : FsStatus.Stale;
        }

        try
        {
            using var handle = type == FsNodeType.Directory
                ? OpenDirectoryToChange(resolved.Path, target.File)
                : OpenToChangeAttributes(resolved.Path, target);
            return handle is null ? FsStatus.Stale : Sync(handle);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return StatusOf(exception);
        }
    }

    /// <summary>Flushes an open file to the host's storage (FUSE FSYNC through a handle that holds it).</summary>
    /// <param name="file">The file, as <see cref="OpenToReadAsync"/> or a kept descriptor has it open.</param>
    public FsStatus Sync(SafeFileHandle file)
    {
        try
        {
            Native.Sync(file);
            AfterSync?.Invoke(file);
            return FsStatus.Ok;
        }
        catch (IOException exception)
        {
            return StatusOf(exception);
        }
    }

    /// <summary>
    /// Checks that an open regular file is the one lstat found at its path, unchanged since, with the mode stat'ed
    /// there. A mismatch can also be the host changing the file, so the caller tries again.
    /// </summary>
    private static bool IsFileStated(SafeFileHandle file, FileStat stated)
    {
        try
        {
            var opened = Native.StatOf(file);
            return opened.IsUnchangedFrom(stated) && opened.Mode == stated.Mode;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Checks that the root and every directory between it and a path are real directories.</summary>
    /// <param name="path">A path in the export, or the root.</param>
    /// <returns>
    /// <see cref="FsStatus.SymlinkInPath"/> at a symlink, <see cref="FsStatus.Stale"/> where one is gone or isn't a
    /// directory.
    /// </returns>
    private FsStatus CheckDirectoriesOnTheWay(string path)
    {
        // A pinned root that's another directory now is the host's new one, which is never served.
        if (_pinnedRoot is { } pinned && !(Native.TryStat(Root, out var now) && pinned.Matches(now)))
            return FsStatus.Stale;
        // Below the root, each separator ends a directory on the way; the last component is the caller's to check.
        var end = Root.Length;
        while (end > 0)
        {
            var type = TypeOf(end == Root.Length ? Root : path[..end]);
            if (type == FsNodeType.Symlink)
                return FsStatus.SymlinkInPath;
            if (type != FsNodeType.Directory)
                return FsStatus.Stale;
            end = end + 1 < path.Length ? path.IndexOf('/', end + 1) : -1;
        }

        return FsStatus.Ok;
    }

    /// <summary>Reads a path's attributes as <see cref="TryStat(string, FsCaller, out FsAttributes, out FileStat?,
    /// bool)"/> does, without the file's stat.</summary>
    private FsStatus TryStat(string path, FsCaller caller, out FsAttributes attributes, bool checksFile = true) =>
        TryStat(path, caller, out attributes, out _, checksFile);

    /// <summary>
    /// Reads a path's attributes without following a symlink there, giving it an ID if it has none. The caller has
    /// checked the directories on the way.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="attributes">The attributes, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="file">The regular file's stat, when the status is <see cref="FsStatus.Ok"/> and it was checked;
    /// otherwise null.</param>
    /// <param name="checksFile">
    /// Whether a regular file found there must be the one its ID was given for (<see cref="NodeIds.TryIdOfFile"/>),
    /// which needs the path's stripe held. Not where a snapshot version answers for the path's ID.
    /// </param>
    /// <returns>
    /// <see cref="FsStatus.NotFound"/> if nothing is there or it can't be stat'ed, <see cref="FsStatus.Io"/> if it
    /// needs an ID and none is left.
    /// </returns>
    private FsStatus TryStat(
        string path, FsCaller caller, out FsAttributes attributes, out FileStat? file, bool checksFile = true)
    {
        attributes = default;
        file = null;
        try
        {
            var info = new FileInfo(path);
            if (TypeOf(info) is not { } type)
                return FsStatus.NotFound;
            if (type == FsNodeType.File && checksFile)
            {
                var status = TryStatFile(path, caller, out attributes, out var stat);
                file = status == FsStatus.Ok ? stat : null;
                return status;
            }
            var (mode, size) = type switch
            {
                FsNodeType.Symlink => (SymlinkMode, Encoding.UTF8.GetByteCount(info.LinkTarget ?? "")),
                FsNodeType.Directory => ((uint)info.UnixFileMode, DirectorySize),
                _ => ((uint)info.UnixFileMode, info.Length),
            };
            if (!Ids.TryIdOf(path, type, out var id))
                return FsStatus.Io;
            attributes = new FsAttributes(id, type, mode, size, info.LastWriteTimeUtc, info.LastAccessTimeUtc, caller);
            return FsStatus.Ok;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return FsStatus.NotFound;
        }
    }

    /// <summary>
    /// Reads a regular file's attributes by lstat, and gets the ID of the file found, a new one if the path's ID was
    /// given for another file. The caller holds the path's stripe.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <param name="attributes">The attributes, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="stat">What lstat found, when the status is <see cref="FsStatus.Ok"/>.</param>
    private FsStatus TryStatFile(string path, FsCaller caller, out FsAttributes attributes, out FileStat stat)
    {
        attributes = default;
        if (!Native.TryStat(path, out stat))
            return FsStatus.NotFound;
        if (!Ids.TryIdOfFile(path, stat, isChange: false, out var id))
            return FsStatus.Io;
        attributes = new FsAttributes(id, FsNodeType.File, stat.Mode, stat.Size, stat.MTime, stat.ATime, caller);
        return FsStatus.Ok;
    }

    /// <summary>
    /// Records the regular file a change through the server just made, changed or moved to a path as the one the
    /// path's ID names, so the times the change moved don't make it look replaced, at a snapshot path too. The caller
    /// holds the path's stripe.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="file">
    /// A descriptor open on the file changed, checked to be the file the change targets, which holds its inode so no
    /// other file can take its device and inode meanwhile. Its stat is what's recorded, and only if the path still
    /// holds it; if the path holds another now (the host's), the next lookup finds it replaced.
    /// </param>
    private void RecordChanged(string path, SafeFileHandle file)
    {
        FileStat changed;
        try
        {
            changed = Native.StatOf(file);
        }
        catch (IOException)
        {
            return;
        }
        if (Native.TryStat(path, out var now) && now.File == changed.File)
            Ids.TryIdOfFile(path, changed, isChange: true, out _);
    }

    /// <summary>Gets the parent of a directory in the export; the root's is the root.</summary>
    private string ParentOf(string directory) =>
        directory == Root ? Root : directory[..directory.LastIndexOf('/')];

    /// <summary>
    /// Finds whether the root's file system treats names that differ in case or Unicode normalization as one.
    /// </summary>
    /// <returns>True if it does, or if that can't be told: checking spellings everywhere is only slower.</returns>
    /// <remarks>
    /// The root is the user's own directory, so a scratch file is made there only on a VM's file sharing from the
    /// user's machine, whose host decides and nothing else tells. A local Linux file system folds names only in a
    /// directory with the casefold flag, and any other type, a network share included, is taken to fold them.
    /// pen-proxy runs only on Linux; elsewhere, as when its tests run on macOS, the scratch file decides.
    /// </remarks>
    private static bool DetectFoldsNames(string root)
    {
        if (!OperatingSystem.IsLinux())
            return ProbeFoldsNames(root);
        uint type;
        try
        {
            type = Native.FileSystemType(root);
        }
        catch (IOException)
        {
            return true;
        }

        return FileSystemTypes.Classify(type) switch
        {
            FileSystemKind.VmShared => ProbeFoldsNames(root),
            FileSystemKind.Local or FileSystemKind.Overlay => Native.IsCaseFolded(root) ?? true,
            _ => true,
        };
    }

    /// <summary>
    /// Finds whether the root's file system treats names that differ in case or Unicode normalization as one, with a
    /// scratch file it removes.
    /// </summary>
    /// <returns>
    /// True if it does, or if the scratch file can't be made: checking spellings everywhere is only slower.
    /// </returns>
    private static bool ProbeFoldsNames(string root)
    {
        // Ends in a precomposed "é", which a folding file system also finds as "É" and as "e" + U+0301.
        var stem = $".pen-names-{RandomNumberGenerator.GetHexString(16, lowercase: true)}-";
        var path = Path.Join(root, stem + "\u00e9");
        try
        {
            File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write).Dispose();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }

        try
        {
            return TypeOf(Path.Join(root, stem.ToUpperInvariant() + "\u00c9")) is not null
                || TypeOf(Path.Join(root, stem + "e\u0301")) is not null;
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Left behind; it's never served as anything but an ordinary file.
            }
        }
    }

    /// <summary>Gets what a path holds, by lstat.</summary>
    /// <returns>Null if nothing is there or it can't be stat'ed.</returns>
    private static FsNodeType? TypeOf(string path)
    {
        try
        {
            return TypeOf(new FileInfo(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static FsNodeType? TypeOf(FileInfo info)
    {
        var attributes = info.Attributes;
        if ((int)attributes == -1)
            return null;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return FsNodeType.Symlink;
        return (attributes & FileAttributes.Directory) != 0 ? FsNodeType.Directory : FsNodeType.File;
    }

    /// <summary>A path an ID resolved to, with the stripes taken for it.</summary>
    /// <param name="Status">How resolving ended.</param>
    /// <param name="Path">The path, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="Attributes">Its attributes, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="Locks">The stripes, held only when the status is OK; dispose it once.</param>
    /// <param name="File">
    /// The regular file's stat its attributes were read from, when the status is OK and the host answers for the ID.
    /// </param>
    internal readonly record struct Resolved(
        FsStatus Status, string Path, FsAttributes Attributes, PathLocks.Held Locks, FileStat? File = null)
    {
        public static Resolved Failed(FsStatus status) => new(status, "", default, default);
    }

    /// <summary>A rename's two directories, with the stripes taken for it.</summary>
    /// <param name="Status">How resolving ended.</param>
    /// <param name="FromDirectory">The source's directory's path, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="FromAttributes">Its attributes, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="ToDirectory">The target's directory's path, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="ToAttributes">Its attributes, when the status is <see cref="FsStatus.Ok"/>.</param>
    /// <param name="Locks">The stripes, held only when the status is OK; dispose it once.</param>
    internal readonly record struct ResolvedRename(
        FsStatus Status,
        string FromDirectory,
        FsAttributes FromAttributes,
        string ToDirectory,
        FsAttributes ToAttributes,
        PathLocks.Held Locks)
    {
        public static ResolvedRename Failed(FsStatus status) => new(status, "", default, "", default, default);
    }
}

/// <summary>The outcome of a read.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Count">The bytes read into the buffer.</param>
/// <param name="IsEndOfFile">Whether the read reached the end of the file.</param>
internal readonly record struct ReadResult(FsStatus Status, int Count, bool IsEndOfFile);

/// <summary>One entry of a directory listing.</summary>
/// <param name="Name">The entry's name.</param>
/// <param name="Cookie">Where the next listing resumes after this entry.</param>
/// <param name="Attributes">The entry's attributes, its ID included; a symlink's own.</param>
internal readonly record struct DirEntry(string Name, ulong Cookie, FsAttributes Attributes);

/// <summary>Part of a directory listing.</summary>
/// <param name="Entries">The entries, in order.</param>
/// <param name="IsComplete">Whether the listing reached the directory's last entry.</param>
internal sealed record DirListing(IReadOnlyList<DirEntry> Entries, bool IsComplete)
{
    /// <summary>Gets an empty, unfinished listing.</summary>
    public static DirListing Empty { get; } = new([], false);
}

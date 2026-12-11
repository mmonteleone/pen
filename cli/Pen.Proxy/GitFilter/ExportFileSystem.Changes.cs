using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;
using Pen.Shared.Git;

namespace Pen.Proxy.GitFilter;

/// <remarks>
/// <para>
/// The changes an export allows, other than renames: attributes, writes, new files, directories and symlinks, and
/// removals. Each is checked against <see cref="Policy"/> by the path it changes, relative to the root, and a refusal
/// ends it with <see cref="FsStatus.Refused"/> before the host is touched. Each takes the locks the class remarks give
/// it and holds them from resolving its IDs until the change is made and the IDs, kept descriptors and listings that
/// record it are updated. A regular file a change writes, truncates or gives a new mode or times is recorded as its
/// ID's file again (<see cref="NodeIds.TryIdOfFile"/>), so only the host's own changes give it a new ID. A change to a
/// snapshot file retires its current version (<see cref="FileSnapshots.Retire"/>) just before the host is changed.
/// </para>
/// <para>
/// A change never follows a host symlink and never opens anything but a regular file or a directory. A new entry is
/// made only where lstat finds nothing, by calls that fail rather than follow or replace what's at the name. An
/// existing file or directory is changed through a descriptor opened without following a symlink at the name and
/// checked to be the one its ID resolved to under the locks: a regular file the one the resolution stat'ed, as the IDs
/// tell files apart (<see cref="NodeIds.IsSameFile"/>), a kept descriptor included, and a directory by device and
/// inode. So a FIFO is never waited on, and a file the host swaps in isn't changed or recorded as the ID's. A write's
/// content check reads the very descriptor it then writes.
/// </para>
/// <para>
/// A file in a git dir's objects/ that the server didn't create in this run can't be written or truncated, and Git
/// never changes one once written. Removing one is allowed, as gc and prune do. A loose object's path (a file in one
/// of objects/' fan-out directories) is then retired for the rest of the run, as it is when the object is moved away,
/// compared ignoring case as a host that folds names would: nothing is created or renamed there again, so removing an
/// object and creating it anew can't replace it. Other paths in objects/ aren't retired, as Git rewrites packs,
/// graphs and indexes under their names. That is all the rule protects: it doesn't check the objects, so a pack,
/// commit-graph, MIDX or bitmap, or a new loose object that doesn't match its name, isn't caught.
/// </para>
/// <para>
/// A file's owner may write it whatever its mode says, as knfsd lets it: Git creates objects 0444 and writes them
/// through the descriptor it made them with, which the server's own descriptor stands in for only until it's closed.
/// The server then adds the owner's write bit for as long as it takes to open the file, through a read descriptor
/// checked to be the file's, and puts the mode back.
/// </para>
/// </remarks>
internal sealed partial class ExportFileSystem
{
    /// <summary>The most bytes one write takes.</summary>
    public const int MaxWriteCount = 1 << 20;

    /// <summary>The longest symlink target, in bytes of UTF-8.</summary>
    public const int MaxLinkTargetBytes = 4095;

    /// <summary>The bits a mode may hold: permissions, setuid, setgid and sticky.</summary>
    private const uint ModeBits = 0xFFF;

    /// <summary>The owner's write bit.</summary>
    private const uint OwnerWrite = 0x80;

    /// <summary>The setuid bit.</summary>
    private const uint SetUserId = 0x800;

    /// <summary>The setgid bit.</summary>
    private const uint SetGroupId = 0x400;

    /// <summary>The IDs of the files the server created in a git dir's objects/, which stay writable.</summary>
    private readonly ConcurrentDictionary<ulong, byte> _createdObjects = new();

    /// <summary>
    /// The retired paths of loose objects, relative to the root: those of the loose objects the server removed or moved
    /// away without having created them, compared ignoring case.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _retiredObjects = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets what a change runs, with the gate and its stripes held, after its checks and before it changes the
    /// host. Null but in tests, which use it to hold a change there or change the host under it.
    /// </summary>
    internal Func<string, ValueTask>? BeforeChange { get; set; }

    /// <summary>
    /// Gets or sets what opening a file to write by its path runs, once the descriptor open to read is checked and,
    /// for the owner override, while its owner write bit is set. Null but in tests, which use it to change the host
    /// there.
    /// </summary>
    internal Action<string>? BeforeOpenToWrite { get; set; }

    /// <summary>
    /// Gets or sets what the owner override runs as it puts a file's mode back, given the descriptor it opened to
    /// write, if any. Null but in tests, which use it to make putting the mode back fail.
    /// </summary>
    internal Action<SafeFileHandle?>? BeforeModeRestored { get; set; }

    /// <summary>Changes a file's or directory's mode, size or times.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="set">What to change; the size only for a regular file.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>The attributes after the change, when the status is <see cref="FsStatus.Ok"/>.</returns>
    /// <remarks>
    /// A symlink's own attributes can't be changed. A new mode must leave a git dir's own HEAD, objects and refs usable
    /// by their owner (<see cref="Policy.CheckMode"/>), and can't be setuid, or setgid on a file
    /// (<see cref="RefusalOfSpecialBits"/>). A new size is checked as a write is: never a git dir's index or
    /// an object the server didn't create, and a file with a content rule must pass it truncated or extended.
    /// </remarks>
    public async ValueTask<FsChange> SetAttrAsync(ulong id, FsSetAttributes set, FsCaller caller)
    {
        if ((set.Mode is { } requested && (requested & ~ModeBits) != 0) || set.Size < 0)
            return new(FsStatus.Invalid, default);

        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveLockedAsync(id, null, caller);
        using var locks = resolved.Locks;
        if (resolved.Status != FsStatus.Ok)
            return new(resolved.Status, default);
        if (set.IsEmpty)
            return new(FsStatus.Ok, resolved.Attributes);
        var type = resolved.Attributes.Type;
        if (type == FsNodeType.Symlink)
            return new(FsStatus.Invalid, default);
        var isDirectory = type == FsNodeType.Directory;
        if (isDirectory && set.Size is not null)
            return new(FsStatus.IsDirectory, default);

        var relative = RelativeOf(resolved.Path);
        if (set.Mode is { } newMode && RefusalOfSpecialBits(newMode, isDirectory) is { } special)
            return Refuse(relative, special);
        var check = set.Mode is { } mode
            ? Policy.CheckMode(relative, isDirectory, mode)
            : Policy.Check(relative, isDirectory);
        if (check.Refusal is { } refusal)
            return Refuse(relative, refusal);
        if (set.Size is not null && RefusalOfRewrite(check, id) is { } rewrite)
            return Refuse(relative, rewrite);
        var targetStatus = TryGetTarget(resolved, out var target);
        if (targetStatus != FsStatus.Ok)
            return new(targetStatus == FsStatus.NotFound ? FsStatus.Io : targetStatus, default);
        if (BeforeChange is { } beforeChange)
            await beforeChange(resolved.Path);
        Snapshots.Retire(resolved.Path);

        try
        {
            if (isDirectory)
            {
                using var directory = OpenDirectoryToChange(resolved.Path, target.File);
                if (directory is null)
                    return new(FsStatus.Io, default);
                ApplyModeAndTimes(directory, set);
                Names.Invalidate(id);
            }
            else if (set.Size is { } size)
            {
                using var file = OpenToWrite(id, resolved.Path, target);
                if (file.Handle is not { } handle)
                    return new(FsStatus.Io, default);
                try
                {
                    if (check.HasContentRule && RefusalOfContent(handle, check.InGitDir, 0, [], size) is { } content)
                        return Refuse(relative, content);
                    RandomAccess.SetLength(handle, size);
                    ApplyModeAndTimes(handle, set);
                }
                finally
                {
                    RecordChanged(resolved.Path, handle);
                }
            }
            else
            {
                using var file = OpenToChangeAttributes(resolved.Path, target);
                if (file is null)
                    return new(FsStatus.Io, default);
                try
                {
                    ApplyModeAndTimes(file, set);
                }
                finally
                {
                    RecordChanged(resolved.Path, file);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(StatusOf(exception), default);
        }

        var status = TryStat(resolved.Path, caller, out var after);
        return new(status, after);
    }

    /// <summary>Writes bytes into a file at an offset, extending it with zeros past its end.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="offset">Where the bytes go.</param>
    /// <param name="data">The bytes, at most <see cref="MaxWriteCount"/>.</param>
    /// <returns>How many bytes were written, when the status is <see cref="FsStatus.Ok"/>: all of them.</returns>
    /// <remarks>
    /// Never a git dir's index, which Git replaces by renaming a new one over it, or an object the server didn't
    /// create. A file with a content rule must pass it with the write merged into what it holds.
    /// </remarks>
    public async ValueTask<WriteResult> WriteAsync(ulong id, long offset, ReadOnlyMemory<byte> data)
    {
        if (offset < 0 || data.Length > MaxWriteCount || offset > long.MaxValue - data.Length)
            return new(FsStatus.Invalid, 0);

        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveLockedAsync(id, null, default);
        using var locks = resolved.Locks;
        if (resolved.Status != FsStatus.Ok)
            return new(resolved.Status, 0);
        var type = resolved.Attributes.Type;
        if (type != FsNodeType.File)
            return new(type == FsNodeType.Directory ? FsStatus.IsDirectory : FsStatus.Invalid, 0);

        var relative = RelativeOf(resolved.Path);
        var check = Policy.Check(relative, isDirectory: false);
        var refusal = check.Refusal ?? RefusalOfRewrite(check, id);
        if (refusal is not null)
            return new(FsStatus.Refused, 0, new FsRefusal(relative, refusal));
        var targetStatus = TryGetTarget(resolved, out var target);
        if (targetStatus != FsStatus.Ok)
            return new(targetStatus == FsStatus.NotFound ? FsStatus.Io : targetStatus, 0);
        if (BeforeChange is { } beforeChange)
            await beforeChange(resolved.Path);
        Snapshots.Retire(resolved.Path);

        try
        {
            using var file = OpenToWrite(id, resolved.Path, target);
            if (file.Handle is not { } handle)
                return new(FsStatus.Io, 0);
            try
            {
                if (check.HasContentRule
                    && RefusalOfContent(handle, check.InGitDir, offset, data.Span, null) is { } content)
                {
                    return new(FsStatus.Refused, 0, new FsRefusal(relative, content));
                }

                RandomAccess.Write(handle, data.Span, offset);
                return new(FsStatus.Ok, data.Length);
            }
            finally
            {
                // The write, or the owner override's turn of the mode, moved the file's change time.
                RecordChanged(resolved.Path, handle);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(StatusOf(exception), 0);
        }
    }

    /// <summary>Checks that a file may be opened to write, so a refusal comes at open() rather than at a write.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The file's attributes, when the status is <see cref="FsStatus.Ok"/>; <see cref="FsStatus.Refused"/> for a file
    /// no write to which <see cref="WriteAsync"/> would allow, whatever its content.
    /// </returns>
    /// <remarks>
    /// Nothing is opened or changed, and the mode isn't checked: the owner may write a file whatever its mode says.
    /// Each write is checked again, its content included.
    /// </remarks>
    public async ValueTask<FsChange> CheckOpenToWriteAsync(ulong id, FsCaller caller)
    {
        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveLockedAsync(id, null, caller);
        using var locks = resolved.Locks;
        if (resolved.Status != FsStatus.Ok)
            return new(resolved.Status, default);
        var type = resolved.Attributes.Type;
        if (type != FsNodeType.File)
            return new(type == FsNodeType.Directory ? FsStatus.IsDirectory : FsStatus.Invalid, default);

        var relative = RelativeOf(resolved.Path);
        var check = Policy.Check(relative, isDirectory: false);
        var refusal = check.Refusal ?? RefusalOfRewrite(check, id);
        return refusal is null ? new(FsStatus.Ok, resolved.Attributes) : Refuse(relative, refusal);
    }

    /// <summary>Creates an empty regular file, keeping its descriptor for the writes that follow.</summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="name">The file's name.</param>
    /// <param name="mode">Its permission bits, given it exactly; neither setuid nor setgid
    /// (<see cref="RefusalOfSpecialBits"/>).</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The new file's attributes, when the status is <see cref="FsStatus.Ok"/>; <see cref="FsStatus.Exists"/> if
    /// anything answers to the name.
    /// </returns>
    public async ValueTask<FsChange> CreateAsync(ulong directoryId, string name, uint mode, FsCaller caller)
    {
        if ((mode & ~ModeBits) != 0 || !IsWellFormed(name))
            return new(FsStatus.Invalid, default);

        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveEntryLockedAsync(directoryId, name, caller);
        using var locks = resolved.Locks;
        if (resolved.Status != FsStatus.Ok)
            return new(resolved.Status, default);
        var path = Path.Join(resolved.Path, name);
        var relative = RelativeOf(path);
        if (RefusalOfSpecialBits(mode, isDirectory: false) is { } special)
            return Refuse(relative, special);
        var check = Policy.Check(relative, isDirectory: false);
        if (check.Refusal is { } refusal)
            return Refuse(relative, refusal);
        if (IsLooseObject(check) && _retiredObjects.ContainsKey(relative))
        {
            return Refuse(
                relative, "an object removed or moved away in this session, which a new file there would replace");
        }
        var status = CheckFree(resolved, name, path);
        if (status != FsStatus.Ok)
            return new(status, default);
        if (BeforeChange is { } beforeChange)
            await beforeChange(path);
        Snapshots.Retire(path);

        SafeFileHandle? file = null;
        try
        {
            file = Native.CreateNew(path, (UnixFileMode)mode);
            Names.Invalidate(directoryId);

            // open(2) takes the umask off the mode.
            Native.SetMode(file, (UnixFileMode)mode);
            status = TryStat(path, caller, out var entry);
            if (status == FsStatus.Ok && entry.Type != FsNodeType.File)
                status = FsStatus.Io;
            if (status != FsStatus.Ok)
                return new(status, default);
            if (check.IsInObjects)
                _createdObjects[entry.Id] = 0;
            if (Descriptors.TryAdd(entry.Id, file))
                file = null;
            return new(FsStatus.Ok, entry);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Made by someone else since it was found free, if the create itself failed and the name is taken.
            var isTaken = file is null && TypeOf(path) is not null;
            return new(isTaken ? FsStatus.Exists : StatusOf(exception), default);
        }
        finally
        {
            file?.Dispose();
        }
    }

    /// <summary>Creates a directory.</summary>
    /// <param name="directoryId">The ID of the directory to make it in.</param>
    /// <param name="name">The new directory's name.</param>
    /// <param name="mode">Its permission bits, less the server's umask; not setuid
    /// (<see cref="RefusalOfSpecialBits"/>).</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The new directory's attributes, when the status is <see cref="FsStatus.Ok"/>; <see cref="FsStatus.Exists"/>
    /// if anything answers to the name.
    /// </returns>
    public async ValueTask<FsChange> MakeDirectoryAsync(ulong directoryId, string name, uint mode, FsCaller caller)
    {
        if ((mode & ~ModeBits) != 0 || !IsWellFormed(name))
            return new(FsStatus.Invalid, default);

        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveEntryLockedAsync(directoryId, name, caller);
        using var locks = resolved.Locks;
        if (resolved.Status != FsStatus.Ok)
            return new(resolved.Status, default);
        var path = Path.Join(resolved.Path, name);
        var relative = RelativeOf(path);
        if (RefusalOfSpecialBits(mode, isDirectory: true) is { } special)
            return Refuse(relative, special);
        if (Policy.Check(relative, isDirectory: true).Refusal is { } refusal)
            return Refuse(relative, refusal);
        var status = CheckFree(resolved, name, path);
        if (status != FsStatus.Ok)
            return new(status, default);
        if (BeforeChange is { } beforeChange)
            await beforeChange(path);

        try
        {
            // Its parent was resolved as a real directory under the locks, so only the new name is made.
            Directory.CreateDirectory(path, (UnixFileMode)mode);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(TypeOf(path) is null ? StatusOf(exception) : FsStatus.Exists, default);
        }

        Names.Invalidate(directoryId);
        status = TryStat(path, caller, out var entry);
        if (status == FsStatus.Ok && entry.Type != FsNodeType.Directory)
            status = FsStatus.Exists;
        return status == FsStatus.Ok ? new(FsStatus.Ok, entry) : new(status, default);
    }

    /// <summary>
    /// Creates a symlink, with the gate held exclusive: it could stand in for a directory on the way.
    /// </summary>
    /// <param name="directoryId">The ID of the directory to make it in.</param>
    /// <param name="name">The symlink's name.</param>
    /// <param name="target">What it points at, stored as given and never followed by the server.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The new symlink's attributes, when the status is <see cref="FsStatus.Ok"/>; <see cref="FsStatus.Exists"/> if
    /// anything answers to the name.
    /// </returns>
    public async ValueTask<FsChange> MakeSymlinkAsync(ulong directoryId, string name, string target, FsCaller caller)
    {
        if (!IsWellFormed(name) || target.Length == 0 || target.Contains('\0') || !IsWellFormed(target))
            return new(FsStatus.Invalid, default);
        if (Encoding.UTF8.GetByteCount(target) > MaxLinkTargetBytes)
            return new(FsStatus.NameTooLong, default);

        using var gate = await Gate.ExclusiveAsync();
        var resolved = await ResolveEntryLockedAsync(directoryId, name, caller);
        using var locks = resolved.Locks;
        if (resolved.Status != FsStatus.Ok)
            return new(resolved.Status, default);
        var path = Path.Join(resolved.Path, name);
        var relative = RelativeOf(path);
        if (Policy.CheckSymlink(relative).Refusal is { } refusal)
            return Refuse(relative, refusal);
        var status = CheckFree(resolved, name, path);
        if (status != FsStatus.Ok)
            return new(status, default);
        if (BeforeChange is { } beforeChange)
            await beforeChange(path);

        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(TypeOf(path) is null ? StatusOf(exception) : FsStatus.Exists, default);
        }

        Names.Invalidate(directoryId);
        status = TryStat(path, caller, out var entry);
        if (status == FsStatus.Ok && entry.Type != FsNodeType.Symlink)
            status = FsStatus.Exists;
        return status == FsStatus.Ok ? new(FsStatus.Ok, entry) : new(status, default);
    }

    /// <summary>Removes a file or symlink (not what it points at).</summary>
    /// <param name="directoryId">The directory's ID.</param>
    /// <param name="name">The entry's name, as spelled on disk.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>The removed entry's attributes as they were, when the status is <see cref="FsStatus.Ok"/>.</returns>
    public ValueTask<FsChange> RemoveAsync(ulong directoryId, string name, FsCaller caller) =>
        RemoveEntryAsync(directoryId, name, caller, isDirectory: false);

    /// <summary>Removes an empty directory.</summary>
    /// <param name="directoryId">The ID of the directory it's in.</param>
    /// <param name="name">Its name, as spelled on disk.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The removed directory's attributes as they were, when the status is <see cref="FsStatus.Ok"/>.
    /// </returns>
    public ValueTask<FsChange> RemoveDirectoryAsync(ulong directoryId, string name, FsCaller caller) =>
        RemoveEntryAsync(directoryId, name, caller, isDirectory: true);

    /// <summary>Refuses a hard link, which no export allows (see <see cref="Policy.CheckHardLink"/>).</summary>
    /// <param name="id">The ID of the file to link.</param>
    /// <param name="directoryId">The ID of the directory the link would be in.</param>
    /// <param name="name">The link's name.</param>
    /// <returns>
    /// <see cref="FsStatus.Refused"/>, with no refusal to report for Git moving a new object into place, which falls
    /// back to a rename; or why the IDs or name don't do.
    /// </returns>
    /// <remarks>Nothing on the host is read or changed, so no locks are taken.</remarks>
    public FsChange Link(ulong id, ulong directoryId, string name)
    {
        var status = CheckName(name);
        if (status != FsStatus.Ok)
            return new(status, default);
        if (!Ids.TryGetPath(id, out var source, out _) || !Ids.TryGetPath(directoryId, out var directory, out var type))
            return new(FsStatus.Stale, default);
        if (type != FsNodeType.Directory)
            return new(FsStatus.NotDirectory, default);

        var from = RelativeOf(source);
        var to = RelativeOf(Path.Join(directory, name));
        if (Policy.IsRoutineHardLink(from, to))
            return new(FsStatus.Refused, default);
        return Refuse(to, Policy.CheckHardLink(from, to).Refusal ?? "hard links aren't allowed");
    }

    private async ValueTask<FsChange> RemoveEntryAsync(
        ulong directoryId, string name, FsCaller caller, bool isDirectory)
    {
        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveEntryLockedAsync(directoryId, name, caller);
        using var locks = resolved.Locks;
        var status = resolved.Status;

        // On a file system that folds names, another spelling would remove the entry under its own.
        if (status == FsStatus.Ok && FoldsNames)
            status = CheckSpelling(resolved, name);
        if (status != FsStatus.Ok)
            return new(status, default);
        var path = Path.Join(resolved.Path, name);
        status = TryStat(path, caller, out var entry);
        if (status != FsStatus.Ok)
            return new(status, default);
        var isEntryDirectory = entry.Type == FsNodeType.Directory;
        if (isDirectory != isEntryDirectory)
            return new(isDirectory ? FsStatus.NotDirectory : FsStatus.IsDirectory, default);

        var relative = RelativeOf(path);
        var check = Policy.CheckRemove(relative, isDirectory);
        if (check.Refusal is { } refusal)
            return Refuse(relative, refusal);
        if (BeforeChange is { } beforeChange)
            await beforeChange(path);
        Snapshots.Retire(path);

        try
        {
            // Neither follows a symlink at the name: unlink removes the link, and rmdir refuses one.
            if (isDirectory)
                Directory.Delete(path, recursive: false);
            else
                File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(isDirectory && HasEntries(path) ? FsStatus.NotEmpty : StatusOf(exception), default);
        }

        Ids.Forget(path);
        Descriptors.Close(entry.Id);
        Names.Invalidate(directoryId);
        if (isDirectory)
            Names.Invalidate(entry.Id);
        var wasCreated = _createdObjects.TryRemove(entry.Id, out _);
        if (!isDirectory && !wasCreated && IsLooseObject(check))
            _retiredObjects.TryAdd(relative, 0);
        return new(FsStatus.Ok, entry);
    }

    /// <summary>Finds why a write or truncation of a file the policy allows is refused, before its content is checked.
    /// </summary>
    /// <returns>Null if it's allowed so far.</returns>
    private string? RefusalOfRewrite(PathCheck check, ulong id)
    {
        if (check.IsIndex)
            return "git replaces its index by renaming a checked new one over it, and never writes it in place";
        if (check.IsInObjects && !_createdObjects.ContainsKey(id))
            return "an object the server didn't create in this session, and git never changes one once written";
        return null;
    }

    /// <summary>
    /// Checks what a file with a content rule will hold after a write, or after it's truncated or extended to a size.
    /// </summary>
    /// <param name="file">The file, opened to read and write; the change goes through this same descriptor.</param>
    /// <param name="inGitDir">The file's path relative to its git dir.</param>
    /// <param name="offset">Where the write's bytes go.</param>
    /// <param name="data">The write's bytes; empty for a new size.</param>
    /// <param name="size">The new size, or null for a write.</param>
    /// <returns>Null if the rule allows it, otherwise why not.</returns>
    private static string? RefusalOfContent(
        SafeFileHandle file, string inGitDir, long offset, ReadOnlySpan<byte> data, long? size)
    {
        var length = RandomAccess.GetLength(file);
        var end = size ?? Math.Max(length, offset + data.Length);
        if (end > GitDirFiles.MaxLength)
            return "too large for a file git keeps state in";

        // What's kept of the file, then zeros up to the write or the new end.
        var content = new byte[end];
        var kept = (int)Math.Min(length, end);
        var total = 0;
        while (total < kept)
        {
            var read = RandomAccess.Read(file, content.AsSpan(total, kept - total), total);
            if (read == 0)
                break;
            total += read;
        }

        data.CopyTo(content.AsSpan((int)offset));
        return ContentRules.IsAllowed(inGitDir, content, out var refusal) ? null : refusal;
    }

    /// <summary>Checks that nothing answers to a new entry's name in a resolved directory.</summary>
    private FsStatus CheckFree(Resolved directory, string name, string path)
    {
        var status = CheckNewName(directory.Path, directory.Attributes, name);
        if (status != FsStatus.Ok)
            return status;
        return TypeOf(path) is null ? FsStatus.Ok : FsStatus.Exists;
    }

    /// <summary>
    /// Gets the stat of what a change to a resolved ID may touch at its path, which the descriptor it changes through
    /// must match.
    /// </summary>
    /// <param name="resolved">The ID's resolution, with its stripes held.</param>
    /// <param name="target">
    /// For a regular file the host answers for, the stat the resolution found the ID's file by, so a file the host
    /// swaps in since is never changed and then recorded as the ID's. For a file a snapshot version answered for, the
    /// file lstat finds now, once the version is retired, which records the file it was read from as the ID's, and
    /// only if it's that file. For a directory, whose ID follows its path, what lstat finds now.
    /// </param>
    /// <returns>
    /// <see cref="FsStatus.NotFound"/> if nothing is at the path now; <see cref="FsStatus.Stale"/> or
    /// <see cref="FsStatus.Superseded"/> if anything other than the ID's file is; <see cref="FsStatus.Io"/> if it
    /// needs an ID and none is left.
    /// </returns>
    private FsStatus TryGetTarget(in Resolved resolved, out FileStat target)
    {
        if (resolved.File is { } stated)
        {
            target = stated;
            return FsStatus.Ok;
        }
        if (resolved.Attributes.Type != FsNodeType.File)
            return Native.TryStat(resolved.Path, out target) ? FsStatus.Ok : FsStatus.NotFound;

        // Retired first, so no version answers for the ID once the host's file is checked against it, and the change
        // that follows acts only on the file the version was read from.
        var id = resolved.Attributes.Id;
        Snapshots.Retire(resolved.Path);
        // Only a regular file can be the ID's; anything else there gets an ID of its own type.
        target = default;
        var status = TryStat(resolved.Path, default, out var attributes, out var file);
        if (status != FsStatus.Ok)
            return status;
        if (attributes.Type != FsNodeType.File || attributes.Id != id || file is not { } host)
            return StaleOrSuperseded(id);
        target = host;
        return FsStatus.Ok;
    }

    /// <summary>
    /// Opens a file to write: the descriptor kept since the server created it, or the file at its path; either must be
    /// the file the change targets.
    /// </summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="path">Its path, resolved under the caller's locks.</param>
    /// <param name="target">The file the change targets (<see cref="TryGetTarget"/>).</param>
    /// <returns>A descriptor to dispose once, with no handle if it isn't open on the target.</returns>
    [SuppressMessage("Reliability", "CA2000", Justification = "Returned to the caller, which disposes it")]
    private WriteHandle OpenToWrite(ulong id, string path, FileStat target)
    {
        if (Descriptors.TryLease(id, out var lease))
        {
            if (IsTarget(lease.Handle, target))
                return new WriteHandle(lease.Handle, lease, isLeased: true);
            lease.Dispose();
            return default;
        }

        // Opening to write can move the change time itself, as an overlay copies a lower layer's file up, keeping its
        // inode; so can the owner override, which gives write access for as long as it takes to open and puts the mode
        // back. So the file is first opened to read and checked to be the target, and the descriptor opened to write
        // is checked by device and inode against it, as the one open to read holds the file's inode meanwhile.
        using var reader = VerifiedFile(Native.OpenRegularNoFollow(path), target);
        if (reader is null)
            return default;
        var mode = target.Mode;
        var isOverride = (mode & OwnerWrite) == 0;
        if (isOverride)
            Native.SetMode(reader, (UnixFileMode)(mode | OwnerWrite));
        SafeFileHandle? writer = null;
        try
        {
            BeforeOpenToWrite?.Invoke(path);
            writer = Verified(Native.OpenRegularNoFollowForWriting(path), target.File);
            return new WriteHandle(writer, default, false);
        }
        finally
        {
            if (isOverride)
                RestoreMode(reader, mode, writer);
        }
    }

    /// <summary>
    /// Puts back the mode the owner override changed. If it can't, the descriptor opened to write meanwhile is closed,
    /// so nothing is written to a file left writable, and the failure is thrown.
    /// </summary>
    /// <param name="reader">The file, open to read.</param>
    /// <param name="mode">Its mode before the override.</param>
    /// <param name="writer">The descriptor the override opened to write, or null if none.</param>
    private void RestoreMode(SafeFileHandle reader, uint mode, SafeFileHandle? writer)
    {
        try
        {
            BeforeModeRestored?.Invoke(writer);
            Native.SetMode(reader, (UnixFileMode)mode);
        }
        catch
        {
            writer?.Dispose();
            throw;
        }
    }

    /// <summary>Opens a regular file to change its mode or times, checked to be the file the change targets.</summary>
    /// <returns>The descriptor, which the caller owns, or null if the path holds anything else.</returns>
    private SafeFileHandle? OpenToChangeAttributes(string path, FileStat target) =>
        VerifiedFile(Native.OpenRegularNoFollow(path), target);

    /// <summary>
    /// Opens a directory to change its mode or times, checked to be the one with the device and inode lstat found.
    /// </summary>
    /// <returns>The descriptor, which the caller owns, or null if the path holds anything else.</returns>
    private static SafeFileHandle? OpenDirectoryToChange(string path, FileId fileId) =>
        Verified(Native.OpenDirectoryNoFollow(path), fileId);

    /// <summary>Keeps a descriptor only if it's open on the file a change targets.</summary>
    /// <returns>The descriptor, which the caller owns, or null, having closed it.</returns>
    private SafeFileHandle? VerifiedFile(SafeFileHandle? opened, FileStat target)
    {
        if (opened is null || IsTarget(opened, target))
            return opened;
        opened.Dispose();
        return null;
    }

    /// <summary>
    /// Tells whether an open regular file is the one a change targets, as the export's IDs tell files apart
    /// (<see cref="NodeIds.IsSameFile"/>). One that can't be stat'ed isn't known to be, and is refused like one that
    /// isn't.
    /// </summary>
    private bool IsTarget(SafeFileHandle file, FileStat target)
    {
        try
        {
            return Ids.IsSameFile(target, Native.StatOf(file));
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Keeps a descriptor only if it's open on a file with the given device and inode.</summary>
    /// <returns>The descriptor, which the caller owns, or null, having closed it.</returns>
    private static SafeFileHandle? Verified(SafeFileHandle? opened, FileId fileId)
    {
        if (opened is null)
            return null;
        try
        {
            if (Native.FileIdOf(opened) == fileId)
                return opened;
        }
        catch (IOException)
        {
            // Not known to be the file: refused like one that isn't.
        }

        opened.Dispose();
        return null;
    }

    private static void ApplyModeAndTimes(SafeFileHandle handle, FsSetAttributes set)
    {
        if (set.Mode is { } mode)
            Native.SetMode(handle, (UnixFileMode)mode);
        if (set.ATime is { } atime)
            File.SetLastAccessTimeUtc(handle, atime);
        if (set.MTime is { } mtime)
            File.SetLastWriteTimeUtc(handle, mtime);
    }

    /// <summary>Tells whether a directory that couldn't be removed still has entries.</summary>
    private static bool HasEntries(string path)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Tells whether text is well-formed UTF-16, so it has one spelling in UTF-8 on the host.</summary>
    private static bool IsWellFormed(string text)
    {
        var rest = text.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out _, out var used) is not System.Buffers.OperationStatus.Done)
                return false;
            rest = rest[used..];
        }
        return true;
    }

    /// <summary>Gets a path in the export relative to the root, with '/' between names; "" for the root.</summary>
    private string RelativeOf(string path) => path.Length == Root.Length ? "" : path[(Root.Length + 1)..];

    /// <summary>Checks a mode a change would give a file or directory for setuid and setgid.</summary>
    /// <returns>
    /// Null if it's allowed: neither bit, or setgid on a directory, where it only makes new entries take the
    /// directory's group (Git sets it for core.sharedRepository).
    /// </returns>
    /// <remarks>
    /// The host's file is the host user's, so a program the agent marked setuid or setgid would run with that user's
    /// IDs for whoever else on the host runs it.
    /// </remarks>
    private static string? RefusalOfSpecialBits(uint mode, bool isDirectory)
    {
        if ((mode & SetUserId) != 0)
            return "setuid, which would run the file as its host owner";
        return !isDirectory && (mode & SetGroupId) != 0
            ? "setgid on a file, which would run it with its host group"
            : null;
    }

    private static FsChange Refuse(string relative, string reason) =>
        new(FsStatus.Refused, default, new FsRefusal(relative, reason));

    /// <summary>A write descriptor, kept or opened for one change, released when disposed.</summary>
    /// <remarks>Dispose it once. A default instance has no handle and releases nothing.</remarks>
    private readonly struct WriteHandle(SafeFileHandle? handle, WriteDescriptors.Lease lease, bool isLeased)
        : IDisposable
    {
        /// <summary>Gets the descriptor, or null if none could be opened on the file.</summary>
        public SafeFileHandle? Handle => handle;

        public void Dispose()
        {
            if (isLeased)
                lease.Dispose();
            else
                handle?.Dispose();
        }
    }
}

/// <summary>The outcome of a write.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Count">The bytes written.</param>
/// <param name="Refusal">
/// Why the rules refused it, when the status is <see cref="FsStatus.Refused"/>; null for any other status.
/// </param>
internal readonly record struct WriteResult(FsStatus Status, int Count, FsRefusal? Refusal = null);

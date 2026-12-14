using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Pen.Shared.Control;

namespace Pen.Proxy.GitFilter.Fuse;

/// <remarks>
/// <para>
/// Each request is answered from the export, by the node ID the kernel names (the export's IDs, the root's 1), with
/// the caller from the request's header reported as the owner. A change the export's rules refuse is answered EACCES
/// at the call that asked for it, and published. A file opened to write is checked then, so a file no write to which
/// is allowed fails at open(), and each write is checked again, its content included, so a content refusal fails at
/// write(). The kernel truncates by SETATTR, checked like a write.
/// </para>
/// <para>
/// A read-only open holds what it opened (<see cref="FuseOpenFile"/>): the snapshot version its ID answers for
/// (<see cref="ExportFileSystem.Open"/>), or else the host's file, opened and checked as a read is
/// (<see cref="ExportFileSystem.OpenToReadAsync"/>). Its reads and its fstat (GETATTR with the open file's handle, or
/// without one once the ID no longer resolves) answer from what was opened, even once the path is removed or has a
/// newer file, so another Git process's gc can replace a pack or commit-graph a reader has open or mapped. A lookup
/// then gives the path a new ID (<see cref="NodeIds.TryIdOfFile"/>), so the kernel never caches two files' pages under
/// one. An open to write reads and writes what's at the path, by its ID. A lookup meanwhile that gives the path a new
/// ID, for a new snapshot version or a file the host replaced or changed, supersedes that ID, so the open file's later
/// writes fail with ESTALE rather than reach a file it didn't open.
/// </para>
/// <para>
/// CREATE without O_EXCL of a name another creator made first opens the file there, as open(2) does: looked up,
/// checked as OPEN checks it, and with O_TRUNC truncated as SETATTR truncates.
/// </para>
/// <para>
/// Hard links are left to the export, which allows none, and a rename that exchanges two names
/// (RENAME_EXCHANGE) or leaves a whiteout is refused with EINVAL: it would put a file in place unchecked. Locks,
/// extended attributes, fallocate, copy_file_range, O_TMPFILE and the like answer ENOSYS, which the kernel takes as
/// unsupported (keeping locks local), and nothing but regular files, directories and symlinks can be made.
/// </para>
/// </remarks>
internal sealed partial class FuseServer
{
    private const uint AccessModeMask = 3;
    private const uint ReadOnly = 0;
    private const uint FileTypeMask = 0xF000;
    private const uint RegularFileType = 0x8000;
    private const uint DirectoryType = 0x4000;
    private const uint SymlinkType = 0xA000;
    private const uint PermissionMask = 0xFFF;

    private const uint CreateExclusive = 0x80;
    private const uint Truncate = 0x200;

    private const uint RenameNoReplace = 1;

    private const uint SetMode = 1 << 0;
    private const uint SetUid = 1 << 1;
    private const uint SetGid = 1 << 2;
    private const uint SetSize = 1 << 3;
    private const uint SetATime = 1 << 4;
    private const uint SetMTime = 1 << 5;
    private const uint SetATimeNow = 1 << 7;
    private const uint SetMTimeNow = 1 << 8;

    private const uint ReadAccess = 4;
    private const uint WriteAccess = 2;
    private const uint ExecuteAccess = 1;

    private const uint DirentDirectory = 4;
    private const uint DirentRegular = 8;
    private const uint DirentSymlink = 10;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask DispatchAsync(FuseLayout.InHeader header, Memory<byte> body, Memory<byte> reply)
    {
        var opcode = (FuseOpcode)header.Opcode;
        if (opcode == FuseOpcode.Init)
        {
            await InitAsync(header, body);
            return;
        }

        if (!_isInitialized)
        {
            if (HasReply(opcode))
                await ReplyErrorAsync(header.Unique, LinuxErrno.EIO);
            return;
        }

        var caller = new FsCaller(header.Uid, header.Gid);
        switch (opcode)
        {
            case FuseOpcode.Lookup:
                await LookupAsync(header, body, caller);
                break;
            case FuseOpcode.Forget:
                Forget(header, body.Span);
                break;
            case FuseOpcode.BatchForget:
                BatchForget(body.Span);
                break;
            case FuseOpcode.GetAttr:
                await GetAttrAsync(header, body, caller);
                break;
            case FuseOpcode.SetAttr:
                await SetAttrAsync(header, body, caller);
                break;
            case FuseOpcode.ReadLink:
                await ReadLinkAsync(header);
                break;
            case FuseOpcode.Symlink:
                await SymlinkAsync(header, body, caller);
                break;
            case FuseOpcode.Mknod:
                await MknodAsync(header, body, caller);
                break;
            case FuseOpcode.Mkdir:
                await MkdirAsync(header, body, caller);
                break;
            case FuseOpcode.Unlink:
                await RemoveAsync(header, body, caller, isDirectory: false);
                break;
            case FuseOpcode.Rmdir:
                await RemoveAsync(header, body, caller, isDirectory: true);
                break;
            case FuseOpcode.Rename:
                await RenameAsync(header, body, caller, isRename2: false);
                break;
            case FuseOpcode.Rename2:
                await RenameAsync(header, body, caller, isRename2: true);
                break;
            case FuseOpcode.Link:
                await LinkAsync(header, body);
                break;
            case FuseOpcode.Open:
                await OpenAsync(header, body, caller);
                break;
            case FuseOpcode.Read:
                await ReadAsync(header, body, reply);
                break;
            case FuseOpcode.Write:
                await WriteAsync(header, body);
                break;
            case FuseOpcode.Statfs:
                await StatfsAsync(header);
                break;
            case FuseOpcode.Release:
                await ReleaseAsync(header, body);
                break;
            case FuseOpcode.Create:
                await CreateAsync(header, body, caller);
                break;
            case FuseOpcode.OpenDir:
                await OpenDirAsync(header, caller);
                break;
            case FuseOpcode.ReadDir:
                await ReadDirAsync(header, body, caller, reply);
                break;
            case FuseOpcode.Access:
                await AccessAsync(header, body, caller);
                break;
            case FuseOpcode.Fsync:
                await FsyncAsync(header, body);
                break;
            case FuseOpcode.FsyncDir:
                await ReplyErrorAsync(header.Unique, LinuxErrno.Of(await _export.SyncAsync(header.NodeId)));
                break;

            // Nothing to do: writes reach the host as they're made, and directories hold nothing open.
            case FuseOpcode.Flush or FuseOpcode.ReleaseDir or FuseOpcode.Destroy:
                await ReplyErrorAsync(header.Unique, 0);
                break;

            // No reply: requests already answered aren't cut short, and no notification is ever sent.
            case FuseOpcode.Interrupt or FuseOpcode.NotifyReply:
                break;
            default:
                await ReplyErrorAsync(header.Unique, LinuxErrno.ENOSYS);
                break;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask LookupAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        if (!TryReadName(body.Span, out var name, out _))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        var found = await _export.LookupAsync(header.NodeId, name, caller);
        if (found.Status != FsStatus.Ok)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(found.Status));
            return;
        }

        // The lookup counted a reference the kernel never got.
        if (!await ReplyAsync(header.Unique, EntryOf(found.Value)))
            _export.Forget(found.Value.Id, 1);
    }

    private void Forget(FuseLayout.InHeader header, ReadOnlySpan<byte> body)
    {
        if (TryRead<FuseLayout.ForgetIn>(body, out var forget))
            _export.Forget(header.NodeId, forget.NLookup);
    }

    private void BatchForget(ReadOnlySpan<byte> body)
    {
        if (!TryRead<FuseLayout.BatchForgetIn>(body, out var batch))
            return;
        var entries = body[Unsafe.SizeOf<FuseLayout.BatchForgetIn>()..];
        var size = Unsafe.SizeOf<FuseLayout.ForgetOne>();
        var count = Math.Min(batch.Count, (uint)(entries.Length / size));
        for (var i = 0; i < (int)count; i++)
        {
            var one = MemoryMarshal.Read<FuseLayout.ForgetOne>(entries[(i * size)..]);
            _export.Forget(one.NodeId, one.NLookup);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask GetAttrAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        // fstat of a file opened to read answers from what it opened: a snapshot version or the host's file.
        var open = default(FuseOpenFile);
        if (TryRead<FuseLayout.GetAttrIn>(body.Span, out var input)
            && (input.Flags & FuseLayout.GetAttrFh) != 0
            && Files.TryGet(input.Fh, out var held)
            && held.Id == header.NodeId)
        {
            open = held;
        }

        var found = open.File is { } file
            ? ExportFileSystem.GetAttributes(file, open.Id, caller)
            : await _export.GetAttrAsync(header.NodeId, open.Snapshot, caller);

        // fstat(2) doesn't name the open file, so an ID whose path has another file now, or none, answers from a
        // host file a read-only open holds on it.
        if (found.Status is FsStatus.Superseded or FsStatus.Stale && Files.TryFindHeld(header.NodeId, out var kept))
            found = ExportFileSystem.GetAttributes(kept, header.NodeId, caller);
        if (found.Status != FsStatus.Ok)
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(found.Status));
        else
            await ReplyAsync(header.Unique, AttrOutOf(found.Value));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SetAttrAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        if (!TryRead<FuseLayout.SetAttrIn>(body.Span, out var input))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        // Every file is reported as the caller's, so only a change of owner to the caller is no change at all.
        if (((input.Valid & SetUid) != 0 && input.Uid != caller.Uid)
            || ((input.Valid & SetGid) != 0 && input.Gid != caller.Gid))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EPERM);
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        if (!TryGetTime(input.Valid, SetATime, SetATimeNow, input.ATime, input.ATimeNsec, now, out var atime)
            || !TryGetTime(input.Valid, SetMTime, SetMTimeNow, input.MTime, input.MTimeNsec, now, out var mtime))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        var set = new FsSetAttributes(
            (input.Valid & SetMode) != 0 ? input.Mode & PermissionMask : null,
            (input.Valid & SetSize) != 0 ? (long)input.Size : null,
            atime,
            mtime);
        var change = await _export.SetAttrAsync(header.NodeId, set, caller);
        Publish(GitChange.SetAttributes, change.Refusal);
        if (change.Status != FsStatus.Ok)
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(change.Status));
        else
            await ReplyAsync(header.Unique, AttrOutOf(change.Attributes));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReadLinkAsync(FuseLayout.InHeader header)
    {
        var link = await _export.ReadLinkAsync(header.NodeId);
        if (link.Status != FsStatus.Ok)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(link.Status));
            return;
        }

        var length = OutHeaderSize + Encoding.UTF8.GetByteCount(link.Value);
        var reply = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Encoding.UTF8.GetBytes(link.Value, reply.AsSpan(OutHeaderSize));
            WriteHeader(reply, length, 0, header.Unique);
            await SendAsync(reply.AsMemory(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SymlinkAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        if (!TryReadName(body.Span, out var name, out var used)
            || !TryReadName(body.Span[used..], out var target, out _))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        var change = await _export.MakeSymlinkAsync(header.NodeId, name, target, caller);
        await ReplyNewEntryAsync(header, change, GitChange.MakeSymlink);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask MknodAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        var fixedSize = Unsafe.SizeOf<FuseLayout.MknodIn>();
        if (!TryRead<FuseLayout.MknodIn>(body.Span, out var input)
            || !TryReadName(body.Span[fixedSize..], out var name, out _))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        // Only a regular file, made as CREATE makes one; never a device, FIFO or socket.
        if ((input.Mode & FileTypeMask) != RegularFileType)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EPERM);
            return;
        }

        var change = await _export.CreateAsync(header.NodeId, name, input.Mode & PermissionMask, caller);
        await ReplyNewEntryAsync(header, change, GitChange.Create);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask MkdirAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        var fixedSize = Unsafe.SizeOf<FuseLayout.MkdirIn>();
        if (!TryRead<FuseLayout.MkdirIn>(body.Span, out var input)
            || !TryReadName(body.Span[fixedSize..], out var name, out _))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        // The kernel has taken the caller's umask off the mode already.
        var change = await _export.MakeDirectoryAsync(header.NodeId, name, input.Mode & PermissionMask, caller);
        await ReplyNewEntryAsync(header, change, GitChange.MakeDirectory);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask RemoveAsync(
        FuseLayout.InHeader header, Memory<byte> body, FsCaller caller, bool isDirectory)
    {
        if (!TryReadName(body.Span, out var name, out _))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        var change = isDirectory
            ? await _export.RemoveDirectoryAsync(header.NodeId, name, caller)
            : await _export.RemoveAsync(header.NodeId, name, caller);
        Publish(isDirectory ? GitChange.RemoveDirectory : GitChange.Remove, change.Refusal);
        await ReplyErrorAsync(header.Unique, LinuxErrno.Of(change.Status));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask RenameAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller, bool isRename2)
    {
        var (isRead, toDirectory, flags, fixedSize) = isRename2
            ? (TryRead<FuseLayout.Rename2In>(body.Span, out var rename2), rename2.NewDir, rename2.Flags,
                Unsafe.SizeOf<FuseLayout.Rename2In>())
            : (TryRead<FuseLayout.RenameIn>(body.Span, out var rename), rename.NewDir, 0u,
                Unsafe.SizeOf<FuseLayout.RenameIn>());

        // RENAME_EXCHANGE and RENAME_WHITEOUT would each put a file in place without the checks a rename gets.
        if (!isRead
            || (flags & ~RenameNoReplace) != 0
            || !TryReadName(body.Span[fixedSize..], out var fromName, out var used)
            || !TryReadName(body.Span[(fixedSize + used)..], out var toName, out _))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        var noReplace = (flags & RenameNoReplace) != 0;
        var change = await _export.RenameAsync(header.NodeId, fromName, toDirectory, toName, caller, noReplace);
        Publish(GitChange.Rename, change.Refusal);
        await ReplyErrorAsync(header.Unique, LinuxErrno.Of(change.Status));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask LinkAsync(FuseLayout.InHeader header, Memory<byte> body)
    {
        var fixedSize = Unsafe.SizeOf<FuseLayout.LinkIn>();
        if (!TryRead<FuseLayout.LinkIn>(body.Span, out var input)
            || !TryReadName(body.Span[fixedSize..], out var name, out _))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        await ReplyNewEntryAsync(header, _export.Link(input.OldNodeId, header.NodeId, name), GitChange.Link);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask OpenAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        if (!TryRead<FuseLayout.OpenIn>(body.Span, out var input) || (input.Flags & AccessModeMask) == AccessModeMask)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        // Room for the open file first, so nothing is opened that can't be kept.
        if (!Files.TryAdd(default, out var handle))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.ENFILE);
            return;
        }

        FsStatus status;
        FuseOpenFile open;
        try
        {
            (status, open) = await OpenNodeAsync(header.NodeId, (input.Flags & AccessModeMask) != ReadOnly, caller);
        }
        catch
        {
            Files.TryRemove(handle, out _);
            throw;
        }

        if (status != FsStatus.Ok)
        {
            Files.TryRemove(handle, out _);
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(status));
            return;
        }

        Files.Set(handle, open);
        if (!await ReplyAsync(header.Unique, new FuseLayout.OpenOut { Fh = handle }))
            Close(handle);
    }

    /// <summary>Opens a file the kernel names: checked to write, or to read on what its ID answers for.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="isWrite">Whether it's opened to write.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>The open file, which the caller keeps or closes, when the status is OK.</returns>
    private async ValueTask<(FsStatus Status, FuseOpenFile Open)> OpenNodeAsync(ulong id, bool isWrite, FsCaller caller)
    {
        if (isWrite)
            return (await CheckOpenToWriteAsync(id, caller), new FuseOpenFile(id, IsWrite: true, Snapshot: 0));

        var snapshot = _export.Open(id);
        if (snapshot != 0)
            return (FsStatus.Ok, new FuseOpenFile(id, IsWrite: false, snapshot));
        var (status, file) = await _export.OpenToReadAsync(id);
        return (status, new FuseOpenFile(id, IsWrite: false, Snapshot: 0, file));
    }

    /// <summary>Checks a file may be opened to write, publishing a refusal.</summary>
    private async ValueTask<FsStatus> CheckOpenToWriteAsync(ulong id, FsCaller caller)
    {
        var check = await _export.CheckOpenToWriteAsync(id, caller);
        Publish(GitChange.Open, check.Refusal);
        return check.Status;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask CreateAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        var fixedSize = Unsafe.SizeOf<FuseLayout.CreateIn>();
        if (!TryRead<FuseLayout.CreateIn>(body.Span, out var input)
            || (input.Flags & AccessModeMask) == AccessModeMask
            || !TryReadName(body.Span[fixedSize..], out var name, out _))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        // Room for the open file first, so a file isn't made that can't be opened.
        if (!Files.TryAdd(default, out var handle))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.ENFILE);
            return;
        }

        FsChange change;
        try
        {
            change = await _export.CreateAsync(header.NodeId, name, input.Mode & PermissionMask, caller);
            Publish(GitChange.Create, change.Refusal);
            if (change.Status == FsStatus.Exists && (input.Flags & CreateExclusive) == 0)
            {
                await OpenCreatedAsync(header, handle, name, input.Flags, caller);
                return;
            }
        }
        catch
        {
            Close(handle);
            throw;
        }

        if (change.Status != FsStatus.Ok)
        {
            Files.TryRemove(handle, out _);
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(change.Status));
            return;
        }

        var id = change.Attributes.Id;
        Files.Set(handle, new FuseOpenFile(id, (input.Flags & AccessModeMask) != ReadOnly, 0));
        _export.CountReference(id);
        if (!await ReplyAsync(header.Unique, EntryOf(change.Attributes), new FuseLayout.OpenOut { Fh = handle }))
        {
            Close(handle);
            _export.Forget(id, 1);
        }
    }

    /// <summary>
    /// Answers a CREATE without O_EXCL of a name another creator made first: opens the file there, as open(2) does.
    /// </summary>
    /// <param name="header">The CREATE's header.</param>
    /// <param name="handle">The handle taken for the open file, not yet given to the kernel.</param>
    /// <param name="name">The name in the directory.</param>
    /// <param name="flags">The CREATE's open flags.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <remarks>
    /// The file is looked up, which counts the reference the reply hands out, given back if no reply hands it out
    /// (an unexpected failure included), and opened as OPEN opens it. O_TRUNC needs a write allowed and truncates
    /// through SETATTR's checks first. A directory there is EISDIR; anything else that isn't a regular file, or a name
    /// gone again, keeps the EEXIST.
    /// </remarks>
    private async ValueTask OpenCreatedAsync(
        FuseLayout.InHeader header, ulong handle, string name, uint flags, FsCaller caller)
    {
        var found = await _export.LookupAsync(header.NodeId, name, caller);
        var id = found.Value.Id;

        // Whether the reference the lookup counted is still to be given back, if the reply doesn't hand it out.
        var isCounted = found.Status == FsStatus.Ok;
        try
        {
            var status = found.Status switch
            {
                FsStatus.Ok when found.Value.Type == FsNodeType.Directory => FsStatus.IsDirectory,
                FsStatus.Ok when found.Value.Type != FsNodeType.File => FsStatus.Exists,
                FsStatus.Ok => FsStatus.Ok,
                _ => FsStatus.Exists,
            };
            var entry = found.Value;
            if (status == FsStatus.Ok && (flags & Truncate) != 0)
            {
                status = await CheckOpenToWriteAsync(id, caller);
                if (status == FsStatus.Ok)
                {
                    var truncated = await _export.SetAttrAsync(id, new FsSetAttributes(Size: 0), caller);
                    Publish(GitChange.SetAttributes, truncated.Refusal);

                    // The reply hands out only the ID the lookup counted, so a file that's another ID's by now is
                    // stale.
                    (status, entry) = truncated.Status == FsStatus.Ok && truncated.Attributes.Id != id
                        ? (FsStatus.Stale, entry)
                        : (truncated.Status, truncated.Attributes);
                }
            }

            // Opened once truncated, so a read-only open holds the file truncated, as open(2) has it.
            var open = default(FuseOpenFile);
            if (status == FsStatus.Ok)
                (status, open) = await OpenNodeAsync(id, (flags & AccessModeMask) != ReadOnly, caller);

            if (status != FsStatus.Ok)
            {
                CloseFile(open);
                Files.TryRemove(handle, out _);
                if (isCounted)
                {
                    isCounted = false;
                    _export.Forget(id, 1);
                }
                await ReplyErrorAsync(header.Unique, LinuxErrno.Of(status));
                return;
            }

            Files.Set(handle, open);
            var isDelivered = await ReplyAsync(header.Unique, EntryOf(entry), new FuseLayout.OpenOut { Fh = handle });
            isCounted = false;
            if (!isDelivered)
            {
                Close(handle);
                _export.Forget(id, 1);
            }
        }
        catch
        {
            if (isCounted)
                _export.Forget(id, 1);
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReadAsync(FuseLayout.InHeader header, Memory<byte> body, Memory<byte> reply)
    {
        if (!TryRead<FuseLayout.ReadIn>(body.Span, out var input) || input.Offset > long.MaxValue)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        if (!Files.TryGet(input.Fh, out var open) || open.Id != header.NodeId)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EBADF);
            return;
        }

        // At most the largest read the kernel sends, and never past the largest offset a file can have, so
        // offset + count can't overflow.
        var offset = (long)input.Offset;
        var count = (int)Math.Min(Math.Min(input.Size, (uint)MaxRead), long.MaxValue - offset);
        var data = reply.Slice(OutHeaderSize, count);
        var read = open.File is { } file
            ? ExportFileSystem.ReadFile(file, offset, data.Span)
            : await ReadByIdAsync(header.NodeId, open.Snapshot, offset, data);
        if (read.Status != FsStatus.Ok)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(read.Status));
            return;
        }

        var length = OutHeaderSize + read.Count;
        WriteHeader(reply.Span, length, 0, header.Unique);
        await SendAsync(reply[..length]);
    }

    /// <summary>
    /// Reads through the export by ID, a snapshot version's or the host's file at the path, in as many reads as the
    /// export's largest takes, so the buffer is filled unless the file ends first.
    /// </summary>
    private async ValueTask<ReadResult> ReadByIdAsync(ulong id, ulong snapshot, long offset, Memory<byte> buffer)
    {
        var filled = 0;
        while (true)
        {
            var chunk = Math.Min(buffer.Length - filled, ExportFileSystem.MaxReadCount);
            var read = await _export.ReadAsync(id, snapshot, offset + filled, buffer.Slice(filled, chunk));
            if (read.Status != FsStatus.Ok)
                return read;
            filled += read.Count;
            if (read.Count < chunk || read.IsEndOfFile || filled == buffer.Length)
                return read with { Count = filled };
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteAsync(FuseLayout.InHeader header, Memory<byte> body)
    {
        var fixedSize = Unsafe.SizeOf<FuseLayout.WriteIn>();
        if (!TryRead<FuseLayout.WriteIn>(body.Span, out var input)
            || input.Size > body.Length - fixedSize
            || input.Offset > long.MaxValue)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        if (!Files.TryGet(input.Fh, out var open) || !open.IsWrite || open.Id != header.NodeId)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EBADF);
            return;
        }

        var data = body.Slice(fixedSize, (int)input.Size);
        var written = await _export.WriteAsync(header.NodeId, (long)input.Offset, data);
        Publish(GitChange.Write, written.Refusal);
        if (written.Status != FsStatus.Ok)
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(written.Status));
        else
            await ReplyAsync(header.Unique, new FuseLayout.WriteOut { Size = (uint)written.Count });
    }

    /// <summary>
    /// Answers with fixed, ample figures: Docker needs STATFS answered to bind the mount, and the host's own would only
    /// tell the agent about it.
    /// </summary>
    private ValueTask<bool> StatfsAsync(FuseLayout.InHeader header)
    {
        const ulong Ample = 1UL << 30;
        var statfs = new FuseLayout.StatfsOut
        {
            Blocks = Ample,
            BFree = Ample,
            BAvail = Ample,
            Files = Ample,
            FFree = Ample,
            BSize = BlockSize,
            NameLen = ExportFileSystem.MaxNameBytes,
            FrSize = BlockSize,
        };
        return ReplyAsync(header.Unique, statfs);
    }

    /// <summary>
    /// Flushes an open file to the host's storage: the host file a read-only open holds, or what's at the path for an
    /// open to write. A snapshot version has nothing on the host to flush.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FsyncAsync(FuseLayout.InHeader header, Memory<byte> body)
    {
        if (!TryRead<FuseLayout.FsyncIn>(body.Span, out var input))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        if (!Files.TryGet(input.Fh, out var open) || open.Id != header.NodeId)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EBADF);
            return;
        }

        var status = open switch
        {
            { File: { } file } => _export.Sync(file),
            { IsWrite: false, Snapshot: not 0 } => FsStatus.Ok,
            _ => await _export.SyncAsync(header.NodeId),
        };
        await ReplyErrorAsync(header.Unique, LinuxErrno.Of(status));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReleaseAsync(FuseLayout.InHeader header, Memory<byte> body)
    {
        if (TryRead<FuseLayout.ReleaseIn>(body.Span, out var input))
            Close(input.Fh);
        await ReplyErrorAsync(header.Unique, 0);
    }

    /// <summary>Forgets an open file and closes what it holds; a handle never given changes nothing.</summary>
    private void Close(ulong handle)
    {
        if (Files.TryRemove(handle, out var open))
            CloseFile(open);
    }

    /// <summary>Gives back an open file's snapshot handle and closes its host descriptor, whichever it holds.
    /// </summary>
    /// <remarks>A read under way on the descriptor keeps it open until it ends: the descriptor isn't reused under it.
    /// </remarks>
    private void CloseFile(FuseOpenFile open)
    {
        _export.Release(open.Snapshot);
        open.File?.Dispose();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask OpenDirAsync(FuseLayout.InHeader header, FsCaller caller)
    {
        var found = await _export.GetAttrAsync(header.NodeId, caller);
        var status = found.Status == FsStatus.Ok && found.Value.Type != FsNodeType.Directory
            ? FsStatus.NotDirectory
            : found.Status;
        if (status != FsStatus.Ok)
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(status));
        else
            await ReplyAsync(header.Unique, default(FuseLayout.OpenOut));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReadDirAsync(
        FuseLayout.InHeader header, Memory<byte> body, FsCaller caller, Memory<byte> reply)
    {
        if (!TryRead<FuseLayout.ReadIn>(body.Span, out var input))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        var size = (int)Math.Min(input.Size, (uint)MaxRead);
        var listing = await _export.ReadDirAsync(
            header.NodeId, input.Offset, Math.Max(1, size / FuseLayout.DirentSize(1)), caller);
        if (listing.Status != FsStatus.Ok)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(listing.Status));
            return;
        }

        var length = WriteDirents(reply.Span[..(OutHeaderSize + size)], listing.Value.Entries);
        WriteHeader(reply.Span, length, 0, header.Unique);
        await SendAsync(reply[..length]);
    }

    /// <summary>Writes as many entries as fit after the reply's header, each padded to 8 bytes with zeros.</summary>
    /// <param name="reply">The reply, the room for its header included.</param>
    /// <param name="entries">The entries; those that don't fit are left for the next READDIR, from the last cookie.
    /// </param>
    /// <returns>The reply's length.</returns>
    internal static int WriteDirents(Span<byte> reply, IReadOnlyList<DirEntry> entries)
    {
        var at = OutHeaderSize;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var nameLength = Encoding.UTF8.GetByteCount(entry.Name);
            var size = FuseLayout.DirentSize(nameLength);
            if (size > reply.Length - at)
                break;
            var slot = reply.Slice(at, size);
            var dirent = new FuseLayout.Dirent
            {
                Ino = entry.Attributes.Id,
                Off = entry.Cookie,
                NameLen = (uint)nameLength,
                Type = entry.Attributes.Type switch
                {
                    FsNodeType.Directory => DirentDirectory,
                    FsNodeType.Symlink => DirentSymlink,
                    _ => DirentRegular,
                },
            };
            MemoryMarshal.Write(slot, in dirent);
            var name = slot[FuseLayout.DirentNameOffset..];
            name.Clear();
            Encoding.UTF8.GetBytes(entry.Name, name);
            at += size;
        }

        return at;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AccessAsync(FuseLayout.InHeader header, Memory<byte> body, FsCaller caller)
    {
        if (!TryRead<FuseLayout.AccessIn>(body.Span, out var input))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EINVAL);
            return;
        }

        var found = await _export.GetAttrAsync(header.NodeId, caller);
        var status = found.Status;
        if (status == FsStatus.Ok)
            status = await CheckAccessAsync(found.Value, input.Mask, caller);
        await ReplyErrorAsync(header.Unique, LinuxErrno.Of(status));
    }

    /// <summary>Answers access(2) as the owner, which every caller is: by the owner's mode bits, and for writing a
    /// file by whether a write would be allowed at all.</summary>
    /// <remarks>
    /// Root reads and writes whatever the bits say and executes what anyone may. A file's own write bit doesn't
    /// count, as the owner may write it anyway; a file no write to which is allowed, the index among them, is refused,
    /// quietly, as nothing was changed.
    /// </remarks>
    private async ValueTask<FsStatus> CheckAccessAsync(FsAttributes attributes, uint mask, FsCaller caller)
    {
        var isRoot = caller.Uid == 0;
        var owner = (attributes.Mode >> 6) & 7;
        var isDirectory = attributes.Type == FsNodeType.Directory;
        if ((mask & ReadAccess) != 0 && !isRoot && (owner & ReadAccess) == 0)
            return FsStatus.AccessDenied;
        if ((mask & ExecuteAccess) != 0 && (isRoot ? (attributes.Mode & 0x49) == 0 && !isDirectory : (owner & 1) == 0))
            return FsStatus.AccessDenied;
        if ((mask & WriteAccess) == 0)
            return FsStatus.Ok;
        if (isDirectory)
            return isRoot || (owner & WriteAccess) != 0 ? FsStatus.Ok : FsStatus.AccessDenied;
        if (attributes.Type != FsNodeType.File)
            return FsStatus.Ok;
        var check = await _export.CheckOpenToWriteAsync(attributes.Id, caller);
        return check.Status;
    }

    /// <summary>Replies to a change that made an entry (MKNOD, MKDIR, SYMLINK, LINK), counting the reference.</summary>
    private async ValueTask ReplyNewEntryAsync(FuseLayout.InHeader header, FsChange change, GitChange operation)
    {
        Publish(operation, change.Refusal);
        if (change.Status != FsStatus.Ok)
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.Of(change.Status));
            return;
        }

        var id = change.Attributes.Id;
        _export.CountReference(id);
        if (!await ReplyAsync(header.Unique, EntryOf(change.Attributes)))
            _export.Forget(id, 1);
    }

    /// <summary>Reads a name ending in NUL, as well-formed UTF-8.</summary>
    /// <param name="span">Where the name starts.</param>
    /// <param name="name">The name, when the result is true; the export checks what it may be.</param>
    /// <param name="used">The bytes it took, its NUL included.</param>
    private static bool TryReadName(ReadOnlySpan<byte> span, out string name, out int used)
    {
        var end = span.IndexOf((byte)0);
        used = end + 1;
        if (end < 0 || !Utf8.IsValid(span[..end]))
        {
            name = "";
            return false;
        }

        name = Encoding.UTF8.GetString(span[..end]);
        return true;
    }

    /// <summary>Gets the time SETATTR sets, if it sets one.</summary>
    /// <param name="valid">SETATTR's bits saying what it sets.</param>
    /// <param name="setBit">The bit saying it sets this time to <paramref name="seconds"/>.</param>
    /// <param name="nowBit">The bit saying it sets this time to now.</param>
    /// <param name="seconds">Seconds since the Unix epoch, signed.</param>
    /// <param name="nanoseconds">Nanoseconds after them.</param>
    /// <param name="now">The time now, UTC.</param>
    /// <param name="time">The time to set, or null to leave it.</param>
    /// <returns>False for a time .NET can't hold: before year 1 or after year 9999.</returns>
    private static bool TryGetTime(
        uint valid, uint setBit, uint nowBit, ulong seconds, uint nanoseconds, DateTime now, out DateTime? time)
    {
        time = null;
        if ((valid & nowBit) != 0)
        {
            time = now;
            return true;
        }

        if ((valid & setBit) == 0)
            return true;
        var since = (long)seconds;
        var earliest = (DateTime.MinValue - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond;
        var latest = (DateTime.MaxValue - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond;
        if (since < earliest || since >= latest || nanoseconds >= 1_000_000_000)
            return false;
        time = DateTime.UnixEpoch.AddTicks((since * TimeSpan.TicksPerSecond) + (nanoseconds / 100));
        return true;
    }

    /// <summary>Gets an entry reply: the node, valid for no time, and its attributes.</summary>
    internal static FuseLayout.EntryOut EntryOf(in FsAttributes attributes) =>
        new() { NodeId = attributes.Id, Attr = AttrOf(attributes) };

    /// <summary>Gets an attributes reply, valid for no time.</summary>
    internal static FuseLayout.AttrOut AttrOutOf(in FsAttributes attributes) => new() { Attr = AttrOf(attributes) };

    /// <summary>Gets a file's attributes as FUSE reports them, with the caller as its owner.</summary>
    /// <remarks>.NET has no change time, so the modification time stands in for it.</remarks>
    internal static FuseLayout.Attr AttrOf(in FsAttributes attributes)
    {
        var (aSeconds, aNanoseconds) = UnixTimeOf(attributes.ATime);
        var (mSeconds, mNanoseconds) = UnixTimeOf(attributes.MTime);
        var type = attributes.Type switch
        {
            FsNodeType.Directory => DirectoryType,
            FsNodeType.Symlink => SymlinkType,
            _ => RegularFileType,
        };
        return new FuseLayout.Attr
        {
            Ino = attributes.Id,
            Size = (ulong)attributes.Size,
            Blocks = (ulong)((attributes.Size + 511) / 512),
            ATime = (ulong)aSeconds,
            MTime = (ulong)mSeconds,
            CTime = (ulong)mSeconds,
            ATimeNsec = aNanoseconds,
            MTimeNsec = mNanoseconds,
            CTimeNsec = mNanoseconds,
            Mode = type | (attributes.Mode & PermissionMask),
            NLink = attributes.LinkCount,
            Uid = attributes.Owner.Uid,
            Gid = attributes.Owner.Gid,
            BlkSize = BlockSize,
        };
    }

    /// <summary>Splits a UTC time into whole seconds since the Unix epoch (rounded down) and nanoseconds.</summary>
    private static (long Seconds, uint Nanoseconds) UnixTimeOf(DateTime time)
    {
        var ticks = (time - DateTime.UnixEpoch).Ticks;
        var seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var rest);
        if (rest < 0)
        {
            seconds--;
            rest += TimeSpan.TicksPerSecond;
        }
        return (seconds, (uint)(rest * 100));
    }
}

using Pen.Proxy.Platform;
using Pen.Shared.Git;

namespace Pen.Proxy.GitFilter;

/// <remarks>
/// <para>
/// Renames. Each is checked against <see cref="Policy"/> by both its paths (<see cref="Policy.CheckRename"/>), and by
/// what its target is:
/// </para>
/// <list type="bullet">
/// <item>
/// A git dir's index: the new index must pass <see cref="IndexCheck"/>. Once it's in place, the index's path gets a
/// new ID for it (<see cref="NodeIds.TryNewVersion"/>) and the bytes checked are its snapshot
/// (<see cref="FileSnapshots.Placed"/>). A rename of or onto any other snapshot file retires its current version.
/// </item>
/// <item>A file with a content rule: what's moved there must pass it whole.</item>
/// <item>
/// A loose object, a file in one of a git dir's objects/ fan-out directories: its path mustn't be retired (compared
/// ignoring case), and a file there the server didn't create in this run can't be replaced, since Git never
/// replaces an object. Moving a loose object the server didn't create away retires its path, as removing it does. An
/// object the server created stays writable once it's renamed into place. Other files in objects/ (packs, indexes,
/// graphs) may be replaced, as Git does when it rewrites them.
/// </item>
/// </list>
/// <para>
/// A file in a git dir's objects/ that the server didn't create can't be moved out of objects/: Git never does, and it
/// can't be written anywhere in objects/, where it stays. A file may be another repo's too, as a local clone
/// hard-links its objects and packs, so one written under another name would change that repo's.
/// </para>
/// <para>
/// A rename takes the gate shared, or exclusive when its source or target is a directory or symlink, and the stripes
/// of its source, its target and the target's directory (<see cref="ResolveRenameLockedAsync"/>). It holds them from
/// its checks until the IDs and caches record it, so the file checked is the file moved, the file it replaces is the
/// one read, and no other change through the server comes between.
/// </para>
/// <para>
/// A rename onto a git dir's index also takes the export's index turn, after the gate and stripes, and holds it until
/// it returns. Only one index check per export runs at a time, so the indexes read whole (the new one and the one it
/// replaces, each up to <see cref="Configuration.GitFilterOptions.MaxIndexSize"/>) are held for one rename at a
/// time, however many git dirs the agent renames onto at once. Its holder waits on nothing else, so it can't deadlock
/// with the gate or stripes.
/// </para>
/// <para>
/// The host's rename is made between descriptors of the two directories, opened without following a symlink at their
/// names and checked to be the directories resolved, by device and inode. Just before it, the source must still be
/// the file checked, by device and inode. So a directory the host swaps for a symlink isn't followed, and a file the
/// host puts in the source's place isn't moved unchecked.
/// </para>
/// </remarks>
internal sealed partial class ExportFileSystem
{
    /// <summary>The largest index a rename may put in place, in bytes.</summary>
    private readonly int _maxIndexSize;

    /// <summary>What reads the files a rename checks.</summary>
    private readonly IGitDirFiles _files;

    /// <summary>The index turn: held by the one rename onto a git dir's index that may check it.</summary>
    private readonly SemaphoreSlim _indexTurn = new(1, 1);

    /// <summary>
    /// Gets or sets what a rename runs with its target's path, with the gate and its stripes held, once it has
    /// opened the two directories and before it checks the source again and renames it. Null but in tests, which use
    /// it to change the host there.
    /// </summary>
    internal Func<string, ValueTask>? BeforeRenameAt { get; set; }

    /// <summary>Renames a file, directory or symlink, replacing what the target holds.</summary>
    /// <param name="fromDirectoryId">The ID of the source's directory.</param>
    /// <param name="fromName">The source's name, as spelled on disk.</param>
    /// <param name="toDirectoryId">The ID of the target's directory.</param>
    /// <param name="toName">The target's name.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>
    /// The moved entry's attributes at its new path, when the status is <see cref="FsStatus.Ok"/>.
    /// </returns>
    /// <remarks>
    /// As rename(2) does, a file can't replace a directory nor a directory anything else, a directory replaced must be
    /// empty, a directory can't move into itself, and nothing changes when both names are already the same file.
    /// </remarks>
    public async ValueTask<FsChange> RenameAsync(
        ulong fromDirectoryId, string fromName, ulong toDirectoryId, string toName, FsCaller caller)
    {
        if (!IsWellFormed(fromName) || !IsWellFormed(toName))
            return new(FsStatus.Invalid, default);

        // Whether either end is a directory or symlink is found with the gate held shared. If one is, the gate is
        // let go, taken exclusive, and everything is checked again.
        var isExclusive = false;
        while (true)
        {
            using var gate = isExclusive ? await Gate.ExclusiveAsync() : await Gate.SharedAsync();
            var resolved = await ResolveRenameLockedAsync(fromDirectoryId, fromName, toDirectoryId, toName, caller);
            using var locks = resolved.Locks;
            if (resolved.Status != FsStatus.Ok)
                return new(resolved.Status, default);
            if (await RenameLockedAsync(resolved, fromName, toName, caller, isExclusive) is { } change)
                return change;
            isExclusive = true;
        }
    }

    /// <summary>Checks and makes a rename whose directories are resolved, with the gate and stripes held.</summary>
    /// <returns>Null if either end is a directory or symlink and the gate isn't held exclusive.</returns>
    private async ValueTask<FsChange?> RenameLockedAsync(
        ResolvedRename resolved, string fromName, string toName, FsCaller caller, bool isExclusive)
    {
        var fromPath = Path.Join(resolved.FromDirectory, fromName);
        var toPath = Path.Join(resolved.ToDirectory, toName);

        // On a file system that folds names, another spelling would move the entry under its own.
        var status = FoldsNames
            ? CheckSpelling(resolved.FromDirectory, resolved.FromAttributes, fromName)
            : FsStatus.Ok;
        var source = default(FsAttributes);
        if (status == FsStatus.Ok)
            status = TryStat(fromPath, caller, out source);
        if (status != FsStatus.Ok)
            return new(status, default);

        var fromRelative = RelativeOf(fromPath);
        var toRelative = RelativeOf(toPath);
        var isDirectory = source.Type == FsNodeType.Directory;
        var check = source.Type == FsNodeType.Symlink
            ? Policy.CheckRenameSymlink(fromRelative, toRelative)
            : Policy.CheckRename(fromRelative, toRelative, isDirectory);
        if (check.Refusal is { } refusal)
            return Refuse(toRelative, refusal);

        status = CheckNewName(resolved.ToDirectory, resolved.ToAttributes, toName);
        if (status != FsStatus.Ok)
            return new(status, default);
        status = TryStat(toPath, caller, out var target);
        if (status is not (FsStatus.Ok or FsStatus.NotFound))
            return new(status, default);
        FsAttributes? replaced = status == FsStatus.Ok ? target : null;
        if (!isExclusive && (source.Type != FsNodeType.File || replaced is { Type: not FsNodeType.File }))
            return null;
        if (fromPath == toPath)
            return new(FsStatus.Ok, source);

        status = CheckTypes(source, replaced, fromPath, resolved.ToDirectory);
        if (status != FsStatus.Ok)
            return new(status, default);

        // A file in objects/ the server didn't create stays in objects/, where it can't be written.
        var sourceCheck = Policy.Check(fromRelative, isDirectory: false);
        var isExistingObject = source.Type == FsNodeType.File
            && sourceCheck.IsInObjects
            && !_createdObjects.ContainsKey(source.Id);
        if (isExistingObject && !check.IsInObjects)
        {
            return Refuse(
                toRelative,
                $"from {fromRelative}: a file in objects/ the server didn't create in this session, which git never " +
                "moves out of objects/");
        }
        if (RefusalOfObjectTarget(check, toRelative, replaced) is { } objectRefusal)
            return Refuse(toRelative, objectRefusal);
        if (!Native.TryGetFileId(fromPath, out var sourceFile)
            || !Native.TryGetFileId(resolved.FromDirectory, out var fromDirectoryFile)
            || !Native.TryGetFileId(resolved.ToDirectory, out var toDirectoryFile))
        {
            return new(FsStatus.Io, default);
        }

        // Both names are one file already, so rename(2) would leave both.
        if (replaced is not null && Native.TryGetFileId(toPath, out var targetFile) && targetFile == sourceFile)
            return new(FsStatus.Ok, source);

        using var indexTurn = check.IsIndex ? await TakeIndexTurnAsync() : default;
        CheckedContent? content = null;
        if (check.IsIndex || check.HasContentRule)
        {
            content = CheckContent(fromPath, sourceFile, check, out var contentStatus, out var contentRefusal);
            if (contentRefusal is not null)
                return Refuse(toRelative, contentRefusal);
            if (contentStatus != FsStatus.Ok)
                return new(contentStatus, default);
        }

        if (BeforeChange is { } beforeChange)
            await beforeChange(toPath);

        // A checked index's snapshot takes over from the one it replaces when it's placed.
        Snapshots.Retire(fromPath);
        if (content is not { Index: not null })
            Snapshots.Retire(toPath);
        status = await RenameOnHostAsync(resolved, fromName, toName, sourceFile, (fromDirectoryFile, toDirectoryFile));
        if (status != FsStatus.Ok)
            return new(status, default);

        RecordRename(resolved, source, replaced, isExistingObject && IsLooseObject(sourceCheck) ? fromRelative : null);
        if (content is { Index: { } checkedIndex, GitDir: { } gitDir })
        {
            Indexes.Placed(gitDir, content.Key, checkedIndex);
            PlaceVersion(fromPath, toPath, source, replaced, content.Bytes);
        }
        else
        {
            Ids.Moved(source.Id, fromPath, toPath);
        }

        status = TryStat(toPath, caller, out var after);
        return status == FsStatus.Ok ? new(FsStatus.Ok, after) : new(status, default);
    }

    /// <summary>Checks that a rename's source can take its target's place, as rename(2) requires.</summary>
    private static FsStatus CheckTypes(
        FsAttributes source, FsAttributes? replaced, string fromPath, string toDirectory)
    {
        var isDirectory = source.Type == FsNodeType.Directory;
        var isIntoItself = toDirectory == fromPath
            || toDirectory.StartsWith(fromPath + "/", StringComparison.Ordinal);
        if (isDirectory && isIntoItself)
            return FsStatus.Invalid;
        if (replaced is not { } target)
            return FsStatus.Ok;
        if (target.Type == FsNodeType.Directory && !isDirectory)
            return FsStatus.IsDirectory;
        return target.Type != FsNodeType.Directory && isDirectory ? FsStatus.NotDirectory : FsStatus.Ok;
    }

    /// <summary>Finds why a rename onto a loose object's path is refused.</summary>
    /// <param name="check">The target's check.</param>
    /// <param name="toRelative">The target's path relative to the root.</param>
    /// <param name="replaced">What the target holds, if anything.</param>
    /// <returns>Null if it's allowed.</returns>
    private string? RefusalOfObjectTarget(PathCheck check, string toRelative, FsAttributes? replaced)
    {
        if (!IsLooseObject(check))
            return null;
        if (_retiredObjects.ContainsKey(toRelative))
            return "an object removed or moved away in this session, which a file renamed there would replace";
        if (replaced is { } target && !_createdObjects.ContainsKey(target.Id))
            return "an object the server didn't create in this session, and git never replaces one";
        return null;
    }

    /// <summary>Waits for the export's index turn.</summary>
    /// <returns>The turn, given back by disposing it once.</returns>
    private async ValueTask<PathLocks.Held> TakeIndexTurnAsync()
    {
        await _indexTurn.WaitAsync();
        return new PathLocks.Held(_indexTurn, null, null);
    }

    /// <summary>
    /// Tells whether an allowed path in a git dir is a loose object's: a file in one of objects/' two-hex-digit
    /// fan-out directories.
    /// </summary>
    private static bool IsLooseObject(PathCheck check) =>
        check.IsInObjects
        && check.InGitDir.Split('/') is ["objects", var fanOut, _]
        && fanOut.Length == 2
        && char.IsAsciiHexDigit(fanOut[0])
        && char.IsAsciiHexDigit(fanOut[1]);

    /// <summary>
    /// Reads a rename's source whole and checks it against the target's content rule, or as a new index.
    /// </summary>
    /// <param name="path">The source's path.</param>
    /// <param name="file">The device and inode lstat found there under the locks.</param>
    /// <param name="check">The target's check.</param>
    /// <param name="status">How reading ended.</param>
    /// <param name="refusal">Why the rules refuse what it holds, or null.</param>
    /// <returns>What was read and checked, when the status is OK and there's no refusal.</returns>
    private CheckedContent? CheckContent(
        string path, FileId file, PathCheck check, out FsStatus status, out string? refusal)
    {
        refusal = null;
        byte[]? bytes;
        IndexKey key;
        try
        {
            using var handle = Verified(Native.OpenRegularNoFollow(path), file);
            if (handle is null)
            {
                status = FsStatus.Io;
                return null;
            }
            bytes = _files.Read(handle, check.IsIndex ? _maxIndexSize : GitDirFiles.MaxLength);
            key = IndexCheck.KeyOf(handle);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            status = StatusOf(exception);
            return null;
        }

        status = FsStatus.Ok;
        if (bytes is null)
        {
            refusal = check.IsIndex
                ? "larger than the largest index this checks"
                : "too large for a file git keeps state in";
            return null;
        }
        if (check.HasContentRule && !ContentRules.IsAllowed(check.InGitDir, bytes, out refusal))
            return null;
        if (check is not { IsIndex: true, GitDir: { } gitDir })
            return new CheckedContent(bytes, key, null, null);
        return Indexes.IsAllowed(gitDir, bytes, out var checkedIndex, out refusal)
            ? new CheckedContent(bytes, key, checkedIndex, gitDir)
            : null;
    }

    /// <summary>
    /// Renames on the host, between descriptors of the two directories checked to be the ones resolved, once the
    /// source is checked to be the file that was.
    /// </summary>
    /// <param name="resolved">The rename's directories.</param>
    /// <param name="fromName">The source's name.</param>
    /// <param name="toName">The target's name.</param>
    /// <param name="sourceFile">The source's device and inode, read under the locks.</param>
    /// <param name="directoryFiles">The directories' devices and inodes, read under the locks.</param>
    private async ValueTask<FsStatus> RenameOnHostAsync(
        ResolvedRename resolved,
        string fromName,
        string toName,
        FileId sourceFile,
        (FileId From, FileId To) directoryFiles)
    {
        var isOneDirectory = resolved.FromDirectory == resolved.ToDirectory;
        try
        {
            using var fromDirectory = Verified(
                Native.OpenDirectoryNoFollow(resolved.FromDirectory), directoryFiles.From);
            using var otherDirectory = isOneDirectory
                ? null
                : Verified(Native.OpenDirectoryNoFollow(resolved.ToDirectory), directoryFiles.To);
            var toDirectory = isOneDirectory ? fromDirectory : otherDirectory;
            if (fromDirectory is null || toDirectory is null)
                return FsStatus.Io;
            if (BeforeRenameAt is { } beforeRenameAt)
                await beforeRenameAt(Path.Join(resolved.ToDirectory, toName));
            if (!Native.TryGetFileIdAt(fromDirectory, fromName, out var now) || now != sourceFile)
                return FsStatus.Io;
            return StatusOf(Native.RenameAt(fromDirectory, fromName, toDirectory, toName));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return StatusOf(exception);
        }
    }

    /// <summary>Updates the kept descriptors, listings and objects' records after a rename on the host.</summary>
    /// <param name="resolved">The rename's directories.</param>
    /// <param name="source">What was moved.</param>
    /// <param name="replaced">What the target held, if anything.</param>
    /// <param name="retiredPath">
    /// The source's path relative to the root if it was a loose object the server didn't create, which is retired as
    /// a removal retires it; otherwise null.
    /// </param>
    /// <remarks>
    /// A file the server created in objects/ is recorded by its ID, which moves with it, so it stays writable under
    /// its new name.
    /// </remarks>
    private void RecordRename(
        ResolvedRename resolved, FsAttributes source, FsAttributes? replaced, string? retiredPath)
    {
        Descriptors.Close(source.Id);
        Names.Invalidate(resolved.FromAttributes.Id);
        Names.Invalidate(resolved.ToAttributes.Id);
        var isDirectory = source.Type == FsNodeType.Directory;
        if (isDirectory)
            Names.Invalidate(source.Id);
        if (replaced is { } target)
        {
            Descriptors.Close(target.Id);
            _createdObjects.TryRemove(target.Id, out _);
            if (target.Type == FsNodeType.Directory)
                Names.Invalidate(target.Id);
        }
        if (retiredPath is not null)
            _retiredObjects.TryAdd(retiredPath, 0);
    }

    /// <summary>
    /// Gives a checked file's path a new ID for the version moved there, and makes its bytes the path's snapshot.
    /// Without an ID to give, the source's ID moves with it instead, and the target's snapshot is retired.
    /// </summary>
    private void PlaceVersion(string fromPath, string toPath, FsAttributes source, FsAttributes? replaced, byte[] bytes)
    {
        if (!Ids.TryNewVersion(toPath, out var id))
        {
            Snapshots.Retire(toPath);
            Ids.Moved(source.Id, fromPath, toPath);
            return;
        }

        Ids.Forget(fromPath);
        ulong? replacedId = replaced is { Type: FsNodeType.File } file ? file.Id : null;
        Snapshots.Placed(toPath, id, replacedId, bytes, source);
    }

    private static FsStatus StatusOf(RenameOutcome outcome) => outcome switch
    {
        RenameOutcome.Done => FsStatus.Ok,
        RenameOutcome.NotFound => FsStatus.NotFound,
        RenameOutcome.NotEmpty => FsStatus.NotEmpty,
        RenameOutcome.IsDirectory => FsStatus.IsDirectory,
        RenameOutcome.NotDirectory => FsStatus.NotDirectory,
        RenameOutcome.Invalid => FsStatus.Invalid,
        RenameOutcome.AccessDenied => FsStatus.AccessDenied,
        RenameOutcome.NameTooLong => FsStatus.NameTooLong,
        _ => FsStatus.Io,
    };

    /// <summary>What a rename's source held, read and checked before the rename.</summary>
    /// <param name="Bytes">The bytes.</param>
    /// <param name="Key">The file they were read from.</param>
    /// <param name="Index">What the index check read, for a git dir's index.</param>
    /// <param name="GitDir">The git dir the index is for, relative to the root.</param>
    private sealed record CheckedContent(byte[] Bytes, IndexKey Key, CheckedIndex? Index, string? GitDir);
}

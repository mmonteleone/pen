using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// Serves one export, a host directory, to the transports: files named by server IDs, attributes, reads and listings.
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
/// The stripe of the path an ID or name names: getattr, lookup, read, readlink, setattr, write, create, mkdir, symlink
/// and remove. A listing's directory. A rename's source and target, and the directory whose index it checks.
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
/// On a file system that treats names differing in case or Unicode normalization as one (<see cref="FoldsNames"/>), a
/// name counts only when spelled as its entry is on disk, compared ordinally: a lookup of another spelling finds
/// nothing, and changes check each name they create or replace with <see cref="CheckNewName"/>. So each file has one
/// path, one ID and one stripe. The check is made once, at the root; a directory below it that folds names on its own
/// (Linux casefold) isn't detected.
/// </para>
/// </remarks>
internal sealed class ExportFileSystem : IDisposable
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

    /// <summary>Opens an export.</summary>
    /// <param name="root">The export root: an absolute path in normal form, without a trailing separator.</param>
    /// <param name="policy">The rules for changes to the export.</param>
    /// <param name="time">The clock for the descriptor cache's sweeper.</param>
    /// <exception cref="ArgumentException">The root isn't an absolute path in normal form.</exception>
    /// <exception cref="IOException">The root isn't a directory, or is a symlink.</exception>
    public ExportFileSystem(string root, Policy policy, TimeProvider time)
    {
        if (!Path.IsPathFullyQualified(root) || Path.GetFullPath(root) != root || Path.GetFileName(root).Length == 0)
            throw new ArgumentException($"the export root {root} isn't an absolute path in normal form", nameof(root));
        if (TypeOf(root) != FsNodeType.Directory)
            throw new IOException($"the export root {root} isn't a directory (a symlink isn't served)");
        Root = root;
        Policy = policy;
        FoldsNames = ProbeFoldsNames(root);
        Ids = new NodeIds(root);
        Gate = new ExportGate();
        Locks = new PathLocks();
        Names = new DirectoryNames();
        Descriptors = new WriteDescriptors(time);
    }

    /// <summary>Gets the export root.</summary>
    public string Root { get; }

    /// <summary>Gets the rules for changes to the export.</summary>
    public Policy Policy { get; }

    /// <summary>
    /// Gets whether the export's file system treats names that differ in case or Unicode normalization as one.
    /// </summary>
    public bool FoldsNames { get; }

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

    /// <summary>Gets a file's attributes.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="caller">Who asks, reported as the owner.</param>
    /// <returns>The attributes, when the status is <see cref="FsStatus.Ok"/>.</returns>
    public async ValueTask<FsResult<FsAttributes>> GetAttrAsync(ulong id, FsCaller caller)
    {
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
    public async ValueTask<FsResult<FsAttributes>> LookupAsync(ulong directoryId, string name, FsCaller caller)
    {
        var status = CheckName(name);
        if (status != FsStatus.Ok)
            return new(status, default);

        using var gate = await Gate.SharedAsync();
        var resolved = await ResolveLockedAsync(directoryId, name, caller);
        using var locks = resolved.Locks;
        status = AsDirectory(resolved);
        if (status == FsStatus.Ok && FoldsNames)
            status = CheckSpelling(resolved, name);
        if (status != FsStatus.Ok)
            return new(status, default);
        status = TryStat(Path.Join(resolved.Path, name), caller, out var entry);
        return new(status, entry);
    }

    /// <summary>Reads part of a file into a buffer.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="offset">Where to start reading.</param>
    /// <param name="buffer">Where the bytes go; at most <see cref="MaxReadCount"/> are read.</param>
    public async ValueTask<ReadResult> ReadAsync(ulong id, long offset, Memory<byte> buffer)
    {
        if (offset < 0)
            return new ReadResult(FsStatus.Invalid, 0, false);
        var (status, file) = await OpenToReadAsync(id);
        if (file is null)
            return new ReadResult(status, 0, false);

        using (file)
        {
            var count = Math.Min(buffer.Length, MaxReadCount);
            try
            {
                var read = await RandomAccess.ReadAsync(file, buffer[..count], offset);
                return new ReadResult(FsStatus.Ok, read, offset + read >= RandomAccess.GetLength(file));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new ReadResult(StatusOf(exception), 0, false);
            }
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
        status = Names.Get(directoryId, directory, resolved.Attributes.MTime, out var snapshot);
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
            status = TryStat(path, caller, out var attributes);
            if (status == FsStatus.Ok)
                entries.Add(new DirEntry(name, position + 1, attributes));
            else if (status != FsStatus.NotFound)
                return new(status, DirListing.Empty);
        }

        return new(FsStatus.Ok, new DirListing(entries, position == total));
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
            return (int)new FileInfo(Path.Join(directory, name)).Attributes == -1 ? FsStatus.Ok : FsStatus.Exists;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return StatusOf(exception);
        }
    }

    /// <summary>Stops the descriptor cache's sweeper and closes what it kept.</summary>
    public void Dispose() => Descriptors.Dispose();

    /// <summary>Maps a failed host call to a status.</summary>
    internal static FsStatus StatusOf(Exception exception) => exception switch
    {
        FileNotFoundException or DirectoryNotFoundException => FsStatus.NotFound,
        UnauthorizedAccessException => FsStatus.AccessDenied,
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
    private FsStatus CheckSpelling(Resolved directory, string name)
    {
        var status = Names.Get(directory.Attributes.Id, directory.Path, directory.Attributes.MTime, out var snapshot);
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
            if (!Ids.TryGetPath(id, out var path, out var type))
                return Resolved.Failed(FsStatus.Stale);
            var locks = name is null
                ? await Locks.LockAsync(path)
                : await Locks.LockAsync(path, Path.Join(path, name));

            // A rename through the server moved the file while this waited: take the stripes of where it went.
            if (!Ids.TryGetPath(id, out var now, out _) || now != path)
            {
                locks.Dispose();
                continue;
            }

            var status = CheckDirectoriesOnTheWay(path);
            var attributes = default(FsAttributes);
            if (status == FsStatus.Ok)
            {
                status = TryStat(path, caller, out attributes) switch
                {
                    FsStatus.Ok when attributes.Id == id && attributes.Type == type => FsStatus.Ok,
                    FsStatus.Ok or FsStatus.NotFound => FsStatus.Stale,
                    var failed => failed,
                };
            }

            if (status == FsStatus.Ok)
                return new Resolved(FsStatus.Ok, path, attributes, locks);
            locks.Dispose();
            return Resolved.Failed(status);
        }

        return Resolved.Failed(FsStatus.Stale);
    }

    /// <summary>Opens a file to read, under the locks, and checks it's the regular file the ID resolved to.</summary>
    /// <returns>The open file, which the caller owns, when the status is <see cref="FsStatus.Ok"/>.</returns>
    private async ValueTask<(FsStatus Status, SafeFileHandle? File)> OpenToReadAsync(ulong id)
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

            SafeFileHandle? file = null;
            try
            {
                file = File.OpenHandle(resolved.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (IsFileStated(file, resolved.Attributes))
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

    /// <summary>
    /// Checks that an open file is a regular file with the mode, size and modification time stat'ed at its path: not
    /// a file a symlink there led to. A mismatch can also be the host changing the file, so the caller tries again.
    /// </summary>
    private static bool IsFileStated(SafeFileHandle file, FsAttributes stated)
    {
        try
        {
            return (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
                && (uint)File.GetUnixFileMode(file) == stated.Mode
                && RandomAccess.GetLength(file) == stated.Size
                && File.GetLastWriteTimeUtc(file) == stated.MTime;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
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

    /// <summary>
    /// Reads a path's attributes without following a symlink there, giving it an ID if it has none. The caller has
    /// checked the directories on the way.
    /// </summary>
    /// <returns>
    /// <see cref="FsStatus.NotFound"/> if nothing is there or it can't be stat'ed, <see cref="FsStatus.Io"/> if it
    /// needs an ID and none is left.
    /// </returns>
    private FsStatus TryStat(string path, FsCaller caller, out FsAttributes attributes)
    {
        attributes = default;
        try
        {
            var info = new FileInfo(path);
            if (TypeOf(info) is not { } type)
                return FsStatus.NotFound;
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

    /// <summary>Gets the parent of a directory in the export; the root's is the root.</summary>
    private string ParentOf(string directory) =>
        directory == Root ? Root : directory[..directory.LastIndexOf('/')];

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
    private readonly record struct Resolved(
        FsStatus Status, string Path, FsAttributes Attributes, PathLocks.Held Locks)
    {
        public static Resolved Failed(FsStatus status) => new(status, "", default, default);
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

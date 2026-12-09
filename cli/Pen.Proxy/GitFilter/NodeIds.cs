using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>The IDs the server gives an export's paths, in place of the inode numbers .NET doesn't expose.</summary>
/// <remarks>
/// <para>
/// The root's ID is <see cref="RootId"/>. Every other ID is a random part fixed for this run in the high 32 bits and
/// a counter in the low 32, given to a path the first time the server sees it and never reused in the run. An ID from
/// an earlier run is unknown to this one, so it can't name a file this run found at its path.
/// </para>
/// <para>
/// Each ID keeps the type of file it was given for, and the path is given a new ID if the server finds another type
/// there. A rename through the server moves the ID, and its descendants' paths, with the file; a removal through the
/// server forgets it. Changes are serialized so the two maps always agree; lookups don't lock.
/// </para>
/// <para>
/// A file's path can also be given a new ID for a new version of the file (<see cref="TryNewVersion"/>). The ID it
/// had stays known, superseded: it names the earlier version, not what's at the path, until
/// <see cref="ForgetVersion"/>. A superseded ID never moves, is never given to a path again and isn't forgotten
/// with its path.
/// </para>
/// <para>
/// A regular file's ID can also keep the file it was given for (<see cref="TryIdOfFile"/>), so one ID never answers
/// for two files' contents. A path found holding a file that doesn't match is given a new ID, as the host replaced the
/// file. The ID it had is superseded while the kernel holds references to it (<see cref="CountReference"/>), and
/// forgotten once it gives the last back (<see cref="GiveBack"/>). A change through the server records the file it
/// changed as the ID's own, so it doesn't make the file look replaced.
/// </para>
/// <para>
/// On a Linux disk file system (<see cref="FileSystemKind.Local"/>) that reports birth times, a file is its device,
/// inode and birth time, so the host changing it in place (an append, a new mode) keeps its ID. Elsewhere, on a VM's
/// file sharing, which reuses inode numbers and has no birth times, on an overlay, where copying a file up gives it a
/// new birth time, and on a file system that isn't known, a file is also its size, modification time and change time
/// (<see cref="FileStat.IsUnchangedFrom"/>): any change the host makes to it gives it a new ID. There, a file the
/// agent keeps open to write gets ESTALE once the host changes it, and something that watches inode numbers sees the
/// change as a replacement.
/// </para>
/// </remarks>
internal sealed class NodeIds
{
    /// <summary>The export root's ID, fixed because FUSE requires it.</summary>
    public const ulong RootId = 1;

    private readonly ConcurrentDictionary<ulong, Node> _nodes = new();
    private readonly ConcurrentDictionary<string, ulong> _ids = new(StringComparer.Ordinal);
    private readonly Lock _changes = new();
    private readonly ulong _run = (ulong)RandomNumberGenerator.GetInt32(1, int.MaxValue) << 32;
    private readonly bool _trustsBirthTimes;
    private uint _next;

    /// <summary>Creates the IDs for an export, with only the root's.</summary>
    /// <param name="root">The export root, absolute and without a trailing separator.</param>
    /// <param name="given">How many of this run's IDs count as already given; tests use it to reach the last.</param>
    /// <param name="kind">The export's file system, which decides what tells its files apart.</param>
    public NodeIds(string root, uint given = 0, FileSystemKind kind = FileSystemKind.Unknown)
    {
        Root = root;
        _next = given;
        _trustsBirthTimes = kind == FileSystemKind.Local;
        _nodes[RootId] = new Node(root, FsNodeType.Directory);
        _ids[root] = RootId;
    }

    /// <summary>Gets the export root.</summary>
    public string Root { get; }

    /// <summary>
    /// Gets or sets what <see cref="TryIdOf"/> and <see cref="TryIdOfFile"/> run between finding a path's ID and that
    /// ID's file without the lock.
    /// Null but in tests, which use it to change the IDs there.
    /// </summary>
    internal Action<string>? BetweenFastLookups { get; set; }

    /// <summary>Gets the number of IDs known, the root's included.</summary>
    public int Count => _nodes.Count;

    /// <summary>
    /// Tells whether two stats are of one file as the export's IDs tell files apart
    /// (<see cref="FileStat.IsSameFileAs"/>).
    /// </summary>
    /// <param name="known">The stat an ID's file was found by.</param>
    /// <param name="file">Another stat, as of an open descriptor.</param>
    public bool IsSameFile(in FileStat known, in FileStat file) => known.IsSameFileAs(file, _trustsBirthTimes);

    /// <summary>Finds the path an ID was given for, without checking what's there now.</summary>
    /// <returns>False if the ID is unknown: never given in this run, or forgotten.</returns>
    public bool TryGetPath(ulong id, [NotNullWhen(true)] out string? path, out FsNodeType type) =>
        TryGetPath(id, out path, out type, out _);

    /// <summary>Finds the path an ID was given for, without checking what's there now.</summary>
    /// <param name="id">The ID.</param>
    /// <param name="path">The path it was given for; for a superseded ID, the path its version had.</param>
    /// <param name="type">The type of file it was given for.</param>
    /// <param name="isSuperseded">Whether the path has since been given a newer version's ID.</param>
    /// <returns>False if the ID is unknown: never given in this run, or forgotten.</returns>
    public bool TryGetPath(
        ulong id, [NotNullWhen(true)] out string? path, out FsNodeType type, out bool isSuperseded)
    {
        if (_nodes.TryGetValue(id, out var node))
        {
            path = node.Path;
            type = node.Type;
            isSuperseded = node.IsSuperseded;
            return true;
        }

        path = null;
        type = default;
        isSuperseded = false;
        return false;
    }

    /// <summary>Gets the ID of a path the server found holding a file of a type, giving one if needed.</summary>
    /// <param name="path">A path in the export, absolute.</param>
    /// <param name="type">What the server just found there.</param>
    /// <param name="id">The ID, when the result is true.</param>
    /// <returns>False if the path needs a new ID and this run has given every one it can.</returns>
    /// <remarks>
    /// If the path's ID was given for another type, the host replaced the file: that ID, and those under it when it
    /// was a directory, are forgotten. The root always keeps <see cref="RootId"/>, whatever is there.
    /// </remarks>
    public bool TryIdOf(string path, FsNodeType type, out ulong id)
    {
        if (path == Root)
        {
            id = RootId;
            return true;
        }

        // Unlocked, the path's ID may be superseded between the two reads.
        if (_ids.TryGetValue(path, out id))
        {
            BetweenFastLookups?.Invoke(path);
            if (_nodes.TryGetValue(id, out var node) && node.Type == type && !node.IsSuperseded)
                return true;
        }

        lock (_changes)
        {
            if (_ids.TryGetValue(path, out id))
            {
                if (_nodes.TryGetValue(id, out var current) && current.Type == type)
                    return true;
                ForgetLocked(path, id);
            }

            return TryGiveLocked(path, type, out id);
        }
    }

    /// <summary>
    /// Gets the ID of a path the server found holding a regular file, giving one if needed, and checks the file is
    /// the one the ID was given for.
    /// </summary>
    /// <param name="path">A path in the export, absolute, not the root's.</param>
    /// <param name="file">What lstat just found there, with the path's stripe held.</param>
    /// <param name="isChange">
    /// Whether the server itself just made, changed or moved the file there: the stat is recorded as the ID's file's
    /// rather than checked.
    /// </param>
    /// <param name="id">The ID, when the result is true.</param>
    /// <returns>False if the path needs a new ID and this run has given every one it can.</returns>
    /// <remarks>
    /// An ID with no file recorded (given by <see cref="TryIdOf"/>, or moved from a path that has none) takes this
    /// one. An ID whose file doesn't match is superseded if the kernel holds a reference to it and forgotten if not,
    /// and the path gets a new ID. One given for another type is forgotten, with those under it.
    /// </remarks>
    public bool TryIdOfFile(string path, in FileStat file, bool isChange, out ulong id)
    {
        if (path == Root)
            throw new ArgumentException("the export root is a directory");

        // Unlocked, the path's ID may be superseded between the two reads.
        if (!isChange && _ids.TryGetValue(path, out id))
        {
            BetweenFastLookups?.Invoke(path);
            if (_nodes.TryGetValue(id, out var node)
                && node is { Type: FsNodeType.File, IsSuperseded: false, File: { } known }
                && known.IsSameFileAs(file, _trustsBirthTimes))
            {
                return true;
            }
        }

        lock (_changes)
        {
            if (_ids.TryGetValue(path, out id))
            {
                if (_nodes.TryGetValue(id, out var current) && current.Type == FsNodeType.File)
                {
                    if (isChange || current.File is not { } known || known.IsSameFileAs(file, _trustsBirthTimes))
                    {
                        _nodes[id] = current with { File = file };
                        return true;
                    }

                    // Another file, or on a file system that can't tell, this one changed by someone else: the ID stays
                    // with what it was given for.
                    if (_next == uint.MaxValue)
                        return false;
                    _ids.TryRemove(path, out _);
                    if (current.References == 0)
                        _nodes.TryRemove(id, out _);
                    else
                        _nodes[id] = current with { IsSuperseded = true };
                }
                else
                {
                    ForgetLocked(path, id);
                }
            }

            return TryGiveLocked(path, FsNodeType.File, out id, file);
        }
    }

    /// <summary>
    /// Records the regular file a snapshot version of a path was read from as the file the version's ID names, as the
    /// version stops answering for it, so the ID goes on naming that file and no other (<see cref="TryIdOfFile"/>).
    /// </summary>
    /// <param name="id">The version's ID; nothing is recorded unless it's still its path's ID.</param>
    /// <param name="path">The version's path.</param>
    /// <param name="file">The stat of the file the version's bytes were read from.</param>
    public void RecordVersionFile(ulong id, string path, in FileStat file)
    {
        lock (_changes)
        {
            if (_ids.TryGetValue(path, out var current) && current == id
                && _nodes.TryGetValue(id, out var node) && node.Type == FsNodeType.File)
            {
                _nodes[id] = node with { File = file };
            }
        }
    }

    /// <summary>Counts one reference the kernel holds to an ID with a file recorded, which a reply handed out.
    /// </summary>
    /// <param name="id">The ID; <see cref="GiveBack"/> gives the reference back. One with no file recorded, or
    /// unknown, isn't counted.</param>
    public void CountReference(ulong id)
    {
        lock (_changes)
        {
            if (_nodes.TryGetValue(id, out var node) && node.File is not null)
                _nodes[id] = node with { References = node.References + 1 };
        }
    }

    /// <summary>Gives back references the kernel no longer holds to an ID (FUSE FORGET), or that a reply didn't
    /// deliver.</summary>
    /// <param name="id">The ID.</param>
    /// <param name="count">How many of the references <see cref="CountReference"/> counted to give back.</param>
    /// <remarks>A superseded ID left with none is forgotten. An ID never counted changes nothing.</remarks>
    public void GiveBack(ulong id, ulong count)
    {
        lock (_changes)
        {
            if (!_nodes.TryGetValue(id, out var node) || node.References == 0)
                return;
            var left = node.References > count ? node.References - count : 0;
            if (left == 0 && node.IsSuperseded)
                _nodes.TryRemove(id, out _);
            else
                _nodes[id] = node with { References = left };
        }
    }

    /// <summary>Gives a file's path a new ID for a new version of the file there.</summary>
    /// <param name="path">A path in the export, absolute, not the root's.</param>
    /// <param name="id">The new ID, when the result is true.</param>
    /// <returns>False if this run has given every ID it can; the path keeps the ID it had.</returns>
    /// <remarks>
    /// The path's ID, if it was given for a file, stays known as superseded; one given for another type is forgotten,
    /// with those under it.
    /// </remarks>
    public bool TryNewVersion(string path, out ulong id)
    {
        if (path == Root)
            throw new ArgumentException("the export root has no versions");
        lock (_changes)
        {
            if (_next == uint.MaxValue)
            {
                id = 0;
                return false;
            }

            if (_ids.TryGetValue(path, out var current) && _nodes.TryGetValue(current, out var node))
            {
                if (node.Type == FsNodeType.File)
                {
                    _ids.TryRemove(path, out _);
                    _nodes[current] = node with { IsSuperseded = true };
                }
                else
                {
                    ForgetLocked(path, current);
                }
            }

            return TryGiveLocked(path, FsNodeType.File, out id);
        }
    }

    /// <summary>Forgets a superseded ID, once nothing serves the version it names.</summary>
    /// <returns>False if the ID isn't a superseded one: unknown, or still its path's.</returns>
    public bool ForgetVersion(ulong id)
    {
        lock (_changes)
            return _nodes.TryGetValue(id, out var node) && node.IsSuperseded && _nodes.TryRemove(id, out _);
    }

    /// <summary>Records a rename through the server: the ID, and everything under it, moves with the file.</summary>
    /// <param name="id">The moved file's ID.</param>
    /// <param name="from">The path it had.</param>
    /// <param name="to">
    /// The path it has now. Whatever had an ID there, and under it, was replaced and is forgotten.
    /// </param>
    public void Moved(ulong id, string from, string to)
    {
        if (id == RootId || from == Root || to == Root)
            throw new ArgumentException("the export root doesn't move");
        if (to.StartsWith(from + "/", StringComparison.Ordinal))
            throw new ArgumentException("a directory can't move into itself");
        lock (_changes)
        {
            if (_ids.TryGetValue(to, out var replaced) && replaced != id)
                ForgetLocked(to, replaced);
            _ids.TryRemove(from, out _);
            _ids[to] = id;
            var node = _nodes.TryGetValue(id, out var known) ? known with { Path = to } : new Node(to, FsNodeType.File);
            _nodes[id] = node;
            if (node.Type != FsNodeType.Directory)
                return;
            var prefix = from + "/";
            foreach (var (path, child) in _ids)
            {
                if (!path.StartsWith(prefix, StringComparison.Ordinal) || !_ids.TryRemove(path, out _))
                    continue;
                var moved = string.Concat(to, path.AsSpan(from.Length));
                _ids[moved] = child;
                if (_nodes.TryGetValue(child, out var descendant))
                    _nodes[child] = descendant with { Path = moved };
            }
        }
    }

    /// <summary>Records a removal through the server: the path's ID, and those under it, are forgotten.</summary>
    /// <param name="path">The removed path.</param>
    public void Forget(string path)
    {
        if (path == Root)
            throw new ArgumentException("the export root isn't forgotten");
        lock (_changes)
        {
            if (_ids.TryGetValue(path, out var id))
                ForgetLocked(path, id);
        }
    }

    /// <summary>Gives a path that has no ID one, under the changes lock.</summary>
    /// <param name="path">The path.</param>
    /// <param name="type">The type of file found there.</param>
    /// <param name="id">The ID, when the result is true.</param>
    /// <param name="file">The regular file found there, to record, or null.</param>
    /// <returns>False if this run has given every ID it can.</returns>
    private bool TryGiveLocked(string path, FsNodeType type, out ulong id, FileStat? file = null)
    {
        if (_next == uint.MaxValue)
        {
            id = 0;
            return false;
        }

        id = _run | ++_next;
        _ids[path] = id;
        _nodes[id] = new Node(path, type, File: file);
        return true;
    }

    /// <summary>Forgets a path's ID and, for a directory, every ID under it, under the changes lock.</summary>
    private void ForgetLocked(string path, ulong id)
    {
        _ids.TryRemove(path, out _);
        if (!_nodes.TryRemove(id, out var node) || node.Type != FsNodeType.Directory)
            return;
        var prefix = path + "/";
        foreach (var (descendant, child) in _ids)
        {
            if (descendant.StartsWith(prefix, StringComparison.Ordinal) && _ids.TryRemove(descendant, out _))
                _nodes.TryRemove(child, out _);
        }
    }

    /// <summary>What an ID was given for.</summary>
    /// <param name="Path">Its path; for a superseded ID, the path its file had.</param>
    /// <param name="Type">The type of file found there.</param>
    /// <param name="IsSuperseded">Whether the path has since been given a newer ID.</param>
    /// <param name="File">The regular file the ID names, by its stat, or null if none is recorded.</param>
    /// <param name="References">The kernel's references to the ID, counted once a file is recorded.</param>
    private readonly record struct Node(
        string Path, FsNodeType Type, bool IsSuperseded = false, FileStat? File = null, ulong References = 0);
}

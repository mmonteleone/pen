using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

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
/// </remarks>
internal sealed class NodeIds
{
    /// <summary>The export root's ID, fixed because FUSE requires it.</summary>
    public const ulong RootId = 1;

    private readonly ConcurrentDictionary<ulong, Node> _nodes = new();
    private readonly ConcurrentDictionary<string, ulong> _ids = new(StringComparer.Ordinal);
    private readonly Lock _changes = new();
    private readonly ulong _run = (ulong)RandomNumberGenerator.GetInt32(1, int.MaxValue) << 32;
    private uint _next;

    /// <summary>Creates the IDs for an export, with only the root's.</summary>
    /// <param name="root">The export root, absolute and without a trailing separator.</param>
    /// <param name="given">How many of this run's IDs count as already given; tests use it to reach the last.</param>
    public NodeIds(string root, uint given = 0)
    {
        Root = root;
        _next = given;
        _nodes[RootId] = new Node(root, FsNodeType.Directory);
        _ids[root] = RootId;
    }

    /// <summary>Gets the export root.</summary>
    public string Root { get; }

    /// <summary>
    /// Gets or sets what <see cref="TryIdOf"/> runs between finding a path's ID and that ID's file without the lock.
    /// Null but in tests, which use it to change the IDs there.
    /// </summary>
    internal Action<string>? BetweenFastLookups { get; set; }

    /// <summary>Gets the number of IDs known, the root's included.</summary>
    public int Count => _nodes.Count;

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
            var type = _nodes.TryGetValue(id, out var node) ? node.Type : FsNodeType.File;
            _nodes[id] = new Node(to, type);
            if (type != FsNodeType.Directory)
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
    /// <returns>False if this run has given every ID it can.</returns>
    private bool TryGiveLocked(string path, FsNodeType type, out ulong id)
    {
        if (_next == uint.MaxValue)
        {
            id = 0;
            return false;
        }

        id = _run | ++_next;
        _ids[path] = id;
        _nodes[id] = new Node(path, type);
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

    private readonly record struct Node(string Path, FsNodeType Type, bool IsSuperseded = false);
}

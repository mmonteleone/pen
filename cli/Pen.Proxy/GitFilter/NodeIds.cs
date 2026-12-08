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

    /// <summary>Gets the number of IDs known, the root's included.</summary>
    public int Count => _nodes.Count;

    /// <summary>Finds the path an ID was given for, without checking what's there now.</summary>
    /// <returns>False if the ID is unknown: never given in this run, or forgotten.</returns>
    public bool TryGetPath(ulong id, [NotNullWhen(true)] out string? path, out FsNodeType type)
    {
        if (_nodes.TryGetValue(id, out var node))
        {
            path = node.Path;
            type = node.Type;
            return true;
        }

        path = null;
        type = default;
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

        if (_ids.TryGetValue(path, out id) && _nodes.TryGetValue(id, out var node) && node.Type == type)
            return true;
        lock (_changes)
        {
            if (_ids.TryGetValue(path, out id))
            {
                if (_nodes.TryGetValue(id, out var current) && current.Type == type)
                    return true;
                ForgetLocked(path, id);
            }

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

    private readonly record struct Node(string Path, FsNodeType Type);
}

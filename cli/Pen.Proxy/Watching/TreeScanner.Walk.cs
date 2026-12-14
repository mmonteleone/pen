using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;

namespace Pen.Proxy.Watching;

internal sealed partial class TreeScanner
{
    /// <summary>The directory a walk through the tree is in, reached from the tree's root one name at a time and never
    /// through a symlink, with each directory on the way.</summary>
    /// <remarks>
    /// <para>Moving between directories costs as many opens as names between them, whatever their depth: the walk
    /// climbs only as far as the two paths share, then opens each name below. Each of the first
    /// <see cref="MaxHeldLevels"/> directories on the way keeps its descriptor; a deeper one is reached again from the
    /// one below it by "..", and taken only when it's the directory (device and inode) the walk came through. When it
    /// isn't, as when the agent moved it, the walk opens the path from the root again by name, as if it were new. So
    /// the descriptors held stay few however deep the walk goes.</para>
    /// <para>A descriptor held is a directory reached by its path when it was opened; one moved since stays the
    /// directory the walk is in, still in the tree.</para>
    /// </remarks>
    private sealed class Walk(TreeScanner scanner) : IDisposable
    {
        /// <summary>How many directories from the root keep their descriptors while the walk is below them.</summary>
        private const int MaxHeldLevels = 32;

        // The directories from the root (the first) to the one the walk is in (the last).
        private readonly List<Level> _levels = [];

        // The path of the directory the walk is in, relative to the tree, in _path[.._length].
        private byte[] _path = new byte[256];
        private int _length;

        /// <summary>Gets how many names the directory the walk is in is below the root: zero for the root, and -1
        /// before the walk has opened the root.</summary>
        public int Depth => _levels.Count - 1;

        /// <summary>Gets the descriptor of the directory the walk is in, which the walk owns.</summary>
        public SafeFileHandle Current => _levels[^1].Handle
            ?? throw new InvalidOperationException("the walk isn't in a directory");

        /// <summary>Gets the path of the directory the walk is in, relative to the tree, until the walk moves.
        /// </summary>
        public ReadOnlySpan<byte> Path => _path.AsSpan(0, _length);

        /// <summary>Gets the path of the directory at <paramref name="depth"/> on the way.</summary>
        public ReadOnlySpan<byte> PathAt(int depth) => _path.AsSpan(0, _levels[depth].End);

        /// <summary>Gets the watch descriptor of the directory at <paramref name="depth"/> on the way, as the walk was
        /// told it (<see cref="SetWatch"/>), or zero when it wasn't.</summary>
        public int WatchAt(int depth) => _levels[depth].Watch;

        /// <summary>Notes the watch descriptor of the directory the walk is in.</summary>
        public void SetWatch(int watch) => _levels[^1] = _levels[^1] with { Watch = watch };

        /// <summary>Gets the name of the directory at <paramref name="depth"/>, one or more, until the walk moves.
        /// </summary>
        public ReadOnlySpan<byte> NameAt(int depth)
        {
            var start = depth == 1 ? 0 : _levels[depth - 1].End + 1;
            return _path.AsSpan(start, _levels[depth].End - start);
        }

        /// <summary>Gets the path of the entry <paramref name="name"/> in the directory the walk is in, until the walk
        /// moves or the next call.</summary>
        public ReadOnlySpan<byte> ChildPath(ReadOnlySpan<byte> name)
        {
            var separator = _length > 0 ? 1 : 0;
            EnsureRoom(_length + separator + name.Length);
            if (separator > 0)
                _path[_length] = (byte)'/';
            name.CopyTo(_path.AsSpan(_length + separator));
            return _path.AsSpan(0, _length + separator + name.Length);
        }

        /// <summary>Moves to the directory <paramref name="target"/>, relative to the tree.</summary>
        /// <param name="target">The directory; never a span of <see cref="Path"/>, which the move changes.</param>
        /// <param name="denied">Whether a directory on the way was there but couldn't be opened even so.</param>
        /// <returns>Whether the walk is there; when not, it's in the deepest directory on the way it reached, or in
        /// none when it couldn't open the root.</returns>
        /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
        public bool TryMoveTo(ReadOnlySpan<byte> target, out bool denied)
        {
            denied = false;
            var shared = SharedDepth(target);
            while (Depth > shared)
            {
                if (!TryClimb())
                {
                    Reset();
                    break;
                }
            }
            if (_levels.Count == 0 && !TryOpenRoot(out denied))
                return false;
            var skip = Depth;
            foreach (var range in target.Split((byte)'/'))
            {
                var name = target[range];
                if (IsNoName(name) || skip-- > 0)
                    continue;
                if (!TryDescend(name, out denied))
                    return false;
            }
            return true;
        }

        /// <summary>Moves into the directory <paramref name="name"/> in the one the walk is in.</summary>
        /// <param name="name">The directory's name.</param>
        /// <param name="denied">Whether it's there but couldn't be opened even so.</param>
        /// <returns>Whether the walk is in it; when not, it hasn't moved.</returns>
        /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
        [SuppressMessage("Reliability", "CA2000", Justification = "The walk owns the descriptor until it climbs")]
        public bool TryDescend(ReadOnlySpan<byte> name, out bool denied)
        {
            var parent = _levels[^1];
            scanner.Tick();
            var handle = scanner.OpenChild(Current, Path, name, out denied);
            if (handle is null)
                return false;
            FileId id;
            try
            {
                id = Native.FileIdOf(handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
            if (Depth >= MaxHeldLevels)
            {
                parent.Handle?.Dispose();
                _levels[^1] = parent with { Handle = null };
            }
            var end = _length + (_length > 0 ? 1 : 0) + name.Length;
            ChildPath(name);
            _length = end;
            _levels.Add(new Level(end, id, handle, 0));
            return true;
        }

        /// <summary>Moves to the directory the walk is in's parent on the way, by its descriptor or by "..", taking
        /// what ".." reaches only when it's that directory.</summary>
        /// <returns>Whether it moved; when not, the walk hasn't moved.</returns>
        /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
        public bool TryClimb()
        {
            var top = _levels[^1];
            var parent = _levels[^2];
            if (parent.Handle is null)
            {
                SafeFileHandle? reached = null;
                scanner.Tick();
                try
                {
                    reached = Native.OpenDirectoryAt(Current, ".."u8);
                    if (reached is null || Native.FileIdOf(reached) != parent.Id)
                    {
                        reached?.Dispose();
                        return false;
                    }
                }
                catch (Exception exception) when (
                    exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
                {
                    reached?.Dispose();
                    return false;
                }
                _levels[^2] = parent with { Handle = reached };
            }
            top.Handle?.Dispose();
            _levels.RemoveAt(_levels.Count - 1);
            _length = parent.End;
            return true;
        }

        /// <summary>Leaves every directory, closing their descriptors.</summary>
        public void Reset()
        {
            foreach (var level in _levels)
                level.Handle?.Dispose();
            _levels.Clear();
            _length = 0;
        }

        public void Dispose() => Reset();

        /// <summary>Tells whether a name between '/' names no directory to open: empty, "." or "..".</summary>
        private static bool IsNoName(ReadOnlySpan<byte> name) =>
            name.IsEmpty || name.SequenceEqual("."u8) || name.SequenceEqual(".."u8);

        /// <summary>Opens the root, giving its owner read and search permission first if it can't be.</summary>
        [SuppressMessage("Reliability", "CA2000", Justification = "The walk owns the descriptor until it's reset")]
        private bool TryOpenRoot(out bool denied)
        {
            scanner.Tick();
            var root = scanner.OpenChild(scanner._root, [], "."u8, out denied);
            if (root is null)
                return false;
            FileId id;
            try
            {
                id = Native.FileIdOf(root);
            }
            catch
            {
                root.Dispose();
                throw;
            }
            _length = 0;
            _levels.Add(new Level(0, id, root, 0));
            return true;
        }

        /// <summary>Finds how deep the directory the walk is in and <paramref name="target"/> share their path.
        /// </summary>
        /// <returns>The depth of the deepest directory on both paths, or -1 before the walk has opened the root.
        /// </returns>
        private int SharedDepth(ReadOnlySpan<byte> target)
        {
            if (_levels.Count == 0)
                return -1;
            var depth = 0;
            foreach (var range in target.Split((byte)'/'))
            {
                var name = target[range];
                if (IsNoName(name))
                    continue;
                if (depth == Depth || !NameAt(depth + 1).SequenceEqual(name))
                    break;
                depth++;
            }
            return depth;
        }

        private void EnsureRoom(int length)
        {
            if (length > _path.Length)
                Array.Resize(ref _path, Math.Max(length, _path.Length * 2));
        }

        /// <summary>A directory on the way.</summary>
        /// <param name="End">Where its path ends in the walk's.</param>
        /// <param name="Id">Its device and inode when it was opened.</param>
        /// <param name="Handle">Its descriptor, or null while the walk is below it and it's too deep to keep one.
        /// </param>
        /// <param name="Watch">Its watch descriptor, once the walk was told it; zero until then.</param>
        private readonly record struct Level(int End, FileId Id, SafeFileHandle? Handle, int Watch);
    }
}

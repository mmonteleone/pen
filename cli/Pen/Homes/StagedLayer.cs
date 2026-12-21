using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Pen.Platform;

namespace Pen.Homes;

/// <summary>One layer of a home as staging copied it into a directory Pen made privately: what it supplies
/// (<see cref="Snapshot"/>), and its files' bytes for installing them.</summary>
/// <remarks>
/// <para>
/// Pen alone writes the staged directory, but it's still read through descriptors, never following a symlink and
/// never opening anything but regular files and directories, in bounded reads. What it holds that isn't a regular
/// file or directory, or that can't be read in full, is unknown in the snapshot, never absent: a symlink as
/// <see cref="SourceProblem.UnsafeLink"/>, anything else as <see cref="SourceProblem.Unreadable"/>, and a directory
/// whose names can't all be listed as <see cref="SourceProblem.IncompleteListing"/>.
/// </para>
/// <para>
/// A file is read again to install it, and what's read is checked against the fingerprint planned
/// (<see cref="HomeApplier"/>), so bytes that changed since the snapshot are never put in place.
/// </para>
/// </remarks>
internal sealed class StagedLayer
{
    /// <summary>The deepest directory read, so a deep tree can't run Pen out of stack.</summary>
    private const int MaxDepth = 128;

    private readonly string? _directory;

    private StagedLayer(HomeLayerSnapshot snapshot, string? directory)
    {
        Snapshot = snapshot;
        _directory = directory;
    }

    /// <summary>Gets which layer it is.</summary>
    public HomeLayer Layer => Snapshot.Layer;

    /// <summary>Gets what it supplies.</summary>
    public HomeLayerSnapshot Snapshot { get; }

    /// <summary>Gets a layer confirmed to supply nothing, such as a missing optional seed.</summary>
    public static StagedLayer Empty(HomeLayer layer) => new(HomeLayerSnapshot.Empty(layer), null);

    /// <summary>Gets a layer that couldn't be read at all, such as a seed that's a dangling link.</summary>
    public static StagedLayer Unavailable(HomeLayer layer, SourceProblem problem) =>
        new(HomeLayerSnapshot.Unavailable(layer, problem), null);

    /// <summary>Reads the layer staged in <paramref name="directory"/>.</summary>
    /// <param name="layer">Which layer it is.</param>
    /// <param name="directory">The directory staging made, laid out like a home.</param>
    /// <param name="problems">The paths staging couldn't copy in full, and why: each is unknown in the snapshot, with
    /// everything below it unless only its listing is incomplete. One whose directory staging didn't make is taken
    /// to cover the highest such directory on its way.</param>
    /// <returns>The layer; one that couldn't be read at all where the directory can't be opened.</returns>
    /// <exception cref="ArgumentException">A path in <paramref name="problems"/> isn't home-relative.</exception>
    public static StagedLayer Read(
        HomeLayer layer,
        string directory,
        IReadOnlyDictionary<string, SourceProblem> problems)
    {
        if (problems.Keys.Any(path => path != HomePath.Root && !HomePath.IsValid(path)))
            throw new ArgumentException("a path isn't home-relative", nameof(problems));
        using var root = OpenRoot(directory);
        if (root is null)
            return Unavailable(layer, SourceProblem.Unreadable);
        var reader = new Reader();
        reader.ReadDirectory(root, HomePath.Root, depth: 0);
        reader.Apply(problems);
        return new(reader.ToSnapshot(layer), directory);
    }

    /// <summary>Opens the regular file the layer supplies at <paramref name="path"/>, to install it.</summary>
    /// <param name="path">A home-relative path.</param>
    /// <returns>The file, open for reading, with its owner executable bit; or null where it isn't a regular file
    /// there now or can't be opened.</returns>
    [SuppressMessage("Reliability", "CA2000", Justification = "Returned in the LayerFile, which the caller disposes")]
    public LayerFile? OpenFile(string path)
    {
        if (_directory is null || !HomePath.IsValid(path))
            return null;
        var current = OpenRoot(_directory);
        try
        {
            var names = path.Split('/');
            foreach (var name in names[..^1])
            {
                if (current is null)
                    return null;
                var next = Native.OpenDirectoryIn(current, name);
                current.Dispose();
                current = next;
            }
            if (current is null)
                return null;
            var file = Native.OpenProtectedIn(current, names[^1], write: false);
            if (file is null)
                return null;
            if (Native.StatOpenFile(file) is { IsRegularFile: true } status)
                return new(file, HomeFiles.IsExecutable(status));
            file.Dispose();
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>Opens the staged directory, without following a symlink at its own name.</summary>
    private static SafeFileHandle? OpenRoot(string directory)
    {
        var trimmed = directory.TrimEnd('/');
        if (Path.GetDirectoryName(trimmed) is not { } parentPath)
            return null;
        using var parent = Native.OpenDirectoryToSearch(parentPath);
        return parent is null ? null : Native.OpenDirectoryIn(parent, Path.GetFileName(trimmed));
    }

    /// <summary>Collects a staged directory's snapshot.</summary>
    private sealed class Reader
    {
        private readonly Dictionary<string, FileFingerprint> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SourceProblem> _unknown = new(StringComparer.Ordinal);
        private int _entries;

        public void ReadDirectory(SafeHandle directory, string path, int depth)
        {
            var names = Native.ListNamesIn(directory, HomeManifest.MaxEntries);
            if (names is null)
            {
                _unknown[path] = SourceProblem.IncompleteListing;
                return;
            }
            foreach (var name in names.Order(StringComparer.Ordinal))
            {
                var child = HomePath.Join(path, name);
                // A name that isn't valid UTF-8, or makes too long a path, can't be named as Pen names paths.
                if (!HomePath.IsValid(child) || ++_entries > HomeManifest.MaxEntries)
                {
                    _unknown[path] = SourceProblem.IncompleteListing;
                    continue;
                }
                ReadEntry(directory, path, name, child, depth);
            }
        }

        public void Apply(IReadOnlyDictionary<string, SourceProblem> problems)
        {
            foreach (var (given, problem) in problems.OrderBy(pair => pair.Key.Length))
            {
                // Below a directory that isn't staged: the whole of the highest one on the way is unknown.
                var path = given;
                while (path != HomePath.Root)
                {
                    var parent = HomePath.GetParent(path);
                    if (parent == HomePath.Root || _directories.Contains(parent))
                        break;
                    path = parent;
                }
                var covering = problem;
                var listed = path == HomePath.Root || _directories.Contains(path);
                if (covering == SourceProblem.IncompleteListing && (path != given || !listed))
                    covering = SourceProblem.Unreadable;
                if (IsCovered(path))
                    continue;
                if (covering != SourceProblem.IncompleteListing)
                    RemoveAtAndBelow(path);
                _unknown[path] = covering;
            }
        }

        public HomeLayerSnapshot ToSnapshot(HomeLayer layer) =>
            HomeLayerSnapshot.Create(layer, _files, _directories, _unknown);

        private void ReadEntry(SafeHandle directory, string path, string name, string child, int depth)
        {
            var status = Native.StatIn(directory, name, out var missing);
            if (status is not { } found)
            {
                // Gone since it was listed, or listed under a name that doesn't lead back to it.
                if (missing)
                    _unknown[path] = SourceProblem.IncompleteListing;
                else
                    _unknown[child] = SourceProblem.Unreadable;
                return;
            }
            if (found.IsSymlink)
            {
                _unknown[child] = SourceProblem.UnsafeLink;
            }
            else if (found.IsDirectory)
            {
                if (depth + 1 > MaxDepth)
                {
                    _unknown[child] = SourceProblem.StagingLimit;
                    return;
                }
                var opened = Native.OpenDirectoryIn(directory, name);
                if (opened is null || Native.StatOpenFile(opened) is not { } now || !HomeTree.IsSame(now, found))
                {
                    opened?.Dispose();
                    _unknown[child] = SourceProblem.Unreadable;
                    return;
                }
                using (opened)
                {
                    _directories.Add(child);
                    ReadDirectory(opened, child, depth + 1);
                }
            }
            else if (found.IsRegularFile && ReadFile(directory, name, found) is { } file)
            {
                _files[child] = file;
            }
            else
            {
                _unknown[child] = SourceProblem.Unreadable;
            }
        }

        private static FileFingerprint? ReadFile(SafeHandle directory, string name, FileStatus found)
        {
            try
            {
                using var file = Native.OpenProtectedIn(directory, name, write: false);
                if (file is null || Native.StatOpenFile(file) is not { } opened || !HomeTree.IsSame(opened, found))
                    return null;
                return HomeFiles.Fingerprint(file, HomeFiles.IsExecutable(opened));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Tells whether an unknown path above <paramref name="path"/>, or a path itself unknown beyond
        /// its listing, covers it already.</summary>
        private bool IsCovered(string path)
        {
            if (_unknown.TryGetValue(HomePath.Root, out var top) && top != SourceProblem.IncompleteListing)
                return true;
            return HomePath.EnumerateAncestors(path)
                .Any(ancestor => _unknown.TryGetValue(ancestor, out var above)
                    && above != SourceProblem.IncompleteListing);
        }

        private void RemoveAtAndBelow(string path)
        {
            bool IsAtOrBelow(string candidate) => path == HomePath.Root || candidate == path
                || candidate.StartsWith(path + "/", StringComparison.Ordinal);
            foreach (var file in _files.Keys.Where(IsAtOrBelow).ToList())
                _files.Remove(file);
            _directories.RemoveWhere(IsAtOrBelow);
            foreach (var unknown in _unknown.Keys.Where(IsAtOrBelow).ToList())
                _unknown.Remove(unknown);
        }
    }
}

/// <summary>A layer's regular file, open to install it (<see cref="StagedLayer.OpenFile"/>).</summary>
/// <param name="Handle">The file, open for reading, which the holder disposes.</param>
/// <param name="Executable">Its owner executable bit.</param>
internal sealed record LayerFile(SafeFileHandle Handle, bool Executable) : IDisposable
{
    /// <inheritdoc/>
    public void Dispose() => Handle.Dispose();
}

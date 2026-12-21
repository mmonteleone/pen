namespace Pen.Homes;

/// <summary>What one layer supplies to a home, laid out like a home: each file's fingerprint, each directory, and
/// where it couldn't be read.</summary>
/// <remarks>
/// <para>
/// A path it doesn't name, under no <see cref="Unknown"/> path, is confirmed absent from the layer. Every path it
/// names is in a directory it names, or at the top.
/// </para>
/// <para>
/// An unknown path with <see cref="SourceProblem.IncompleteListing"/> is a directory the layer has, whose subtree
/// is unknown; with any other problem the path itself is unknown too, and nothing below it is named.
/// <see cref="HomePath.Root"/> stands for the whole layer.
/// </para>
/// </remarks>
internal sealed class HomeLayerSnapshot
{
    private HomeLayerSnapshot(
        HomeLayer layer,
        Dictionary<string, FileFingerprint> files,
        HashSet<string> directories,
        Dictionary<string, SourceProblem> unknown)
    {
        Layer = layer;
        Files = files;
        Directories = directories;
        Unknown = unknown;
    }

    /// <summary>Gets which layer it is.</summary>
    public HomeLayer Layer { get; }

    /// <summary>Gets each regular file it supplies, by home-relative path.</summary>
    public IReadOnlyDictionary<string, FileFingerprint> Files { get; }

    /// <summary>Gets each directory it supplies.</summary>
    public IReadOnlySet<string> Directories { get; }

    /// <summary>Gets each path it couldn't read in full, and why.</summary>
    public IReadOnlyDictionary<string, SourceProblem> Unknown { get; }

    /// <summary>Gets the snapshot of a layer that supplies nothing, such as a missing optional seed.</summary>
    public static HomeLayerSnapshot Empty(HomeLayer layer) => Create(layer, new Dictionary<string, FileFingerprint>(),
        [], new Dictionary<string, SourceProblem>());

    /// <summary>Gets the snapshot of a layer that couldn't be read at all, such as a seed that's a dangling link.
    /// </summary>
    public static HomeLayerSnapshot Unavailable(HomeLayer layer, SourceProblem problem) =>
        Create(layer, new Dictionary<string, FileFingerprint>(), [],
            new Dictionary<string, SourceProblem> { [HomePath.Root] = problem });

    /// <summary>Makes a snapshot, checking it's laid out like a home.</summary>
    /// <exception cref="ArgumentException">A path isn't home-relative, a fingerprint is damaged, a path is both a
    /// file and a directory, or a path isn't in a directory the layer supplies.</exception>
    public static HomeLayerSnapshot Create(
        HomeLayer layer,
        IReadOnlyDictionary<string, FileFingerprint> files,
        IEnumerable<string> directories,
        IReadOnlyDictionary<string, SourceProblem> unknown)
    {
        if (!Enum.IsDefined(layer))
            throw new ArgumentException("not a layer", nameof(layer));
        var fileCopy = new Dictionary<string, FileFingerprint>(files, StringComparer.Ordinal);
        var directoryCopy = new HashSet<string>(directories, StringComparer.Ordinal);
        var unknownCopy = new Dictionary<string, SourceProblem>(unknown, StringComparer.Ordinal);
        foreach (var (path, file) in fileCopy)
        {
            if (!HomePath.IsValid(path) || !FileFingerprint.IsValidDigest(file.Digest))
                throw new ArgumentException("a file's path or fingerprint is damaged", nameof(files));
            if (directoryCopy.Contains(path))
                throw new ArgumentException("a path is both a file and a directory", nameof(files));
            RequireParent(path, directoryCopy, nameof(files));
        }
        foreach (var path in directoryCopy)
        {
            if (!HomePath.IsValid(path))
                throw new ArgumentException("a directory's path is damaged", nameof(directories));
            RequireParent(path, directoryCopy, nameof(directories));
        }
        foreach (var (path, problem) in unknownCopy)
        {
            if (!Enum.IsDefined(problem) || (path != HomePath.Root && !HomePath.IsValid(path)))
                throw new ArgumentException("an unknown path or its problem is damaged", nameof(unknown));
            if (path == HomePath.Root)
                continue;
            RequireParent(path, directoryCopy, nameof(unknown));
            var listed = directoryCopy.Contains(path);
            if (problem == SourceProblem.IncompleteListing ? !listed : listed || fileCopy.ContainsKey(path))
                throw new ArgumentException("an unknown path is named as what it isn't", nameof(unknown));
        }
        return new(layer, fileCopy, directoryCopy, unknownCopy);
    }

    /// <summary>Finds the unknown path that covers <paramref name="path"/>, if any: one above it, or the path itself
    /// unless only its listing is incomplete.</summary>
    /// <param name="path">A home-relative path.</param>
    /// <param name="root">The unknown path that covers it.</param>
    /// <param name="problem">Why it's unknown.</param>
    public bool TryFindUnknown(string path, out string root, out SourceProblem problem)
    {
        root = HomePath.Root;
        problem = default;
        if (Unknown.Count == 0)
            return false;
        if (Unknown.TryGetValue(HomePath.Root, out problem))
            return true;
        foreach (var ancestor in HomePath.EnumerateAncestors(path))
        {
            if (Unknown.TryGetValue(ancestor, out problem))
            {
                root = ancestor;
                return true;
            }
        }
        if (Unknown.TryGetValue(path, out problem) && problem != SourceProblem.IncompleteListing)
        {
            root = path;
            return true;
        }
        return false;
    }

    private static void RequireParent(string path, HashSet<string> directories, string parameter)
    {
        var parent = HomePath.GetParent(path);
        if (parent != HomePath.Root && !directories.Contains(parent))
            throw new ArgumentException("a path isn't in a directory the layer supplies", parameter);
    }
}

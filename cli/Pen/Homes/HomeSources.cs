namespace Pen.Homes;

/// <summary>The layers a home follows, merged: for each path, which layer's file or directory wins.</summary>
/// <remarks>
/// A higher layer's file wins a path whole and hides everything lower layers have below it. Directories merge by
/// child name, so each child is decided on its own. A layer that couldn't be read where it would decide a path
/// makes the path unknown, so no lower layer is put in its place: neither for a winner that couldn't be read, nor
/// below a listing that couldn't be read in full.
/// </remarks>
internal sealed class HomeSources
{
    private static readonly HomeLayer[] HighestFirst = [HomeLayer.Seed, HomeLayer.Inherited, HomeLayer.Defaults];

    private readonly Dictionary<HomeLayer, HomeLayerSnapshot> _layers = [];
    private readonly Dictionary<string, SourceWinner> _resolved = new(StringComparer.Ordinal);

    /// <summary>Merges <paramref name="layers"/>, one snapshot for each layer.</summary>
    /// <remarks>Each layer must be given, as one that's confirmed empty (<see cref="HomeLayerSnapshot.Empty"/>) or
    /// couldn't be read (<see cref="HomeLayerSnapshot.Unavailable"/>): a layer left out would withdraw everything it
    /// supplied.</remarks>
    /// <exception cref="ArgumentException">Two snapshots are of the same layer, or a layer has none.</exception>
    public HomeSources(IEnumerable<HomeLayerSnapshot> layers)
    {
        foreach (var snapshot in layers)
        {
            if (!_layers.TryAdd(snapshot.Layer, snapshot))
                throw new ArgumentException("two snapshots are of one layer", nameof(layers));
        }
        if (HighestFirst.Any(layer => !_layers.ContainsKey(layer)))
            throw new ArgumentException("a layer has no snapshot", nameof(layers));
    }

    /// <summary>Lists every path a layer names: its files, directories and unknown paths, but not
    /// <see cref="HomePath.Root"/>.</summary>
    public IEnumerable<string> EnumeratePaths() => HighestFirst
        .Select(layer => _layers[layer])
        .SelectMany(snapshot => snapshot.Files.Keys.Concat(snapshot.Directories).Concat(snapshot.Unknown.Keys))
        .Where(path => path != HomePath.Root);

    /// <summary>Finds what <paramref name="path"/> follows.</summary>
    /// <param name="path">A home-relative path.</param>
    public SourceWinner Resolve(string path)
    {
        if (_resolved.TryGetValue(path, out var resolved))
            return resolved;
        var parent = HomePath.GetParent(path);
        var winner = parent == HomePath.Root ? FindAt(path) : Resolve(parent) switch
        {
            SourceWinner.Unknown unknown => unknown,
            SourceWinner.Directory => FindAt(path),
            _ => SourceWinner.Absent.Instance,
        };
        _resolved[path] = winner;
        return winner;
    }

    /// <summary>Finds what <paramref name="path"/> follows, its parent being a directory.</summary>
    /// <remarks>A layer with a file above the path hides every lower layer there, even where a higher layer's
    /// directory won the path's parent.</remarks>
    private SourceWinner FindAt(string path)
    {
        foreach (var layer in HighestFirst)
        {
            var snapshot = _layers[layer];
            if (snapshot.TryFindUnknown(path, out var root, out var problem))
                return new SourceWinner.Unknown(layer, root, problem);
            if (snapshot.Files.TryGetValue(path, out var file))
                return new SourceWinner.File(layer, file);
            if (snapshot.Directories.Contains(path))
                return new SourceWinner.Directory(layer);
            if (HomePath.EnumerateAncestors(path).Any(snapshot.Files.ContainsKey))
                return SourceWinner.Absent.Instance;
        }
        return SourceWinner.Absent.Instance;
    }
}

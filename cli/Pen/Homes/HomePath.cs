namespace Pen.Homes;

/// <summary>Home-relative paths, as manifests, pending records and source snapshots hold them: components separated
/// by <c>/</c>, compared ordinally.</summary>
internal static class HomePath
{
    /// <summary>The home itself, which only a snapshot's <see cref="HomeLayerSnapshot.Unknown"/> may name.</summary>
    public const string Root = "";

    /// <summary>The longest path, in UTF-16 code units.</summary>
    public const int MaxLength = 4096;

    /// <summary>Tells whether <paramref name="path"/> is a home-relative path: not empty or too long, not absolute,
    /// with no empty, <c>.</c> or <c>..</c> component, no NUL and no unpaired surrogate.</summary>
    public static bool IsValid(string? path)
    {
        if (path is null || path.Length is 0 or > MaxLength)
            return false;
        foreach (var component in path.Split('/'))
        {
            if (component is "" or "." or "..")
                return false;
        }
        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (c == '\0' || char.IsLowSurrogate(c))
                return false;
            if (!char.IsHighSurrogate(c))
                continue;
            if (i + 1 >= path.Length || !char.IsLowSurrogate(path[i + 1]))
                return false;
            i++;
        }
        return true;
    }

    /// <summary>Gets the path of the directory holding <paramref name="path"/>: <see cref="Root"/> for a top-level
    /// one.</summary>
    public static string GetParent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? Root : path[..slash];
    }

    /// <summary>Gets the last component of <paramref name="path"/>.</summary>
    public static string GetName(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Joins a directory's path and a child's name.</summary>
    public static string Join(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;

    /// <summary>Lists the directories holding <paramref name="path"/>, from the top down, without
    /// <see cref="Root"/> or the path itself.</summary>
    public static IEnumerable<string> EnumerateAncestors(string path)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            yield return path[..slash];
    }
}

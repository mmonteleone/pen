using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;

namespace Pen.Homes;

/// <summary>Finds what a pinned home has at the paths a refresh or reset looks at
/// (<see cref="HomePlanner.ListIncomingPaths"/>), for <see cref="HomePlanner"/>.</summary>
/// <remarks>
/// Every path is reported, never left out: one that couldn't be looked at as
/// <see cref="ObservedKind.Inaccessible"/>, and one below something that isn't a directory, or below a mount, as
/// <see cref="ObservedKind.BlockedParent"/>. The home and each directory carry their names where they could all be
/// listed. Each path is looked up by its own name even where its directory's listing lacks it, so on a file system
/// that folds names by case or Unicode normalization what the lookup finds under another spelling is reported, for
/// the planner to tell apart.
/// </remarks>
internal static class HomeScanner
{
    /// <summary>Looks at each of <paramref name="paths"/> in <paramref name="home"/>.</summary>
    /// <param name="home">The home.</param>
    /// <param name="paths">Home-relative paths, <see cref="HomePath.Root"/> for the home itself; best given parents
    /// first, each directory's subtree together, as <see cref="HomePlanner.ListIncomingPaths"/> gives them, so each
    /// directory is opened once.</param>
    /// <returns>What's at each path.</returns>
    [SuppressMessage("Reliability", "CA2000", Justification = "Kept in a list that finally disposes")]
    public static Dictionary<string, ObservedEntry> Observe(PinnedHome home, IEnumerable<string> paths)
    {
        Dictionary<string, ObservedEntry> observed = new(StringComparer.Ordinal);
        // What each path looked at and not entered makes the paths below it.
        Dictionary<string, ObservedKind> blocked = new(StringComparer.Ordinal);
        // The directories entered on the way to the last path, the home's own children first.
        List<(string Path, SafeFileHandle Handle)> entered = [];
        try
        {
            foreach (var path in paths)
            {
                if (observed.ContainsKey(path))
                    continue;
                if (path == HomePath.Root)
                {
                    observed[path] = ObservedEntry.OfDirectory(HomeTree.ListNames(home.Root));
                    continue;
                }
                var parent = HomePath.GetParent(path);
                while (entered.Count > 0 && !IsAtOrAbove(entered[^1].Path, parent))
                {
                    entered[^1].Handle.Dispose();
                    entered.RemoveAt(entered.Count - 1);
                }
                SafeHandle directory;
                if (parent == HomePath.Root)
                {
                    directory = home.Root;
                }
                else if (entered.Count > 0 && entered[^1].Path == parent)
                {
                    directory = entered[^1].Handle;
                }
                else if (FindBlocked(blocked, path) is { } kind)
                {
                    Block(path, kind);
                    continue;
                }
                else
                {
                    // Out of order: walk down to it afresh.
                    var opened = HomeTree.OpenDirectory(home, parent, out var below);
                    if (opened is null)
                    {
                        Block(path, below);
                        continue;
                    }
                    entered.Add((parent, opened));
                    directory = opened;
                }
                var look = HomeTree.Look(home, directory, HomePath.GetName(path), listNames: true, out var child);
                observed[path] = look.Entry;
                if (child is null)
                    blocked[path] = look.Below;
                else
                    entered.Add((path, child));
            }
        }
        finally
        {
            foreach (var (_, handle) in entered)
                handle.Dispose();
        }
        return observed;

        void Block(string path, ObservedKind kind)
        {
            observed[path] = kind switch
            {
                ObservedKind.Missing => ObservedEntry.Missing,
                ObservedKind.BlockedParent => ObservedEntry.BlockedParent,
                _ => ObservedEntry.Inaccessible,
            };
            blocked[path] = kind;
        }
    }

    /// <summary>Finds what a directory above <paramref name="path"/> that wasn't entered makes it.</summary>
    private static ObservedKind? FindBlocked(Dictionary<string, ObservedKind> blocked, string path)
    {
        foreach (var ancestor in HomePath.EnumerateAncestors(path))
        {
            if (blocked.TryGetValue(ancestor, out var kind))
                return kind;
        }
        return null;
    }

    private static bool IsAtOrAbove(string directory, string path) =>
        path == directory || path.StartsWith(directory + "/", StringComparison.Ordinal);
}

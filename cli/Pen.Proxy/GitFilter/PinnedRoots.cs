namespace Pen.Proxy.GitFilter;

/// <summary>The device, inode and birth time of each pinned export's root (a nested clone's <c>.git</c>) as pen-mount
/// found it in this container when it mounted the filter over it (<see cref="RootPin"/>): the directory the git filter
/// serves there and the watcher keeps, and no other.</summary>
/// <remarks>
/// <para>pen-mount mounts the filter over a pinned root only over the fail-closed mount the session started with, which
/// the kernel takes away (with the filter) when the host removes, replaces or renames the root or a directory above
/// it: so a pinned root it mounted is the directory the session started with, and one it didn't mount never is
/// again. A pinned export start.sh didn't mount has no pin, and is neither served nor kept: the watcher moves aside
/// whatever <c>.git</c> is at its root, like any in the tree.</para>
/// <para>pen-proxy's <c>Program</c> makes it from what start.sh handed over (<see cref="GitFilterHandoff.ReadPins"/>);
/// a test registers its own.</para>
/// </remarks>
/// <param name="pins">Each pinned root start.sh mounted, by its path.</param>
internal sealed class PinnedRoots(IReadOnlyDictionary<string, RootPin> pins)
{
    /// <summary>Gets a set with no pinned root, for a pen-proxy whose git filter serves none.</summary>
    public static PinnedRoots None { get; } = new(new Dictionary<string, RootPin>(StringComparer.Ordinal));

    /// <summary>Finds what <paramref name="root"/> was when the filter was mounted over it.</summary>
    /// <param name="root">An export's root.</param>
    /// <returns>Its pin, or null when it isn't a pinned export start.sh mounted.</returns>
    public RootPin? Find(string root) => pins.TryGetValue(root, out var id) ? id : null;
}

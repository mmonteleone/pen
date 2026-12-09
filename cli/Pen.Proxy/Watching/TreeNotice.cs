namespace Pen.Proxy.Watching;

/// <summary>What a change read from <see cref="TreeNotices"/> asks of the watcher.</summary>
/// <param name="Kind">What to do.</param>
/// <param name="Path">The entry, relative to the tree, as the bytes its names are (<see cref="TreePaths"/>).</param>
/// <param name="Queued">When the change was queued, as a timestamp of the watcher's clock.</param>
internal readonly record struct TreeNotice(TreeNoticeKind Kind, byte[] Path, long Queued = 0)
{
    public bool Equals(TreeNotice other) =>
        Kind == other.Kind && Queued == other.Queued && Path.AsSpan().SequenceEqual(other.Path);

    public override int GetHashCode()
    {
        var hash = default(HashCode);
        hash.Add(Kind);
        hash.AddBytes(Path);
        hash.Add(Queued);
        return hash.ToHashCode();
    }

    public override string ToString() => $"{Kind} {TreePaths.Display(Path)} queued at {Queued}";
}

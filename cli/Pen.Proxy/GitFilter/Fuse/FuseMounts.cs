namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>The git filter's FUSE connections, which pen-proxy's <c>Program</c> opens from what start.sh hands over
/// and closes once the host has stopped, and the exports start.sh found nothing to mount over.</summary>
/// <param name="mounts">The connections, one for each export start.sh mounted.</param>
/// <param name="unmounted">The roots of the exports it didn't mount, which weren't directories reached with no
/// symlink on the way when it tried.</param>
internal sealed class FuseMounts(IReadOnlyList<FuseMount> mounts, IReadOnlyList<string>? unmounted = null)
    : IDisposable
{
    /// <summary>Gets the connections.</summary>
    public IReadOnlyList<FuseMount> Mounts { get; } = mounts;

    /// <summary>Gets the roots of the exports start.sh didn't mount.</summary>
    public IReadOnlyList<string> Unmounted { get; } = unmounted ?? [];

    /// <summary>Makes an empty set, for a pen-proxy that doesn't run the git filter.</summary>
    public static FuseMounts None() => new([]);

    /// <summary>Closes each connection's device that's disposable.</summary>
    public void Dispose()
    {
        foreach (var mount in Mounts)
            (mount.Channel as IDisposable)?.Dispose();
    }
}

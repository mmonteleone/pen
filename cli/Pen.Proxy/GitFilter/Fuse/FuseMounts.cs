namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>The git filter's FUSE connections, which pen-proxy's <c>Program</c> opens from what start.sh hands over
/// and closes once the host has stopped.</summary>
/// <param name="mounts">The connections, one for each export.</param>
internal sealed class FuseMounts(IReadOnlyList<FuseMount> mounts) : IDisposable
{
    /// <summary>Gets the connections.</summary>
    public IReadOnlyList<FuseMount> Mounts { get; } = mounts;

    /// <summary>Makes an empty set, for a pen-proxy that doesn't run the git filter.</summary>
    public static FuseMounts None() => new([]);

    /// <summary>Closes each connection's device that's disposable.</summary>
    public void Dispose()
    {
        foreach (var mount in Mounts)
            (mount.Channel as IDisposable)?.Dispose();
    }
}

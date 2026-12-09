using Pen.GitProtection;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>What the proxy watches and serves, as a session's containers are wired for it.</summary>
/// <param name="Plan">What the proxy watches and serves.</param>
/// <param name="FailClosedDir">
/// The empty directory the agent's container mounts read-only over the git dir the git filter serves
/// (<see cref="SessionDir.FailClosedDir"/>). pen-mount mounts the filter only over a read-only mount there.
/// </param>
internal sealed record ProxyFileWiring(ProxyFilePlan Plan, string FailClosedDir)
{
    /// <summary>
    /// Selects the agent's mounts: where the git filter serves the git dir, those outside it, and the empty read-only
    /// directory over it, which hides anything mounted inside it anyway; otherwise <paramref name="mounts"/>.
    /// </summary>
    /// <param name="mounts">The mounts over the project mount, as dind gets them.</param>
    public IReadOnlyList<Mount> SelectAgentMounts(IReadOnlyList<Mount> mounts)
    {
        if (Plan.FilterRoot is not { } root)
            return mounts;
        return [.. mounts.Where(mount => !PathChecks.IsInside(root, mount.Path)),
            new(root, ReadOnly: true, Source: FailClosedDir)];
    }
}

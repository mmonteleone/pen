using Pen.GitProtection;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>What the proxy watches and serves, as a session's containers are wired for it.</summary>
/// <param name="Plan">What the proxy watches and serves.</param>
/// <param name="FailClosedDir">
/// The empty directory the agent's container mounts read-only over each directory the git filter serves
/// (<see cref="SessionDir.FailClosedDir"/>). pen-mount mounts the filter only over a read-only mount there.
/// </param>
/// <param name="LinkDirs">
/// Where the session copied the symlinks linked worktrees' gitdirs go through (<see cref="WorktreeExports.LinkDirs"/>):
/// each is mounted read-only in the agent's container at the path of the directory it copies, from its copy.
/// </param>
internal sealed record ProxyFileWiring(
    ProxyFilePlan Plan,
    string FailClosedDir,
    IReadOnlyList<Mount>? LinkDirs = null)
{
    /// <summary>
    /// Selects the agent's mounts, which are dind's too: where the git filter serves anything, those outside what it
    /// serves and the empty read-only directory over each directory it serves, which hides anything mounted inside it
    /// anyway; otherwise <paramref name="mounts"/>.
    /// </summary>
    /// <param name="mounts">
    /// The mounts over the project mount: none in a submodule's checkout
    /// (<see cref="SubmoduleExports.RefuseMountsInCheckouts"/>).
    /// </param>
    /// <remarks>
    /// Nothing binds a directory on the way to a submodule's checkout or a nested clone's .git over itself here: Docker
    /// would resolve that
    /// source on the host, following a symlink put there since it was checked. pen-mount binds each in the agent's
    /// mount namespace before it mounts the filter, without following symlinks, and the entrypoint waits for every
    /// filter mount before the agent runs.
    /// </remarks>
    public IReadOnlyList<Mount> SelectAgentMounts(IReadOnlyList<Mount> mounts)
    {
        var roots = Plan.FilterRoots;
        if (roots.Count == 0)
            return mounts;
        return [.. mounts.Where(mount => !roots.Any(root => PathChecks.IsInside(root, mount.Path))),
            .. roots.Select(root => new Mount(root, ReadOnly: true, Source: FailClosedDir)),
            .. LinkDirs ?? []];
    }
}

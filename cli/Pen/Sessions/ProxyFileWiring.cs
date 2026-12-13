using Pen.GitProtection;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>What the proxy watches and serves, as a session's containers are wired for it.</summary>
/// <param name="Plan">What the proxy watches and serves.</param>
/// <param name="LinkDirs">
/// Where the session copied the symlinks linked worktrees' gitdirs go through (<see cref="WorktreeExports.LinkDirs"/>):
/// each is mounted read-only in the agent's container at the path of the directory it copies, from its copy.
/// </param>
internal sealed record ProxyFileWiring(
    ProxyFilePlan Plan,
    IReadOnlyList<Mount>? LinkDirs = null)
{
    /// <summary>
    /// Selects the agent's mounts, which are dind's too: where the git filter serves anything, those outside what it
    /// serves and the fail-closed mount over each directory it serves, an empty read-only tmpfs, which hides anything
    /// mounted inside it anyway; otherwise <paramref name="mounts"/>.
    /// </summary>
    /// <param name="mounts">
    /// The mounts over the project mount: none in a submodule's checkout
    /// (<see cref="SubmoduleExports.RefuseMountsInCheckouts"/>).
    /// </param>
    /// <remarks>
    /// <para>pen-mount mounts the filter only over a read-only mount at a directory the filter serves. The fail-closed
    /// mount is a tmpfs rather than a bind of an empty directory: Docker Desktop for Mac puts a deny delete ACL on the
    /// host directory under a bind, which keeps the watcher and the session-end check from moving it aside, and a
    /// tmpfs gets none.</para>
    /// <para>Nothing binds a directory on the way to a submodule's checkout or a nested clone's .git over itself here:
    /// Docker would resolve that source on the host, following a symlink put there since it was checked. pen-mount
    /// binds each in the agent's mount namespace before it mounts the filter, without following symlinks, and the
    /// entrypoint waits for every filter mount before the agent runs.</para>
    /// </remarks>
    public IReadOnlyList<Mount> SelectAgentMounts(IReadOnlyList<Mount> mounts)
    {
        var roots = Plan.FilterRoots;
        if (roots.Count == 0)
            return mounts;
        return [.. mounts.Where(mount => !roots.Any(root => PathChecks.IsInside(root, mount.Path))),
            .. roots.Select(Mount.EmptyReadOnly),
            .. LinkDirs ?? []];
    }
}

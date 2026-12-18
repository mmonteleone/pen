using System.Text;
using Pen.GitProtection;
using Pen.Platform;
using Pen.Shared.Control;

namespace Pen.Sessions;

/// <summary>What the proxy watches and serves, as a session's containers are wired for it.</summary>
/// <param name="Plan">What the proxy watches and serves.</param>
/// <param name="LinkDirs">
/// Where the session copied the symlinks linked worktrees' gitdirs go through (<see cref="WorktreeExports.LinkDirs"/>):
/// each is mounted read-only in the agent's container at the path of the directory it copies, from its copy.
/// </param>
/// <param name="Protect">
/// What the proxy's start.sh protects in the agent's mount namespace (proxy.json's), which the entrypoint waits for
/// (<see cref="ProtectVariable"/>); null for nothing.
/// </param>
internal sealed record ProxyFileWiring(
    ProxyFilePlan Plan,
    IReadOnlyList<Mount>? LinkDirs = null,
    ProxyConfigFile.ProtectSettings? Protect = null)
{
    /// <summary>
    /// The agent's environment variable naming what the entrypoint waits for start.sh to protect before the agent
    /// runs: a line each, <see cref="SelfBindPrefix"/> or <see cref="ReadOnlyPrefix"/> and the path.
    /// </summary>
    public const string ProtectVariable = "PEN_PROTECT";

    /// <summary>What starts the line of a directory bound over itself (<see cref="ProtectVariable"/>).</summary>
    public const string SelfBindPrefix = "self-bind:";

    /// <summary>What starts the line of a file or directory made read-only (<see cref="ProtectVariable"/>).</summary>
    /// <remarks>The same as in <c>pen-proxy check</c>'s output (<c>MountTargets</c>), where "read-only:" is a
    /// read-only git filter export's instead.</remarks>
    public const string ReadOnlyPrefix = "protect:";

    /// <summary>
    /// The most bytes <see cref="ProtectVariable"/>'s value may take: Linux refuses to start a program with an
    /// environment string longer than 128 KiB (MAX_ARG_STRLEN), the variable's name, its <c>=</c> and the closing NUL
    /// included, so the agent's container wouldn't start.
    /// </summary>
    public static readonly int MaxProtectBytes = (128 * 1024) - ProtectVariable.Length - 2;

    /// <summary>
    /// Formats <see cref="ProtectVariable"/>'s value: a line for each protected path, in proxy.json's order; or null
    /// where nothing is protected.
    /// </summary>
    /// <remarks>No path holds a control character (<c>ProtectEntry</c>, and pen-proxy refuses one).</remarks>
    public string? FormatProtect() => FormatProtect(Protect);

    /// <summary>
    /// Refuses to start a session whose <see cref="ProtectVariable"/> would take more than
    /// <see cref="MaxProtectBytes"/>, which the agent's container couldn't start with.
    /// </summary>
    /// <param name="protect">What start.sh is to protect, or null for nothing.</param>
    /// <exception cref="PenException">It would.</exception>
    public static void ThrowIfProtectTooLong(ProxyConfigFile.ProtectSettings? protect)
    {
        if (FormatProtect(protect) is not { } value)
            return;
        var bytes = Encoding.UTF8.GetByteCount(value);
        if (bytes <= MaxProtectBytes)
            return;
        throw new PenException($"protect: the paths pen protects, and the directories it binds over themselves for " +
            $"them, take {bytes} bytes in the agent's environment, and Linux allows at most {MaxProtectBytes}: " +
            "protect fewer paths, or the directories they're in");
    }

    private static string? FormatProtect(ProxyConfigFile.ProtectSettings? protect) =>
        protect is { Paths.Count: > 0 }
            ? string.Join('\n', protect.Paths.Select(path =>
                (path.Kind == ProxyConfigFile.SelfBindKind ? SelfBindPrefix : ReadOnlyPrefix) + path.Path))
            : null;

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

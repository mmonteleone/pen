using Pen.Proxy.GitFilter;
using Pen.Shared.Control;

namespace Pen.Proxy.Protection;

/// <summary>The process start.sh protected paths for, the init of the agent's container, with what the watch on
/// protect's mounts reads of it beyond its mount table.</summary>
internal interface IProtectTarget : IMountTarget
{
    /// <summary>Identifies the mount on top at <paramref name="path"/> in the target's mount namespace, and the file
    /// or directory at its root, as a lookup of the path there reaches them, never following a symlink.</summary>
    /// <param name="path">An absolute path in normal form.</param>
    /// <returns>The mount, or null where it can't be told.</returns>
    public ProtectMountIdentity? IdentifyMountAt(string path);
}

namespace Pen.Proxy.Protection;

/// <summary>What's at a protected path in pen-proxy's container, as <c>pen-mount --protect</c> would take it.
/// </summary>
internal enum ProtectableState
{
    /// <summary>Nothing is there, reached without a symlink: pen-mount exits 3, protecting nothing, and start.sh goes
    /// on.</summary>
    Absent,

    /// <summary>What pen-mount protects: a directory, or for a path made read-only, a directory or a regular file,
    /// reached without a symlink.</summary>
    Protectable,

    /// <summary>What pen-mount refuses: a symlink there or on the way, or anything else that isn't
    /// <see cref="Protectable"/>. It exits 4, protecting nothing, and start.sh goes on.</summary>
    Refused,
}

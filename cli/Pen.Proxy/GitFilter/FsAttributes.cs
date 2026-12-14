namespace Pen.Proxy.GitFilter;

/// <summary>The attributes of a file in an export, as the server reports them to one caller.</summary>
/// <remarks>
/// <para>
/// The owner is always the caller, so Git in the sandbox sees a repo it owns (its safe.directory check) whatever the
/// host's IDs are. .NET exposes neither the link count nor the change time: the count is nominal (2 for a directory,
/// 1 otherwise), and callers that need a change time use <see cref="MTime"/>.
/// </para>
/// <para>
/// A symlink's mode is always 0777, as on Linux. .NET stats a symlink's target to fill in its mode, and that is the
/// host file the link points at, which the sandbox mustn't learn about.
/// </para>
/// </remarks>
/// <param name="Id">The server's ID for the file, stable while it keeps its path or moves through the server.</param>
/// <param name="Type">The file's type, without following a symlink.</param>
/// <param name="Mode">The permission bits, setuid, setgid and sticky included (12 bits).</param>
/// <param name="Size">The size in bytes: a symlink's target's length, a nominal 4096 for a directory.</param>
/// <param name="MTime">The last write time, UTC.</param>
/// <param name="ATime">The last access time, UTC.</param>
/// <param name="Owner">The caller, reported as the owner.</param>
internal readonly record struct FsAttributes(
    ulong Id,
    FsNodeType Type,
    uint Mode,
    long Size,
    DateTime MTime,
    DateTime ATime,
    FsCaller Owner)
{
    /// <summary>Gets the nominal link count.</summary>
    public uint LinkCount => Type == FsNodeType.Directory ? 2u : 1u;
}

/// <summary>What a path in an export holds.</summary>
internal enum FsNodeType : byte
{
    /// <summary>A regular file, or anything else that isn't a directory or symlink.</summary>
    File,

    /// <summary>A directory.</summary>
    Directory,

    /// <summary>A symlink, which the server reports but never follows.</summary>
    Symlink,
}

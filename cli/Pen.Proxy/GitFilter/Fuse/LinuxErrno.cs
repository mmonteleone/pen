namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>The Linux errno values FUSE replies carry (negated), and the one each <see cref="FsStatus"/> maps to.
/// </summary>
/// <remarks>pen-proxy serves FUSE only on Linux, so these are Linux's numbers on every architecture it runs on.
/// </remarks>
internal static class LinuxErrno
{
    public const int EPERM = 1;
    public const int ENOENT = 2;
    public const int EIO = 5;
    public const int EBADF = 9;
    public const int EACCES = 13;
    public const int EEXIST = 17;
    public const int ENOTDIR = 20;
    public const int EISDIR = 21;
    public const int EINVAL = 22;
    public const int ENFILE = 23;
    public const int ENAMETOOLONG = 36;
    public const int ENOSYS = 38;
    public const int ENOTEMPTY = 39;
    public const int EPROTO = 71;
    public const int ESTALE = 116;

    /// <summary>Gets the errno a status is reported with.</summary>
    /// <param name="status">How an operation on the export ended.</param>
    /// <returns>0 for <see cref="FsStatus.Ok"/>, otherwise a positive errno.</returns>
    /// <remarks>
    /// An ID that no longer names what it did is ESTALE, never ENOENT: the kernel then looks the name up again, while
    /// ENOENT would tell an open descriptor's reader that a file it holds is gone. That covers a superseded version's
    /// ID and a directory on the way that the host replaced with a symlink, which the server doesn't follow and the
    /// kernel finds as a symlink when it looks again. A refusal by the export's rules is EACCES, as Git words a
    /// permission problem. The server running out of descriptors is ENFILE, a shortage for the system as the agent sees
    /// it, which closing files can relieve, rather than EIO, which says the file is broken.
    /// </remarks>
    public static int Of(FsStatus status) => status switch
    {
        FsStatus.Ok => 0,
        FsStatus.NotFound => ENOENT,
        FsStatus.Stale => ESTALE,
        FsStatus.Superseded => ESTALE,
        FsStatus.NotDirectory => ENOTDIR,
        FsStatus.IsDirectory => EISDIR,
        FsStatus.SymlinkInPath => ESTALE,
        FsStatus.Invalid => EINVAL,
        FsStatus.Exists => EEXIST,
        FsStatus.NotEmpty => ENOTEMPTY,
        FsStatus.Refused => EACCES,
        FsStatus.NameTooLong => ENAMETOOLONG,
        FsStatus.AccessDenied => EACCES,
        FsStatus.TooManyOpenFiles => ENFILE,
        FsStatus.Io => EIO,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "not a status"),
    };
}

using System.Diagnostics.CodeAnalysis;
using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// What a whole read of a git dir file found (<see cref="IGitDirFiles.Read(string, int, Func{long, bool}?)"/>).
/// </summary>
/// <param name="Status">How it ended.</param>
/// <param name="Bytes">The file's bytes, when the status is <see cref="GitDirFileStatus.Read"/>.</param>
/// <param name="Stat">The file's stat after the read, when the status is <see cref="GitDirFileStatus.Read"/>.</param>
internal readonly record struct GitDirFileRead(GitDirFileStatus Status, byte[]? Bytes, FileStat Stat)
{
    /// <summary>Gets whether the file was read whole, so <see cref="Bytes"/> holds it.</summary>
    [MemberNotNullWhen(true, nameof(Bytes))]
    public bool IsRead => Status == GitDirFileStatus.Read && Bytes is not null;

    /// <summary>Makes the outcome of a read that found no bytes to return.</summary>
    public static GitDirFileRead Failed(GitDirFileStatus status) => new(status, null, default);
}

/// <summary>How a whole read of a git dir file ended.</summary>
internal enum GitDirFileStatus
{
    /// <summary>The file was read whole, and didn't change while it was read.</summary>
    Read,

    /// <summary>Nothing is at the path, or a directory on the way is missing.</summary>
    Missing,

    /// <summary>A symlink, directory or anything else but a regular file is at the path.</summary>
    NotRegular,

    /// <summary>The file holds more than the limit.</summary>
    TooLarge,

    /// <summary>The caller didn't admit the file's size, so it wasn't read.</summary>
    NotAdmitted,

    /// <summary>The file grew, shrank or was changed while it was read.</summary>
    Changed,

    /// <summary>The host refused access.</summary>
    AccessDenied,

    /// <summary>The read failed for another reason.</summary>
    Failed,
}

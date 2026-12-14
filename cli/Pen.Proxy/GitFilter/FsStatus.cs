namespace Pen.Proxy.GitFilter;

/// <summary>How an operation on an export ended; each transport maps it to its own error codes.</summary>
internal enum FsStatus
{
    /// <summary>It succeeded.</summary>
    Ok,

    /// <summary>The name isn't in the directory, or the file went while it was being read.</summary>
    NotFound,

    /// <summary>
    /// The ID isn't one this server gave out, or its path no longer holds a file of the type it was given for.
    /// </summary>
    Stale,

    /// <summary>
    /// The ID names an earlier version of a file whose path now has a newer version's ID (see
    /// <see cref="NodeIds.TryNewVersion"/>). It isn't stale, but what's at the path doesn't answer for it.
    /// </summary>
    Superseded,

    /// <summary>A directory was needed and the ID names something else.</summary>
    NotDirectory,

    /// <summary>A file's contents were asked for and the ID names a directory.</summary>
    IsDirectory,

    /// <summary>A directory on the way to the path is a symlink, which the server never follows on the host.</summary>
    SymlinkInPath,

    /// <summary>
    /// The request can't apply: a name such as "." or one holding "/", a negative offset, or a file type without
    /// that operation (reading a symlink's contents).
    /// </summary>
    Invalid,

    /// <summary>
    /// The name is taken: by an entry, or on a file system that folds names, by one spelled another way (see
    /// <see cref="ExportFileSystem.CheckNewName"/>).
    /// </summary>
    Exists,

    /// <summary>A directory to remove still has entries.</summary>
    NotEmpty,

    /// <summary>
    /// The export's rules refuse the change. <see cref="FsChange.Refusal"/> says why, unless Git meets the refusal
    /// routinely.
    /// </summary>
    Refused,

    /// <summary>A name is longer than <see cref="ExportFileSystem.MaxNameBytes"/> bytes of UTF-8.</summary>
    NameTooLong,

    /// <summary>The host refused the server access.</summary>
    AccessDenied,

    /// <summary>
    /// The server has no descriptor left to open the file with, for now: closing files, as Git does with its packs,
    /// lets it try again.
    /// </summary>
    TooManyOpenFiles,

    /// <summary>The host failed the operation for another reason.</summary>
    Io,
}

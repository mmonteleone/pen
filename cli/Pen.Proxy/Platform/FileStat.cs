namespace Pen.Proxy.Platform;

/// <summary>What <c>stat</c> reports of a file that the git filter uses.</summary>
/// <param name="File">Its device and inode.</param>
/// <param name="Mode">Its permission bits, setuid, setgid and sticky included (12 bits).</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="ATime">Its last access time, UTC.</param>
/// <param name="MTime">Its last modification time, UTC.</param>
/// <param name="CTime">Its last status change time, UTC, which no caller can set: any change to the file moves it.
/// </param>
/// <param name="BirthTime">When the file was made, UTC, or null where its file system doesn't report it. Its inode
/// gets a new one when it's reused, and nothing can set it.</param>
internal readonly record struct FileStat(
    FileId File, uint Mode, long Size, DateTime ATime, DateTime MTime, DateTime CTime, DateTime? BirthTime = null)
{
    /// <summary>
    /// Tells whether another stat of a file shows nothing that a change to its content would move: the same device
    /// and inode, size, modification time, change time and birth time. The access time, which reading moves, isn't
    /// compared.
    /// </summary>
    public bool IsUnchangedFrom(FileStat other) =>
        File == other.File
        && Size == other.Size
        && MTime == other.MTime
        && CTime == other.CTime
        && BirthTime == other.BirthTime;

    /// <summary>Tells whether another stat is of the same file, though its content may have changed since.</summary>
    /// <param name="other">The other stat.</param>
    /// <param name="trustsBirthTimes">
    /// Whether the file system's inode and birth time name one file for as long as it exists, as a Linux disk file
    /// system's do. Where they don't, or there's no birth time, a file is told apart by everything
    /// <see cref="IsUnchangedFrom"/> compares, so a change to its content makes it another file.
    /// </param>
    public bool IsSameFileAs(FileStat other, bool trustsBirthTimes) =>
        trustsBirthTimes && BirthTime is { } born && other.BirthTime == born
            ? File == other.File
            : IsUnchangedFrom(other);
}

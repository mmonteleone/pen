namespace Pen.Proxy.Platform;

/// <summary>What <c>stat</c> reports of a file that the git filter uses.</summary>
/// <param name="File">Its device and inode.</param>
/// <param name="Mode">Its permission bits, setuid, setgid and sticky included (12 bits).</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="ATime">Its last access time, UTC.</param>
/// <param name="MTime">Its last modification time, UTC.</param>
/// <param name="CTime">Its last status change time, UTC, which no caller can set: any change to the file moves it.
/// </param>
internal readonly record struct FileStat(
    FileId File, uint Mode, long Size, DateTime ATime, DateTime MTime, DateTime CTime)
{
    /// <summary>
    /// Tells whether another stat of a file shows nothing that a change to its content would move: the same device
    /// and inode, size, modification time and change time. The access time, which reading moves, isn't compared.
    /// </summary>
    public bool IsUnchangedFrom(FileStat other) =>
        File == other.File && Size == other.Size && MTime == other.MTime && CTime == other.CTime;
}

namespace Pen.Platform;

/// <summary>
/// What stat(2) says about a file: which file it is, how many names it has, and whether it's a directory, a
/// symlink or a regular file.
/// </summary>
/// <param name="Device">The device it's on.</param>
/// <param name="Inode">Its inode number on that device.</param>
/// <param name="IsDirectory">Whether it's a directory.</param>
/// <param name="IsSymlink">Whether it's a symlink (only when the symlink itself was asked about).</param>
/// <param name="Links">Its link count: how many directory entries name it (2 or more for a hard-linked file).</param>
/// <param name="IsRegularFile">Whether it's a regular file: not a directory, symlink, FIFO, socket or device.</param>
/// <param name="BirthTime">
/// When it was created, in nanoseconds since the Unix epoch, or null where the file system doesn't say.
/// </param>
/// <param name="Owner">The user ID that owns it, or null where stat didn't say.</param>
/// <param name="Permissions">Its permission bits, or null where stat didn't say.</param>
/// <param name="Size">Its size in bytes, or null where stat didn't say.</param>
/// <param name="ModifiedTime">When its content last changed, in nanoseconds since the Unix epoch, or null where stat
/// didn't say.</param>
/// <param name="ChangedTime">When its content or status last changed (ctime), in nanoseconds since the Unix epoch, or
/// null where stat didn't say.</param>
/// <remarks>
/// Device and inode name one file however the path to it was spelled: through a symlink, "..", or a macOS firmlink
/// (/System/Volumes/Data/Users is /Users), which realpath(3) leaves as written. They name it only while it exists:
/// ext4 gives a directory made just after another is removed the removed one's inode, so a file that must be the same
/// one later is also told apart by its birth time.
/// </remarks>
internal readonly record struct FileStatus(ulong Device, ulong Inode, bool IsDirectory, bool IsSymlink, ulong Links,
    bool IsRegularFile, long? BirthTime = null, uint? Owner = null, UnixFileMode? Permissions = null,
    ulong? Size = null, long? ModifiedTime = null, long? ChangedTime = null);

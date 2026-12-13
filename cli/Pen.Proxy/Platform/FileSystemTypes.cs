namespace Pen.Proxy.Platform;

/// <summary>
/// Sorts Linux file system types, the magic numbers <c>statfs</c> reports, by where their files live.
/// </summary>
internal static class FileSystemTypes
{
    // From linux/magic.h, and the file systems' own sources where it has none.
    private const uint Ext4 = 0xEF53; // ext2 and ext3 too
    private const uint Xfs = 0x58465342;
    private const uint Btrfs = 0x9123683E;
    private const uint Tmpfs = 0x01021994;
    private const uint F2fs = 0xF2F52010;
    private const uint Overlay = 0x794C7630;
    private const uint Bcachefs = 0xCA451A4E;
    private const uint Fuse = 0x65735546; // virtiofs too, as OrbStack and Docker Desktop share host directories
    private const uint FakeOwner = 0x6A656A63; // Docker VMM's fakeowner, over its virtiofs shares
    private const uint V9fs = 0x01021997; // 9p, as WSL and some VMs share host directories
    private const uint Vboxsf = 0x786F4256;

    /// <summary>Gets where a file system type's files live.</summary>
    /// <param name="type">The <c>f_type</c> <c>statfs</c> reported.</param>
    /// <remarks>
    /// Types not listed are <see cref="FileSystemKind.Unknown"/>, ZFS among them, since a ZFS dataset can be made
    /// to ignore case without the casefold flag. XFS's ASCII case folding, deprecated and since removed from Linux,
    /// isn't told apart. Network shares (NFS, SMB and CIFS) are <see cref="FileSystemKind.Unknown"/> too: whatever
    /// serves them is another machine, which may be shared with other users, so nothing is written there to find out
    /// how it treats names.
    /// </remarks>
    public static FileSystemKind Classify(uint type) => type switch
    {
        Ext4 or Xfs or Btrfs or Tmpfs or F2fs or Bcachefs => FileSystemKind.Local,
        Overlay => FileSystemKind.Overlay,
        Fuse or FakeOwner or V9fs or Vboxsf => FileSystemKind.VmShared,
        _ => FileSystemKind.Unknown,
    };

    /// <summary>Tells whether a kind of file system's stats show each change the host makes as it's made.</summary>
    /// <remarks>
    /// A VM's file sharing, or a file system of a kind not known here, needn't. Docker Desktop's keeps a directory's
    /// times and link count as a running container first read them while the host adds entries, though a listing
    /// and a lookup of a new name find them.
    /// </remarks>
    public static bool TrustsStats(FileSystemKind kind) => kind is FileSystemKind.Local or FileSystemKind.Overlay;
}

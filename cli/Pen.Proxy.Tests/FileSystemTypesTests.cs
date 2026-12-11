using Pen.Proxy.Platform;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class FileSystemTypesTests
{
    [Theory]
    [InlineData(0xEF53u)] // ext2, ext3 and ext4
    [InlineData(0x58465342u)] // XFS
    [InlineData(0x9123683Eu)] // Btrfs
    [InlineData(0x01021994u)] // tmpfs
    [InlineData(0xF2F52010u)] // F2FS
    [InlineData(0xCA451A4Eu)] // bcachefs
    public void LinuxDiskAndMemoryFileSystemsAreLocal(uint type) =>
        Assert.Equal(FileSystemKind.Local, FileSystemTypes.Classify(type));

    [Fact]
    public void AnOverlayIsAnOverlay() =>
        Assert.Equal(FileSystemKind.Overlay, FileSystemTypes.Classify(0x794C7630u));

    [Theory]
    [InlineData(0x65735546u)] // FUSE, virtiofs included
    [InlineData(0x6A656A63u)] // Docker VMM's fakeowner
    [InlineData(0x01021997u)] // 9p
    [InlineData(0x786F4256u)] // VirtualBox shared folders
    public void VmFileSharingIsAVmShare(uint type) =>
        Assert.Equal(FileSystemKind.VmShared, FileSystemTypes.Classify(type));

    [Theory]
    [InlineData(0x6969u)] // NFS, where nothing is written to find out how names are treated
    [InlineData(0x517Bu)] // SMB
    [InlineData(0xFF534D42u)] // CIFS
    [InlineData(0xFE534D42u)] // SMB2
    [InlineData(0x2FC12FC1u)] // ZFS, which can ignore case without the casefold flag
    [InlineData(0u)]
    [InlineData(0x12345678u)]
    public void AnythingElseIsUnknown(uint type) =>
        Assert.Equal(FileSystemKind.Unknown, FileSystemTypes.Classify(type));

    [Fact]
    public void OnLinux_ADirectorysTypeAndCasefoldFlagAreRead_AndAFileHasNoFlagToTell()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "statfs and the casefold flag are read only on Linux");
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "file");
        File.WriteAllText(file, "");
        var type = Native.FileSystemType(t.Path);

        Assert.NotEqual(0u, type);
        Assert.Null(Native.IsCaseFolded(file));
        Assert.Null(Native.IsCaseFolded(Path.Combine(t.Path, "missing")));
        Assert.Throws<IOException>(() => Native.FileSystemType(Path.Combine(t.Path, "missing")));
        // A temp dir isn't made with the casefold flag, and a local file system keeps flags to read.
        Assert.SkipUnless(
            FileSystemTypes.Classify(type) is FileSystemKind.Local or FileSystemKind.Overlay,
            $"the temp dir's file system {type:X} isn't local");
        Assert.False(Native.IsCaseFolded(t.Path));
    }
}

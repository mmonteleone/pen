using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Pen.Proxy.GitFilter;
using Pen.Proxy.GitFilter.Fuse;

namespace Pen.Proxy.Tests;

public class FuseLayoutTests
{
    private static int SizeOf<T>()
        where T : struct => Unsafe.SizeOf<T>();

    private static int OffsetOf<T>(string field) => (int)Marshal.OffsetOf<T>(field);

    [Fact]
    public void EachStructHasTheKernelsSize()
    {
        // The sizes linux/fuse.h gives for protocol 7.31.
        Assert.Equal(40, SizeOf<FuseLayout.InHeader>());
        Assert.Equal(16, SizeOf<FuseLayout.OutHeader>());
        Assert.Equal(16, SizeOf<FuseLayout.InitIn>());
        Assert.Equal(64, SizeOf<FuseLayout.InitOut>());
        Assert.Equal(88, SizeOf<FuseLayout.Attr>());
        Assert.Equal(128, SizeOf<FuseLayout.EntryOut>());
        Assert.Equal(104, SizeOf<FuseLayout.AttrOut>());
        Assert.Equal(8, SizeOf<FuseLayout.ForgetIn>());
        Assert.Equal(8, SizeOf<FuseLayout.BatchForgetIn>());
        Assert.Equal(16, SizeOf<FuseLayout.ForgetOne>());
        Assert.Equal(16, SizeOf<FuseLayout.GetAttrIn>());
        Assert.Equal(88, SizeOf<FuseLayout.SetAttrIn>());
        Assert.Equal(16, SizeOf<FuseLayout.MknodIn>());
        Assert.Equal(8, SizeOf<FuseLayout.MkdirIn>());
        Assert.Equal(8, SizeOf<FuseLayout.RenameIn>());
        Assert.Equal(16, SizeOf<FuseLayout.Rename2In>());
        Assert.Equal(8, SizeOf<FuseLayout.LinkIn>());
        Assert.Equal(8, SizeOf<FuseLayout.OpenIn>());
        Assert.Equal(16, SizeOf<FuseLayout.CreateIn>());
        Assert.Equal(16, SizeOf<FuseLayout.OpenOut>());
        Assert.Equal(24, SizeOf<FuseLayout.ReleaseIn>());
        Assert.Equal(40, SizeOf<FuseLayout.ReadIn>());
        Assert.Equal(40, SizeOf<FuseLayout.WriteIn>());
        Assert.Equal(8, SizeOf<FuseLayout.WriteOut>());
        Assert.Equal(80, SizeOf<FuseLayout.StatfsOut>());
        Assert.Equal(8, SizeOf<FuseLayout.AccessIn>());
        Assert.Equal(24, SizeOf<FuseLayout.Dirent>());
    }

    [Fact]
    public void FieldsAreWhereTheKernelPutsThem()
    {
        Assert.Equal(8, OffsetOf<FuseLayout.InHeader>(nameof(FuseLayout.InHeader.Unique)));
        Assert.Equal(16, OffsetOf<FuseLayout.InHeader>(nameof(FuseLayout.InHeader.NodeId)));
        Assert.Equal(24, OffsetOf<FuseLayout.InHeader>(nameof(FuseLayout.InHeader.Uid)));
        Assert.Equal(28, OffsetOf<FuseLayout.InHeader>(nameof(FuseLayout.InHeader.Gid)));
        Assert.Equal(4, OffsetOf<FuseLayout.OutHeader>(nameof(FuseLayout.OutHeader.Error)));
        Assert.Equal(16, OffsetOf<FuseLayout.InitOut>(nameof(FuseLayout.InitOut.MaxBackground)));
        Assert.Equal(20, OffsetOf<FuseLayout.InitOut>(nameof(FuseLayout.InitOut.MaxWrite)));
        Assert.Equal(24, OffsetOf<FuseLayout.InitOut>(nameof(FuseLayout.InitOut.TimeGran)));
        Assert.Equal(28, OffsetOf<FuseLayout.InitOut>(nameof(FuseLayout.InitOut.MaxPages)));
        Assert.Equal(48, OffsetOf<FuseLayout.Attr>(nameof(FuseLayout.Attr.ATimeNsec)));
        Assert.Equal(60, OffsetOf<FuseLayout.Attr>(nameof(FuseLayout.Attr.Mode)));
        Assert.Equal(64, OffsetOf<FuseLayout.Attr>(nameof(FuseLayout.Attr.NLink)));
        Assert.Equal(68, OffsetOf<FuseLayout.Attr>(nameof(FuseLayout.Attr.Uid)));
        Assert.Equal(72, OffsetOf<FuseLayout.Attr>(nameof(FuseLayout.Attr.Gid)));
        Assert.Equal(80, OffsetOf<FuseLayout.Attr>(nameof(FuseLayout.Attr.BlkSize)));
        Assert.Equal(16, OffsetOf<FuseLayout.EntryOut>(nameof(FuseLayout.EntryOut.EntryValid)));
        Assert.Equal(32, OffsetOf<FuseLayout.EntryOut>(nameof(FuseLayout.EntryOut.EntryValidNsec)));
        Assert.Equal(40, OffsetOf<FuseLayout.EntryOut>(nameof(FuseLayout.EntryOut.Attr)));
        Assert.Equal(16, OffsetOf<FuseLayout.AttrOut>(nameof(FuseLayout.AttrOut.Attr)));
        Assert.Equal(8, OffsetOf<FuseLayout.GetAttrIn>(nameof(FuseLayout.GetAttrIn.Fh)));
        Assert.Equal(16, OffsetOf<FuseLayout.SetAttrIn>(nameof(FuseLayout.SetAttrIn.Size)));
        Assert.Equal(32, OffsetOf<FuseLayout.SetAttrIn>(nameof(FuseLayout.SetAttrIn.ATime)));
        Assert.Equal(56, OffsetOf<FuseLayout.SetAttrIn>(nameof(FuseLayout.SetAttrIn.ATimeNsec)));
        Assert.Equal(68, OffsetOf<FuseLayout.SetAttrIn>(nameof(FuseLayout.SetAttrIn.Mode)));
        Assert.Equal(76, OffsetOf<FuseLayout.SetAttrIn>(nameof(FuseLayout.SetAttrIn.Uid)));
        Assert.Equal(80, OffsetOf<FuseLayout.SetAttrIn>(nameof(FuseLayout.SetAttrIn.Gid)));
        Assert.Equal(8, OffsetOf<FuseLayout.Rename2In>(nameof(FuseLayout.Rename2In.Flags)));
        Assert.Equal(8, OffsetOf<FuseLayout.CreateIn>(nameof(FuseLayout.CreateIn.Umask)));
        Assert.Equal(16, OffsetOf<FuseLayout.ReadIn>(nameof(FuseLayout.ReadIn.Size)));
        Assert.Equal(16, OffsetOf<FuseLayout.WriteIn>(nameof(FuseLayout.WriteIn.Size)));
        Assert.Equal(40, OffsetOf<FuseLayout.StatfsOut>(nameof(FuseLayout.StatfsOut.BSize)));
        Assert.Equal(44, OffsetOf<FuseLayout.StatfsOut>(nameof(FuseLayout.StatfsOut.NameLen)));
        Assert.Equal(16, OffsetOf<FuseLayout.Dirent>(nameof(FuseLayout.Dirent.NameLen)));
        Assert.Equal(20, OffsetOf<FuseLayout.Dirent>(nameof(FuseLayout.Dirent.Type)));
    }

    [Theory]
    [InlineData(1, 32)]
    [InlineData(8, 32)]
    [InlineData(9, 40)]
    [InlineData(16, 40)]
    [InlineData(255, 280)]
    public void ADirentIsPaddedToEightBytes(int nameLength, int size) =>
        Assert.Equal(size, FuseLayout.DirentSize(nameLength));

    [Fact]
    public void DirentsAreWrittenWithTheirCookiesTypesAndZeroPadding()
    {
        var owner = new FsCaller(1, 2);
        var file = new FsAttributes(10, FsNodeType.File, 0x1A4, 5, default, default, owner);
        var directory = file with { Id = 11, Type = FsNodeType.Directory };
        var symlink = file with { Id = 12, Type = FsNodeType.Symlink };
        DirEntry[] entries = [new("a", 3, file), new("12345678", 4, directory), new("é123456", 5, symlink)];
        var reply = new byte[16 + 128].AsSpan();
        reply.Fill(0xFF);

        var length = FuseServer.WriteDirents(reply, entries);

        Assert.Equal(16 + 32 + 32 + 32, length);
        AssertDirent(reply[16..48], 10, 3, "a", 8);
        AssertDirent(reply[48..80], 11, 4, "12345678", 4);
        AssertDirent(reply[80..112], 12, 5, "é123456", 10);
    }

    [Fact]
    public void DirentsThatDontFitAreLeftForTheNextRead()
    {
        var file = new FsAttributes(10, FsNodeType.File, 0x1A4, 5, default, default, default);
        DirEntry[] entries = [new("a", 3, file), new("b", 4, file), new("c", 5, file)];

        var length = FuseServer.WriteDirents(new byte[16 + 70], entries);

        Assert.Equal(16 + 64, length);
    }

    private static void AssertDirent(ReadOnlySpan<byte> slot, ulong ino, ulong cookie, string name, uint type)
    {
        var dirent = MemoryMarshal.Read<FuseLayout.Dirent>(slot);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        Assert.Equal(
            (ino, cookie, (uint)nameBytes.Length, type), (dirent.Ino, dirent.Off, dirent.NameLen, dirent.Type));
        Assert.Equal(nameBytes, slot.Slice(FuseLayout.DirentNameOffset, nameBytes.Length).ToArray());
        var padding = slot[(FuseLayout.DirentNameOffset + nameBytes.Length)..].ToArray();
        Assert.All(padding, zero => Assert.Equal(0, zero));
    }

    [Fact]
    public void EveryStatusHasADeliberateErrno()
    {
        var expected = new Dictionary<FsStatus, int>
        {
            [FsStatus.Ok] = 0,
            [FsStatus.NotFound] = 2,
            [FsStatus.Stale] = 116,
            [FsStatus.Superseded] = 116,
            [FsStatus.NotDirectory] = 20,
            [FsStatus.IsDirectory] = 21,
            [FsStatus.SymlinkInPath] = 116,
            [FsStatus.Invalid] = 22,
            [FsStatus.Exists] = 17,
            [FsStatus.NotEmpty] = 39,
            [FsStatus.Refused] = 13,
            [FsStatus.NameTooLong] = 36,
            [FsStatus.AccessDenied] = 13,
            [FsStatus.TooManyOpenFiles] = 23,
            [FsStatus.Io] = 5,
        };

        Assert.Equal(Enum.GetValues<FsStatus>().Order(), expected.Keys.Order());
        foreach (var (status, errno) in expected)
            Assert.Equal((status, errno), (status, LinuxErrno.Of(status)));
    }

    [Fact]
    public void AttributesNameTheCallerAsOwner_WithTheirTypeAndTimes()
    {
        var caller = new FsCaller(1234, 5678);
        var mtime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567);
        var atime = new DateTime(1969, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(5);
        var attributes = new FsAttributes(77, FsNodeType.Directory, 0x1ED, 4096, mtime, atime, caller);

        var attr = FuseServer.AttrOf(attributes);

        Assert.Equal((77UL, 4096UL, 8UL), (attr.Ino, attr.Size, attr.Blocks));
        Assert.Equal((0x41EDu, 2u, 1234u, 5678u), (attr.Mode, attr.NLink, attr.Uid, attr.Gid));
        var seconds = (ulong)(mtime - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond;
        Assert.Equal((seconds, 123456700u), (attr.MTime, attr.MTimeNsec));
        Assert.Equal((attr.MTime, attr.MTimeNsec), (attr.CTime, attr.CTimeNsec));
        Assert.Equal((unchecked((ulong)-1L), 500u), (attr.ATime, attr.ATimeNsec));
    }

    [Fact]
    public void EntriesAndAttributesAreValidForNoTime()
    {
        var attributes = new FsAttributes(77, FsNodeType.File, 0x1A4, 1, default, default, new FsCaller(1, 2));

        var entry = FuseServer.EntryOf(attributes);
        var attr = FuseServer.AttrOutOf(attributes);

        Assert.Equal((77UL, 0UL), (entry.NodeId, entry.Generation));
        Assert.Equal(
            (0UL, 0UL, 0u, 0u), (entry.EntryValid, entry.AttrValid, entry.EntryValidNsec, entry.AttrValidNsec));
        Assert.Equal((0UL, 0u), (attr.AttrValid, attr.AttrValidNsec));
        Assert.Equal(0x81A4u, entry.Attr.Mode);
    }
}

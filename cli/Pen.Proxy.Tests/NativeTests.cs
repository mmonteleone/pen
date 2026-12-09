using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class NativeTests
{
    [Fact]
    public void OnLinux_TheDescriptorLimitIsRaisedToTheHardLimit()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Throws<PlatformNotSupportedException>(() => Native.RaiseOpenFileLimit());
            return;
        }

        var raised = Native.RaiseOpenFileLimit();

        var (soft, hard) = Native.OpenFileLimits();
        Assert.Equal((hard, hard), (raised, soft));
    }

    [Theory]
    [InlineData(23)]
    [InlineData(24)]
    public void AnOpenWithNoDescriptorLeftIsToldApartFromAFileThatIsntThere(int errno)
    {
        // ENFILE and EMFILE have these numbers on Linux and macOS alike.
        var failure = Native.OpenFailure(errno, "/export/objects/pack/pack-1.pack");

        Assert.IsType<TooManyOpenFilesException>(failure);
        Assert.Equal(FsStatus.TooManyOpenFiles, ExportFileSystem.StatusOf(failure));
        Assert.IsType<FileNotFoundException>(Native.OpenFailure(2, "/export/gone"));
        Assert.Null(Native.OpenFailure(OperatingSystem.IsMacOS() ? 62 : 40, "/export/a-symlink"));
    }

    [Fact]
    public void AStatOfAPathOrItsOpenFile_NamesTheFileAsLstatAndFstatDo_WithItsTimes()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "file");
        File.WriteAllText(path, "ours");

        Assert.True(Native.TryStat(path, out var stat));
        using var handle = File.OpenHandle(path);
        var opened = Native.StatOf(handle);

        Assert.True(Native.TryGetFileId(path, out var file));
        Assert.Equal(file, stat.File);
        Assert.Equal(Native.FileIdOf(handle), opened.File);
        Assert.Equal(stat, opened with { ATime = stat.ATime });
        Assert.Equal((4L, File.GetLastWriteTimeUtc(path)), (stat.Size, stat.MTime));
        Assert.Equal((uint)File.GetUnixFileMode(path), stat.Mode);
        if (stat.BirthTime is { } born)
            Assert.Equal(File.GetCreationTimeUtc(path), born);
        else
            Assert.False(OperatingSystem.IsMacOS(), "APFS reports birth times");
        Assert.False(Native.TryStat(Path.Combine(t.Path, "missing"), out _));
    }
}

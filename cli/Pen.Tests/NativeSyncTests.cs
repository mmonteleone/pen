namespace Pen.Tests;

/// <summary>Which answers to macOS's F_BARRIERFSYNC fall back to plain fsync: only those saying the file system or
/// device can't do it, never a real I/O failure.</summary>
public class NativeSyncTests
{
    [Theory]
    [InlineData(19)] // ENODEV
    [InlineData(22)] // EINVAL
    [InlineData(25)] // ENOTTY
    [InlineData(45)] // ENOTSUP
    [InlineData(78)] // ENOSYS
    [InlineData(102)] // EOPNOTSUPP
    public void AnUnsupportedBarrier_FallsBackToFsync(int errno)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS's errno values");
        Assert.True(Native.IsUnsupportedFcntl(errno));
    }

    [Theory]
    [InlineData(5)] // EIO
    [InlineData(9)] // EBADF
    [InlineData(28)] // ENOSPC
    public void AnIoFailure_IsNoFallback(int errno)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS's errno values");
        Assert.False(Native.IsUnsupportedFcntl(errno));
    }

    [Fact]
    public void SyncingAFile_Succeeds()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "file");
        File.WriteAllText(path, "x");
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
        Native.Sync(handle);
    }
}

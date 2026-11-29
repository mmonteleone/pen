using System.Diagnostics;

namespace Pen.Tests;

/// <summary>Native.Stat reports a file's link count and type, and whether a failure means nothing is there.</summary>
public class FileStatusTests
{
    [Fact]
    public void APlainFileHasOneLinkAndAHardLinkedOneTwo()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "f");
        File.WriteAllText(file, "x");
        Assert.Equal(1UL, Native.Stat(file, follow: false)!.Value.Links);

        var other = Path.Combine(t.Path, "other");
        var r = Process.RunAndCaptureText(new ProcessStartInfo("ln", [file, other]) { RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.Equal(0, r.ExitStatus.ExitCode);

        Assert.Equal(2UL, Native.Stat(file, follow: false)!.Value.Links);
        Assert.Equal(2UL, Native.Stat(other, follow: false)!.Value.Links);
        Assert.Equal(Native.Stat(file, follow: false)!.Value.Inode, Native.Stat(other, follow: false)!.Value.Inode);
    }

    [Fact]
    public void ASymlinkCountsItsOwnLinksUnlessFollowed()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "f");
        File.WriteAllText(file, "x");
        var r = Process.RunAndCaptureText(new ProcessStartInfo("ln", [file, Path.Combine(t.Path, "g")]) { RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.Equal(0, r.ExitStatus.ExitCode);
        var link = Path.Combine(t.Path, "link");
        File.CreateSymbolicLink(link, file);

        Assert.Equal(1UL, Native.Stat(link, follow: false)!.Value.Links);
        Assert.Equal(2UL, Native.Stat(link, follow: true)!.Value.Links);
    }

    [Fact]
    public void OnlyARegularFileIsARegularFile()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "f");
        File.WriteAllText(file, "x");
        var link = Path.Combine(t.Path, "link");
        File.CreateSymbolicLink(link, file);
        var fifo = Path.Combine(t.Path, "fifo");
        var r = Process.RunAndCaptureText(new ProcessStartInfo("mkfifo", [fifo]) { RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.Equal(0, r.ExitStatus.ExitCode);

        Assert.True(Native.Stat(file, follow: false)!.Value.IsRegularFile);
        Assert.True(Native.Stat(link, follow: true)!.Value.IsRegularFile);
        Assert.False(Native.Stat(link, follow: false)!.Value.IsRegularFile);
        Assert.False(Native.Stat(t.Path, follow: false)!.Value.IsRegularFile);
        Assert.False(Native.Stat(fifo, follow: false)!.Value.IsRegularFile);
    }

    [Fact]
    public void OnlyNothingThere_IsMissing_NotALookupThatsDenied()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root searches any directory");
        using var t = new TempDir();
        var shut = t.Sub("shut");
        File.WriteAllText(Path.Combine(shut, "f"), "x");
        File.CreateSymbolicLink(Path.Combine(t.Path, "dangling"), Path.Combine(t.Path, "nowhere"));

        Assert.Null(Native.Stat(Path.Combine(t.Path, "nowhere"), follow: false, out var missing));
        Assert.True(missing);
        Assert.NotNull(Native.Stat(Path.Combine(t.Path, "dangling"), follow: false, out missing));
        Assert.False(missing);
        Assert.Null(Native.Stat(Path.Combine(t.Path, "dangling"), follow: true, out missing));
        Assert.True(missing);
        File.SetUnixFileMode(shut, UnixFileMode.None);
        try
        {
            Assert.Null(Native.Stat(Path.Combine(shut, "f"), follow: false, out missing));
            Assert.False(missing);
            Assert.Null(Native.Stat(Path.Combine(shut, "gone"), follow: false, out missing));
            Assert.False(missing);
        }
        finally
        {
            File.SetUnixFileMode(shut, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}

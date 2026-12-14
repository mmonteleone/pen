using System.Diagnostics;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The host's reads of git dir files (<see cref="GitDirFiles"/>) and the stats they report.</summary>
public class GitDirFilesTests
{
    private static readonly GitDirFiles Files = new();

    [Fact]
    public void AFileIsReadWhole_WithItsStatFromTheSameDescriptor()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "HEAD");
        File.WriteAllText(path, "ref: refs/heads/main\n");
        File.SetUnixFileMode(path, (UnixFileMode)Convert.ToUInt32("640", 8));
        var then = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234567);
        File.SetLastWriteTimeUtc(path, then);

        var read = Files.Read(path, 100);

        Assert.True(read.IsRead);
        Assert.Equal("ref: refs/heads/main\n"u8.ToArray(), read.Bytes);
        Assert.True(Native.TryGetFileId(path, out var file));
        Assert.Equal((file, Convert.ToUInt32("640", 8), 21L), (read.Stat.File, read.Stat.Mode, read.Stat.Size));
        Assert.Equal((then, File.GetLastAccessTimeUtc(path)), (read.Stat.MTime, read.Stat.ATime));
        Assert.True(Files.TryStat(path, out var stat));
        Assert.True(stat.IsUnchangedFrom(read.Stat));
    }

    [Fact]
    public void AModeChangeMovesTheChangeTimeAlone()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "config");
        File.WriteAllText(path, "[core]\n");
        Assert.True(Files.TryStat(path, out var before));
        Thread.Sleep(50);

        File.SetUnixFileMode(path, (UnixFileMode)Convert.ToUInt32("600", 8));

        Assert.True(Files.TryStat(path, out var after));
        Assert.Equal((before.File, before.Size, before.MTime), (after.File, after.Size, after.MTime));
        Assert.True(after.CTime > before.CTime);
        Assert.False(after.IsUnchangedFrom(before));
    }

    [Fact]
    public void AFileShrunkOrRewrittenInPlaceWhileReadIsntTakenAsRead()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "packed-refs");
        var files = new GitDirFiles();
        var then = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.WriteAllText(path, "1111 refs/heads/main\n");
        files.AfterRead = read => File.WriteAllText(read, "1111 refs/heads/m\n");

        Assert.Equal(GitDirFileStatus.Changed, files.Read(path, 100).Status);

        File.WriteAllText(path, "1111 refs/heads/main\n");
        File.SetLastWriteTimeUtc(path, then);
        files.AfterRead = read =>
        {
            using (var stream = new FileStream(read, FileMode.Open, FileAccess.Write))
                stream.Write("2222"u8);
            File.SetLastWriteTimeUtc(read, then.AddSeconds(1));
        };

        Assert.Equal(GitDirFileStatus.Changed, files.Read(path, 100).Status);
        files.AfterRead = null;
        Assert.Equal("2222 refs/heads/main\n"u8.ToArray(), files.Read(path, 100).Bytes);
    }

    [Fact]
    public void ASizeTheCallerDoesntAdmitIsntRead()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "HEAD");
        File.WriteAllText(path, "ref: refs/heads/main\n");
        long? asked = null;

        var read = Files.Read(path, 100, size =>
        {
            asked = size;
            return false;
        });

        Assert.Equal((GitDirFileStatus.NotAdmitted, 21L), (read.Status, asked));
        Assert.True(Files.Read(path, 100, _ => true).IsRead);
    }

    [Fact]
    public void WhatIsntAWholeRegularFileWithinTheLimitIsntRead()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "file");
        File.WriteAllText(file, "12345");
        var link = Path.Combine(t.Path, "link");
        File.CreateSymbolicLink(link, file);
        var fifo = Path.Combine(t.Path, "fifo");
        Process.Start("mkfifo", fifo).WaitForExit();

        Assert.Equal(GitDirFileStatus.Missing, Files.Read(Path.Combine(t.Path, "none"), 100).Status);
        Assert.Equal(GitDirFileStatus.Missing, Files.Read(Path.Combine(t.Path, "none", "x"), 100).Status);
        Assert.Equal(GitDirFileStatus.NotRegular, Files.Read(link, 100).Status);
        Assert.Equal(GitDirFileStatus.NotRegular, Files.Read(t.Path, 100).Status);
        Assert.Equal(GitDirFileStatus.NotRegular, Files.Read(fifo, 100).Status);
        Assert.Equal(GitDirFileStatus.TooLarge, Files.Read(file, 4).Status);
        Assert.Equal(GitDirFileStatus.Read, Files.Read(file, 5).Status);
        Assert.False(Files.TryStat(Path.Combine(t.Path, "none"), out _));
    }
}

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

    [Fact]
    public void OnLinux_TheProcessCanTurnOffTransparentHugePagesForItself()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux has transparent huge pages");
        var before = Native.AreTransparentHugePagesDisabled();
        try
        {
            Native.SetTransparentHugePagesDisabled(true);

            Assert.True(Native.AreTransparentHugePagesDisabled());
        }
        finally
        {
            Native.SetTransparentHugePagesDisabled(before);
        }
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
    public void AnOpenAtANameThatFailsAsOnAnIOError_IsToldApartFromAnotherKindOfFileThere()
    {
        // EIO and ENOMEM: what's there may be a directory the scanner has to look in.
        Assert.IsType<IOException>(Native.OpenAtFailure(5));
        Assert.IsType<IOException>(Native.OpenAtFailure(12));
        // ENOTDIR, ELOOP and ENXIO: another kind of file is there.
        Assert.Null(Native.OpenAtFailure(20));
        Assert.Null(Native.OpenAtFailure(OperatingSystem.IsMacOS() ? 62 : 40));
        Assert.Null(Native.OpenAtFailure(6));
        Assert.IsType<FileNotFoundException>(Native.OpenAtFailure(2));
        Assert.IsType<UnauthorizedAccessException>(Native.OpenAtFailure(13));
        Assert.IsType<TooManyOpenFilesException>(Native.OpenAtFailure(24));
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
        {
            // .NET reads macOS's st_birthtime, but on Linux gives the earlier of the change and modification times,
            // which the write can put a clock tick after the birth.
            if (OperatingSystem.IsMacOS())
                Assert.Equal(File.GetCreationTimeUtc(path), born);
            else
                Assert.InRange(born, stat.MTime - TimeSpan.FromMinutes(1), stat.MTime);
        }
        else
        {
            Assert.False(OperatingSystem.IsMacOS(), "APFS reports birth times");
        }
        Assert.False(Native.TryStat(Path.Combine(t.Path, "missing"), out _));
    }

    [Fact]
    public void ARenameThatMustntReplace_LeavesWhatHasTheName()
    {
        using var t = new TempDir();
        File.WriteAllText(Path.Combine(t.Path, "from"), "moved");
        File.WriteAllText(Path.Combine(t.Path, "taken"), "kept");
        Directory.CreateDirectory(Path.Combine(t.Path, "empty"));
        using var directory = Native.OpenDirectoryNoFollow(t.Path)!;

        Assert.Equal(RenameOutcome.Exists, Native.RenameNoReplaceAt(directory, "from"u8, "taken"u8));
        Assert.Equal(RenameOutcome.Exists, Native.RenameNoReplaceAt(directory, "from"u8, "empty"u8));
        Assert.Equal(RenameOutcome.NotFound, Native.RenameNoReplaceAt(directory, "missing"u8, "to"u8));
        Assert.Equal(RenameOutcome.Done, Native.RenameNoReplaceAt(directory, "from"u8, "to"u8));

        Assert.Equal("kept", File.ReadAllText(Path.Combine(t.Path, "taken")));
        Assert.Equal("moved", File.ReadAllText(Path.Combine(t.Path, "to")));
        Assert.False(File.Exists(Path.Combine(t.Path, "from")));
        Assert.Equal(RenameOutcome.Done, Native.RenameAt(directory, "to"u8, "taken"u8));
        Assert.Equal("moved", File.ReadAllText(Path.Combine(t.Path, "taken")));
    }

    [Fact]
    public void StatsAndOpensANameInADirectory_NeverThroughASymlink()
    {
        using var t = new TempDir();
        File.WriteAllText(Path.Combine(t.Path, "file"), "x");
        Directory.CreateDirectory(Path.Combine(t.Path, "dir"));
        File.CreateSymbolicLink(Path.Combine(t.Path, "link"), Path.Combine(t.Path, "dir"));
        File.WriteAllText(Path.Combine(t.Path, "linked"), "y");
        File.CreateHardLink(Path.Combine(t.Path, "second"), Path.Combine(t.Path, "linked"));
        using var directory = Native.OpenDirectoryNoFollow(t.Path)!;

        Assert.True(Native.TryStatAt(directory, "file"u8, out var file));
        Assert.True(Native.TryStatAt(directory, "dir"u8, out var dir));
        Assert.True(Native.TryStatAt(directory, "link"u8, out var link));
        Assert.True(Native.TryStatAt(directory, "linked"u8, out var linked));
        Assert.False(Native.TryStatAt(directory, "missing"u8, out _));
        Assert.Equal(
            (FileHandleType.RegularFile, FileHandleType.Directory, FileHandleType.SymbolicLink),
            (file.Type, dir.Type, link.Type));
        Assert.True(Native.TryGetFileId(Path.Combine(t.Path, "file"), out var fileId));
        Assert.Equal((fileId, 1L, 1L), (file.Stat.File, file.Stat.Size, file.Links));
        Assert.Equal(2L, linked.Links);
        Assert.NotEqual(fileId, link.Stat.File);

        using (var opened = Native.OpenDirectoryAt(directory, "dir"u8))
            Assert.NotNull(opened);
        Assert.Null(Native.OpenDirectoryAt(directory, "link"u8));
        Assert.Null(Native.OpenDirectoryAt(directory, "file"u8));
        using (var read = Native.OpenRegularAt(directory, "file"u8))
            Assert.NotNull(read);
        Assert.Null(Native.OpenRegularAt(directory, "dir"u8));
        Assert.Throws<FileNotFoundException>(() => Native.OpenRegularAt(directory, "missing"u8));
        Assert.Throws<FileNotFoundException>(() => Native.OpenDirectoryAt(directory, "missing"u8));
    }

    [Fact]
    public void AddsToTheModeOfADirectoryByName_NeverThroughASymlink()
    {
        using var t = new TempDir();
        var dir = Path.Combine(t.Path, "dir");
        var target = Path.Combine(t.Path, "target");
        Directory.CreateDirectory(dir);
        File.WriteAllText(target, "x");
        File.SetUnixFileMode(dir, UnixFileMode.UserExecute);
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.CreateSymbolicLink(Path.Combine(t.Path, "link"), target);
        Directory.CreateSymbolicLink(Path.Combine(t.Path, "dirlink"), Path.Combine(t.Path, "other"));
        Directory.CreateDirectory(Path.Combine(t.Path, "other"));
        File.SetUnixFileMode(Path.Combine(t.Path, "other"), UnixFileMode.UserWrite);
        using var directory = Native.OpenDirectoryNoFollow(t.Path)!;
        const UnixFileMode ReadSearch = UnixFileMode.UserRead | UnixFileMode.UserExecute;

        Assert.Equal(ReadSearch, Native.AddDirectoryModeAt(directory, "dir"u8, ReadSearch));
        Assert.Null(Native.AddDirectoryModeAt(directory, "dir"u8, ReadSearch));
        Assert.Null(Native.AddDirectoryModeAt(directory, "link"u8, ReadSearch));
        Assert.Null(Native.AddDirectoryModeAt(directory, "dirlink"u8, ReadSearch));
        Assert.Null(Native.AddDirectoryModeAt(directory, "target"u8, ReadSearch));
        Assert.Null(Native.AddDirectoryModeAt(directory, "missing"u8, ReadSearch));

        Assert.Equal(ReadSearch, File.GetUnixFileMode(dir));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
        Assert.Equal(UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(t.Path, "other")));
        File.SetUnixFileMode(
            Path.Combine(t.Path, "other"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void ListsADirectoryThroughItsDescriptor_WithEachNamesBytes()
    {
        using var t = new TempDir();
        Directory.CreateDirectory(Path.Combine(t.Path, "dir"));
        File.WriteAllText(Path.Combine(t.Path, ".hidden"), "x");
        File.CreateSymbolicLink(Path.Combine(t.Path, "link"), "dir");
        if (OperatingSystem.IsLinux())
            MakeDirectoryNamed(t.Path, [(byte)'b', (byte)'a', (byte)'d', 0xFF]);
        using var directory = Native.OpenDirectoryNoFollow(t.Path)!;

        var first = Native.ListDirectory(directory);
        var again = Native.ListDirectory(directory);

        List<(byte[] Name, FileHandleType Type)> expected =
        [
            (".hidden"u8.ToArray(), FileHandleType.RegularFile),
            ("dir"u8.ToArray(), FileHandleType.Directory),
            ("link"u8.ToArray(), FileHandleType.SymbolicLink),
        ];
        if (OperatingSystem.IsLinux())
            expected.Add(([(byte)'b', (byte)'a', (byte)'d', 0xFF], FileHandleType.Directory));
        Assert.Equal(Sorted(expected), Sorted(first));
        Assert.Equal(Sorted(first), Sorted(again));

        static List<string> Sorted(IEnumerable<(byte[] Name, FileHandleType Type)> entries) =>
            [
                .. entries.Select(entry => $"{Convert.ToHexString(entry.Name)} {entry.Type}")
                    .Order(StringComparer.Ordinal),
            ];
    }

    /// <summary>Makes a directory whose name is <paramref name="name"/>'s bytes, which needn't be UTF-8 (Linux).
    /// </summary>
    private static void MakeDirectoryNamed(string parent, byte[] name)
    {
        var octal = string.Concat(name.Select(value => "\\" + Convert.ToString(value, 8).PadLeft(3, '0')));
        using var mkdir = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo("sh", ["-c", $"mkdir \"$(printf '{octal}')\""])
            {
                WorkingDirectory = parent,
            })!;
        mkdir.WaitForExit();
        Assert.Equal(0, mkdir.ExitCode);
    }
}

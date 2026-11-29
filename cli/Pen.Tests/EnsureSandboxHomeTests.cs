namespace Pen.Tests;

/// <summary>
/// A session's start creates the project's sandbox home on the host, mode 700, leaves an existing one as it is, and
/// refuses a symlink or anything but a directory there, since compose binds it at /home/agent.
/// </summary>
public class EnsureSandboxHomeTests
{
    private const UnixFileMode Mode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const string Key = "pen-proj-0123abcd";

    [Fact]
    public void AMissingHome_IsCreated_Mode700_WithItsRuntimeDir()
    {
        using var t = new TempDir();
        var host = t.Host();
        var home = host.GetSandboxHomeDir(Key);

        SessionRunner.EnsureSandboxHome(host, Key);

        Assert.Equal(Path.Combine(host.GetRuntimeDir(Key), "home"), home);
        Assert.True(Directory.Exists(home));
        Assert.False(PathChecks.IsLink(home));
        Assert.Equal(Mode700, File.GetUnixFileMode(home) & (UnixFileMode)0b111_111_111);
        Assert.Empty(Directory.EnumerateFileSystemEntries(home));
    }

    [Fact]
    public void AnExistingHome_IsLeftAsItIs()
    {
        using var t = new TempDir();
        var host = t.Host();
        var home = host.GetSandboxHomeDir(Key);
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bash_history"), "ls\n");
        var mode = File.GetUnixFileMode(home);

        SessionRunner.EnsureSandboxHome(host, Key);

        Assert.Equal("ls\n", File.ReadAllText(Path.Combine(home, ".bash_history")));
        Assert.Equal([Path.Combine(home, ".bash_history")], Directory.EnumerateFileSystemEntries(home));
        Assert.Equal(mode, File.GetUnixFileMode(home));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASymlinkThere_IsRefused_AndLeftAlone(bool dangling)
    {
        using var t = new TempDir();
        var host = t.Host();
        var home = host.GetSandboxHomeDir(Key);
        Directory.CreateDirectory(host.GetRuntimeDir(Key));
        var target = dangling ? Path.Combine(t.Path, "missing") : t.Sub("elsewhere");
        File.CreateSymbolicLink(home, target);

        var error = Assert.Throws<PenException>(() => SessionRunner.EnsureSandboxHome(host, Key));

        Assert.Equal(
            $"not starting: the sandbox home ~/.local/state/pen/{Key}/home is a symlink, and pen mounts only a real "
                + "directory there: remove the link, and the next session creates an empty home",
            error.Message);
        Assert.True(PathChecks.IsLink(home));
        Assert.Equal(dangling, !Directory.Exists(target));
        if (!dangling)
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    [Fact]
    public void AFileThere_IsRefused_AndLeftAlone()
    {
        using var t = new TempDir();
        var host = t.Host();
        var home = host.GetSandboxHomeDir(Key);
        Directory.CreateDirectory(host.GetRuntimeDir(Key));
        File.WriteAllText(home, "not a dir");

        var error = Assert.Throws<PenException>(() => SessionRunner.EnsureSandboxHome(host, Key));

        Assert.Contains("isn't a directory", error.Message, StringComparison.Ordinal);
        Assert.Equal("not a dir", File.ReadAllText(home));
    }
}

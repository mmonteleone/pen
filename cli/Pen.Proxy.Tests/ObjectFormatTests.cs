using System.Diagnostics;
using Pen.Proxy.GitFilter;
using Pen.Shared.Git;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class ObjectFormatTests
{
    private static ObjectFormat Read(string gitDir)
    {
        Assert.True(GitDirObjectFormat.TryRead(GitFilterTesting.Files, gitDir, out var format, out var error), error);
        return format;
    }

    private static string Fails(string gitDir)
    {
        Assert.False(GitDirObjectFormat.TryRead(GitFilterTesting.Files, gitDir, out var format, out var error));
        Assert.Null(format);
        return error;
    }

    private static string GitDirWithConfig(TempDir t, string config)
    {
        var gitDir = t.Sub("git");
        File.WriteAllText(Path.Combine(gitDir, "config"), config);
        return gitDir;
    }

    [Theory]
    [InlineData("sha1")]
    [InlineData("sha256")]
    public void TheFormatGitInitWritesIsRead(string format)
    {
        using var t = new TempDir();
        var repo = t.Sub("repo");
        Git.Run(repo, "init", "-q", $"--object-format={format}");

        var read = Read(Path.Combine(repo, ".git"));

        Assert.Equal(format, read.Name);
        Assert.Equal(format == "sha256" ? 32 : 20, read.HashSize);
    }

    [Fact]
    public void ASubmoduleGitDirHasItsOwnFormat()
    {
        using var t = new TempDir();
        var repo = t.Sub("repo");
        Git.Run(repo, "init", "-q");
        var module = Path.Combine(repo, ".git", "modules", "sub");
        Git.Run(repo, "init", "-q", "--bare", "--object-format=sha256", module);

        Assert.Same(ObjectFormat.Sha1, Read(Path.Combine(repo, ".git")));
        Assert.Same(ObjectFormat.Sha256, Read(module));
    }

    [Fact]
    public void AGitDirWithNoConfigIsSha1()
    {
        using var t = new TempDir();
        Assert.Same(ObjectFormat.Sha1, Read(t.Sub("git")));
    }

    [Fact]
    public void TheLastValueDecides()
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t,
            "[core]\n\trepositoryformatversion = 1\n[extensions]\n\tobjectformat = sha256\n" +
            "[EXTENSIONS]\n\tObjectFormat = sha1\n");
        Assert.Same(ObjectFormat.Sha1, Read(gitDir));
    }

    [Fact]
    public void AnObjectFormatInASubsectionIsntTheExtension()
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t, "[extensions \"x\"]\n\tobjectformat = sha256\n");
        Assert.Same(ObjectFormat.Sha1, Read(gitDir));
    }

    [Fact]
    public void WithNoVersionTheExtensionIsIgnored()
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t, "[extensions]\n\tobjectformat = sha256\n");
        Assert.Same(ObjectFormat.Sha1, Read(gitDir));
    }

    [Fact]
    public void Version0WithoutTheExtensionIsSha1()
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t, "[core]\n\trepositoryformatversion = 0\n");
        Assert.Same(ObjectFormat.Sha1, Read(gitDir));
    }

    [Theory]
    [InlineData("sha1")]
    [InlineData("sha256")]
    public void Version0WithTheExtensionFails(string value)
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t,
            $"[extensions]\n\tobjectformat = {value}\n[core]\n\trepositoryformatversion = 0\n");
        Assert.Contains("version 0, which git refuses", Fails(gitDir));
    }

    [Fact]
    public void Version1HonorsTheExtensionAndTheLastVersionDecides()
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t,
            "[core]\n\trepositoryformatversion = 0\n[extensions]\n\tobjectformat = sha256\n" +
            "[core]\n\trepositoryformatversion = 1\n");
        Assert.Same(ObjectFormat.Sha256, Read(gitDir));
    }

    [Theory]
    [InlineData("2")] // Git refuses versions it doesn't know
    [InlineData("01")] // Git reads these other spellings, which aren't followed here
    [InlineData("-1")]
    [InlineData("1k")]
    [InlineData("")]
    public void AnotherVersionFails(string version)
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t, $"[core]\n\trepositoryformatversion = {version}\n");
        Assert.Contains("not 0 or 1", Fails(gitDir));
    }

    [Fact]
    public void AVersionWithNoValueFails()
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t, "[core]\n\trepositoryformatversion\n");
        Assert.Contains("not 0 or 1", Fails(gitDir));
    }

    [Theory]
    [InlineData("SHA256")] // Git matches the name with case
    [InlineData("sha512")]
    [InlineData("")]
    public void AValueGitRefusesFails(string value)
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t,
            $"[extensions]\n\tobjectformat = {value}\n[extensions]\n\tobjectformat = sha256\n");
        Assert.Contains("isn't a format git knows", Fails(gitDir));
    }

    [Fact]
    public void AKeyWithNoValueFails()
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t, "[extensions]\n\tobjectformat\n");
        Assert.Contains("isn't a format git knows", Fails(gitDir));
    }

    [Fact]
    public void AConfigThatDoesntParseFails()
    {
        using var t = new TempDir();
        var gitDir = GitDirWithConfig(t, "[extensions\n\tobjectformat = sha256\n");
        Assert.Contains("can't parse", Fails(gitDir));
    }

    [Fact]
    public void AConfigThatsASymlinkIsRefused_EvenToARegularFile()
    {
        using var t = new TempDir();
        var real = Path.Combine(t.Sub("elsewhere"), "config");
        File.WriteAllText(real, "[core]\n\trepositoryformatversion = 1\n[extensions]\n\tobjectformat = sha256\n");
        var gitDir = t.Sub("git");
        File.CreateSymbolicLink(Path.Combine(gitDir, "config"), real);

        Assert.Contains("isn't a regular file", Fails(gitDir));
    }

    [Fact]
    public void AConfigThatsADirectoryIsRefused()
    {
        using var t = new TempDir();
        var gitDir = t.Sub("git");
        Directory.CreateDirectory(Path.Combine(gitDir, "config"));

        Assert.Contains("isn't a regular file", Fails(gitDir));
    }

    [Fact]
    public void AConfigThatsAFifoIsRefused_WithoutWaitingForAWriter()
    {
        using var t = new TempDir();
        var gitDir = t.Sub("git");
        using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [Path.Combine(gitDir, "config")]));
        Assert.NotNull(mkfifo);
        mkfifo.WaitForExit();
        Assert.Equal(0, mkfifo.ExitCode);

        Assert.Contains("isn't a regular file", Within10s(() => Fails(gitDir)));
    }

    /// <summary>Fails instead of hanging the run if the code under test blocks opening a FIFO.</summary>
    private static T Within10s<T>(Func<T> f)
    {
        var task = Task.Factory.StartNew(f, CancellationToken.None, TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "blocked: the FIFO was opened for reading");
        return task.Result;
    }

    [Fact]
    public void AConfigOverTheLimitIsRefused_AndOneAtItIsRead()
    {
        using var t = new TempDir();
        var header = "[core]\n\trepositoryformatversion = 1\n[extensions]\n\tobjectformat = sha256\n";
        var atLimit = header + new string('#', GitDirFiles.MaxLength - header.Length);
        var gitDir = GitDirWithConfig(t, atLimit);
        Assert.Same(ObjectFormat.Sha256, Read(gitDir));

        File.AppendAllText(Path.Combine(gitDir, "config"), "#");
        Assert.Contains("isn't a regular file of a reasonable size", Fails(gitDir));
    }

    [Fact]
    public void AGitDirThatsMissingIsSha1()
    {
        using var t = new TempDir();
        Assert.Same(ObjectFormat.Sha1, Read(Path.Combine(t.Path, "missing")));
    }
}

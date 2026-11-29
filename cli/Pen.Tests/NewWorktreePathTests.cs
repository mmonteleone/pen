namespace Pen.Tests;

/// <summary>Where pen worktree add may make a worktree: beside the repo, out of every sandbox's reach.</summary>
public sealed class NewWorktreePathTests : IDisposable
{
    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly string _repo;

    public NewWorktreePathTests()
    {
        _host = _t.Host();
        Directory.CreateDirectory(_host.Home);
        _repo = Git.Repo(_t.Sub("repo"));
    }

    public void Dispose() => _t.Dispose();

    private string Check(string given, string? start = null) =>
        NewWorktreePath.Check(given, start ?? _repo, _host, SandboxTrees.Find(_host));

    private string Refused(string given, string? start = null) =>
        Assert.Throws<PenException>(() => Check(given, start)).Message;

    /// <summary>Records <paramref name="dirs"/> as another project's sandbox dirs, as a session start does.</summary>
    private void RecordSandboxDirs(params string[] dirs)
    {
        var runtime = Directory.CreateDirectory(_host.GetRuntimeDir("pen-other-12345678")).FullName;
        File.WriteAllLines(Path.Combine(runtime, ProjectRuntime.SandboxDirsFile), dirs);
    }

    [Fact]
    public void APathBesideTheRepo_ResolvesFromTheStartDir_ThroughItsParentsRealPath()
    {
        Assert.Equal(Path.Combine(_t.Path, "repo-x"), Check("../repo-x"));
        Assert.Equal(Path.Combine(_t.Path, "repo-x"), Check("../repo-x/"));
        Assert.Equal(Path.Combine(_t.Path, "repo-x"), Check(Path.Combine(_t.Path, "repo-x")));
        var real = _t.Sub("real");
        File.CreateSymbolicLink(Path.Combine(_t.Path, "link"), real);
        Assert.Equal(Path.Combine(real, "wt"), Check("link/wt", _t.Path));
    }

    [Fact]
    public void AnExistingPath_IsRefused_ADanglingSymlinkToo()
    {
        Directory.CreateDirectory(Path.Combine(_t.Path, "dir"));
        File.WriteAllText(Path.Combine(_t.Path, "file"), "");
        File.CreateSymbolicLink(Path.Combine(_t.Path, "dangling"), Path.Combine(_t.Path, "nowhere"));

        foreach (var name in new[] { "dir", "file", "dangling" })
            Assert.Contains("it already exists", Refused(Path.Combine(_t.Path, name)));
    }

    [Fact]
    public void AMissingParent_OrNoName_IsRefused()
    {
        Assert.Contains("create it first", Refused("../missing/wt"));
        Assert.Contains("names no directory", Refused("/"));
    }

    [Fact]
    public void APathInsideAGitWorkingTree_IsRefused_TheMainCheckoutItsGitDirAndWorktreesIncluded()
    {
        var wt = Path.Combine(_t.Path, "linked");
        Git.Run(_repo, "worktree", "add", "-q", "--detach", wt);
        var other = Git.Repo(_t.Sub("other"));
        Directory.CreateDirectory(Path.Combine(_repo, "src", "deep"));

        Assert.Contains($"inside the Git working tree {_repo}", Refused("wt"));
        Assert.Contains($"inside the Git working tree {_repo}", Refused("src/deep/wt"));
        Assert.Contains($"inside the Git working tree {_repo}", Refused(".git/wt"));
        Assert.Contains($"inside the Git working tree {wt}", Refused(Path.Combine(wt, "x")));
        Assert.Contains($"inside the Git working tree {other}", Refused(Path.Combine(other, "x")));
        Assert.Contains("put worktrees beside the repo", Refused("wt"));
    }

    [Fact]
    public void APathInsideASandboxWritableTree_IsRefused()
    {
        var plain = _t.Sub("plain-project");
        RecordSandboxDirs($"1 2 {plain}");
        var cache = Directory.CreateDirectory(_host.CacheRoot).FullName;

        Assert.Contains("inside a directory a sandbox writes", Refused(Path.Combine(plain, "wt")));
        Assert.Contains("inside a directory a sandbox writes", Refused(Path.Combine(_host.StateRoot, "wt")));
        Assert.Contains("inside a directory a sandbox writes", Refused(Path.Combine(cache, "wt")));
        Assert.Equal(Path.Combine(_t.Path, "beside"), Check("../beside"));
    }

    [Fact]
    public void AMovedSandboxDir_IsStillKnownByItsIdentity()
    {
        var moved = _t.Sub("moved");
        var status = Native.Stat(moved, follow: false)!.Value;
        RecordSandboxDirs($"{status.Device} {status.Inode} {Path.Combine(_t.Path, "was-here")}");

        Assert.Contains("inside a directory a sandbox writes", Refused(Path.Combine(moved, "wt")));
    }

    [Fact]
    public void AnUnreadableRecord_RefusesEveryPath()
    {
        var runtime = Directory.CreateDirectory(_host.GetRuntimeDir("pen-other-12345678")).FullName;
        Directory.CreateDirectory(Path.Combine(runtime, ProjectRuntime.SandboxDirsFile));

        Assert.Contains("so it can't tell whether a sandbox writes there", Refused("../beside"));
    }

    [Fact]
    public void WhatASessionCouldntRunIn_IsRefused()
    {
        var config = Directory.CreateDirectory(_host.ConfigDir).FullName;

        Assert.Contains("a session couldn't run there", Refused(Path.Combine(config, "wt")));
        Assert.Contains("newline", Refused("../a\nb"));
    }
}

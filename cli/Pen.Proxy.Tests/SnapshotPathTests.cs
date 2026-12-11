using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>Which files the policy says snapshots serve (<see cref="Policy.TryGetSnapshotPath"/>).</summary>
public class SnapshotPathTests
{
    private static Policy GitDirWithSubmodule(TempDir t)
    {
        var sub = t.Sub("git", "modules", "sub");
        File.WriteAllText(Path.Combine(sub, "HEAD"), "ref: refs/heads/main\n");
        t.Sub("git", "modules", "sub", "objects");
        return GitFilterTesting.ForGitDir(t.Sub("git"));
    }

    [Theory]
    [InlineData("index", "", "Index")]
    [InlineData("config", "", "Config")]
    [InlineData("HEAD", "", "Ref")]
    [InlineData("ORIG_HEAD", "", "Ref")]
    [InlineData("MERGE_HEAD", "", "Ref")]
    [InlineData("CHERRY_PICK_HEAD", "", "Ref")]
    [InlineData("AUTO_MERGE", "", "Ref")]
    [InlineData("packed-refs", "", "PackedRefs")]
    [InlineData("refs/heads/main", "", "Ref")]
    [InlineData("refs/heads/topic/one", "", "Ref")]
    [InlineData("refs/tags/v1", "", "Ref")]
    [InlineData("modules/sub/index", "modules/sub", "Index")]
    [InlineData("modules/sub/HEAD", "modules/sub", "Ref")]
    [InlineData("modules/sub/refs/heads/main", "modules/sub", "Ref")]
    public void TheFilesGitReplacesByRenameAreSnapshots(string path, string gitDir, string kind)
    {
        using var t = new TempDir();
        var policy = GitDirWithSubmodule(t);

        Assert.True(policy.TryGetSnapshotPath(path, out var snapshot));

        Assert.Equal((gitDir, kind), (snapshot.GitDir, snapshot.Kind.ToString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("index.lock")]
    [InlineData("HEAD.lock")]
    [InlineData("refs/heads/main.lock")]
    [InlineData("packed-refs.lock")]
    [InlineData("refs")]
    [InlineData("logs/HEAD")]
    [InlineData("logs/refs/heads/main")]
    [InlineData("COMMIT_EDITMSG")]
    [InlineData("objects/01/23")]
    [InlineData("info/refs")]
    [InlineData("index.stash.12")]
    [InlineData("modules/sub")]
    [InlineData("modules/other/HEAD")]
    [InlineData("rebase-merge/head-name")]
    public void OtherFilesAreNot(string path)
    {
        using var t = new TempDir();

        Assert.False(GitDirWithSubmodule(t).TryGetSnapshotPath(path, out _));
    }

    [Fact]
    public void AWorkingTreeHasNone()
    {
        Assert.False(Policy.ForWorkingTree().TryGetSnapshotPath("HEAD", out _));
        Assert.False(Policy.ForWorkingTree().TryGetSnapshotPath("refs/heads/main", out _));
    }
}

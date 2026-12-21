using Pen.Homes;

namespace Pen.Tests;

/// <summary>
/// pen home reset: puts back one managed path from its sources, holding project.lock exclusive as pen clean does,
/// and refuses while a session of the repo runs or hasn't ended, while any of its containers is left or Docker can't
/// say, for a path Pen doesn't manage, and where a source or the home can't be read in full, keeping the home's
/// version. Takes locks and replaces the console: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class HomeResetCommandTests : IDisposable
{
    private readonly HomeRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    /// <summary>A reset with no writers left, whose recovery of abandoned sessions does nothing, unless told
    /// otherwise.</summary>
    private HomeResetCommand Command(
        Func<string, IReadOnlyList<string>>? writers = null,
        IReadOnlyList<HomeSelection>? inherit = null) =>
        new(_repo.Host, _repo.Project, inherit ?? [], TimeProvider.System)
        {
            ListWriters = writers ?? (_ => []),
            Recover = () => { },
        };

    private (int Code, string Stdout, string Stderr) Reset(string path, HomeResetCommand? command = null) =>
        HomeRepo.Capture(() => (command ?? Command()).Run(path));

    private string[] Staging() =>
        Directory.GetFileSystemEntries(_repo.RuntimeDir, HomeAdmission.StagingPrefix + "*");

    [Fact]
    public void AChangedFile_GetsItsSourceBack_AndFollowsItAgain()
    {
        _repo.WriteSeed(".profile", "v1\n");
        _repo.Refresh();
        _repo.WriteHome(".profile", "mine\n");
        _repo.Refresh();
        Assert.Equal(ManagedState.Local, _repo.Entry(".profile")!.State);
        _repo.WriteSeed(".profile", "v2\n");

        var (code, _, stderr) = Reset(".profile");

        Assert.Equal(0, code);
        Assert.Equal("v2\n", _repo.ReadHome(".profile"));
        Assert.Equal(ManagedState.Following, _repo.Entry(".profile")!.State);
        Assert.Equal("pen: reset .profile:\n  .profile replaced with the one from the seed\n", stderr);
        Assert.Empty(Staging());
    }

    [Fact]
    public void ARememberedDeletion_IsPutBack()
    {
        _repo.WriteSeed(".profile", "v1\n");
        _repo.Refresh();
        File.Delete(Path.Combine(_repo.Home, ".profile"));
        _repo.Refresh();
        Assert.Equal(ManagedState.Deleted, _repo.Entry(".profile")!.State);

        var (code, _, stderr) = Reset(".profile");

        Assert.Equal(0, code);
        Assert.Equal("v1\n", _repo.ReadHome(".profile"));
        Assert.Equal(ManagedState.Following, _repo.Entry(".profile")!.State);
        Assert.Contains(".profile installed from the seed", stderr);
    }

    /// <summary>Resetting a deleted directory clears its mask: what's missing below it comes back, and a file the
    /// home made again there, or its own file there, is kept.</summary>
    [Fact]
    public void AMaskedDirectory_GetsWhatsMissingBack_KeepingWhatTheHomeMadeThere()
    {
        _repo.WriteSeed("skills/a.md", "a\n");
        _repo.WriteSeed("skills/b.md", "b\n");
        _repo.Refresh();
        Directory.Delete(Path.Combine(_repo.Home, "skills"), recursive: true);
        _repo.Refresh();
        Assert.Equal(ManagedState.Deleted, _repo.Entry("skills")!.State);
        _repo.WriteHome("skills/a.md", "made again\n");
        _repo.WriteHome("skills/mine.md", "mine\n");
        _repo.Refresh();

        var (code, _, stderr) = Reset("skills/");

        Assert.Equal(0, code);
        Assert.Equal("made again\n", _repo.ReadHome("skills/a.md"));
        Assert.Equal("b\n", _repo.ReadHome("skills/b.md"));
        Assert.Equal("mine\n", _repo.ReadHome("skills/mine.md"));
        Assert.Equal(ManagedState.Following, _repo.Entry("skills")!.State);
        Assert.Equal(ManagedState.Following, _repo.Entry("skills/b.md")!.State);
        Assert.NotEqual(ManagedState.Following, _repo.Entry("skills/a.md")?.State);
        Assert.Contains("skills/b.md installed from the seed", stderr);
    }

    /// <summary>Where every source has withdrawn a changed file, the reset removes the home's copy and forgets it.
    /// </summary>
    [Fact]
    public void AConfirmedWithdrawal_RemovesTheTrackedOverride()
    {
        var seed = _repo.WriteSeed(".profile", "v1\n");
        _repo.Refresh();
        _repo.WriteHome(".profile", "mine\n");
        File.Delete(seed);
        _repo.Refresh();
        Assert.Equal("mine\n", _repo.ReadHome(".profile"));

        var (code, _, stderr) = Reset(".profile");

        Assert.Equal(0, code);
        Assert.Null(_repo.ReadHome(".profile"));
        Assert.Null(_repo.Entry(".profile"));
        Assert.Contains(".profile removed", stderr);
    }

    /// <summary>Where a source can't be read at the path, the reset is refused and the home's version stays: a
    /// lower layer never stands in for it.</summary>
    [Fact]
    public void AnUnreadableSource_RefusesTheReset_KeepingTheOverride()
    {
        if (Native.GetUid() == 0)
            return;
        var seed = _repo.WriteSeed(".codex/config.toml", "seed\n");
        _repo.Refresh();
        _repo.WriteHome(".codex/config.toml", "mine\n");
        _repo.Refresh();
        var manifest = File.ReadAllBytes(_repo.ManifestPath);
        File.SetUnixFileMode(seed, UnixFileMode.None);
        try
        {
            var (code, _, stderr) = Reset(".codex/config.toml");

            Assert.Equal(1, code);
            Assert.Contains("pen: error: refusing to reset .codex/config.toml: Pen couldn't read all of its sources, " +
                "so the home's version stays:\n", stderr);
        }
        finally
        {
            File.SetUnixFileMode(seed, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        Assert.Equal("mine\n", _repo.ReadHome(".codex/config.toml"));
        Assert.Equal(manifest, File.ReadAllBytes(_repo.ManifestPath));
        Assert.Empty(Staging());
    }

    /// <summary>Where the home can't be looked at below the path, the reset is refused and nothing changes.</summary>
    [Fact]
    public void ABlockedPathInTheHome_RefusesTheReset()
    {
        if (Native.GetUid() == 0)
            return;
        _repo.WriteSeed("skills/a.md", "a\n");
        _repo.Refresh();
        Directory.Delete(Path.Combine(_repo.Home, "skills"), recursive: true);
        _repo.Refresh();
        _repo.WriteHome("skills/a.md", "made again\n");
        var skills = Path.Combine(_repo.Home, "skills");
        File.SetUnixFileMode(skills, UnixFileMode.UserWrite);
        try
        {
            var (code, _, stderr) = Reset("skills");

            Assert.Equal(1, code);
            Assert.Contains("pen: error: refusing to reset skills: Pen couldn't look at all of it in the home", stderr);
        }
        finally
        {
            File.SetUnixFileMode(skills, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.Equal(ManagedState.Deleted, _repo.Entry("skills")!.State);
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../x")]
    [InlineData("a//b")]
    [InlineData("./x")]
    public void AnInvalidPath_IsRefused(string path)
    {
        var (code, _, stderr) = Reset(path);

        Assert.Equal(1, code);
        Assert.StartsWith("pen: error: refusing to reset ", stderr);
        Assert.Contains(": it isn't a path in the sandbox home", stderr);
    }

    [Fact]
    public void APathPenDoesntManage_IsRefused_AndLeftAlone()
    {
        _repo.Refresh();
        _repo.WriteHome("notes.txt", "mine\n");

        var (code, _, stderr) = Reset("notes.txt");

        Assert.Equal(1, code);
        Assert.StartsWith("pen: error: refusing to reset notes.txt: Pen doesn't manage it in the sandbox home\n",
            stderr);
        Assert.Equal("mine\n", _repo.ReadHome("notes.txt"));
    }

    [Fact]
    public void AnEscapedPath_IsShownEscaped()
    {
        var (_, _, stderr) = Reset("x\e[31m\ny");

        Assert.Contains(@"x\x1b[31m\ny", stderr);
        Assert.DoesNotContain("\e", stderr);
    }

    /// <summary>A session running, with its project.lock shared, keeps the reset out, as it keeps pen clean out.
    /// </summary>
    [Fact]
    public void ARunningSession_RefusesTheReset()
    {
        _repo.WriteSeed(".profile", "v1\n");
        _repo.Refresh();
        _repo.WriteHome(".profile", "mine\n");
        var session = _repo.OpenSession("12345678");

        (int Code, string Stdout, string Stderr) result;
        using (SessionRegistry.TakeForSession(_repo.RuntimeDir, _repo.Project.Dir))
        using (FileLock.TryTake(session.LockFile, exclusive: true))
            result = Reset(".profile");

        Assert.Equal(1, result.Code);
        Assert.Contains("pen: error: refusing to reset while a session is running in this project:", result.Stderr);
        Assert.Equal("mine\n", _repo.ReadHome(".profile"));
    }

    /// <summary>A session left open once abandoned ones were ended (one whose end check is pending, say) keeps the
    /// reset out.</summary>
    [Fact]
    public void ASessionThatHasntEnded_RefusesTheReset()
    {
        _repo.WriteSeed(".profile", "v1\n");
        _repo.Refresh();
        _repo.WriteHome(".profile", "mine\n");
        _ = _repo.OpenSession("12345678");

        var (code, _, stderr) = Reset(".profile");

        Assert.Equal(1, code);
        Assert.Contains("pen: error: refusing to reset while a session of this repo hasn't ended:\n", stderr);
        Assert.Equal("mine\n", _repo.ReadHome(".profile"));
    }

    [Fact]
    public void AContainerLeft_OrDockerNotAnswering_RefusesTheReset()
    {
        _repo.WriteSeed(".profile", "v1\n");
        _repo.Refresh();
        _repo.WriteHome(".profile", "mine\n");
        _repo.Refresh();

        var left = Reset(".profile", Command(writers: key => [$"{key}-12345678-agent"]));
        var unknown = Reset(".profile", Command(writers: _ =>
            throw new PenException("docker ps failed: Cannot connect to the Docker daemon",
                hint: "is Docker running?")));

        Assert.Equal(1, left.Code);
        Assert.Contains($"pen: error: refusing to reset: {_repo.Project.Key}-12345678-agent can still write to the " +
            "sandbox home\n", left.Stderr);
        Assert.Equal(1, unknown.Code);
        Assert.Contains("pen: error: refusing to reset: docker ps failed: Cannot connect to the Docker daemon\n" +
            "  hint: is Docker running?", unknown.Stderr);
        Assert.Equal("mine\n", _repo.ReadHome(".profile"));
        Assert.Empty(Staging());
    }

    /// <summary>A directory above the path that the home deleted masks it: that's reset first.</summary>
    [Fact]
    public void APathBelowAMask_IsRefused()
    {
        _repo.WriteSeed("skills/a.md", "a\n");
        _repo.Refresh();
        Directory.Delete(Path.Combine(_repo.Home, "skills"), recursive: true);
        _repo.Refresh();

        var (code, _, stderr) = Reset("skills/a.md");

        Assert.Equal(1, code);
        Assert.Contains("pen: error: refusing to reset skills/a.md: skills/ above it is the home's own, which masks " +
            "it\n  hint: reset skills first", stderr);
    }

    [Fact]
    public void AHomeNotMadeYet_IsRefused_AndNothingIsCreated()
    {
        Directory.Delete(_repo.Home);

        var (code, _, stderr) = Reset(".profile");

        Assert.Equal(1, code);
        Assert.StartsWith("pen: error: refusing to reset: the sandbox home ", stderr);
        Assert.Contains("doesn't exist yet", stderr);
        Assert.False(Directory.Exists(_repo.Home));
    }

    /// <summary>What the reset keeps as the home's own below a directory it puts back (a symlink where a source has a
    /// file) is warned of: from now on the manifest records it so, and no refresh warns of it again.</summary>
    [Fact]
    public void WhatTheResetKeepsAsTheHomesOwn_IsWarnedOf()
    {
        if (!Native.CanStat)
            return;
        _repo.WriteSeed("skills/a.md", "a\n");
        _repo.WriteSeed("skills/b.md", "b\n");
        _repo.Refresh();
        Directory.Delete(Path.Combine(_repo.Home, "skills"), recursive: true);
        _repo.Refresh();
        Directory.CreateDirectory(Path.Combine(_repo.Home, "skills"));
        File.CreateSymbolicLink(Path.Combine(_repo.Home, "skills", "b.md"), "/etc/hosts");

        var (code, _, stderr) = Reset("skills/");

        Assert.Equal(0, code);
        Assert.Contains("pen: reset skills:\n  skills/a.md installed from the seed\n", stderr);
        Assert.Contains("pen: warning: skills/b.md isn't a regular file in the home, so it's kept as the home's " +
            "own\n", stderr);
        Assert.Equal(ManagedState.Local, _repo.Entry("skills/b.md")!.State);
        Assert.Equal("/etc/hosts", new FileInfo(Path.Combine(_repo.Home, "skills", "b.md")).LinkTarget);
    }

    /// <summary>Where the reset changes nothing in the home but leaves a path as the home's own, it still warns of it.
    /// </summary>
    [Fact]
    public void AResetThatChangesNothing_StillWarnsOfWhatItKept()
    {
        _repo.WriteSeed("skills/b.md", "b\n");
        _repo.Refresh();
        Directory.Delete(Path.Combine(_repo.Home, "skills"), recursive: true);
        _repo.Refresh();
        Directory.CreateDirectory(Path.Combine(_repo.Home, "skills"));
        File.CreateSymbolicLink(Path.Combine(_repo.Home, "skills", "b.md"), "/etc/hosts");

        var (code, _, stderr) = Reset("skills");

        Assert.Equal(0, code);
        Assert.Contains("pen: reset skills: Pen's record of it now matches what the home has\n", stderr);
        Assert.Contains("pen: warning: skills/b.md isn't a regular file in the home", stderr);
        Assert.Equal("/etc/hosts", new FileInfo(Path.Combine(_repo.Home, "skills", "b.md")).LinkTarget);
    }

    /// <summary>A directory with something in it where a source has a file is never removed: the reset is refused,
    /// and the directory, what's in it and the manifest stay as they were.</summary>
    [Fact]
    public void APopulatedDirectoryInPlaceOfAFile_IsRefused_AndKept()
    {
        _repo.WriteSeed(".profile", "v1\n");
        _repo.Refresh();
        File.Delete(Path.Combine(_repo.Home, ".profile"));
        _repo.WriteHome(".profile/notes.txt", "mine\n");
        _repo.Refresh();
        var manifest = File.ReadAllBytes(_repo.ManifestPath);

        var (code, _, stderr) = Reset(".profile");

        Assert.Equal(1, code);
        Assert.Contains("pen: error: refusing to reset .profile: it's a directory with something in it, which Pen " +
            "doesn't remove\n", stderr);
        Assert.Equal("mine\n", _repo.ReadHome(".profile/notes.txt"));
        Assert.Equal(manifest, File.ReadAllBytes(_repo.ManifestPath));
        Assert.Empty(Staging());
    }

    /// <summary>A path whose directory the home removed since the last refresh is refused, not made with it.
    /// </summary>
    [Fact]
    public void APathWhoseDirectoryIsGone_IsRefused()
    {
        _repo.WriteSeed("skills/a.md", "a\n");
        _repo.Refresh();
        Directory.Delete(Path.Combine(_repo.Home, "skills"), recursive: true);
        var manifest = File.ReadAllBytes(_repo.ManifestPath);

        var (code, _, stderr) = Reset("skills/a.md");

        Assert.Equal(1, code);
        Assert.Contains("pen: error: refusing to reset skills/a.md: the directory that holds it is gone from the " +
            "home\n", stderr);
        Assert.False(Directory.Exists(Path.Combine(_repo.Home, "skills")));
        Assert.Equal(manifest, File.ReadAllBytes(_repo.ManifestPath));
    }

    /// <summary>A failure once the reset has changed the home isn't worded as a refusal: the path was reset, and the
    /// next refresh or reset finishes recording it.</summary>
    [Fact]
    public void AFailureAfterTheHomeChanged_SaysTheResetDidntFinish()
    {
        if (Native.GetUid() == 0)
            return;
        _repo.WriteSeed(".profile", "v1\n");
        _repo.Refresh();
        _repo.WriteHome(".profile", "mine\n");
        _repo.Refresh();
        var mode = File.GetUnixFileMode(_repo.RuntimeDir);
        var command = new HomeResetCommand(_repo.Host, _repo.Project, [], TimeProvider.System)
        {
            ListWriters = _ => [],
            Recover = () => { },
            // Once the pending record is saved, the manifest can't be.
            Looked = _ => File.SetUnixFileMode(_repo.RuntimeDir, UnixFileMode.UserRead | UnixFileMode.UserExecute),
        };
        (int Code, string Stdout, string Stderr) result;
        try
        {
            result = Reset(".profile", command);
        }
        finally
        {
            File.SetUnixFileMode(_repo.RuntimeDir, mode);
        }

        Assert.Equal(1, result.Code);
        Assert.Contains("pen: error: couldn't finish resetting .profile: Pen couldn't save ", result.Stderr);
        Assert.DoesNotContain("refusing", result.Stderr);
        Assert.Equal("v1\n", _repo.ReadHome(".profile"));
    }
}

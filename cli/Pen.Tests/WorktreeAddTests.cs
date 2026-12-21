namespace Pen.Tests;

/// <summary>
/// pen worktree add on fixture repos with real Git and no sessions to pause: the checkout, what it leaves unchanged
/// and runs nothing of, the vouching record and its two readers, and the refusals. Takes the project's locks and
/// captures the console: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class WorktreeAddTests : IDisposable
{
    private const string WorktreeConfig = "[core]\n\tsparseCheckout = false\n";

    private static readonly Dictionary<string, string> NoUserConfig = new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
    };

    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly string _repo;
    private readonly string _git;

    public WorktreeAddTests()
    {
        _host = _t.Host();
        Directory.CreateDirectory(_host.Home);
        _repo = Git.Repo(_t.Sub("repo"));
        _git = Path.Combine(_repo, ".git");
        File.WriteAllText(Path.Combine(_repo, "f"), "committed\n");
        Git.Run(_repo, "add", "f");
        Git.Run(_repo, "commit", "-qm", "f");
    }

    public void Dispose() => _t.Dispose();

    private string Key => Project.ComputeKey(_repo);

    private string RuntimeDir => _host.GetRuntimeDir(Key);

    private string At(string name) => Path.Combine(_t.Path, name);

    private string Entry(string name) => Path.Combine(_git, "worktrees", name);

    private sealed record Outcome(string Stderr, PenException? Error);

    private Outcome Add(string path, string? branch = null, bool detach = false, string? commitIsh = null,
        string? from = null, Action? afterPaused = null)
    {
        var start = from ?? _repo;
        var command = new WorktreeAddCommand(_host, Project.Resolve(start, _host), start, TimeProvider.System)
        {
            GitEnv = NoUserConfig,
            AfterPaused = afterPaused,
        };
        var stderr = Console.Error;
        var errors = new StringWriter();
        Console.SetError(errors);
        try
        {
            Assert.Equal(0, command.Run(new(path, branch, detach, commitIsh)));
            return new(errors.ToString(), null);
        }
        catch (PenException exception)
        {
            return new(errors.ToString(), exception);
        }
        finally
        {
            Console.SetError(stderr);
        }
    }

    private Outcome Added(string path, string? branch = null, bool detach = false, string? commitIsh = null,
        string? from = null)
    {
        var outcome = Add(path, branch, detach, commitIsh, from);
        Assert.True(outcome.Error is null, outcome.Error?.Message + "\n" + outcome.Stderr);
        return outcome;
    }

    private string Refused(string path, string? branch = null, string? from = null, Action? afterPaused = null)
    {
        var outcome = Add(path, branch, from: from, afterPaused: afterPaused);
        Assert.NotNull(outcome.Error);
        return outcome.Stderr + outcome.Error.Text();
    }

    /// <summary>Records a session's start in <paramref name="dir"/>, as SessionRunner does, without opening it.</summary>
    private SessionDir Started(string dir, string id, IReadOnlyList<SessionDir>? running = null)
    {
        ProjectRuntime.EnsureRuntimeDir(_host, Project.Resolve(_repo, _host));
        var open = running ?? [];
        var lists = ModuleBaseline.ReadOpenLists(open, _git, dir);
        var mounts = new MountPlanner(dir, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan();
        var found = RepoScan.FindModuleRepos(_git);
        var modules = ModuleBaseline.Choose(found, lists);
        var session = new SessionDir(Key, Path.Combine(RuntimeDir, "sessions", id));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.StartedWithGit, _git + "\n");
        session.WriteModules(modules);
        ProtectedFiles.Save(session, mounts, dir, open, found.Except(modules, StringComparer.Ordinal).ToList());
        return session;
    }

    [Fact]
    public void Add_ChecksOutANewBranch_RecordsTheEntry_AndSaysHowToStart()
    {
        var wt = At("repo-feature");

        var outcome = Added("../repo-feature", branch: "feature");

        Assert.Equal("committed\n", File.ReadAllText(Path.Combine(wt, "f")));
        Assert.Equal("feature\n", Git.Run(wt, "branch", "--show-current"));
        Assert.Equal("", Git.Run(wt, "status", "--porcelain"));
        Assert.Contains($"created the worktree {wt}; to start a session there: cd '{wt}' && pen claude", outcome.Stderr);
        var record = new WorktreeRecords(RuntimeDir).Read(Entry("repo-feature"));
        Assert.NotNull(record);
        Assert.Equal(wt, record.Worktree);
        Assert.Null(record.ConfigSha256);
        Assert.Equal("../..\n", File.ReadAllText(Path.Combine(Entry("repo-feature"), "commondir")));
        Assert.Equal(Path.Combine(wt, ".git") + "\n", File.ReadAllText(Path.Combine(Entry("repo-feature"), "gitdir")));
    }

    [Fact]
    public void Add_FromALinkedWorktree_AddsToTheMainCheckoutsRepo_Detached()
    {
        Added("../one", branch: "one");

        Added("../two", detach: true, commitIsh: "main", from: At("one"));

        Assert.True(Directory.Exists(Entry("two")));
        Assert.Equal("", Git.Run(At("two"), "branch", "--show-current"));
        Assert.True(File.Exists(Path.Combine(At("two"), "f")));
    }

    [Fact]
    public void Add_OfARemoteBranch_OrABranchMadeFromOne_LeavesGitConfigByteForByteUnchanged()
    {
        Git.Run(_repo, "config", "remote.origin.url", "file:///nonexistent");
        Git.Run(_repo, "config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");
        Git.Run(_repo, "config", "worktree.useRelativePaths", "true");
        Git.Run(_repo, "update-ref", "refs/remotes/origin/main", "HEAD");
        Git.Run(_repo, "update-ref", "refs/remotes/origin/only-there", "HEAD");
        var config = Path.Combine(_git, "config");
        var before = File.ReadAllBytes(config);

        Added("../x", branch: "x", commitIsh: "origin/main");
        Added("../only-there", commitIsh: "only-there");
        Added("../detached", detach: true, commitIsh: "origin/main");
        Added("../named-after-the-path");

        Assert.Equal(before, File.ReadAllBytes(config));
        Assert.Equal("only-there\n", Git.Run(At("only-there"), "branch", "--show-current"));
        Assert.Equal("named-after-the-path\n", Git.Run(At("named-after-the-path"), "branch", "--show-current"));
        Assert.Equal(Path.Combine(At("x"), ".git") + "\n", File.ReadAllText(Path.Combine(Entry("x"), "gitdir")));
    }

    [Fact]
    public void Add_RunsNoFilterDriverOrConfigHook_OneForTheNewBranchOnlyIncluded_AndLeavesLfsPointers()
    {
        var markers = _t.Sub("markers");
        File.WriteAllText(Path.Combine(_repo, ".gitattributes"), "*.txt filter=a=b\n*.dat filter=only.ob\n*.lfs filter=lfs\n");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "a\n");
        File.WriteAllText(Path.Combine(_repo, "b.dat"), "b\n");
        const string pointer = "version https://git-lfs.github.com/spec/v1\noid sha256:00\nsize 1\n";
        File.WriteAllText(Path.Combine(_repo, "c.lfs"), pointer);
        Git.Run(_repo, "add", "-A");
        Git.Run(_repo, "commit", "-qm", "filtered");
        string Smudge(string name) => $"\"sh -c 'echo {name} >> {markers}/{name}; cat'\"";
        File.AppendAllText(Path.Combine(_git, "config"),
            $"[filter \"a=b\"]\n\tsmudge = {Smudge("ab")}\n\tclean = {Smudge("abclean")}\n\trequired = true\n" +
            $"[filter \"lfs\"]\n\tsmudge = {Smudge("lfs")}\n\tprocess = {Smudge("lfsprocess")}\n" +
            "[includeIf \"onbranch:ob\"]\n\tpath = ob.inc\n" +
            $"[hook \"planted\"]\n\tcommand = \"echo hook >> {markers}/hook\"\n" +
            "\tevent = reference-transaction\n\tevent = post-checkout\n\tevent = post-index-change\n" +
            // Makes hook.reference-transaction.enabled=false the switch of a hook by that name, not of the event.
            "[hook \"reference-transaction\"]\n\tparallel = true\n");
        // A hook only the new branch's config names, which the main checkout's doesn't.
        File.WriteAllText(Path.Combine(_git, "ob.inc"), $"[filter \"only.ob\"]\n\tsmudge = {Smudge("ob")}\n" +
            $"[hook \"Ob.only\"]\n\tcommand = \"echo obhook >> {markers}/obhook\"\n" +
            "\tevent = reference-transaction\n\tevent = post-checkout\n\tevent = post-index-change\n");

        var outcome = Added("../ob", branch: "ob");

        Assert.Empty(Directory.EnumerateFileSystemEntries(markers));
        Assert.Equal("b\n", File.ReadAllText(Path.Combine(At("ob"), "b.dat")));
        Assert.Equal(pointer, File.ReadAllText(Path.Combine(At("ob"), "c.lfs")));
        Assert.Contains("filters were off for the checkout (a=b, lfs, only.ob)", outcome.Stderr);
        Assert.Contains("git lfs pull", outcome.Stderr);
    }

    [Fact]
    public void TheRecord_VouchesForGitsCopyOfConfigWorktree_AtASessionsEndAndAStart_UntilItChanges()
    {
        Git.Run(_repo, "config", "extensions.worktreeConfig", "true");
        File.WriteAllText(Path.Combine(_git, "config.worktree"), WorktreeConfig);
        var first = Started(_repo, "aaaaaaaa");
        var second = Started(_repo, "bbbbbbbb", [first]);
        var copied = Path.Combine(Entry("wt"), "config.worktree");

        Added("../wt", branch: "wt");

        Assert.Equal(WorktreeConfig, File.ReadAllText(copied));
        Assert.NotNull(new WorktreeRecords(RuntimeDir).Read(Entry("wt"))!.ConfigSha256);
        Assert.DoesNotContain(GitCheck.RunAtSessionEnd(_repo, first).Moved, q => q.From == copied);
        Assert.True(File.Exists(copied));
        var inWt = Started(At("wt"), "cccccccc", [second]);
        Assert.False(Assert.Single(ProtectedFiles.Read(inWt)!.Files, f => f.Path == copied).Adopted);

        File.AppendAllText(copied, "\tfsmonitor = /evil\n");
        var late = Started(At("wt"), "dddddddd", [second]);
        Assert.True(Assert.Single(ProtectedFiles.Read(late)!.Files, f => f.Path == copied).Adopted);
        Assert.Contains(GitCheck.RunAtSessionEnd(_repo, second).Moved, q => q.From == copied);
    }

    [Fact]
    public void TheRecord_StopsVouching_OnceAHookIsNamedInGitsCopy_AndTheSessionsEndQuarantinesIt()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        Git.Run(_repo, "config", "extensions.worktreeConfig", "true");
        File.WriteAllText(Path.Combine(_git, "config.worktree"), WorktreeConfig);
        var session = Started(_repo, "aaaaaaaa");
        var copied = Path.Combine(Entry("wt"), "config.worktree");
        Added("../wt", branch: "wt");
        var marker = At("ran");
        File.AppendAllText(copied, $"[hook \"planted\"]\n\tcommand = touch '{marker}'\n\tevent = reference-transaction\n");
        Git.Run(At("wt"), "update-ref", "refs/heads/before", "HEAD");
        Assert.True(File.Exists(marker), "the replay isn't real: the planted hook didn't run before the check");
        File.Delete(marker);

        Assert.Contains(GitCheck.RunAtSessionEnd(_repo, session).Moved, q => q.From == copied);

        Git.Run(At("wt"), "update-ref", "refs/heads/after", "HEAD");
        Assert.False(File.Exists(marker), "the planted hook ran");
    }

    [Fact]
    public void ARecordForOneEntry_DoesntVouchForTheSameConfigInAnother()
    {
        Git.Run(_repo, "config", "extensions.worktreeConfig", "true");
        File.WriteAllText(Path.Combine(_git, "config.worktree"), WorktreeConfig);
        var session = Started(_repo, "aaaaaaaa");
        Added("../wt", branch: "wt");
        // One made by plain Git while the session ran, with the same content.
        Git.Run(_repo, "-c", "core.hooksPath=/dev/null", "worktree", "add", "-q", "--detach", At("plain"));
        var planted = Path.Combine(Entry("plain"), "config.worktree");
        Assert.Equal(WorktreeConfig, File.ReadAllText(planted));

        var moved = GitCheck.RunAtSessionEnd(_repo, session).Moved;

        Assert.Contains(moved, q => q.From == planted);
        Assert.DoesNotContain(moved, q => q.From == Path.Combine(Entry("wt"), "config.worktree"));
    }

    /// <summary>A docker that runs the containers named by running-&lt;name&gt; files beside its calls, and pauses and
    /// unpauses any.</summary>
    private const string RunningDocker = """
        case "$1" in
          ps)
            name=$(printf '%s' "$4" | sed 's/^name=^\/?//; s/\$$//')
            if [ "$6" = status=running ] && [ -f "running-$name" ]; then echo "$name"; fi ;;
        esac

        """;

    /// <summary>
    /// Opens a running docker session in the main checkout, as pen worktree add finds one to pause, with a fake docker
    /// that runs its agent; disposing it closes the session and puts docker back.
    /// </summary>
    private DockerSessionOpen OpenDockerSession()
    {
        ProjectRuntime.EnsureRuntimeDir(_host, Project.Resolve(_repo, _host));
        var session = new SessionDir(Key, Path.Combine(RuntimeDir, "sessions", "aaaa0001"));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={_repo}\nPEN_PROJECT={Key}\n");
        File.WriteAllText(session.StartedWithGit, _git + "\n");
        File.WriteAllText(session.DockerMarker, "");
        Directory.CreateDirectory(session.ProtectedDir);
        File.WriteAllText(session.ProtectedManifest, ProtectedFiles.Serialize(new([], [])));
        File.WriteAllText(session.ComposeFile, "");
        File.WriteAllText(Path.Combine(_t.Path, "running-" + session.Container), "");
        return new(session, FileLock.TryTake(session.LockFile, exclusive: true)!, new FakeDocker(_t, RunningDocker));
    }

    /// <summary>An open docker session, its lock held as its pen holds it, and the fake docker it runs under.</summary>
    private sealed class DockerSessionOpen(SessionDir session, IDisposable sessionLock, FakeDocker docker)
        : IDisposable
    {
        public SessionDir Session => session;

        public void Dispose()
        {
            File.Delete(session.ComposeFile);
            sessionLock.Dispose();
            docker.Dispose();
        }
    }

    [Fact]
    public void APlantedHazard_MakesAddRefuse_BeforeGitRuns_WhileADockerSessionRuns()
    {
        var commondir = Path.Combine(_git, "commondir");
        File.WriteAllText(commondir, "../elsewhere\n");

        using (var open = OpenDockerSession())
        {
            Assert.Contains("deal with the files above first", Refused("../wt", branch: "wt"));
            Assert.Contains($"pause {open.Session.Container}", File.ReadAllLines(Path.Combine(_t.Path, "calls")));
        }

        Assert.False(File.Exists(commondir));
        Assert.False(Directory.Exists(At("wt")));
        Assert.False(Directory.Exists(Path.Combine(_git, "worktrees")));
    }

    [Fact]
    public void APromptHazard_MakesAddRefuse_WhileADockerSessionRuns()
    {
        var state = Directory.CreateDirectory(Path.Combine(_git, "rebase-merge")).FullName;
        File.WriteAllText(Path.Combine(state, "msgnum"), "$(true)\n");

        using (OpenDockerSession())
            Assert.Contains("deal with the files above first", Refused("../wt", branch: "wt"));
        Assert.False(Directory.Exists(At("wt")));
    }

    /// <summary>
    /// Without a docker session, whose containers in Docker-in-Docker could write .git past the git filter, add
    /// checks nothing there: the filter refused each hazard a session's agent tried, so one there is the user's own.
    /// </summary>
    [Fact]
    public void WithoutADockerSession_AddChecksNothing()
    {
        var state = Directory.CreateDirectory(Path.Combine(_git, "rebase-merge")).FullName;
        File.WriteAllText(Path.Combine(state, "msgnum"), "$(true)\n");

        Added("../wt", branch: "wt");

        Assert.True(File.Exists(Path.Combine(state, "msgnum")));
        Assert.True(File.Exists(Path.Combine(At("wt"), "f")));
    }

    [Fact]
    public void ASymlinkInPlaceOfWorktrees_MakesAddRefuse()
    {
        var elsewhere = _t.Sub("elsewhere");
        File.CreateSymbolicLink(Path.Combine(_git, "worktrees"), elsewhere);

        Assert.Contains("worktrees isn't a directory", Refused("../wt", branch: "wt"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.False(Directory.Exists(At("wt")));
    }

    [Fact]
    public void APathTakenWhileTheSessionsArePaused_MakesAddRefuse_BeforeGitRuns()
    {
        var taken = At("taken");

        var message = Refused("../taken", branch: "taken", afterPaused: () => Directory.CreateDirectory(taken));

        Assert.Contains("it already exists", message);
        Assert.Contains("this changed after pen first checked it", message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(taken));
        Assert.False(Directory.Exists(Path.Combine(_git, "worktrees")));
        Assert.Equal("", Git.Run(_repo, "branch", "--list", "taken"));
    }

    [Fact]
    public void APathWhoseParentNowResolvesElsewhere_MakesAddRefuse()
    {
        var parent = _t.Sub("parent");
        var elsewhere = _t.Sub("elsewhere");

        var message = Refused("../parent/wt", branch: "wt", afterPaused: () =>
        {
            Directory.Delete(parent);
            File.CreateSymbolicLink(parent, elsewhere);
        });

        Assert.Contains("this changed after pen first checked it", message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.False(Directory.Exists(Path.Combine(_git, "worktrees")));
    }

    [Fact]
    public void TheEntryCheck_AcceptsTheEntryGitMade_AndRefusesAWorktreeOfAnotherRepoOrOneThatIsntOne()
    {
        Added("../mine", branch: "mine");
        Added("../gone", branch: "gone");
        Directory.Delete(Entry("gone"), recursive: true);
        var other = Git.Repo(_t.Sub("other"));
        Git.Run(other, "worktree", "add", "-q", "--detach", At("theirs"));

        Assert.Equal(Entry("mine"), WorktreeAddCommand.RequireEntry(At("mine"), _git));
        foreach (var notOurs in new[] { At("theirs"), At("gone"), _repo, At("missing") })
        {
            var error = Assert.Throws<PenException>(() => WorktreeAddCommand.RequireEntry(notOurs, _git));
            Assert.Contains("isn't the .git file of a worktree of this repo", error.Message);
        }
    }

    [Fact]
    public void APenCleanRunning_MakesAddRefuse()
    {
        ProjectRuntime.EnsureRuntimeDir(_host, Project.Resolve(_repo, _host));
        using var clean = FileLock.TryTake(SessionRegistry.GetProjectLockFile(RuntimeDir), exclusive: true);

        Assert.Contains("a pen clean or pen home reset is running", Refused("../wt", branch: "wt"));
        Assert.False(Directory.Exists(At("wt")));
    }

    [Fact]
    public void OutsideARepo_OrInAWorktreeOfABareRepo_AddIsRefused()
    {
        var plain = _t.Sub("plain");
        Assert.Contains("isn't a git repo", Refused("../wt", from: plain));

        var bare = At("bare.git");
        Git.Run(_t.Path, "clone", "-q", "--bare", _repo, bare);
        Git.Run(bare, "worktree", "add", "-q", "--detach", At("of-bare"));
        Assert.Contains("worktree of the bare repo", Refused("../wt", from: At("of-bare")));
    }

    [Fact]
    public void AFailureAfterGitMadeTheEntry_LeavesAHalfMadeWorktree_AndSaysHowToRemoveIt()
    {
        // A blobless clone whose other branch's blob it never fetched: pen's Git won't fetch it.
        Git.Run(_repo, "config", "uploadpack.allowFilter", "true");
        Git.Run(_repo, "switch", "-q", "-c", "other");
        File.WriteAllText(Path.Combine(_repo, "g"), "only on other\n");
        Git.Run(_repo, "add", "g");
        Git.Run(_repo, "commit", "-qm", "g");
        Git.Run(_repo, "switch", "-q", "main");
        var clone = At("clone");
        Git.Run(_t.Path, "clone", "-q", "--filter=blob:none", "file://" + _repo, clone);

        var outcome = Add("../in-clone", branch: "c", commitIsh: "origin/other", from: clone);

        Assert.NotNull(outcome.Error);
        var message = outcome.Error.Text();

        Assert.Contains("partial (blobless) clone", message);
        Assert.Contains($"a half-made worktree is left at {At("in-clone")}\n  hint: remove it with pen worktree " +
            $"remove --force '{At("in-clone")}'", message);
        Assert.True(File.Exists(Path.Combine(At("in-clone"), ".git")));
    }
}

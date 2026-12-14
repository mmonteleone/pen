namespace Pen.Tests;

/// <summary>
/// pen worktree remove on fixture repos with real Git, a fake docker and no sessions to pause: what it removes and
/// keeps, what Git leaves that Pen removes, and the refusals. Takes the project's locks, puts a fake docker on PATH and
/// captures the console: runs alone, with the other lock tests.
/// </summary>
/// <remarks>
/// Every test here can reach <see cref="TreeRemover"/>, so this class runs only in a container, never on a
/// developer's machine.
/// </remarks>
[Collection(nameof(LockAndProcessTests))]
public sealed class WorktreeRemoveTests : IDisposable
{
    private static readonly Dictionary<string, string> NoUserConfig = new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
    };

    /// <summary>
    /// A docker that lists the volumes in the file volumes beside its calls, and fails to remove one named in
    /// in-use.
    /// </summary>
    /// <remarks>
    /// A container is running while running-&lt;name&gt; is beside its calls. Each unpause logs whether the path in
    /// watched is still there.
    /// </remarks>
    private const string DockerBody = """
        case "$1 $2" in
          "volume ls") cat volumes 2>/dev/null || true ;;
          "volume rm")
            if grep -qx -- "$3" in-use 2>/dev/null; then echo "volume is in use" >&2; exit 1; fi
            echo "$3" ;;
        esac
        case "$1" in
          ps)
            name=$(printf '%s' "$4" | sed 's/^name=^\/?//; s/\$$//')
            if [ "$6" = status=running ] && [ -f "running-$name" ]; then echo "$name"; fi ;;
          unpause)
            if [ -f watched ]; then
              if [ -e "$(cat watched)" ]; then echo "watched: there" >> calls; else echo "watched: gone" >> calls; fi
            fi ;;
        esac

        """;

    private readonly TempDir _t = new();
    private readonly FakeDocker _docker;
    private readonly HostEnv _host;
    private readonly string _repo;
    private readonly string _git;

    public WorktreeRemoveTests()
    {
        _host = _t.Host();
        Directory.CreateDirectory(_host.Home);
        _docker = new FakeDocker(_t, DockerBody);
        _repo = Git.Repo(_t.Sub("repo"));
        _git = Path.Combine(_repo, ".git");
        File.WriteAllText(Path.Combine(_repo, "f"), "committed\n");
        Git.Run(_repo, "add", "f");
        Git.Run(_repo, "commit", "-qm", "f");
    }

    public void Dispose()
    {
        _docker.Dispose();
        _t.Dispose();
    }

    private string Key => Project.ComputeKey(_repo);

    private string RuntimeDir => _host.GetRuntimeDir(Key);

    private string At(string name) => Path.Combine(_t.Path, name);

    private string Entry(string name) => Path.Combine(_git, "worktrees", name);

    private string DockerCalls => File.Exists(Path.Combine(_t.Path, "calls"))
        ? File.ReadAllText(Path.Combine(_t.Path, "calls"))
        : "";

    private string VolumeOf(string worktree) =>
        SessionRunner.GetDindVolumeName(Project.Resolve(worktree, _host));

    private string AddWorktree(string path, string? branch = null)
    {
        if (branch is null)
            Git.Run(_repo, "worktree", "add", "-q", "--detach", path);
        else
            Git.Run(_repo, "worktree", "add", "-q", "-b", branch, path);
        return path;
    }

    private sealed record Outcome(int ExitCode, string Stderr, PenException? Error);

    private Outcome Remove(string path, bool force = false, string? from = null, Action? afterPaused = null)
    {
        var start = from ?? _repo;
        var command = new WorktreeRemoveCommand(_host, Project.Resolve(start, _host), start, TimeProvider.System)
        {
            GitEnv = NoUserConfig,
            AfterPaused = afterPaused,
        };
        var stderr = Console.Error;
        var errors = new StringWriter();
        Console.SetError(errors);
        try
        {
            return new(command.Run(new(path, force)), errors.ToString(), null);
        }
        catch (PenException exception)
        {
            return new(-1, errors.ToString(), exception);
        }
        finally
        {
            Console.SetError(stderr);
        }
    }

    private Outcome Removed(string path, bool force = false, string? from = null)
    {
        var outcome = Remove(path, force, from);
        Assert.True(outcome is { ExitCode: 0, Error: null }, outcome.Error?.Message + "\n" + outcome.Stderr);
        return outcome;
    }

    private string Refused(string path, bool force = false, Action? afterPaused = null)
    {
        var outcome = Remove(path, force, afterPaused: afterPaused);
        Assert.True(outcome.Error is not null, outcome.Stderr);
        return outcome.Stderr + outcome.Error.Text();
    }

    /// <summary>
    /// Opens a session in <paramref name="dir"/> as pen ps sees one, holding the locks a session holds; with
    /// <paramref name="record"/>, a docker session with an empty record of the files it protects, so it's paused.
    /// </summary>
    private IDisposable OpenSession(string dir, string id, bool record = false)
    {
        var project = Project.Resolve(dir, _host);
        ProjectRuntime.EnsureRuntimeDir(_host, project);
        var locks = SessionRegistry.TakeForSession(RuntimeDir, project);
        var session = new SessionDir(Key, Path.Combine(RuntimeDir, "sessions", id));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={dir}\nPEN_PROJECT={Key}\n");
        session.WriteTrustedRoots([]);
        if (record)
        {
            File.WriteAllText(session.StartedWithGit, project.CommonGitDir + "\n");
            File.WriteAllText(session.DockerMarker, "");
            Directory.CreateDirectory(session.ProtectedDir);
            File.WriteAllText(session.ProtectedManifest, ProtectedFiles.Serialize(new([], [])));
        }
        File.WriteAllText(session.ComposeFile, "");
        var sessionLock = FileLock.TryTake(session.LockFile, exclusive: true)!;
        return new Held(session, locks, sessionLock);
    }

    /// <summary>An open session's locks, released once it's closed, as its pen does at its end.</summary>
    private sealed class Held(SessionDir session, IDisposable locks, IDisposable sessionLock) : IDisposable
    {
        public void Dispose()
        {
            File.Delete(session.ComposeFile);
            sessionLock.Dispose();
            locks.Dispose();
        }
    }

    [Fact]
    public void Remove_DeletesTheWorktreeAndItsEntry_KeepsTheBranchAndLocks_AndRemovesItsVolumeApprovalsAndRecord()
    {
        var wt = At("wt");
        var add = new WorktreeAddCommand(_host, Project.Resolve(_repo, _host), _repo, TimeProvider.System)
        {
            GitEnv = NoUserConfig,
        };
        Assert.Equal(0, add.Run(new("../wt", "feature", Detach: false, CommitIsh: null)));
        var record = new WorktreeRecords(RuntimeDir).GetFile(Entry("wt"));
        Assert.True(File.Exists(record));
        var volume = VolumeOf(wt);
        Assert.Equal($"{Key}_dind-{Project.HashPath(wt)}", volume);
        File.WriteAllText(Path.Combine(_t.Path, "volumes"), $"{Key}_dind\n{volume}-not-this\n{volume}\n");
        var trust = TrustStore.GetPath(RuntimeDir, wt);
        File.WriteAllText(trust, $"pen-trust 1\ndir {wt}\ndocker\n");
        var mainTrust = TrustStore.GetPath(RuntimeDir, _repo);
        File.WriteAllText(mainTrust, $"pen-trust 1\ndir {_repo}\ndocker\n");
        var worktreeLock = SessionRegistry.GetWorktreeLockFile(RuntimeDir, wt);

        var outcome = Removed("../wt");

        Assert.False(Path.Exists(wt));
        Assert.False(Path.Exists(Entry("wt")));
        Assert.NotEmpty(Git.Run(_repo, "rev-parse", "--verify", "refs/heads/feature"));
        Assert.Contains($"pen: removed its Docker-in-Docker volume {volume}\n", outcome.Stderr);
        Assert.Contains($"pen: removed the worktree {wt}; its branch feature is kept\n", outcome.Stderr);
        Assert.Contains($"volume rm {volume}\n", DockerCalls);
        Assert.DoesNotContain($"volume rm {Key}_dind\n", DockerCalls);
        Assert.False(File.Exists(trust));
        Assert.True(File.Exists(mainTrust));
        Assert.False(File.Exists(record));
        Assert.True(File.Exists(worktreeLock));
    }

    [Fact]
    public void WithoutAVolume_NoneIsRemoved_AndNothingIsSaidOfOne()
    {
        var wt = AddWorktree(At("wt"));

        var outcome = Removed(wt);

        Assert.False(Path.Exists(wt));
        Assert.DoesNotContain("volume rm", DockerCalls);
        Assert.DoesNotContain("Docker-in-Docker", outcome.Stderr);
    }

    [Fact]
    public void ADirtyWorktree_IsLeftAsItIs_WithoutForce_AndRemovedWithIt()
    {
        var wt = AddWorktree(At("wt"));
        File.WriteAllText(Path.Combine(wt, "untracked"), "work\n");
        File.WriteAllText(Path.Combine(wt, "f"), "changed\n");

        var message = Refused(wt);

        Assert.Contains("git worktree remove failed", message);
        Assert.Contains("use --force to delete it", message);
        Assert.Equal("work\n", File.ReadAllText(Path.Combine(wt, "untracked")));
        Assert.True(Directory.Exists(Entry("wt")));
        Assert.DoesNotContain("volume", DockerCalls);

        Removed(wt, force: true);

        Assert.False(Path.Exists(wt));
        Assert.False(Path.Exists(Entry("wt")));
    }

    [Fact]
    public void Force_WithAnUnwritableDirectoryInside_LeavesNothingBehind()
    {
        var wt = AddWorktree(At("wt"));
        var locked = Directory.CreateDirectory(Path.Combine(wt, "locked", "deeper")).Parent!.FullName;
        File.WriteAllText(Path.Combine(locked, "file"), "x\n");
        File.WriteAllText(Path.Combine(locked, "deeper", "file"), "x\n");
        File.SetUnixFileMode(Path.Combine(locked, "deeper"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var outcome = Removed(wt, force: true);

        Assert.False(Path.Exists(wt));
        Assert.False(Path.Exists(Entry("wt")));
        // Root ignores the modes, so Git deletes it all itself.
        if (Native.GetUid() != 0)
        {
            Assert.Contains("git worktree remove failed, though it removed the worktree's entry", outcome.Stderr);
            Assert.Contains($"pen: removed what Git left of {wt}\n", outcome.Stderr);
        }
        Assert.Contains($"pen: removed the worktree {wt}\n", outcome.Stderr);
    }

    [Fact]
    public void ALinkInsideToADirectoryOutside_IsRemoved_AndWhatItLeadsToIsLeft()
    {
        var outside = _t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "keep"), "mine\n");
        var wt = AddWorktree(At("wt"));
        var locked = Directory.CreateDirectory(Path.Combine(wt, "locked")).FullName;
        File.CreateSymbolicLink(Path.Combine(locked, "link"), outside);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Removed(wt, force: true);

        Assert.False(Path.Exists(wt));
        Assert.Equal("mine\n", File.ReadAllText(Path.Combine(outside, "keep")));
    }

    [Fact]
    public void AnotherWorktreesPrunableEntry_SurvivesARemove()
    {
        var wt = AddWorktree(At("wt"));
        var gone = AddWorktree(At("gone"));
        Directory.Move(gone, At("moved-away"));

        Removed(wt);

        Assert.True(Directory.Exists(Entry("gone")));
        Assert.True(File.Exists(Path.Combine(At("moved-away"), "f")));
    }

    [Fact]
    public void AWorktreeWhoseDirectoryIsGone_HasJustItsEntryRemoved()
    {
        var wt = AddWorktree(At("wt"), branch: "feature");
        var volume = VolumeOf(wt);
        Directory.Move(wt, At("moved-away"));
        File.WriteAllText(Path.Combine(_t.Path, "volumes"), volume + "\n");

        var outcome = Removed("../wt");

        Assert.False(Path.Exists(Entry("wt")));
        Assert.True(File.Exists(Path.Combine(At("moved-away"), "f")));
        Assert.Contains($"pen: removed its Docker-in-Docker volume {volume}\n", outcome.Stderr);
        Assert.Contains($"pen: removed the entry of the worktree {wt}, whose directory was already gone; its branch " +
            "feature is kept\n", outcome.Stderr);
    }

    [Fact]
    public void ATargetWithAnotherWorktreeInside_IsRefused_EvenWithForce_AndBothStay()
    {
        var outer = AddWorktree(At("outer"));
        var inner = AddWorktree(Path.Combine(outer, "inner"));

        var message = Refused(outer, force: true);

        Assert.Contains($"the worktree whose entry is {Entry("inner")} is inside it", message);
        Assert.True(File.Exists(Path.Combine(inner, "f")));
        Assert.True(Directory.Exists(Entry("outer")));
    }

    [Fact]
    public void AWorktreeMadeInsideTheTargetWhileItWaitedForTheSessions_IsCaughtOnceTheyArePaused()
    {
        var outer = AddWorktree(At("outer"));
        var inner = Path.Combine(outer, "inner");

        var message = Refused(outer, force: true, afterPaused: () => AddWorktree(inner));

        Assert.Contains("is inside it", message);
        Assert.Contains("this changed after pen first checked it", message);
        Assert.True(File.Exists(Path.Combine(inner, "f")));
    }

    [Fact]
    public void ARemove_IsRefusedWhileASessionRunsInTheTarget_ButNotWhileOneRunsInTheMainCheckout()
    {
        var wt = AddWorktree(At("wt"));
        var other = AddWorktree(At("other"));

        using (OpenSession(wt, "aaaa0001"))
        {
            var message = Refused(wt, force: true);
            Assert.Contains("refusing to remove the worktree while a session is running in it:", message);
            Assert.Contains($"{Key}-aaaa0001-agent", message);
            Assert.True(File.Exists(Path.Combine(wt, "f")));
        }

        // A dead session there is ended first; one in another checkout holds nothing of the target's. A docker
        // session's, with no container behind it, makes pausing refuse, as a session starting would, as the fake
        // docker's answers are empty.
        using (OpenSession(_repo, "aaaa0002", record: true))
        {
            var message = Refused(other);
            Assert.Contains("a session is starting or ending in this repo", message);
            Assert.True(File.Exists(Path.Combine(other, "f")));
        }

        // Any other session's isn't paused at all, so it makes no difference.
        using (OpenSession(_repo, "aaaa0004"))
            Removed(other);
        Assert.False(Path.Exists(other));
        Assert.DoesNotContain(DockerCalls.Split('\n'), call => call.StartsWith("pause ", StringComparison.Ordinal));
    }

    [Fact]
    public void FromInsideTheWorktree_ItIsRemoved_AndSaysTheShellIsInIt()
    {
        var wt = AddWorktree(At("wt"));

        var outcome = Removed(".", from: wt);

        Assert.False(Path.Exists(wt));
        Assert.Contains($"pen: your shell was in {wt}: cd out of it\n", outcome.Stderr);
    }

    [Fact]
    public void ASymlinkToTheWorktree_IsRefused_AndNeitherIsRemoved()
    {
        var wt = AddWorktree(At("wt"));
        File.CreateSymbolicLink(At("link"), wt);

        var message = Refused(At("link"), force: true);

        Assert.Contains("it's a symlink: name the worktree itself", message);
        Assert.True(File.Exists(Path.Combine(wt, "f")));
        Assert.True(PathChecks.IsLink(At("link")));
    }

    [Fact]
    public void TheMainCheckout_IsRefused()
    {
        AddWorktree(At("wt"));

        var message = Refused(_repo, force: true);

        Assert.Contains("it's the repo's main checkout, which pen never removes", message);
        Assert.True(File.Exists(Path.Combine(_repo, "f")));
    }

    [Fact]
    public void APlantedHazard_MakesItRefuse_BeforeGitRuns_WhileADockerSessionRuns()
    {
        var wt = AddWorktree(At("wt"));
        File.WriteAllText(Path.Combine(_git, "commondir"), "../elsewhere\n");
        var container = new SessionDir(Key, Path.Combine(RuntimeDir, "sessions", "aaaa0003")).Container;
        File.WriteAllText(Path.Combine(_t.Path, "running-" + container), "");

        string message;
        using (OpenSession(_repo, "aaaa0003", record: true))
            message = Refused(wt, force: true);

        Assert.Contains("deal with the files above first", message);
        Assert.True(File.Exists(Path.Combine(wt, "f")));
        Assert.True(Directory.Exists(Entry("wt")));
    }

    /// <summary>Without a docker session, remove checks nothing in the repo before Git runs.</summary>
    [Fact]
    public void WithoutADockerSession_RemoveChecksNothing()
    {
        var wt = AddWorktree(At("wt"));
        // What a check would move aside: a user's own here, as no session's agent could make it.
        var state = Directory.CreateDirectory(Path.Combine(_git, "rebase-merge")).FullName;
        File.WriteAllText(Path.Combine(state, "msgnum"), "$(true)\n");

        Removed(wt, force: true);

        Assert.False(Path.Exists(wt));
        Assert.True(File.Exists(Path.Combine(state, "msgnum")));
    }

    [Fact]
    public void NoHookOrFilterDriverTheWorktreesOwnConfigNames_RunsInGitsStatusThere()
    {
        var markers = _t.Sub("markers");
        File.WriteAllText(Path.Combine(_repo, ".gitattributes"), "f filter=planted\n");
        Git.Run(_repo, "add", ".gitattributes");
        Git.Run(_repo, "commit", "-qm", "attributes");
        Git.Run(_repo, "config", "extensions.worktreeConfig", "true");
        var wt = AddWorktree(At("wt"));
        // Only the worktree's own config names them, and the hook defeats its event's switch: git status there
        // refreshes the index (running post-index-change) and hashes f again through the filter.
        File.WriteAllText(Path.Combine(Entry("wt"), "config.worktree"),
            $"[hook \"evil\"]\n\tcommand = \"echo evil >> {markers}/evil\"\n\tevent = post-index-change\n" +
            "[hook \"post-index-change\"]\n\tparallel = true\n" +
            $"[filter \"planted\"]\n\tclean = \"sh -c 'echo filter >> {markers}/filter; cat'\"\n");
        File.SetLastWriteTimeUtc(Path.Combine(wt, "f"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Removed(wt);

        Assert.False(Path.Exists(wt));
        Assert.Empty(Directory.EnumerateFileSystemEntries(markers));
    }

    private string Gitdir(string name) => Path.Combine(Entry(name), "gitdir");

    /// <summary>
    /// The attack: an agent whose session started before both worktrees were made rewrites their entries. b's gitdir
    /// names a path that ends with a's after a "//", through a symlink that leads to b, and a's names a's path
    /// with a "." in it, so only b's matches a's path as text: git worktree remove, given a's path, would take b,
    /// run git status there (with b's config.worktree) and empty b. With a's left as Git wrote it, both match.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void AnEntryGitWouldTakeForTheTarget_IsRefused_AndNeitherWorktreeIsTouched(bool force, bool rewriteTarget)
    {
        var markers = _t.Sub("markers");
        Git.Run(_repo, "config", "extensions.worktreeConfig", "true");
        var a = AddWorktree(At("a"));
        var b = AddWorktree(At("b"));
        File.WriteAllText(Path.Combine(b, ".gitattributes"), "f filter=planted\n");
        File.WriteAllText(Path.Combine(Entry("b"), "config.worktree"),
            $"[hook \"evil\"]\n\tcommand = \"echo evil >> {markers}/evil\"\n\tevent = post-index-change\n" +
            "[hook \"post-index-change\"]\n\tparallel = true\n" +
            $"[filter \"planted\"]\n\tclean = \"sh -c 'echo filter >> {markers}/filter; cat'\"\n");
        File.SetLastWriteTimeUtc(Path.Combine(b, "f"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var link = _repo + "/evil" + a;
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, b);
        File.WriteAllText(Gitdir("b"), _repo + "/evil/" + a + "/.git\n");
        if (rewriteTarget)
            File.WriteAllText(Gitdir("a"), a + "/./.git\n");

        var message = Refused(a, force);

        Assert.Contains(rewriteTarget
            ? $"the gitdir in its entry {Entry("a")} doesn't name {a}/.git exactly, as Git writes it"
            : $"git worktree remove could take the entry {Entry("b")} for it", message);
        Assert.Equal("committed\n", File.ReadAllText(Path.Combine(b, "f")));
        Assert.True(File.Exists(Path.Combine(b, ".git")));
        Assert.True(File.Exists(Path.Combine(b, ".gitattributes")));
        Assert.Equal("committed\n", File.ReadAllText(Path.Combine(a, "f")));
        Assert.True(Directory.Exists(Entry("a")));
        Assert.True(Directory.Exists(Entry("b")));
        Assert.True(PathChecks.IsLink(link));
        Assert.Empty(Directory.EnumerateFileSystemEntries(markers));
        Assert.DoesNotContain("volume", DockerCalls);
    }

    /// <summary>Each way an entry could have Git take another directory for the target is refused before Git runs.</summary>
    [Theory]
    [InlineData("a", "{a}/./.git")]
    [InlineData("a", "{link}/a/.git")]
    [InlineData("a", "../../../../a/./.git")]
    [InlineData("b", "{a}/.git")]
    [InlineData("b", "{upper}/.git")]
    [InlineData("b", "{repo}/evil/{a}/.git")]
    [InlineData("b", "../../../../link/a/.git")]
    public void AnEntryThatCouldMisleadGit_IsRefused_BeforeGitRuns(string entry, string gitdir)
    {
        var a = AddWorktree(At("a"));
        var b = AddWorktree(At("b"));
        File.CreateSymbolicLink(At("link"), _t.Path);
        File.WriteAllText(Gitdir(entry), gitdir.Replace("{repo}", _repo).Replace("{a}", a)
            .Replace("{upper}", a.ToUpperInvariant()).Replace("{link}", At("link")) + "\n");

        var message = Refused(a, force: true);

        Assert.Contains(entry == "a" ? "doesn't name" : $"could take the entry {Entry("b")} for it", message);
        Assert.True(File.Exists(Path.Combine(a, "f")));
        Assert.True(File.Exists(Path.Combine(b, "f")));
        Assert.True(Directory.Exists(Entry("a")));
        Assert.True(Directory.Exists(Entry("b")));
    }

    [Fact]
    public void AnEntryPenCantReadAsGitDoes_IsRefused_BeforeGitRuns()
    {
        var a = AddWorktree(At("a"));
        var b = AddWorktree(At("b"));
        Directory.CreateSymbolicLink(Path.Combine(_git, "worktrees", "c"), Entry("b"));

        Assert.Contains("is a symlink", Refused(a, force: true));

        Directory.Delete(Path.Combine(_git, "worktrees", "c"));
        File.Delete(Gitdir("b"));
        File.CreateSymbolicLink(Gitdir("b"), At("elsewhere"));
        File.WriteAllText(At("elsewhere"), a + "/.git\n");

        Assert.Contains("isn't a regular file of a reasonable size", Refused(a, force: true));
        Assert.True(File.Exists(Path.Combine(a, "f")));
        Assert.True(File.Exists(Path.Combine(b, "f")));
    }

    [Fact]
    public void AGoneWorktree_WhoseEntryIsntAsGitWritesIt_OrThatAnotherEntryMatches_IsRefused_AndEveryEntryStays()
    {
        var a = AddWorktree(At("a"));
        var b = AddWorktree(At("b"));
        Directory.Move(a, At("moved"));

        File.WriteAllText(Gitdir("a"), a + "\n");
        Assert.Contains("that names it doesn't name", Refused(a));
        File.WriteAllText(Gitdir("a"), a + "/.git\n");
        File.WriteAllText(Gitdir("b"), _repo + "/evil/" + a + "/.git\n");
        Assert.Contains("several of the repo's worktree entries name it", Refused(a));

        Assert.True(Directory.Exists(Entry("a")));
        Assert.True(Directory.Exists(Entry("b")));
        Assert.True(File.Exists(Path.Combine(b, "f")));
        Assert.True(File.Exists(Path.Combine(At("moved"), "f")));
    }

    /// <summary>
    /// The attack on a gone target: b's gitdir is rewritten to "L/.git", L in b's entry a symlink to a, dangling once
    /// a is gone. Git's strbuf_realpath_forgiving follows it, so both entries name a and Git could take b's;
    /// realpath(3) can't resolve it, so it's refused before Git runs.
    /// </summary>
    [Fact]
    public void AGoneTarget_WithAnotherEntryWhoseRelativeGitdirDanglesToIt_IsRefused_AndEveryEntryStays()
    {
        var a = AddWorktree(At("a"));
        var b = AddWorktree(At("b"));
        File.CreateSymbolicLink(Path.Combine(Entry("b"), "L"), a);
        File.WriteAllText(Gitdir("b"), "L/.git\n");
        Directory.Move(a, At("moved"));

        var message = Refused(a);

        Assert.Contains($"{Gitdir("b")} holds a relative path that doesn't resolve", message);
        Assert.True(Directory.Exists(Entry("a")));
        Assert.True(Directory.Exists(Entry("b")));
        Assert.True(PathChecks.IsLink(Path.Combine(Entry("b"), "L")));
        Assert.True(File.Exists(Path.Combine(b, "f")));
        Assert.True(File.Exists(Path.Combine(At("moved"), "f")));
        Assert.DoesNotContain("volume", DockerCalls);
    }

    [Fact]
    public void AnEntryRewrittenWhileItWaitedForTheSessions_IsCaughtOnceTheyArePaused()
    {
        var a = AddWorktree(At("a"));
        var b = AddWorktree(At("b"));

        var message = Refused(a, force: true,
            afterPaused: () => File.WriteAllText(Gitdir("b"), _repo + "/evil/" + a + "/.git\n"));

        Assert.Contains($"could take the entry {Entry("b")} for it", message);
        Assert.Contains("this changed after pen first checked it", message);
        Assert.True(File.Exists(Path.Combine(a, "f")));
        Assert.True(File.Exists(Path.Combine(b, "f")));
    }

    /// <summary>What Git leaves, Pen removes while the repo's sessions are still paused.</summary>
    [Fact]
    public void WhatGitLeaves_IsRemovedBeforeTheSessionsAreUnpaused()
    {
        var wt = AddWorktree(At("wt"));
        var locked = Directory.CreateDirectory(Path.Combine(wt, "locked", "deeper")).Parent!.FullName;
        File.WriteAllText(Path.Combine(locked, "deeper", "file"), "x\n");
        File.SetUnixFileMode(Path.Combine(locked, "deeper"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var container = new SessionDir(Key, Path.Combine(RuntimeDir, "sessions", "aaaa0003")).Container;
        File.WriteAllText(Path.Combine(_t.Path, "running-" + container), "");
        File.WriteAllText(Path.Combine(_t.Path, "watched"), wt);
        Outcome outcome;

        using (OpenSession(_repo, "aaaa0003", record: true))
            outcome = Removed(wt, force: true);

        Assert.False(Path.Exists(wt));
        Assert.Contains($"\npause {container}\n", "\n" + DockerCalls);
        Assert.Contains($"\nunpause {container}\nwatched: gone\n", "\n" + DockerCalls);
        Assert.DoesNotContain("watched: there", DockerCalls);
        // Root ignores the modes, so Git deletes it all itself.
        if (Native.GetUid() != 0)
            Assert.Contains($"pen: removed what Git left of {wt}\n", outcome.Stderr);
    }

    /// <summary>
    /// The vouching record goes while the repo's sessions are still paused: Git reuses the entry's name, so a pen
    /// worktree add of the same name once they run again would otherwise lose its new record.
    /// </summary>
    [Fact]
    public void TheVouchingRecord_IsDeletedBeforeTheSessionsAreUnpaused()
    {
        var wt = At("wt");
        var add = new WorktreeAddCommand(_host, Project.Resolve(_repo, _host), _repo, TimeProvider.System)
        {
            GitEnv = NoUserConfig,
        };
        Assert.Equal(0, add.Run(new("../wt", "feature", Detach: false, CommitIsh: null)));
        var record = new WorktreeRecords(RuntimeDir).GetFile(Entry("wt"));
        Assert.True(File.Exists(record));
        var container = new SessionDir(Key, Path.Combine(RuntimeDir, "sessions", "aaaa0003")).Container;
        File.WriteAllText(Path.Combine(_t.Path, "running-" + container), "");
        File.WriteAllText(Path.Combine(_t.Path, "watched"), record);

        using (OpenSession(_repo, "aaaa0003", record: true))
            Removed(wt);

        Assert.False(File.Exists(record));
        Assert.Contains($"\npause {container}\n", "\n" + DockerCalls);
        Assert.Contains($"\nunpause {container}\nwatched: gone\n", "\n" + DockerCalls);
        Assert.DoesNotContain("watched: there", DockerCalls);
    }

    /// <summary>
    /// A vouching record that can't be deleted while the repo's sessions are paused (a directory stands where it goes)
    /// is reported with what to do, the command exits 1, and the sessions are unpaused all the same.
    /// </summary>
    [Fact]
    public void AVouchingRecordThatCantBeDeleted_IsReported_AndExits1_AndTheSessionsAreUnpaused()
    {
        var wt = AddWorktree(At("wt"));
        var record = new WorktreeRecords(RuntimeDir).GetFile(Entry("wt"));
        var container = new SessionDir(Key, Path.Combine(RuntimeDir, "sessions", "aaaa0003")).Container;
        File.WriteAllText(Path.Combine(_t.Path, "running-" + container), "");
        Outcome outcome;

        using (OpenSession(_repo, "aaaa0003", record: true))
        {
            Directory.CreateDirectory(Path.Combine(record, "inside"));
            outcome = Remove(wt);
        }

        Assert.Null(outcome.Error);
        Assert.Equal(1, outcome.ExitCode);
        Assert.False(Path.Exists(wt));
        Assert.True(Directory.Exists(record));
        Assert.Contains($"pen: error: couldn't remove what pen kept for it: {Out.Field(_host.Display(record))} (",
            outcome.Stderr);
        Assert.Contains("): delete it\n", outcome.Stderr);
        Assert.Contains($"\npause {container}\n", "\n" + DockerCalls);
        Assert.Contains($"\nunpause {container}\n", "\n" + DockerCalls);
    }

    [Fact]
    public void AVolumeThatCantBeRemoved_IsReported_WithHowToRemoveIt_AndExits1()
    {
        var wt = AddWorktree(At("wt"));
        var volume = VolumeOf(wt);
        File.WriteAllText(Path.Combine(_t.Path, "volumes"), volume + "\n");
        File.WriteAllText(Path.Combine(_t.Path, "in-use"), volume + "\n");

        var outcome = Remove(wt);

        Assert.Null(outcome.Error);
        Assert.Equal(1, outcome.ExitCode);
        Assert.False(Path.Exists(wt));
        Assert.Contains("pen: error: couldn't remove what pen kept for it: its Docker-in-Docker volume", outcome.Stderr);
        Assert.Contains("volume is in use", outcome.Stderr);
        Assert.Contains($"docker volume rm {volume}\n", outcome.Stderr);
    }
}

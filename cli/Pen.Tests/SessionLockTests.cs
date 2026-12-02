namespace Pen.Tests;

/// <summary>
/// The locks sessions, pen sign and pen clean take, for a project with two
/// dirs (its main checkout and a linked worktree sharing its key).
/// Takes locks: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class SessionLockTests : IDisposable
{
    private const string Key = "pen-repo-00000000";
    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly string _runtime;
    private readonly Project _main;
    private readonly Project _wt;

    public SessionLockTests()
    {
        _host = _t.Host();
        _runtime = _host.GetRuntimeDir(Key);
        Directory.CreateDirectory(_runtime);
        var mainDir = _t.Sub("repo");
        var wtDir = _t.Sub("repo-feat");
        var common = Path.Combine(mainDir, ".git");
        _main = new Project(mainDir, Key, common, mainDir);
        _wt = new Project(wtDir, Key, common, mainDir);
    }

    public void Dispose() => _t.Dispose();

    /// <summary>A session as pen ps sees it: open, PROJECT_DIR set, its session.lock held.</summary>
    private FileLock OpenSession(string id, Project p)
    {
        var s = new SessionDir(Key, Path.Combine(_runtime, "sessions", id));
        Directory.CreateDirectory(s.Path);
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={p.Dir}\nPEN_PROJECT={Key}\n");
        File.WriteAllText(s.ComposeFile, "");
        return FileLock.TryTake(s.LockFile, exclusive: true)!;
    }

    private static string Refused(Func<IDisposable> take) => Assert.Throws<PenException>(() => take().Dispose()).Text();

    [Fact]
    public void WorktreeLockIsPerDir()
    {
        Assert.NotEqual(SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir), SessionRegistry.GetWorktreeLockFile(_runtime, _wt.Dir));
        Assert.Equal(SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir), SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir));
        Assert.Equal(_runtime, Path.GetDirectoryName(SessionRegistry.GetWorktreeLockFile(_runtime, _wt.Dir)));
        Assert.Matches("^worktree-[0-9a-f]{8}\\.lock$", Path.GetFileName(SessionRegistry.GetWorktreeLockFile(_runtime, _wt.Dir)));
    }

    [Fact]
    public void SessionsShareBothLocks_EvenInTheSameDir()
    {
        using var a = SessionRegistry.TakeForSession(_runtime, _main);
        using var b = SessionRegistry.TakeForSession(_runtime, _main);
        using var c = SessionRegistry.TakeForSession(_runtime, _wt);
        Assert.Equal(2, a.Held.Count);
        Assert.Equal(
            [SessionRegistry.GetProjectLockFile(_runtime), SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir)],
            a.Held.Select(l => l.Path));
    }

    [Fact]
    public void SignRefusedWhileASessionRunsInItsDir_ListingOnlyThatDirsSessions()
    {
        using var lm = SessionRegistry.TakeForSession(_runtime, _main);
        using var lw = SessionRegistry.TakeForSession(_runtime, _wt);
        using var sm = OpenSession("aaaa0001", _main);
        using var sw = OpenSession("aaaa0002", _wt);

        var msg = Refused(() => SessionRegistry.TakeForSign(_host, _main));
        Assert.Contains("refusing to sign while a session is running in this directory:", msg);
        Assert.Contains($"  {Key}-aaaa0001-agent", msg);
        Assert.DoesNotContain("aaaa0002", msg);
    }

    [Fact]
    public void SignAllowedWhileOnlyAnotherWorktreeHasASession()
    {
        using var lw = SessionRegistry.TakeForSession(_runtime, _wt);
        using var sw = OpenSession("aaaa0002", _wt);
        using var sign = SessionRegistry.TakeForSign(_host, _main);
        Assert.Equal(2, sign.Held.Count);
    }

    [Fact]
    public void WhileSignRuns_SessionsInItsDirAreRefused_OthersStart()
    {
        using var sign = SessionRegistry.TakeForSign(_host, _main);

        Assert.Equal("pen: error: a pen sign is running in this directory, or pen worktree remove is removing it\n" +
            "  hint: try again once it's done", Refused(() => SessionRegistry.TakeForSession(_runtime, _main)));
        using (SessionRegistry.TakeForSession(_runtime, _wt)) { }

        Assert.Contains("another pen sign is running in this directory", Refused(() => SessionRegistry.TakeForSign(_host, _main)));
        using (SessionRegistry.TakeForSign(_host, _wt)) { }
        Assert.Contains("a pen sign, pen worktree add or remove, or another pen clean is running", Refused(() => SessionRegistry.TakeForClean(_host, _main)));
    }

    [Fact]
    public void WorktreeRemoveRefusedWhileASessionRunsInIt_AndWhileItRuns_SessionsThereAreRefused_OthersStart()
    {
        using (SessionRegistry.TakeForSession(_runtime, _wt))
        using (OpenSession("aaaa0002", _wt))
        {
            var msg = Refused(() => SessionRegistry.TakeForWorktreeRemove(_runtime, Key, _wt.Dir));
            Assert.Contains("refusing to remove the worktree while a session is running in it:", msg);
            Assert.Contains($"  {Key}-aaaa0002-agent", msg);
        }
        const string Held = "refusing to remove the worktree: a session is starting or running in it, or a pen sign or " +
            "another pen worktree remove is\n  hint: try again once it's done";
        using (SessionRegistry.TakeForSign(_host, _wt))
            Assert.Contains(Held, Refused(() => SessionRegistry.TakeForWorktreeRemove(_runtime, Key, _wt.Dir)));
        // A session starting holds the lock shared before it's open.
        using (SessionRegistry.TakeForSession(_runtime, _wt))
            Assert.Contains(Held, Refused(() => SessionRegistry.TakeForWorktreeRemove(_runtime, Key, _wt.Dir)));

        using var remove = SessionRegistry.TakeForWorktreeRemove(_runtime, Key, _wt.Dir);
        Assert.Equal(2, remove.Held.Count);
        Assert.Contains("or pen worktree remove is removing it", Refused(() => SessionRegistry.TakeForSession(_runtime, _wt)));
        using (SessionRegistry.TakeForSession(_runtime, _main)) { }
        Assert.Contains("a pen sign, pen worktree add or remove, or another pen clean is running", Refused(() => SessionRegistry.TakeForClean(_host, _main)));
    }

    [Fact]
    public void ARefusedSessionLeavesProjectLockFree()
    {
        using (SessionRegistry.TakeForSign(_host, _main))
            Assert.Throws<PenException>(() => SessionRegistry.TakeForSession(_runtime, _main));
        // Nothing left held by the refused take: clean gets project.lock exclusive.
        using var clean = SessionRegistry.TakeForClean(_host, _main);
    }

    [Fact]
    public void WhileCleanRuns_SessionsAndSignAreRefused()
    {
        using var clean = SessionRegistry.TakeForClean(_host, _main);
        Assert.Equal("pen: error: a pen clean is running in this project\n  hint: try again once it's done",
            Refused(() => SessionRegistry.TakeForSession(_runtime, _wt)));
        Assert.Contains("refusing to sign: a pen clean is running", Refused(() => SessionRegistry.TakeForSign(_host, _main)));
        // The refused sign released nothing it didn't take, and took nothing: the worktree lock is free.
        using var w = FileLock.TryTake(SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir), exclusive: true);
        Assert.NotNull(w);
    }

    [Fact]
    public void CleanRefusedWhileASessionRunsInAnyDir_ListingAll()
    {
        using var lm = SessionRegistry.TakeForSession(_runtime, _main);
        using var lw = SessionRegistry.TakeForSession(_runtime, _wt);
        using var sm = OpenSession("aaaa0001", _main);
        using var sw = OpenSession("aaaa0002", _wt);

        var msg = Refused(() => SessionRegistry.TakeForClean(_host, _wt));
        Assert.Contains("refusing to clean while 2 sessions are running in this project:", msg);
        Assert.Contains($"  {Key}-aaaa0001-agent", msg);
        Assert.Contains($"  {Key}-aaaa0002-agent", msg);
    }

    [Fact]
    public void RunningIn_FiltersByProjectDir()
    {
        using var sm = OpenSession("aaaa0001", _main);
        using var sw = OpenSession("aaaa0002", _wt);
        var dead = new SessionDir(Key, Path.Combine(_runtime, "sessions", "aaaa0003"));
        Directory.CreateDirectory(dead.Path);
        File.WriteAllText(dead.EnvFile, $"PROJECT_DIR={_main.Dir}\n");
        File.WriteAllText(dead.ComposeFile, "");

        Assert.Equal(["aaaa0001"], SessionRegistry.FindRunningIn(Key, _runtime, _main.Dir).Select(s => s.Id));
        Assert.Equal(["aaaa0002"], SessionRegistry.FindRunningIn(Key, _runtime, _wt.Dir).Select(s => s.Id));
        Assert.Empty(SessionRegistry.FindRunningIn(Key, _runtime, _t.Sub("elsewhere")));
        Assert.Equal(2, SessionRegistry.FindRunning(Key, _runtime).Count);
    }

    [Fact]
    public void AllowTargets_ThisDirsSessions_OrEveryProjectsWithGlobal()
    {
        using var sm = OpenSession("aaaa0001", _main);
        using var sw1 = OpenSession("aaaa0002", _wt);
        using var sw2 = OpenSession("aaaa0003", _wt);

        const string otherKey = "pen-other-11111111";
        var other = new SessionDir(otherKey, Path.Combine(_host.GetRuntimeDir(otherKey), "sessions", "bbbb0001"));
        Directory.CreateDirectory(other.Path);
        File.WriteAllText(other.EnvFile, $"PROJECT_DIR={_t.Sub("other")}\n");
        File.WriteAllText(other.ComposeFile, "");
        using var so = FileLock.TryTake(other.LockFile, exclusive: true)!;

        Assert.Equal(["aaaa0001"], new EgressTarget.InProject(_main).FindRunningSessions(_host).Select(s => s.Id));
        Assert.Equal(["aaaa0002", "aaaa0003"], new EgressTarget.InProject(_wt).FindRunningSessions(_host).Select(s => s.Id));
        Assert.Equal(["aaaa0001", "aaaa0002", "aaaa0003", "bbbb0001"],
            new EgressTarget.Global(_wt).FindRunningSessions(_host).Select(s => s.Id).Order(StringComparer.Ordinal));
        Assert.Equal(4, new EgressTarget.Global(null).FindRunningSessions(_host).Count);
    }

    /// <summary>
    /// Runs a --docker session in <paramref name="first"/> whose compose run waits, calls
    /// <paramref name="whileRunning"/> with the number of docker calls so far, then lets the first end normally.
    /// </summary>
    private void WhileADockerSessionRuns(Project first, Action<int> whileRunning)
    {
        var running = Path.Combine(_t.Path, "first-running");
        var release = Path.Combine(_t.Path, "release-first");
        // Only the first compose run waits, so a second session that isn't refused fails the test at once.
        using var docker = new FakeDocker(_t, $$"""
            case " $* " in *" compose "*" run "*)
              if mkdir '{{running}}' 2>/dev/null; then
                i=0; while [ ! -e '{{release}}' ] && [ $i -lt 600 ]; do sleep 0.05; i=$((i+1)); done
              fi ;;
            esac
            exit 0

            """);
        var firstExit = -1;
        var thread = new Thread(() =>
            firstExit = DockerRunner(first).Run(new(["true"]) { DockerSource = DockerSource.Flag }));
        thread.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Directory.Exists(running), TimeSpan.FromSeconds(30)), "the first session never ran");
            whileRunning(File.ReadAllLines(Path.Combine(_t.Path, "calls")).Length);
        }
        finally
        {
            File.WriteAllText(release, "");
            thread.Join();
        }
        Assert.Equal(0, firstExit);
        Assert.Empty(SessionRegistry.FindOpen(first.Key, _host.GetRuntimeDir(first.Key)));
    }

    private SessionRunner DockerRunner(Project project) =>
        new(new ProjectContext(_host, project, UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, TimeProvider.System);

    private string[] CallsSince(int count) => [.. File.ReadAllLines(Path.Combine(_t.Path, "calls")).Skip(count)];

    [Fact]
    public void DindLockIsPerDir()
    {
        Assert.NotEqual(SessionRegistry.GetDindLockFile(_runtime, _main.Dir), SessionRegistry.GetDindLockFile(_runtime, _wt.Dir));
        Assert.Equal(_runtime, Path.GetDirectoryName(SessionRegistry.GetDindLockFile(_runtime, _main.Dir)));
        Assert.Equal($"dind-{Project.HashPath(_main.Dir)}.lock", Path.GetFileName(SessionRegistry.GetDindLockFile(_runtime, _main.Dir)));
        Assert.Equal($"dind-{Project.HashPath(_wt.Dir)}.lock", Path.GetFileName(SessionRegistry.GetDindLockFile(_runtime, _wt.Dir)));
    }

    /// <summary>
    /// A second docker session in the same dir is refused, naming what gave it Docker and pointing at pen attach,
    /// before it publishes anything or creates a volume, while the first is running and holds the dir's dind lock; the
    /// first then ends normally.
    /// </summary>
    [Theory]
    [InlineData(false, "--docker")]
    [InlineData(true, "docker = true in .pen/config.toml")]
    public void ASecondDockerSessionInTheSameDirIsRefusedWhileTheFirstHoldsTheDindLock(bool fromConfig, string named)
    {
        var source = fromConfig ? DockerSource.ProjectConfig : DockerSource.Flag;
        var project = Project.Resolve(Git.Repo(_t.Sub("docker-repo")), _host);
        var sessions = Path.Combine(_host.GetRuntimeDir(project.Key), "sessions");

        WhileADockerSessionRuns(project, callsBefore =>
        {
            var error = Assert.Throws<PenException>(() =>
                DockerRunner(project).Run(new(["true"]) { DockerSource = source }));

            Assert.Equal($"""
                pen: error: another Docker session is running in this directory, and only one can run in each at a time (this session gets Docker from {named})
                  hint: run pen attach to open a shell in the running one, or start this session in a linked worktree (pen worktree add)
                """, error.Text());
            Assert.Single(Directory.GetDirectories(sessions));
            Assert.DoesNotContain(CallsSince(callsBefore),
                call => call.StartsWith("volume ", StringComparison.Ordinal) || call.StartsWith("compose ", StringComparison.Ordinal));
        });
    }

    /// <summary>
    /// In a dir that isn't a Git repo, where pen worktree add refuses, the refusal of a second docker session points
    /// only at pen attach.
    /// </summary>
    [Fact]
    public void ASecondDockerSessionInAPlainDirIsRefusedWithoutTheWorktreeHint()
    {
        var project = Project.Resolve(_t.Sub("docker-plain"), _host);
        Assert.False(project.IsRepo);

        WhileADockerSessionRuns(project, _ =>
        {
            var error = Assert.Throws<PenException>(() =>
                DockerRunner(project).Run(new(["true"]) { DockerSource = DockerSource.Flag }));

            Assert.Equal("""
                pen: error: another Docker session is running in this directory, and only one can run in each at a time (this session gets Docker from --docker)
                  hint: run pen attach to open a shell in the running one
                """, error.Text());
        });
    }

    /// <summary>
    /// A docker session whose Pen dies (after this start's recovery saw it running) while a shell is attached to it
    /// keeps its dind, so the dind lock is free but the volume is in use: the start is refused, naming the session,
    /// instead of being told to remove the dind as one left over.
    /// </summary>
    [Fact]
    public void ADindStillUsedByASessionWithAttachedShellsIsRefusedByName()
    {
        var project = Project.Resolve(Git.Repo(_t.Sub("docker-repo")), _host);
        ProjectRuntime.EnsureRuntimeDir(_host, project);
        var runtime = _host.GetRuntimeDir(project.Key);
        var attached = new SessionDir(project.Key, Path.Combine(runtime, "sessions", "aaaa0001"));
        Directory.CreateDirectory(attached.ProtectedDir);
        File.WriteAllText(attached.ProtectedManifest, ProtectedFiles.Serialize(new([], [])));
        File.WriteAllText(attached.EnvFile, $"PROJECT_DIR={project.Dir}\nPEN_PROJECT={project.Key}\n");
        File.WriteAllText(attached.StartedWithGit, project.CommonGitDir + "\n");
        File.WriteAllText(attached.ModulesFile, "");
        File.WriteAllText(attached.DockerMarker, "");
        File.WriteAllText(attached.AttachGateFile, "");
        File.WriteAllText(attached.ComposeFile, "");
        var owner = FileLock.TryTake(attached.LockFile, exclusive: true);
        using var gate = FileLock.TryTakeExisting(attached.AttachGateFile, exclusive: false, out _);
        var dying = Path.Combine(_t.Path, "owner-dying");
        var died = Path.Combine(_t.Path, "owner-died");
        // The first docker call comes after recovery: the owner dies there.
        using var docker = new FakeDocker(_t, $$"""
            if [ ! -e '{{died}}' ]; then
              : > '{{dying}}'
              i=0; while [ ! -e '{{died}}' ] && [ $i -lt 600 ]; do sleep 0.05; i=$((i+1)); done
            fi
            case "$*" in "ps -a --filter volume="*) echo '{{attached.DindContainer}}' ;; esac
            exit 0

            """);
        Exception? error = null;
        var start = new Thread(() =>
            error = Record.Exception(() => DockerRunner(project).Run(new(["true"]) { DockerSource = DockerSource.Flag })));
        start.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(dying), TimeSpan.FromSeconds(30)), "docker was never called");
            owner?.Dispose();
        }
        finally
        {
            File.WriteAllText(died, "");
            start.Join();
        }

        Assert.Equal("""
            pen: error: a session with attached shells still uses this directory's Docker (session aaaa0001)
              hint: exit its attached shells, then try again
            """, Assert.IsType<PenException>(error).Text());
        Assert.Equal(["aaaa0001"], Directory.GetDirectories(Path.Combine(runtime, "sessions")).Select(Path.GetFileName));
        Assert.DoesNotContain(CallsSince(0), call => call.StartsWith("volume ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A --docker session in a linked worktree runs while one in the main checkout holds its own dind lock: the
    /// worktree's session checks and creates the worktree's own volume, &lt;key&gt;_dind-&lt;hash of its dir&gt;.
    /// </summary>
    [Fact]
    public void ADockerSessionInAWorktreeRunsWhileTheMainCheckoutsRuns()
    {
        var repo = Git.Repo(_t.Sub("docker-repo"));
        Git.Run(repo, "worktree", "add", "-q", Path.Combine(_t.Path, "docker-wt"));
        var main = Project.Resolve(repo, _host);
        var worktree = Project.Resolve(Path.Combine(_t.Path, "docker-wt"), _host);
        Assert.Equal(main.Key, worktree.Key);
        var volume = $"{main.Key}_dind-{Project.HashPath(worktree.Dir)}";

        WhileADockerSessionRuns(main, callsBefore =>
        {
            Assert.Equal(0, DockerRunner(worktree).Run(new(["true"]) { DockerSource = DockerSource.Flag }));

            var calls = CallsSince(callsBefore);
            Assert.Contains($"ps -a --filter volume={volume} --format {{{{.Names}}}}", calls);
            Assert.Equal([$"volume create {volume}"], calls.Where(call => call.StartsWith("volume ", StringComparison.Ordinal)));
            using var mainDindLock = FileLock.TryTake(SessionRegistry.GetDindLockFile(_host.GetRuntimeDir(main.Key), main.Dir), exclusive: true);
            Assert.Null(mainDindLock);
        });
    }
}

namespace Pen.Tests;

/// <summary>
/// worktree-admin.lock and pausing a repo's sessions: who waits for whom and what happens at the limit, the paused
/// file and the recovery that reads one left over, and the protected-file check made while paused. Docker is a fake
/// that keeps each container's state in files beside its log.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public class SessionPauseTests
{
    private const string Refusal = "refusing to test";

    /// <summary>A repo with its runtime dir made, and the locks of the sessions it runs.</summary>
    private sealed record Fixture(TempDir T, HostEnv Host, Project Project, string Runtime) : IDisposable
    {
        /// <summary>Gets the running sessions' locks, as their Pens hold them.</summary>
        public List<FileLock> SessionLocks { get; } = [];

        public void Dispose()
        {
            foreach (var held in SessionLocks)
                held.Dispose();
        }

        public string AdminLock => SessionPause.GetAdminLockFile(Runtime);

        public string PausedFile => SessionPause.GetPausedFile(Runtime);

        public string Calls => Path.Combine(T.Path, "calls");

        public string[] ReadCalls() => File.Exists(Calls) ? File.ReadAllLines(Calls) : [];

        public string[] ReadLog() => File.Exists(Log) ? File.ReadAllLines(Log) : [];

        private string Log => Path.Combine(T.Path, "log");

        /// <summary>Marks <paramref name="container"/> running for the fake docker.</summary>
        public void Run(string container) => File.WriteAllText(Path.Combine(T.Path, "running-" + container), "");

        /// <summary>Makes the fake docker's pause of <paramref name="container"/> fail.</summary>
        public void FailPause(string container) =>
            File.WriteAllText(Path.Combine(T.Path, "fail-pause-" + container), "");

        /// <summary>Makes the fake docker's unpause of <paramref name="container"/> fail.</summary>
        public void FailUnpause(string container) =>
            File.WriteAllText(Path.Combine(T.Path, "fail-unpause-" + container), "");

        public bool IsPaused(string container) => File.Exists(Path.Combine(T.Path, "paused-" + container));
    }

    private static Fixture Create(TempDir t)
    {
        var host = t.Host();
        var repo = Git.Repo(t.Sub("repo"));
        var project = Project.Resolve(repo, host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        return new(t, host, project, host.GetRuntimeDir(project.Key));
    }

    /// <summary>
    /// A docker whose containers are running while running-&lt;name&gt; is there and paused while paused-&lt;name&gt;
    /// is; pause and unpause log the paused file as it is then. Anything else succeeds.
    /// </summary>
    private static FakeDocker Pausing(Fixture f) => new(f.T, $$"""
        name=$(printf '%s' "${4-}" | sed 's/^name=^\/?//; s/\$$//')
        listed() { if [ -f '{{f.PausedFile}}' ]; then tr '\n' ' ' < '{{f.PausedFile}}'; else printf none; fi; }
        case "$1" in
          ps)
            case "${6-}" in
              status=running) if [ -f "running-$name" ] && [ ! -f "paused-$name" ]; then echo "$name"; fi ;;
              status=paused) if [ -f "paused-$name" ]; then echo "$name"; fi ;;
            esac ;;
          pause)
            printf 'pause %s, listed: %s\n' "$2" "$(listed)" >> log
            if [ -f "fail-pause-$2" ]; then echo 'cannot pause' >&2; exit 1; fi
            : > "paused-$2" ;;
          unpause)
            if [ -f "fail-unpause-$2" ]; then echo 'cannot unpause' >&2; exit 1; fi
            printf 'unpause %s, listed: %s\n' "$2" "$(listed)" >> log
            if [ ! -f "paused-$2" ]; then echo 'not paused' >&2; exit 1; fi
            mv "paused-$2" "unpaused-$2" ;;
        esac
        exit 0

        """);

    /// <summary>
    /// An open session in the project, a docker session and running unless told otherwise (its lock is held), with an
    /// empty record of protected files unless told otherwise.
    /// </summary>
    private static SessionDir Open(Fixture f, string id, bool docker = true, bool record = true, bool running = true)
    {
        var session = new SessionDir(f.Project.Key, Path.Combine(f.Runtime, "sessions", id));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={f.Project.Dir}\n");
        File.WriteAllText(session.StartedWithGit, f.Project.CommonGitDir + "\n");
        File.WriteAllText(session.ModulesFile, "");
        session.WriteTrustedRoots([]);
        if (docker)
            File.WriteAllText(session.DockerMarker, "");
        if (record)
        {
            Directory.CreateDirectory(session.ProtectedDir);
            File.WriteAllText(session.ProtectedManifest, ProtectedFiles.Serialize(new([], [])));
        }
        File.WriteAllText(session.ComposeFile, "stack");
        if (running)
            f.SessionLocks.Add(FileLock.TryTake(session.LockFile, exclusive: true)!);
        return session;
    }

    /// <summary>Opens a session whose saved copy of the repo's .git/config is the one on disk now.</summary>
    private static (SessionDir Session, string Config) OpenSavingConfig(Fixture f, string id)
    {
        var session = Open(f, id, record: false);
        var config = Path.Combine(f.Project.CommonGitDir!, "config");
        ProtectedFiles.Save(session, [new(config, ReadOnly: true, Verify: true)], f.Project.Dir, [], []);
        return (session, config);
    }

    private static void AssertFree(string path)
    {
        using var free = FileLock.TryTake(path, exclusive: true);
        Assert.NotNull(free);
    }

    /// <summary>
    /// A session without Docker-in-Docker, which pen worktree add and remove don't pause, starts while the lock is held
    /// exclusive, without waiting for it.
    /// </summary>
    [Fact]
    public async Task ASessionWithoutDocker_StartsWhileAnExclusiveHolderHasTheLock()
    {
        using var t = new TempDir();
        using var f = Create(t);
        using var docker = new FakeDocker(t, "exit 0\n");
        var run = new SessionRunner(new ProjectContext(f.Host, f.Project, UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, TimeProvider.System);
        var held = FileLock.TryTake(f.AdminLock, exclusive: true)!;
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        int exit;
        try
        {
            var start = Task.Run(() => run.Run(new(["true"])), TestContext.Current.CancellationToken);
            exit = await start.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        finally
        {
            held.Dispose();
            Console.SetError(stderr);
        }

        Assert.Equal(0, exit);
        Assert.DoesNotContain("waiting for pen worktree", captured.ToString());
        Assert.Contains(f.ReadCalls(), call => call.StartsWith("compose ", StringComparison.Ordinal));
        AssertFree(f.AdminLock);
    }

    /// <summary>
    /// The repo check runs holding the lock: a repo it refuses, with the lock held exclusive, is refused only once the
    /// holder lets go, not while the start waits for the lock.
    /// </summary>
    [Fact]
    public async Task ASessionStartsRepoCheckWaitsForAnExclusiveHolder()
    {
        using var t = new TempDir();
        using var f = Create(t);
        Git.Run(t.Sub("repo", "sub"), "init", "-q", "--bare");
        using var docker = new FakeDocker(t, "exit 0\n");
        var run = new SessionRunner(new ProjectContext(f.Host, f.Project, UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, TimeProvider.System);
        var held = FileLock.TryTake(f.AdminLock, exclusive: true)!;
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            var start = Task.Run(() => run.Run(new(["true"]) { DockerSource = DockerSource.Flag }), TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            // Still waiting: the check that refuses the nested repo hasn't run.
            Assert.False(start.IsCompleted);
            Assert.Contains("waiting for pen worktree add or remove to finish in this repo", captured.ToString());
            held.Dispose();
            await Assert.ThrowsAsync<PenException>(() => start.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            held.Dispose();
            Console.SetError(stderr);
        }

        Assert.Empty(f.ReadCalls());
        AssertFree(f.AdminLock);
    }

    /// <summary>
    /// A start refused at the limit while writing its files leaves nothing in its session dir, the lock file included.
    /// </summary>
    [Fact]
    public void ASessionStartRefusedAtTheLimitWhileWritingItsFiles_LeavesNothing()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var files = new SessionFiles(f.Host, f.Project, new SteppingClock(TimeSpan.FromMinutes(4)));
        var session = files.CreateDir();
        using var sessionLock = SessionFiles.TakeLock(session);
        using var held = FileLock.TryTake(f.AdminLock, exclusive: true)!;

        PenException? error = null;
        CapturingStderr(() => error = Assert.Throws<PenException>(() => files.Write(session, new(["true"]) { DockerSource = DockerSource.Flag }, null!, [])));

        Assert.Equal("pen: error: not starting: a pen worktree add or remove is still running in this repo\n" +
            "  hint: try again once it's done", error!.Text());
        Assert.Empty(Directory.GetFileSystemEntries(session.Path));
    }

    [Fact]
    public void ASessionStartStillWaitingAtTheLimit_Refuses()
    {
        using var t = new TempDir();
        using var f = Create(t);
        using var docker = new FakeDocker(t, "exit 0\n");
        var clock = new SteppingClock(TimeSpan.FromMinutes(4));
        var run = new SessionRunner(new ProjectContext(f.Host, f.Project, UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, clock);
        using var held = FileLock.TryTake(f.AdminLock, exclusive: true)!;

        PenException? error = null;
        CapturingStderr(() => error = Assert.Throws<PenException>(() => run.Run(new(["true"]) { DockerSource = DockerSource.Flag })));

        Assert.Equal("pen: error: not starting: a pen worktree add or remove is still running in this repo\n" +
            "  hint: try again once it's done", error!.Text());
        Assert.Empty(f.ReadCalls());
        var sessions = Path.Combine(f.Runtime, "sessions");
        Assert.True(!Directory.Exists(sessions) || Directory.GetDirectories(sessions).Length == 0);
    }

    /// <summary>
    /// The planning takes the lock again after the approval prompt, which doesn't hold it: an exclusive holder that
    /// takes it while the user reads makes the start wait there, and refuse at the limit, before any image is built.
    /// </summary>
    [Fact]
    public void ASessionStartWaitsAgainToPlan_AfterTheApprovalPrompt()
    {
        using var t = new TempDir();
        using var f = Create(t);
        Directory.CreateDirectory(f.Project.PenDir);
        File.WriteAllText(f.Project.ProjectConfigPath, "allow = [\"example.org\"]\n");
        var config = ConfigLoader.LoadProject(f.Project.PenDir, ".pen", RecipeCatalog.Embedded);
        using var docker = new FakeDocker(t, "exit 0\n");
        FileLock? held = null;
        var answers = new Answers(new TakingThenAnswering(() => held = FileLock.TryTake(f.AdminLock, exclusive: true)),
            IsTerminal: true);
        var run = new SessionRunner(new ProjectContext(f.Host, f.Project, UserConfiguration.Empty, config), answers,
            RecipeCatalog.Embedded, new SteppingClock(TimeSpan.FromMinutes(4)));

        PenException? error = null;
        try
        {
            CapturingStderr(() => error = Assert.Throws<PenException>(() => run.Run(new(["true"]) { DockerSource = DockerSource.Flag })));
        }
        finally
        {
            held?.Dispose();
        }

        Assert.NotNull(held);
        Assert.Equal("pen: error: not starting: a pen worktree add or remove is still running in this repo\n" +
            "  hint: try again once it's done", error!.Text());
        Assert.Empty(f.ReadCalls());
    }

    /// <summary>
    /// A session without Docker-in-Docker writes its files without the lock, which another process could take
    /// exclusive both while the start time is recorded and at compose run. (A docker session holds it shared while it
    /// writes them: see <see cref="ASessionStartRefusedAtTheLimitWhileWritingItsFiles_LeavesNothing"/>.)
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_WritesItsFilesWithoutTheLock()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var probes = Path.Combine(t.Path, "probes");
        using var docker = new FakeDocker(t, $$"""
            case " $* " in *" run "*)
              python3 -c '
            import fcntl, sys
            with open(sys.argv[1], "a") as f:
                try:
                    fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    print("run ex free")
                except OSError:
                    print("run ex held")
            ' '{{f.AdminLock}}' >> '{{probes}}' ;;
            esac
            exit 0

            """);
        var seen = new List<string>();
        var clock = new AtFilesWritten(Path.Combine(f.Runtime, "sessions"), () =>
        {
            using (var exclusive = FileLock.TryTake(f.AdminLock, exclusive: true))
                seen.Add(exclusive is null ? "write ex held" : "write ex free");
            using (var shared = FileLock.TryTake(f.AdminLock, exclusive: false))
                seen.Add(shared is null ? "write sh held" : "write sh free");
        });
        var run = new SessionRunner(new ProjectContext(f.Host, f.Project, UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, clock);

        Assert.Equal(0, run.Run(new(["true"])));

        Assert.Equal(["write ex free", "write sh free"], seen);
        Assert.Equal(["run ex free"], File.ReadAllLines(probes));
    }

    /// <summary>
    /// A teardown whose check is still waiting at the limit doesn't check Git and leaves the session open, its stack
    /// stopped; the next pen command ends it, checking Git then.
    /// </summary>
    [Fact]
    public void ATeardownStillWaitingAtTheLimit_LeavesTheSessionOpen_AndTheNextCommandEndsIt()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var session = Open(f, "12345678", running: false);
        var commondir = Path.Combine(f.Project.CommonGitDir!, "commondir");
        File.WriteAllText(commondir, "planted\n");
        using var docker = new FakeDocker(t, """
            case "$1" in rm|compose) exit 0 ;; *) exit 99 ;; esac

            """);
        var held = FileLock.TryTake(f.AdminLock, exclusive: true)!;
        var result = default(SessionEndResult);

        var output = CapturingStderr(() => result = SessionTeardown.End(session, new SteppingClock(TimeSpan.FromMinutes(4))));
        held.Dispose();

        Assert.False(result.CheckFinished);
        Assert.Null(result.ReminderDir);
        Assert.Contains("git wasn't checked", output);
        Assert.Contains($"session {session.Id} is retained, and the next pen command here checks Git", output);
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(session.EndCheckPendingMarker));
        Assert.True(File.Exists(commondir));
        Assert.Contains(f.ReadCalls(), call => call.StartsWith("compose ", StringComparison.Ordinal) && call.Contains(" down "));

        var recovery = new RecoveryResult(false);
        output = CapturingStderr(() => recovery = SessionRecovery.FinishAbandoned(f.Project.Key, f.Runtime, TimeProvider.System));

        Assert.True(recovery.EveryCheckFinished);
        Assert.False(recovery.AnyEndCheckPending);
        Assert.Contains($"checking Git again for session {session.Id}", output);
        Assert.False(session.IsOpen());
        Assert.False(File.Exists(commondir));
        Assert.True(File.Exists(commondir + ".pen-quarantine"));
    }

    [Fact]
    public void PenSignStillWaitingAtTheLimit_RefusesBeforeAnyGit()
    {
        using var t = new TempDir();
        using var f = Create(t);
        using var held = FileLock.TryTake(f.AdminLock, exclusive: true)!;
        var gitCalls = Path.Combine(t.Path, "git-calls");
        using var docker = new FakeDocker(t, "exit 99\n");
        var git = Path.Combine(t.Path, "bin", "git");
        File.WriteAllText(git, $"#!/bin/sh\nprintf '%s\\n' \"$*\" >> '{gitCalls}'\nexit 1\n");
        File.SetUnixFileMode(git, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        PenException? error = null;
        var output = CapturingStderr(() => error = Assert.Throws<PenException>(() =>
            new SignCommand(f.Host, f.Project, new SteppingClock(TimeSpan.FromMinutes(4))).Run(null)));

        Assert.Equal("pen: error: refusing to sign: a pen worktree add or remove is still running in this repo\n" +
            "  hint: try again once it's done", error!.Text());
        Assert.Contains("waiting for pen worktree add or remove to finish in this repo", output);
        Assert.False(File.Exists(gitCalls));
    }

    /// <summary>
    /// Every open docker session's agent, and its running dind, is paused with the paused file already listing them
    /// all, and unpaused, last first, before the file is deleted and the lock released. A session without
    /// Docker-in-Docker isn't paused, or listed.
    /// </summary>
    [Fact]
    public void ThePausedFileIsWrittenBeforePausing_AndRemovedAfterUnpausing()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var plain = Open(f, "aaaa0001", docker: false);
        var docker = Open(f, "aaaa0002");
        var dindStopped = Open(f, "aaaa0003");
        foreach (var container in new[] { plain.Container, docker.Container, docker.DindContainer, dindStopped.Container })
            f.Run(container);
        using var fake = Pausing(f);
        var all = $"{docker.Container} {docker.DindContainer} {dindStopped.Container} ";

        var paused = PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal);
        try
        {
            Assert.Equal([docker.Path, dindStopped.Path], paused.Sessions.Select(session => session.Path));
            Assert.False(f.IsPaused(plain.Container));
            Assert.True(f.IsPaused(docker.DindContainer));
            Assert.False(f.IsPaused(dindStopped.DindContainer));
            Assert.Null(FileLock.TryTake(f.AdminLock, exclusive: false));
            Assert.Equal(
            [
                $"pause {docker.Container}, listed: {all}",
                $"pause {docker.DindContainer}, listed: {all}",
                $"pause {dindStopped.Container}, listed: {all}",
            ], f.ReadLog());
        }
        finally
        {
            paused.Dispose();
        }

        Assert.Equal(
        [
            $"unpause {dindStopped.Container}, listed: {all}",
            $"unpause {docker.DindContainer}, listed: {all}",
            $"unpause {docker.Container}, listed: {all}",
        ], f.ReadLog()[3..]);
        Assert.False(File.Exists(f.PausedFile));
        Assert.False(f.IsPaused(docker.Container) || f.IsPaused(docker.DindContainer));
        AssertFree(f.AdminLock);
    }

    /// <summary>
    /// With only sessions without Docker-in-Docker open, nothing is paused, whatever state their containers are in, and
    /// no paused file is written; the lock is still held exclusive until disposed.
    /// </summary>
    [Fact]
    public void SessionsWithoutDocker_AreNeitherPausedNorChecked()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var running = Open(f, "aaaa0001", docker: false, record: false);
        Open(f, "aaaa0002", docker: false, record: false);
        f.Run(running.Container);
        using var fake = Pausing(f);

        var paused = PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal);
        try
        {
            Assert.Empty(paused.Sessions);
            Assert.Empty(f.ReadLog());
            Assert.False(File.Exists(f.PausedFile));
            Assert.Null(FileLock.TryTake(f.AdminLock, exclusive: false));
        }
        finally
        {
            paused.Dispose();
        }
        AssertFree(f.AdminLock);
    }

    /// <summary>A container that won't unpause keeps the paused file, with a warning; the lock is still released.</summary>
    [Fact]
    public void AnUnpauseThatFailsInDispose_KeepsThePausedFile_AndWarns()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var session = Open(f, "aaaa0001");
        f.Run(session.Container);
        using var fake = Pausing(f);
        var paused = PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal);
        f.FailUnpause(session.Container);

        var output = CapturingStderr(paused.Dispose);

        Assert.True(File.Exists(f.PausedFile));
        Assert.Equal(session.Container + "\n", File.ReadAllText(f.PausedFile));
        Assert.True(f.IsPaused(session.Container));
        Assert.Contains($"couldn't unpause {session.Container}", output);
        Assert.Contains("the next pen command here tries again", output);
        AssertFree(f.AdminLock);
    }

    /// <summary>Signals are held from before the first pause until the last unpause, and not otherwise.</summary>
    [Fact]
    public void SignalsAreHeldWhileTheRepoIsPaused_AndReleasedAfterDispose()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var session = Open(f, "aaaa0001");
        f.Run(session.Container);
        using var fake = Pausing(f);

        var paused = PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal);
        Assert.True(paused.HoldsSignals);
        paused.Dispose();
        Assert.False(paused.HoldsSignals);
    }

    [Fact]
    public void WithNoOpenSessions_NothingIsPaused_ButTheLockIsHeld()
    {
        using var t = new TempDir();
        using var f = Create(t);
        using var fake = Pausing(f);

        using (var paused = PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal))
        {
            Assert.Empty(paused.Sessions);
            Assert.Null(FileLock.TryTake(f.AdminLock, exclusive: false));
            Assert.False(File.Exists(f.PausedFile));
        }

        Assert.Empty(f.ReadCalls());
        AssertFree(f.AdminLock);
    }

    /// <summary>
    /// An open session whose agent isn't running is starting or ending: nothing is paused and no paused file is
    /// written.
    /// </summary>
    [Fact]
    public void ASessionWhoseAgentIsntRunning_Refuses_BeforeAnythingIsPaused()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var running = Open(f, "aaaa0001");
        f.Run(running.Container);
        Open(f, "aaaa0002");
        using var fake = Pausing(f);

        var error = Assert.Throws<PenException>(() => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));

        Assert.Equal($"pen: error: {Refusal}: a session is starting or ending in this repo\n  hint: try again",
            error.Text());
        Assert.Empty(f.ReadLog());
        Assert.False(File.Exists(f.PausedFile));
        AssertFree(f.AdminLock);
    }

    /// <summary>A session whose own pen holds its agent paused while its proxy isn't ready refuses, as that pen
    /// unpauses it once its proxy is ready again, and nothing is paused.</summary>
    [Fact]
    public void ASessionItsPenPausedWhileItsProxyIsntReady_Refuses_BeforeAnythingIsPaused()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var running = Open(f, "aaaa0001");
        f.Run(running.Container);
        var held = Open(f, "aaaa0002");
        File.WriteAllText(held.ProxyPausedMarker, "");
        using var fake = Pausing(f);

        var error = Assert.Throws<PenException>(
            () => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));

        Assert.Equal($"pen: error: {Refusal}: a session in this repo is paused until its proxy is ready again\n" +
            "  hint: try again in a moment", error.Text());
        Assert.Empty(f.ReadLog());
        AssertFree(f.AdminLock);
    }

    /// <summary>One its pen pauses between the listing and the pause is left paused for that pen, and the rest are
    /// unpaused.</summary>
    [Fact]
    public void ASessionItsPenPausesMeanwhile_Refuses_LeavingItsPauseAlone()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var first = Open(f, "aaaa0001");
        var second = Open(f, "aaaa0002");
        f.Run(first.Container);
        f.Run(second.Container);
        File.WriteAllText(second.ProxyPausedMarker, "");
        // Its pen's pause comes just before this one's.
        f.FailPause(second.Container);
        using var fake = new FakeDocker(f.T, $$"""
            name=$(printf '%s' "${4-}" | sed 's/^name=^\/?//; s/\$$//')
            case "$1" in
              ps)
                case "${6-}" in
                  status=running) if [ -f "running-$name" ] && [ ! -f "paused-$name" ]; then echo "$name"; fi ;;
                  status=paused) if [ -f "paused-$name" ]; then echo "$name"; fi ;;
                esac ;;
              pause)
                printf 'pause %s\n' "$2" >> log
                if [ -f "fail-pause-$2" ]; then : > "paused-$2"; echo 'already paused' >&2; exit 1; fi
                : > "paused-$2" ;;
              unpause)
                printf 'unpause %s\n' "$2" >> log
                rm -f "paused-$2" ;;
            esac
            exit 0

            """);

        var error = Assert.Throws<PenException>(
            () => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));

        Assert.Equal($"pen: error: {Refusal}: a session in this repo is paused until its proxy is ready again\n" +
            "  hint: try again in a moment", error.Text());
        Assert.Equal(["pause " + first.Container, "pause " + second.Container, "unpause " + first.Container],
            f.ReadLog());
        Assert.True(f.IsPaused(second.Container));
        AssertFree(f.AdminLock);
    }

    [Fact]
    public void APauseAKilledPenLeft_IsWordedAsNothingWillUnpauseIt()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var session = Open(f, "aaaa0001", running: false);
        File.WriteAllText(session.ProxyPausedMarker, "");

        var error = ProxyLiveness.RefusePaused(session, "it is paused", TimeProvider.System);

        Assert.NotNull(error);
        Assert.Equal("it is paused, and the pen that ran it has exited, so nothing will unpause it", error.Message);
        Assert.Equal($"docker rm -f {session.Container} ends the session; docker unpause {session.Container} lets " +
            "it carry on without pen's checks", error.Hint);
        File.Delete(session.ProxyPausedMarker);
        Assert.Null(ProxyLiveness.RefusePaused(session, "it is paused", TimeProvider.System));
    }

    /// <summary>Another pen's probe of a killed pen's session.lock, which holds it exclusive for a moment, doesn't
    /// make the pause it left read as one its pen still holds.</summary>
    [Fact]
    public void APauseAKilledPenLeft_IsWordedSo_ThoughAnotherPenProbesItsLockMeanwhile()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var session = Open(f, "aaaa0001", running: false);
        File.WriteAllText(session.ProxyPausedMarker, "");
        var probe = FileLock.TryTake(session.LockFile, exclusive: true);
        Assert.NotNull(probe);
        var release = new Thread(() =>
        {
            Thread.Sleep(50);
            probe.Dispose();
        });
        release.Start();

        var error = ProxyLiveness.RefusePaused(session, "it is paused", TimeProvider.System);

        release.Join();
        Assert.Equal("it is paused, and the pen that ran it has exited, so nothing will unpause it", error?.Message);
    }

    /// <summary>A paused file that survives (here, one that can't be read) refuses, naming how to clear it.</summary>
    [Fact]
    public void AnUndeletablePausedFile_Refuses_WithAHintThatCoversDeletingIt()
    {
        using var t = new TempDir();
        using var f = Create(t);
        Directory.CreateDirectory(f.PausedFile);

        var error = Assert.Throws<PenException>(() => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));

        Assert.Contains("couldn't all be unpaused", error.Message);
        Assert.Equal("unpause what it lists with docker unpause and delete it, then try again", error.Hint);
        AssertFree(f.AdminLock);
    }

    /// <summary>A pause that fails unpauses what was paused, removes the file and refuses.</summary>
    [Fact]
    public void APauseFailure_UnpausesTheRest_AndRefuses()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var first = Open(f, "aaaa0001", docker: true);
        var second = Open(f, "aaaa0002");
        foreach (var container in new[] { first.Container, first.DindContainer, second.Container })
            f.Run(container);
        f.FailPause(first.DindContainer);
        using var fake = Pausing(f);

        var error = Assert.Throws<PenException>(() => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));

        Assert.StartsWith($"pen: error: {Refusal}: can't pause this repo's running sessions (rootless Docker needs " +
            "cgroup v2): exit them, or use git worktree between sessions\n  ", error.Text());
        var log = f.ReadLog();
        Assert.Equal(["pause " + first.Container, "pause " + first.DindContainer, "unpause " + first.DindContainer,
            "unpause " + first.Container], log.Select(line => line[..line.IndexOf(',')]));
        Assert.False(f.IsPaused(first.Container));
        Assert.False(File.Exists(f.PausedFile));
        AssertFree(f.AdminLock);
    }

    /// <summary>
    /// A changed protected file makes the check refuse, and the sessions are unpaused; unchanged, the pause stands.
    /// On a case-insensitive filesystem the change is made through .git/CONFIG.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangedProtectedFile_MakesTheCheckRefuse(bool changed)
    {
        using var t = new TempDir();
        using var f = Create(t);
        var (session, config) = OpenSavingConfig(f, "aaaa0001");
        f.Run(session.Container);
        var upper = Path.Combine(Path.GetDirectoryName(config)!, "CONFIG");
        var foldsCase = File.Exists(upper);
        if (changed)
            File.AppendAllText(foldsCase ? upper : config, "[core]\n\tfsmonitor = /tmp/planted\n");
        using var fake = Pausing(f);

        if (!changed)
        {
            using var paused = PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal);
            Assert.True(f.IsPaused(session.Container));
            return;
        }
        var error = Assert.Throws<PenException>(() => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));

        Assert.StartsWith($"{Refusal}: these protected files differ from what the repo's sessions saved", error.Message);
        Assert.Contains("  .git/config\n", error.Text());
        Assert.Equal(["pause " + session.Container, "unpause " + session.Container],
            f.ReadLog().Select(line => line[..line.IndexOf(',')]));
        Assert.False(f.IsPaused(session.Container));
        Assert.False(File.Exists(f.PausedFile));
        AssertFree(f.AdminLock);
    }

    [Fact]
    public void AProtectedFileWhoseModeChanged_MakesTheCheckRefuse()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var (session, config) = OpenSavingConfig(f, "aaaa0001");
        f.Run(session.Container);
        File.SetUnixFileMode(config, File.GetUnixFileMode(config) | UnixFileMode.UserExecute);
        using var fake = Pausing(f);

        var error = Assert.Throws<PenException>(() => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));

        Assert.Contains("  .git/config\n", error.Text());
    }

    /// <summary>
    /// A session saved a worktree entry's files, and the worktree was removed: with the entry's directory gone they
    /// aren't changes, so the repo can still be paused.
    /// </summary>
    [Fact]
    public void AWorktreeEntrysSavedFiles_ArentChanges_OnceTheEntryIsGone()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var (session, entry, _) = OpenSavingEntry(f);
        f.Run(session.Container);
        Directory.Delete(entry, recursive: true);
        using var fake = Pausing(f);

        using var paused = PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal);

        Assert.True(f.IsPaused(session.Container));
    }

    /// <summary>A file gone from a worktree entry that's still there is a change.</summary>
    [Fact]
    public void AFileGoneFromAWorktreeEntryThatsStillThere_IsAChange()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var (session, entry, _) = OpenSavingEntry(f);
        f.Run(session.Container);
        File.Delete(Path.Combine(entry, "commondir"));
        using var fake = Pausing(f);

        var error = Assert.Throws<PenException>(() => Pause(f));

        Assert.StartsWith(
            $"{Refusal}: these protected files differ from what the repo's sessions saved", error.Message);
        Assert.Contains("  .git/worktrees/wt/commondir\n", error.Text());
        Assert.DoesNotContain("config.worktree", error.Text());
    }

    /// <summary>A removed worktree's entry doesn't hide a change to another saved file, such as .git/config.</summary>
    [Fact]
    public void AGoneWorktreeEntry_DoesntHideAChangedConfig()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var (session, entry, config) = OpenSavingEntry(f);
        f.Run(session.Container);
        Directory.Delete(entry, recursive: true);
        File.AppendAllText(config, "[core]\n\tfsmonitor = /tmp/planted\n");
        using var fake = Pausing(f);

        var error = Assert.Throws<PenException>(() => Pause(f));

        Assert.Contains("  .git/config\n", error.Text());
        Assert.DoesNotContain(".git/worktrees/", error.Text());
    }

    /// <summary>
    /// An entry's directory replaced by a regular file or by a symlink (here to an empty directory) isn't a removed
    /// entry: the files saved in it are changes.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWorktreeEntryReplacedByAFileOrLink_IsntRemoved(bool link)
    {
        using var t = new TempDir();
        using var f = Create(t);
        var (session, entry, _) = OpenSavingEntry(f);
        f.Run(session.Container);
        Directory.Delete(entry, recursive: true);
        if (link)
            File.CreateSymbolicLink(entry, Directory.CreateDirectory(Path.Combine(t.Path, "elsewhere")).FullName);
        else
            File.WriteAllText(entry, "");
        using var fake = Pausing(f);

        var error = Assert.Throws<PenException>(() => Pause(f));

        Assert.StartsWith(
            $"{Refusal}: these protected files differ from what the repo's sessions saved", error.Message);
        Assert.Contains("  .git/worktrees/wt/commondir\n", error.Text());
        Assert.False(f.IsPaused(session.Container));
    }

    /// <summary>
    /// Opens a session that saved the commondir and config.worktree of a worktree entry named wt, and the repo's
    /// .git/config.
    /// </summary>
    private static (SessionDir Session, string Entry, string Config) OpenSavingEntry(Fixture f)
    {
        var entry = Path.Combine(f.Project.CommonGitDir!, "worktrees", "wt");
        Directory.CreateDirectory(entry);
        var commondir = Path.Combine(entry, "commondir");
        var configWorktree = Path.Combine(entry, "config.worktree");
        File.WriteAllText(commondir, "../..\n");
        File.WriteAllText(configWorktree, "[core]\n");
        var config = Path.Combine(f.Project.CommonGitDir!, "config");
        var session = Open(f, "aaaa0001", record: false);
        ProtectedFiles.Save(session, [new(commondir, ReadOnly: true, Verify: true),
            new(configWorktree, ReadOnly: true, Verify: true), new(config, ReadOnly: true, Verify: true)],
            f.Project.Dir, [], []);
        return (session, entry, config);
    }

    private static readonly Dictionary<string, string> NoUserConfig = new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
    };

    /// <summary>
    /// pen worktree add refuses while a docker session of another project serves the repo before it pauses anything:
    /// the repo's own docker session isn't paused, and no paused file is written.
    /// </summary>
    [Fact]
    public void WorktreeAdd_RefusesForAnotherProjectsServingSession_BeforePausingAnything()
    {
        using var t = new TempDir();
        using var f = Create(t);
        using var docker = Pausing(f);
        var own = Open(f, "aaaa0001");
        f.Run(own.Container);
        const string otherKey = "pen-ws-11111111";
        var serving = new SessionDir(otherKey, Path.Combine(f.Host.GetRuntimeDir(otherKey), "sessions", "bbbb0001"));
        Directory.CreateDirectory(serving.Path);
        File.WriteAllText(serving.EnvFile, $"PROJECT_DIR={t.Path}\nPEN_PROJECT={otherKey}\n");
        File.WriteAllText(serving.DockerMarker, "");
        File.WriteAllText(serving.ComposeFile, "");
        f.SessionLocks.Add(FileLock.TryTake(serving.LockFile, exclusive: true)!);
        var command = new WorktreeAddCommand(f.Host, f.Project, f.Project.Dir, TimeProvider.System)
        {
            GitEnv = NoUserConfig,
        };

        PenException? error = null;
        CapturingStderr(() => error = Assert.Throws<PenException>(() =>
            command.Run(new(Path.Combine(t.Path, "repo-wt"), null, false, null))));

        Assert.StartsWith("pen: error: refusing to add the worktree while a session hasn't ended in another project " +
            "that serves this repo:", error!.Text());
        Assert.DoesNotContain(f.ReadLog(), line => line.StartsWith("pause ", StringComparison.Ordinal));
        Assert.False(f.IsPaused(own.Container));
        Assert.False(File.Exists(f.PausedFile));
        Assert.False(Directory.Exists(Path.Combine(t.Path, "repo-wt")));
        AssertFree(f.AdminLock);
    }

    /// <summary>
    /// A docker session that serves a nested clone waits, once it holds its own repo's lock, for the clone's lock held
    /// exclusive, as pen worktree add there holds it, saying so, and goes on only once it's released: what the holder
    /// did meanwhile (a worktree added and checked out) is done by the time the session runs. (The holder is this
    /// process's own take of the file, since a Pen's admin lock refuses to wait on itself.)
    /// </summary>
    [Fact]
    public void ADockerSessionStart_WaitsForAServedClonesLockHeldExclusive_ToBeReleased()
    {
        using var t = new TempDir();
        using var repos = TempDir.OutsideContainerDirs();
        var host = t.Host();
        Directory.CreateDirectory(host.Home);
        var cloneDir = Git.Repo(repos.Sub("clones", "c1"));
        File.WriteAllText(Path.Combine(cloneDir, "f"), "committed\n");
        Git.Run(cloneDir, "add", "f");
        Git.Run(cloneDir, "commit", "-qm", "f");
        var folder = Project.Resolve(repos.Sub("clones"), host);
        var clone = Project.Resolve(cloneDir, host);
        ProjectRuntime.EnsureRuntimeDir(host, clone);
        var added = Path.Combine(repos.Path, "c1-feat");
        var probe = Path.Combine(t.Path, "probe");
        using var docker = new FakeDocker(t, $$"""
            case " $* " in *" compose "*" run "*)
              if [ -f '{{added}}/f' ]; then echo added; else echo missing; fi >> '{{probe}}' ;;
            esac
            exit 0

            """);
        var waiting = $"waiting for pen worktree add or remove to finish in the repo of {cloneDir}, which this session " +
            "would serve";
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        // Console's writer is synchronized on itself, so a read holding it sees no write half done.
        var synchronized = Console.Error;
        bool Printed(string text)
        {
            lock (synchronized)
                return captured.ToString().Contains(text, StringComparison.Ordinal);
        }
        var held = FileLock.TryTake(SessionPause.GetAdminLockFile(host.GetRuntimeDir(clone.Key)), exclusive: true)!;
        var sessionExit = -1;
        Exception? sessionError = null;
        var session = new Thread(() => sessionError = Record.Exception(() => sessionExit =
            new SessionRunner(new ProjectContext(host, folder, UserConfiguration.Empty, ProjectConfiguration.Empty),
                    new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, TimeProvider.System)
                .Run(new(["true"]) { DockerSource = DockerSource.Flag })));
        try
        {
            session.Start();
            Assert.True(SpinWait.SpinUntil(() => Printed(waiting) || !session.IsAlive, TimeSpan.FromSeconds(60)),
                "the session never waited");
            Assert.True(session.IsAlive, "the session didn't wait");
            Git.Run(cloneDir, "worktree", "add", "-q", "-b", "feat", added);
            held.Dispose();
            Assert.True(session.Join(TimeSpan.FromSeconds(60)), "the session never ended");
        }
        finally
        {
            held.Dispose();
            Console.SetError(stderr);
            session.Join();
        }

        Assert.Null(sessionError);
        Assert.Equal(0, sessionExit);
        Assert.Equal(["added"], File.ReadAllLines(probe));
    }

    private static PausedRepo Pause(Fixture f) =>
        PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal);

    /// <summary>Saves <paramref name="path"/> in <paramref name="session"/>'s record as <paramref name="content"/>.</summary>
    private static void Save(SessionDir session, string path, string content, DateTime started)
    {
        session.WriteStarted(started);
        Directory.CreateDirectory(session.ProtectedDir);
        var copy = Path.Combine(session.ProtectedDir, "0");
        File.WriteAllText(copy, content);
        File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(session.ProtectedManifest,
            ProtectedFiles.Serialize(new([new(path, "0", File.GetUnixFileMode(path), false)], [])));
    }

    /// <summary>Two sessions saved a file with different contents: the oldest session's copy is the reference.</summary>
    [Theory]
    [InlineData("one", false)]
    [InlineData("two", true)]
    public void TheOldestSavedCopyIsWhatAFileIsComparedWith(string onDisk, bool changed)
    {
        using var t = new TempDir();
        using var f = Create(t);
        var file = Path.Combine(f.Project.Dir, "saved.txt");
        File.WriteAllText(file, onDisk);
        var real = Native.RealPath(file)!;
        var older = Open(f, "aaaa0001", record: false, running: false);
        var newer = Open(f, "aaaa0002", record: false, running: false);
        Save(older, real, "one", new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        Save(newer, real, "two", new(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc));

        var result = ProtectedFiles.FindChangedSinceSaved([newer, older], f.Project.CommonGitDir);

        Assert.Equal(changed ? [real] : [], result);
    }

    /// <summary>A file saved under two names is checked at each one: a name that no longer reads as the file shows.</summary>
    [Fact]
    public void AFileSavedUnderTwoNames_IsCheckedAtEachOfThem()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var file = Path.Combine(f.Project.Dir, "saved.txt");
        File.WriteAllText(file, "one");
        var real = Native.RealPath(file)!;
        var other = Path.Combine(f.Project.Dir, "other.txt");
        File.CreateSymbolicLink(other, real);
        var older = Open(f, "aaaa0001", record: false, running: false);
        var newer = Open(f, "aaaa0002", record: false, running: false);
        Save(older, real, "one", new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        // Saved under a name that resolves to the same file but is a symlink now.
        newer.WriteStarted(new(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc));
        Directory.CreateDirectory(newer.ProtectedDir);
        File.WriteAllText(Path.Combine(newer.ProtectedDir, "0"), "one");
        File.WriteAllText(newer.ProtectedManifest,
            ProtectedFiles.Serialize(new([new(other, "0", File.GetUnixFileMode(real), false)], [])));

        var result = ProtectedFiles.FindChangedSinceSaved([older, newer], f.Project.CommonGitDir);

        Assert.Equal([other], result);
    }

    [Fact]
    public void AnOpenSessionWithoutARecord_MakesTheCheckRefuse()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var recorded = Open(f, "aaaa0001");
        var unrecorded = Open(f, "aaaa0002", record: false);
        f.Run(recorded.Container);
        f.Run(unrecorded.Container);
        using var fake = Pausing(f);

        var error = Assert.Throws<PenException>(() => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));

        Assert.Equal($"{Refusal}: a session open in this repo has no readable record of the files it protects, so " +
            "pen can't tell whether its agent changed them: exit the repo's sessions first", error.Message);
        Assert.False(f.IsPaused(recorded.Container) || f.IsPaused(unrecorded.Container));
        Assert.False(File.Exists(f.PausedFile));
    }

    /// <summary>
    /// Recovery unpauses what a leftover paused file lists, but only this project's own session containers: another
    /// project's, a name that isn't a container's and one that looks like a flag are ignored, with a warning.
    /// </summary>
    [Fact]
    public void RecoveryReadsALeftoverPausedFile_AndUnpausesOnlyThisProjectsSessionContainers()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var live = Open(f, "aaaa0001", docker: true);
        var ended = new SessionDir(f.Project.Key, Path.Combine(f.Runtime, "sessions", "aaaa0002"));
        Directory.CreateDirectory(ended.Path);
        var foreign = $"pen-other-12345678-aaaa0001-agent";
        var unknown = $"{f.Project.Key}-bbbb0001-agent";
        File.WriteAllText(f.PausedFile,
            $"{live.Container}\n{live.DindContainer}\n{foreign}\n{unknown}\n--help\n{ended.Container}\n");
        foreach (var container in new[] { live.Container, live.DindContainer, foreign, unknown, "--help" })
            File.WriteAllText(Path.Combine(t.Path, "paused-" + container), "");
        using var fake = Pausing(f);

        var output = CapturingStderr(() =>
            Assert.True(SessionRecovery.FinishAbandoned(f.Project.Key, f.Runtime, TimeProvider.System).EveryCheckFinished));

        Assert.Equal(["unpause " + ended.Container, "unpause " + live.DindContainer, "unpause " + live.Container],
            f.ReadLog().Select(line => line[..line.IndexOf(',')]));
        Assert.DoesNotContain(f.ReadCalls(), call => call.Contains(foreign) || call.Contains(unknown) || call.Contains("--help"));
        Assert.Contains($"ignoring names in {f.PausedFile} that aren't this project's session containers: " +
            $"{foreign}, {unknown}, --help", output);
        Assert.False(f.IsPaused(live.Container) || f.IsPaused(live.DindContainer));
        Assert.True(f.IsPaused(foreign) && f.IsPaused(unknown) && f.IsPaused("--help"));
        Assert.False(File.Exists(f.PausedFile));
        Assert.True(live.IsOpen());
        AssertFree(f.AdminLock);
    }

    /// <summary>
    /// A leftover paused file whose container won't unpause stays for the next pen command, with a warning; one
    /// already running again doesn't count.
    /// </summary>
    [Fact]
    public void RecoveryKeepsThePausedFile_WhileAContainerStaysPaused()
    {
        using var t = new TempDir();
        using var f = Create(t);
        var stuck = Open(f, "aaaa0001");
        var running = Open(f, "aaaa0002");
        File.WriteAllText(f.PausedFile, $"{stuck.Container}\n{running.Container}\n");
        using var fake = new FakeDocker(t, $$"""
            case "$1" in
              unpause) exit 1 ;;
              ps) case "$*" in *"{{stuck.Container}}"*status=paused*) echo '{{stuck.Container}}' ;; esac ;;
            esac
            exit 0

            """);

        var output = CapturingStderr(() => SessionRecovery.FinishAbandoned(f.Project.Key, f.Runtime, TimeProvider.System));

        Assert.Contains($"couldn't unpause {stuck.Container}", output);
        Assert.DoesNotContain($"couldn't unpause {running.Container}", output);
        Assert.Contains("the next pen command here tries again", output);
        Assert.True(File.Exists(f.PausedFile));

        // While it's there, pausing refuses rather than overwrite it.
        var error = Assert.Throws<PenException>(() =>
            CapturingStderr(() => PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal)));
        Assert.Contains("lists containers a pen that exited left paused", error.Message);
        AssertFree(f.AdminLock);
    }

    /// <summary>A shared take of the lock while this process holds it exclusive would wait on itself, so it throws.</summary>
    [Fact]
    public async Task ASharedTakeWhileThisProcessHoldsTheLockExclusive_Throws()
    {
        using var t = new TempDir();
        using var f = Create(t);
        using var fake = Pausing(f);

        using (PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal))
        {
            // A regressed guard would wait on itself for the 10 minute limit.
            var task = Task.Run(() =>
            {
                Assert.Throws<InvalidOperationException>(() => SessionPause.WaitShared(f.Runtime, TimeProvider.System));
                Assert.Throws<InvalidOperationException>(() =>
                    PausedRepo.Pause(f.Project, f.Runtime, TimeProvider.System, Refusal));
            }, TestContext.Current.CancellationToken);
            // Fails here, not after the limit, if a take waits on itself.
            await task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        using var shared = SessionPause.WaitShared(f.Runtime, TimeProvider.System);
        Assert.NotNull(shared);
    }

    /// <summary>Answers y, first doing what pen worktree add does while the user reads.</summary>
    private sealed class TakingThenAnswering(Action meanwhile) : TextReader
    {
        public override string? ReadLine()
        {
            meanwhile();
            return "y";
        }
    }

    /// <summary>A clock whose every timestamp read is <c>step</c> later than the one before.</summary>
    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private int _reads;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => step.Ticks * _reads++;
    }

    /// <summary>
    /// A clock that runs a hook the first time it's asked the time while a new session's files are written (its env
    /// is there, its start time not yet).
    /// </summary>
    private sealed class AtFilesWritten(string sessions, Action hook) : TimeProvider
    {
        private bool _ran;

        public override DateTimeOffset GetUtcNow()
        {
            if (!_ran && Directory.Exists(sessions))
            {
                foreach (var dir in Directory.GetDirectories(sessions))
                {
                    var session = new SessionDir("", dir);
                    if (File.Exists(session.EnvFile) && !File.Exists(session.StartedFile))
                    {
                        _ran = true;
                        hook();
                    }
                }
            }
            return base.GetUtcNow();
        }
    }

    private static string CapturingStderr(Action action)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try { action(); }
        finally { Console.SetError(stderr); }
        return captured.ToString();
    }
}

namespace Pen.Tests;

/// <summary>
/// What the host sees of shells attached to a session: its gate (attach.lock), held shared by each pen attach, and
/// one attach file each in its attach dir. A session whose Pen died runs on while either is held, so commands that
/// need it ended refuse, and recovery skips it. A lock held through another fd stands in for another process's.
/// Takes locks: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class AttachLockTests : IDisposable
{
    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly Project _project;
    private readonly string _runtime;

    public AttachLockTests()
    {
        _host = _t.Host();
        _project = Project.Resolve(Git.Repo(_t.Sub("repo")), _host);
        ProjectRuntime.EnsureRuntimeDir(_host, _project);
        _runtime = _host.GetRuntimeDir(_project.Key);
    }

    public void Dispose() => _t.Dispose();

    /// <summary>
    /// An open session started by a Pen that supports attaching, a docker session with <paramref name="docker"/>, whose
    /// session.lock nobody holds.
    /// </summary>
    private SessionDir OpenSession(string id = "12345678", Project? project = null, bool docker = false)
    {
        var dir = (project ?? _project).Dir;
        var session = new SessionDir(_project.Key, Path.Combine(_runtime, "sessions", id));
        Directory.CreateDirectory(session.AttachDir);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={dir}\nPEN_PROJECT={_project.Key}\n");
        File.WriteAllText(session.StartedWithGit, Path.Combine(_project.Dir, ".git") + "\n");
        File.WriteAllText(session.ModulesFile, "");
        ProxyTestFiles.WriteEvents(session);
        File.WriteAllText(session.AttachGateFile, "");
        File.WriteAllText(session.AttachableMarker, "");
        session.WriteTrustedRoots([]);
        if (docker)
            File.WriteAllText(session.DockerMarker, "");
        File.WriteAllText(session.ComposeFile, "stack");
        return session;
    }

    /// <summary>
    /// What a pen attach holds: with <paramref name="sessionLocks"/>, the session's project and worktree locks shared;
    /// then the gate shared, then its attach file.
    /// </summary>
    private Attacher Attach(SessionDir session, Project? sessionLocks = null)
    {
        var locks = sessionLocks is null ? null : SessionRegistry.TakeForSession(_runtime, sessionLocks);
        var gate = FileLock.TryTakeExisting(session.AttachGateFile, exclusive: false, out var missing);
        Assert.False(missing);
        Assert.NotNull(gate);
        return new Attacher(locks, gate, AttachFile.Create(session));
    }

    private sealed class Attacher(IDisposable? locks, FileLock gate, AttachFile file) : IDisposable
    {
        public void Dispose()
        {
            file.Dispose();
            gate.Dispose();
            locks?.Dispose();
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

    private static string[] LockFilesIn(SessionDir session) =>
        [.. Directory.EnumerateFiles(session.AttachDir, "*.lock").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    [Fact]
    public void TakingAnExistingLock_NeverCreatesTheFile()
    {
        var path = Path.Combine(_t.Path, "gate.lock");

        Assert.Null(FileLock.TryTakeExisting(path, exclusive: true, out var missing));
        Assert.True(missing);
        Assert.False(FileLock.IsHeld(path));
        Assert.Null(FileLock.TryTakeExisting(Path.Combine(_t.Path, "no-dir", "gate.lock"), exclusive: false, out missing));
        Assert.True(missing);
        Assert.False(File.Exists(path));

        File.WriteAllText(path, "");
        using (var shared = FileLock.TryTakeExisting(path, exclusive: false, out missing))
        using (var another = FileLock.TryTakeExisting(path, exclusive: false, out _))
        {
            Assert.NotNull(shared);
            Assert.NotNull(another);
            Assert.False(missing);
            Assert.True(FileLock.IsHeld(path));
            Assert.Null(FileLock.TryTakeExisting(path, exclusive: true, out missing));
            Assert.False(missing);
        }
        Assert.False(FileLock.IsHeld(path));
        using var exclusive = FileLock.TryTakeExisting(path, exclusive: true, out _);
        Assert.NotNull(exclusive);
    }

    /// <summary>
    /// A session whose Pen died (its session.lock free) is running while a pen attach holds its gate: pen ps, pen allow
    /// and the commands that refuse while one runs find it; once the gate is free, it isn't.
    /// </summary>
    [Fact]
    public void ASessionIsRunningWhileOnlyItsGateIsHeld()
    {
        var session = OpenSession();
        Assert.False(SessionRegistry.IsRunning(session));

        using (var gate = FileLock.TryTakeExisting(session.AttachGateFile, exclusive: false, out _))
        {
            Assert.NotNull(gate);
            Assert.False(SessionRegistry.IsOwned(session));
            Assert.True(SessionRegistry.HasAttached(session));
            Assert.True(SessionRegistry.IsRunning(session));
            Assert.Equal([session.Id], SessionRegistry.FindRunning(_project.Key, _runtime).Select(s => s.Id));
            Assert.Equal([session.Id], SessionRegistry.FindRunningIn(_project.Key, _runtime, _project.Dir).Select(s => s.Id));
            Assert.Equal([session.Id], SessionRegistry.FindRunningEverywhere(_host).Select(s => s.Id));
            Assert.Equal([session.Id], new EgressTarget.InProject(_project).FindRunningSessions(_host).Select(s => s.Id));
        }

        Assert.False(SessionRegistry.IsRunning(session));
        Assert.Empty(SessionRegistry.FindRunning(_project.Key, _runtime));
    }

    /// <summary>
    /// A session started by an older Pen has no gate, and probing it doesn't make one; nor does probing an ended
    /// session's bring its gate or attach dir back.
    /// </summary>
    [Fact]
    public void ProbesDontBringBackAGateOrAttachDirThatsGone()
    {
        var older = OpenSession("00000001");
        File.Delete(older.AttachGateFile);
        Assert.False(SessionRegistry.IsRunning(older));
        Assert.False(File.Exists(older.AttachGateFile));

        var ended = OpenSession("00000002");
        File.WriteAllText(ended.LockFile, "");
        SessionFiles.Delete(ended);
        Assert.False(SessionRegistry.HasAttached(ended));
        Assert.Equal(0, AttachFile.CountHeld(ended));
        Assert.Equal([ended.EventsDir], Directory.EnumerateFileSystemEntries(ended.Path));
    }

    [Fact]
    public void AnAttachFileIsHeldUnderItsFinalName_AndDeletedBeforeItsReleased()
    {
        var session = OpenSession();

        using (var first = AttachFile.Create(session))
        {
            Assert.Equal(session.AttachDir, Path.GetDirectoryName(first.Path));
            Assert.Matches($"^{Environment.ProcessId}-[0-9a-f]{{16}}\\.lock$", Path.GetFileName(first.Path));
            Assert.Equal([Path.GetFileName(first.Path)], Directory.EnumerateFileSystemEntries(session.AttachDir).Select(Path.GetFileName));
            Assert.Null(FileLock.TryTakeExisting(first.Path, exclusive: false, out _));
            Assert.Equal(1, AttachFile.CountHeld(session));

            var second = AttachFile.Create(session);
            Assert.Equal(2, AttachFile.CountHeld(session));
            second.Dispose();
            Assert.False(File.Exists(second.Path));
            Assert.Equal(1, AttachFile.CountHeld(session));
            Assert.True(File.Exists(first.Path));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(session.AttachDir));
        Assert.Equal(0, AttachFile.CountHeld(session));
    }

    /// <summary>
    /// An attach file whose holder died is unlocked, so a probe deletes it; a held one is counted and kept, and a
    /// temporary one left by a holder that died before its rename is neither counted nor touched.
    /// </summary>
    [Fact]
    public void StaleAttachFilesAreDeleted_HeldOnesKept()
    {
        var session = OpenSession();
        var stale = Path.Combine(session.AttachDir, "4242-00000000deadbeef.lock");
        var temporary = Path.Combine(session.AttachDir, "4243-00000000deadbeef.tmp");
        File.WriteAllText(stale, "");
        File.WriteAllText(temporary, "");
        using var held = AttachFile.Create(session);

        Assert.Equal(1, AttachFile.CountHeld(session));

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(held.Path));
        Assert.True(File.Exists(temporary));
    }

    /// <summary>
    /// Counting probes only files that are there: a listed attach file that's gone by its probe (a dangling link
    /// stands in for one deleted in between) isn't counted, and nothing is made at its path.
    /// </summary>
    [Fact]
    public void CountingNeverMakesAnAttachFileThatsGone()
    {
        var session = OpenSession();
        var target = Path.Combine(session.AttachDir, "gone");
        var listed = Path.Combine(session.AttachDir, "4242-00000000deadbeef.lock");
        File.CreateSymbolicLink(listed, target);

        Assert.Equal(0, AttachFile.CountHeld(session));

        Assert.False(File.Exists(target));
        var entries = Directory.EnumerateFileSystemEntries(session.AttachDir).Select(Path.GetFileName);
        Assert.Equal([Path.GetFileName(listed)], entries);
    }

    /// <summary>
    /// Attach files made and released over and over while probes run alongside: a probe never finds one unlocked, so
    /// it never deletes one that's held, and never gets in the way of a rename.
    /// </summary>
    [Fact]
    public void AProbeRunningAlongsideNeverDeletesAHeldAttachFile()
    {
        var session = OpenSession();
        var stop = false;
        var passes = 0;
        Exception? probeFailure = null;
        var probe = new Thread(() =>
        {
            try
            {
                while (!Volatile.Read(ref stop))
                {
                    AttachFile.CountHeld(session);
                    Interlocked.Increment(ref passes);
                }
            }
            catch (Exception e)
            {
                probeFailure = e;
            }
        });
        probe.Start();
        try
        {
            for (var i = 0; i < 300; i++)
            {
                using var file = AttachFile.Create(session);
                // At least one whole probe pass while it's held, from start to end.
                var start = Volatile.Read(ref passes);
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref passes) >= start + 2, TimeSpan.FromSeconds(10)));
                Assert.True(File.Exists(file.Path), $"a probe deleted a held attach file on round {i}");
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            probe.Join();
        }
        Assert.Null(probeFailure);
        Assert.Empty(LockFilesIn(session));
    }

    /// <summary>
    /// The ended session's files go though shells are attached: a held attach file, a stale one and a temporary one;
    /// the attach that holds one releases it without error afterwards.
    /// </summary>
    [Fact]
    public void DeletingASessionsFilesSucceedsWithAttachFilesPresent()
    {
        var session = OpenSession();
        File.WriteAllText(session.LockFile, "");
        File.WriteAllText(Path.Combine(session.AttachDir, "4242-00000000deadbeef.lock"), "");
        File.WriteAllText(Path.Combine(session.AttachDir, "4243-00000000deadbeef.tmp"), "");
        var attacher = Attach(session);

        SessionFiles.Delete(session);

        Assert.Equal([session.EventsDir], Directory.EnumerateFileSystemEntries(session.Path));
        attacher.Dispose();
        Assert.Equal([session.EventsDir], Directory.EnumerateFileSystemEntries(session.Path));
    }

    /// <summary>
    /// The gate and the marker go only after compose.yaml: when deleting compose.yaml fails, the session is still
    /// there and keeps both, so a pen attach can still find and hold it.
    /// </summary>
    [Fact]
    public void AFailedDeleteOfComposeYaml_KeepsTheGateAndMarker()
    {
        var session = OpenSession();
        File.WriteAllText(session.LockFile, "");
        File.Delete(session.ComposeFile);
        Directory.CreateDirectory(session.ComposeFile);
        File.WriteAllText(Path.Combine(session.ComposeFile, "keep"), "");

        Assert.ThrowsAny<Exception>(() => SessionFiles.Delete(session));

        Assert.True(Directory.Exists(session.ComposeFile));
        Assert.True(File.Exists(session.AttachGateFile));
        Assert.True(File.Exists(session.AttachableMarker));
    }

    /// <summary>
    /// Recovery skips a docker session whose Pen died while shells are attached: it says so, reports the check as
    /// unfinished (so commands that run host Git refuse), and changes nothing. Once the shells exit, it ends the
    /// session.
    /// </summary>
    [Fact]
    public void RecoverySkipsASessionWithAttachedShells_ThenEndsItOnceTheyExit()
    {
        var session = OpenSession(docker: true);
        using var docker = new FakeDocker(_t, "exit 0\n");
        var calls = Path.Combine(_t.Path, "calls");
        var first = Attach(session);
        var second = Attach(session);
        var finished = true;

        var output = CapturingStderr(() =>
            finished = SessionRecovery.FinishAbandoned(_project.Key, _runtime, TimeProvider.System).EveryCheckFinished);

        Assert.False(finished);
        Assert.Equal($"pen: warning: session {session.Id} has 2 attached shells, so it wasn't ended\n" +
            "  hint: exit them before using host Git here\n", output);
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(calls));
        // Both locks were released: the next look takes them again.
        using (var sessionLock = FileLock.TryTake(session.LockFile, exclusive: true))
            Assert.NotNull(sessionLock);

        second.Dispose();
        output = CapturingStderr(() =>
            finished = SessionRecovery.FinishAbandoned(_project.Key, _runtime, TimeProvider.System).EveryCheckFinished);
        Assert.False(finished);
        Assert.Equal($"pen: warning: session {session.Id} has 1 attached shell, so it wasn't ended\n" +
            "  hint: exit it before using host Git here\n", output);
        Assert.False(File.Exists(calls));

        first.Dispose();
        output = CapturingStderr(() =>
            finished = SessionRecovery.FinishAbandoned(_project.Key, _runtime, TimeProvider.System).EveryCheckFinished);
        Assert.True(finished);
        Assert.Contains($"ending session {session.Id}, whose pen exited without ending it", output);
        Assert.DoesNotContain("attached", output);
        Assert.False(session.IsOpen());
        Assert.Contains($"rm -f {session.Container}", File.ReadAllLines(calls));
    }

    /// <summary>
    /// Recovery skips a session without Docker-in-Docker whose Pen died while shells are attached too, saying so and
    /// that nothing checks its proxy meanwhile, but its check isn't unfinished: the git filter keeps host Git safe in
    /// its git dirs while it runs.
    /// </summary>
    [Fact]
    public void RecoverySkipsASessionWithoutDockerWithAttachedShells_AndCountsNoUnfinishedCheck()
    {
        var session = OpenSession();
        using var docker = new FakeDocker(_t, "exit 0\n");
        var finished = false;

        using (Attach(session))
        {
            var output = CapturingStderr(() =>
                finished = SessionRecovery.FinishAbandoned(_project.Key, _runtime, TimeProvider.System)
                    .EveryCheckFinished);

            Assert.True(finished);
            Assert.Equal($"pen: warning: session {session.Id} has 1 attached shell, so it wasn't ended\n" +
                "  pen doesn't check its proxy until then, so a repo the sandbox makes in the project may stay there.\n" +
                "  hint: exit it soon\n", output);
            Assert.True(session.IsOpen());
            Assert.False(File.Exists(Path.Combine(_t.Path, "calls")));
        }
    }

    /// <summary>
    /// A session whose end left its check of the working tree pending is still pending when recovery skips it for an
    /// attached shell, so no session starts meanwhile.
    /// </summary>
    [Fact]
    public void RecoverySkipsAPendingSessionWithAttachedShells_AndKeepsItPending()
    {
        var session = OpenSession();
        File.WriteAllText(session.EndCheckPendingMarker, "");
        using var docker = new FakeDocker(_t, "exit 0\n");
        RecoveryResult recovered = default;

        using (Attach(session))
        {
            _ = CapturingStderr(() =>
                recovered = SessionRecovery.FinishAbandoned(_project.Key, _runtime, TimeProvider.System));
        }

        Assert.True(recovered.EveryCheckFinished);
        Assert.True(recovered.AnyEndCheckPending);
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(Path.Combine(_t.Path, "calls")));
    }

    /// <summary>
    /// A gate held with no attach file yet (a pen attach between the two) still counts as one attached shell; an older
    /// Pen's session without a gate is ended as before.
    /// </summary>
    [Fact]
    public void RecoveryCountsAHeldGateAsOneShell_AndEndsASessionWithoutAGate()
    {
        var attached = OpenSession("00000001", docker: true);
        var older = OpenSession("00000002");
        File.Delete(older.AttachGateFile);
        using var docker = new FakeDocker(_t, "exit 0\n");
        using var gate = FileLock.TryTakeExisting(attached.AttachGateFile, exclusive: false, out _);
        var finished = true;

        var output = CapturingStderr(() =>
            finished = SessionRecovery.FinishAbandoned(_project.Key, _runtime, TimeProvider.System).EveryCheckFinished);

        Assert.False(finished);
        Assert.Contains($"pen: warning: session {attached.Id} has 1 attached shell, so it wasn't ended", output);
        Assert.Contains($"ending session {older.Id}, whose pen exited without ending it", output);
        Assert.True(attached.IsOpen());
        Assert.False(older.IsOpen());
        Assert.False(File.Exists(older.AttachGateFile));
    }

    /// <summary>
    /// A clock that, on its <paramref name="reads"/>th timestamp read while <paramref name="lockFile"/> is held (by
    /// recovery, past its first take of the gate; or by the probe <paramref name="release"/> releases, from the first
    /// wait for it), runs <paramref name="release"/> once.
    /// </summary>
    private sealed class ReleasingOnRead(string lockFile, int reads, Action release) : TimeProvider
    {
        private int _readsWhileHeld;

        public override long GetTimestamp()
        {
            if (_readsWhileHeld < reads && FileLock.IsHeld(lockFile) && ++_readsWhileHeld == reads)
                release();
            return base.GetTimestamp();
        }
    }

    /// <summary>
    /// Another Pen's probe of whether the session is running holds its gate exclusive for a moment. When recovery's
    /// take of the gate fails and no attach file is held, it tries again for a while, so a probe released meanwhile
    /// doesn't make it skip the session.
    /// </summary>
    [Fact]
    public void RecoveryWaitsOutAProbeHoldingTheGate_AndEndsTheSession()
    {
        var session = OpenSession();
        File.WriteAllText(session.LockFile, "");
        using var docker = new FakeDocker(_t, "exit 0\n");
        var probe = FileLock.TryTakeExisting(session.AttachGateFile, exclusive: true, out _);
        Assert.NotNull(probe);
        var clock = new ReleasingOnRead(session.LockFile, reads: 2, probe.Dispose);
        var finished = false;

        var output = CapturingStderr(() =>
            finished = SessionRecovery.FinishAbandoned(_project.Key, _runtime, clock).EveryCheckFinished);

        probe.Dispose();
        Assert.True(finished);
        Assert.DoesNotContain("attached", output);
        Assert.Contains($"ending session {session.Id}, whose pen exited without ending it", output);
        Assert.False(session.IsOpen());
    }

    /// <summary>
    /// A gate held exclusive for longer than the wait, with no attach file held, still skips the session.
    /// </summary>
    [Fact]
    public void RecoverySkipsASessionWhoseGateIsHeldPastTheWait()
    {
        var session = OpenSession(docker: true);
        using var docker = new FakeDocker(_t, "exit 0\n");
        using var holder = FileLock.TryTakeExisting(session.AttachGateFile, exclusive: true, out _);
        Assert.NotNull(holder);
        var clock = TimeProvider.System;
        var started = clock.GetTimestamp();
        var finished = true;

        var output = CapturingStderr(() =>
            finished = SessionRecovery.FinishAbandoned(_project.Key, _runtime, clock).EveryCheckFinished);

        Assert.True(clock.GetElapsedTime(started) >= FileLock.ProbeWait);
        Assert.False(finished);
        Assert.Equal($"pen: warning: session {session.Id} has 1 attached shell, so it wasn't ended\n" +
            "  hint: exit it before using host Git here\n", output);
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(Path.Combine(_t.Path, "calls")));
    }

    /// <summary>
    /// Recovery takes a session's session.lock once, unless told that session was found abandoned: one held by its Pen
    /// doesn't hold it up for <see cref="FileLock.ProbeWait"/>, and the session is left running.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("00000002")]
    public void RecoveryTakesASessionLockOnce_AndLeavesASessionWhosePenRuns(string? abandonedId)
    {
        var session = OpenSession();
        using var docker = new FakeDocker(_t, "exit 0\n");
        using var owner = FileLock.TryTake(session.LockFile, exclusive: true);
        Assert.NotNull(owner);
        var clock = TimeProvider.System;
        var started = clock.GetTimestamp();
        var finished = false;

        var output = CapturingStderr(() =>
            finished = SessionRecovery.FinishAbandoned(_project.Key, _runtime, clock, abandonedId).EveryCheckFinished);

        Assert.True(clock.GetElapsedTime(started) < FileLock.ProbeWait);
        Assert.True(finished);
        Assert.Equal("", output);
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(Path.Combine(_t.Path, "calls")));
    }

    /// <summary>
    /// Another Pen's probe of whether a session is running holds its session.lock exclusive for a moment. Recovery
    /// told the session was found abandoned (by the last pen attach of a session whose Pen died) waits that probe out
    /// and ends it, leaving another session whose Pen runs running.
    /// </summary>
    [Fact]
    public void RecoveryOfASessionFoundAbandonedWaitsOutAProbeOfItsLock_AndEndsIt()
    {
        var abandoned = OpenSession("00000001");
        var owned = OpenSession("00000002");
        using var docker = new FakeDocker(_t, "exit 0\n");
        using var owner = FileLock.TryTake(owned.LockFile, exclusive: true);
        Assert.NotNull(owner);
        var probe = FileLock.TryTake(abandoned.LockFile, exclusive: true);
        Assert.NotNull(probe);
        var clock = new ReleasingOnRead(abandoned.LockFile, reads: 1, probe.Dispose);
        var finished = false;

        var output = CapturingStderr(() => finished =
            SessionRecovery.FinishAbandoned(_project.Key, _runtime, clock, abandoned.Id).EveryCheckFinished);

        probe.Dispose();
        Assert.True(finished);
        Assert.Contains($"ending session {abandoned.Id}, whose pen exited without ending it", output);
        Assert.DoesNotContain(owned.Id, output);
        Assert.False(abandoned.IsOpen());
        Assert.True(owned.IsOpen());
    }

    /// <summary>
    /// Ending a session whose Pen died holds its gate exclusive through its teardown, so no pen attach gets in: a
    /// probe from another process at each writer removal and at compose down finds it held.
    /// </summary>
    [Fact]
    public void EndingAnAbandonedSessionHoldsItsGateThroughTheTeardown()
    {
        var session = OpenSession();
        using var docker = new FakeDocker(_t, $$"""
            case "$1" in rm|compose)
              python3 -c '
            import fcntl, sys
            with open(sys.argv[2]) as f:
                try:
                    fcntl.flock(f, fcntl.LOCK_SH | fcntl.LOCK_NB)
                    state = "free"
                except OSError:
                    state = "held"
            print(sys.argv[1], state)
            ' "$1" '{{session.AttachGateFile}}' >> probes ;;
            esac
            exit 0

            """);

        var output = CapturingStderr(() => SessionRecovery.FinishAbandoned(_project.Key, _runtime, TimeProvider.System));

        Assert.Contains("ending session", output);
        Assert.False(session.IsOpen());
        Assert.Equal(["rm held", "compose held"], File.ReadAllLines(Path.Combine(_t.Path, "probes")).Distinct());
    }

    /// <summary>The refusal's lines for a session whose Pen exited while shells are attached to it.</summary>
    private const string OwnerlessHint =
        "  hint: exit them and their attached shells first (or, for one you can't reach, docker rm -f <name>: its pen "
        + "then ends the session, or its last pen attach if its pen has exited)";

    private static string Ownerless(SessionDir session) =>
        $"  {session.Container} (its pen has exited, and shells are attached to it)";

    /// <summary>
    /// pen clean refuses while the only thing holding a session is a pen attach (the session's Pen died), naming the
    /// session as one whose shells keep it running; a session whose Pen runs is listed as before.
    /// </summary>
    [Fact]
    public void CleanRefusesWhileOnlyAnAttachHoldsASession()
    {
        var attached = OpenSession("00000001");
        using var attacher = Attach(attached, _project);

        var error = Assert.Throws<PenException>(() =>
            new CleanCommand(_host, _project, new Answers(new StringReader("y\n"), IsTerminal: true), TimeProvider.System).Run());

        Assert.Equal(
            "pen: error: refusing to clean while a session is running in this project:\n" + Ownerless(attached) + "\n"
                + OwnerlessHint,
            error.Text());

        var owned = OpenSession("00000002");
        using var ownedLock = FileLock.TryTake(owned.LockFile, exclusive: true);
        error = Assert.Throws<PenException>(() => SessionRegistry.TakeForClean(_host, _project));
        Assert.Equal(
            "pen: error: refusing to clean while 2 sessions are running in this project:\n" + Ownerless(attached) + "\n"
                + $"  {owned.Container}\n" + OwnerlessHint,
            error.Text());
    }

    /// <summary>
    /// pen sign refuses while only a pen attach holds a session in its dir: at the worktree lock the attach holds, or,
    /// when the attach holds only the gate, at recovery, which skipped the session.
    /// </summary>
    [Fact]
    public void SignRefusesWhileOnlyAnAttachHoldsASessionInItsDir()
    {
        var session = OpenSession(docker: true);
        using var docker = new FakeDocker(_t, "exit 0\n");
        using (Attach(session, _project))
        {
            var error = Assert.Throws<PenException>(() => new SignCommand(_host, _project, TimeProvider.System).Run(null));
            Assert.Equal(
                "pen: error: refusing to sign while a session is running in this directory:\n" + Ownerless(session) + "\n"
                    + OwnerlessHint,
                error.Text());
        }

        using (Attach(session))
        {
            PenException? error = null;
            var output = CapturingStderr(() =>
                error = Assert.Throws<PenException>(() => new SignCommand(_host, _project, TimeProvider.System).Run(null)));
            Assert.Equal("pen: error: not signing: deal with the warning above first", error!.Text());
            Assert.Contains($"session {session.Id} has 1 attached shell, so it wasn't ended", output);
        }

        // A session without Docker-in-Docker, whose check recovery doesn't wait for, still keeps pen sign out of its
        // dir while it runs.
        File.Delete(session.DockerMarker);
        using (Attach(session))
        {
            PenException? error = null;
            CapturingStderr(() =>
                error = Assert.Throws<PenException>(() => new SignCommand(_host, _project, TimeProvider.System).Run(null)));
            Assert.Equal(
                "pen: error: refusing to sign while a session is running in this directory:\n" + Ownerless(session) + "\n"
                    + OwnerlessHint,
                error!.Text());
        }
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(Path.Combine(_t.Path, "calls")));
    }

    /// <summary>pen worktree remove refuses while only a pen attach holds a session in the worktree.</summary>
    [Fact]
    public void WorktreeRemoveRefusesWhileOnlyAnAttachHoldsASessionInIt()
    {
        var worktreeDir = Path.Combine(_t.Path, "wt");
        Git.Run(_project.Dir, "worktree", "add", "-q", worktreeDir);
        var worktree = Project.Resolve(worktreeDir, _host);
        Assert.Equal(_project.Key, worktree.Key);
        var session = OpenSession(project: worktree);
        using var attacher = Attach(session, worktree);

        var error = Assert.Throws<PenException>(() =>
            SessionRegistry.TakeForWorktreeRemove(_host, _runtime, _project.Key, worktree.Dir).Dispose());

        Assert.Equal(
            "pen: error: refusing to remove the worktree while a session is running in it:\n" + Ownerless(session) + "\n"
                + OwnerlessHint,
            error.Text());
    }
}

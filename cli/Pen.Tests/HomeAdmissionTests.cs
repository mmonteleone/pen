using Pen.Homes;
using Pen.Tools;

namespace Pen.Tests;

/// <summary>
/// A session's start and its repo's sandbox home: starts are admitted one at a time, and the home is refreshed from
/// its layers only when a start finds it idle (no session of the repo open, Docker confirming none of its containers
/// left); otherwise the start uses it as it stands. What a refresh can't do only warns, but a home or record Pen
/// can't use stops the start. Takes locks and replaces the console: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class HomeAdmissionTests : IDisposable
{
    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly Project _project;
    private readonly string _runtime;

    public HomeAdmissionTests()
    {
        _host = _t.Host();
        _project = Project.Resolve(Git.Repo(_t.Sub("repo")), _host);
        ProjectRuntime.EnsureRuntimeDir(_host, _project);
        _runtime = _host.GetRuntimeDir(_project.Key);
        SessionRunner.EnsureSandboxHome(_host, _project.Key);
    }

    public void Dispose() => _t.Dispose();

    private string Home => _host.GetSandboxHomeDir(_project.Key);

    private string ManifestPath => Path.Combine(_runtime, HomeRefresher.ManifestName);

    private string PendingPath => Path.Combine(_runtime, HomeRefresher.PendingName);

    private string? ReadHome(string relative)
    {
        var path = Path.Combine(Home, relative);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    private string WriteSeed(string relative, string text)
    {
        var path = Path.Combine(_host.SeedDir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string[] Staging() =>
        Directory.Exists(_runtime) ? Directory.GetFileSystemEntries(_runtime, HomeAdmission.StagingPrefix + "*") : [];

    /// <summary>An admission with no writers left, unless <paramref name="writers"/> says otherwise.</summary>
    private HomeAdmission Admission(
        Func<string, IReadOnlyList<string>>? writers = null,
        Action<HomeAction>? looked = null,
        IReadOnlyList<HomeSelection>? inherit = null) =>
        new(_host, _project.Key, inherit ?? [])
        {
            ListWriters = writers ?? (_ => []),
            Looked = looked,
        };

    /// <summary>An open session, as a start publishes it: its compose.yaml written; from an older Pen without a gate
    /// with <paramref name="gate"/> false.</summary>
    private SessionDir OpenSession(string id, bool gate = true)
    {
        var session = new SessionDir(_project.Key, Path.Combine(_runtime, "sessions", id));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={_project.Dir}\nPEN_PROJECT={_project.Key}\n");
        if (gate)
            File.WriteAllText(session.AttachGateFile, "");
        File.WriteAllText(session.ComposeFile, "stack");
        return session;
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

    [Fact]
    public void AnIdleHome_IsRefreshedFromEveryLayer_AndItsStagingRemoved()
    {
        WriteSeed(".bashrc", "seed\n");
        var outcome = HomeAdmissionOutcome.SessionOpen;

        var output = CapturingStderr(() => outcome = Admission().RefreshIfIdle());

        Assert.Equal(HomeAdmissionOutcome.Refreshed, outcome);
        Assert.Equal("seed\n", ReadHome(".bashrc"));
        Assert.NotNull(ReadHome(".codex/AGENTS.md"));
        Assert.True(File.Exists(ManifestPath));
        Assert.False(File.Exists(PendingPath));
        Assert.Empty(Staging());
        Assert.Equal("", output);
    }

    [Fact]
    public void ASelectedPersonalFile_IsInheritedOnlyWhenIdle()
    {
        var personal = Path.Combine(_host.Home, ".bash_aliases");
        File.WriteAllText(personal, "alias l=ls\n");

        _ = Admission(inherit: StagingSetup.Select(".bash_aliases")).RefreshIfIdle();

        Assert.Equal("alias l=ls\n", ReadHome(".bash_aliases"));
    }

    /// <summary>
    /// A session running, or one whose Pen died with a shell still attached, or one an older Pen started and still
    /// runs, defers the refresh without asking Docker or staging anything; the next start that finds the home idle
    /// applies what changed meanwhile.
    /// </summary>
    [Theory]
    [InlineData("owned")]
    [InlineData("attached")]
    [InlineData("older pen")]
    public void ARunningSession_DefersTheRefresh_AndTheNextIdleStartAppliesIt(string how)
    {
        WriteSeed(".bashrc", "v1\n");
        _ = Admission().RefreshIfIdle();
        WriteSeed(".bashrc", "v2\n");
        var session = OpenSession("12345678", gate: how != "older pen");
        var asked = 0;
        var outcome = HomeAdmissionOutcome.Refreshed;
        string output;
        using (how == "attached"
                   ? FileLock.TryTakeExisting(session.AttachGateFile, exclusive: false, out _)
                   : FileLock.TryTake(session.LockFile, exclusive: true))
        {
            output = CapturingStderr(() => outcome = Admission(writers: _ =>
            {
                asked++;
                return [];
            }).RefreshIfIdle());
        }

        Assert.Equal(HomeAdmissionOutcome.SessionRunning, outcome);
        Assert.Equal("v1\n", ReadHome(".bashrc"));
        Assert.Equal(0, asked);
        Assert.Empty(Staging());
        Assert.Equal("", output);

        File.Delete(session.ComposeFile);
        Assert.Equal(HomeAdmissionOutcome.Refreshed, Admission().RefreshIfIdle());
        Assert.Equal("v2\n", ReadHome(".bashrc"));
    }

    /// <summary>A session that's open but not running, one recovery couldn't end (kept for a retry), defers the
    /// refresh too, with a warning.</summary>
    [Fact]
    public void AnOpenSessionNobodyRuns_DefersTheRefresh_WithAWarning()
    {
        WriteSeed(".bashrc", "seed\n");
        _ = OpenSession("12345678");
        var outcome = HomeAdmissionOutcome.Refreshed;

        var output = CapturingStderr(() => outcome = Admission().RefreshIfIdle());

        Assert.Equal(HomeAdmissionOutcome.SessionOpen, outcome);
        Assert.Null(ReadHome(".bashrc"));
        Assert.Contains("not refreshing the sandbox home: an earlier session of this repo hasn't ended", output);
    }

    /// <summary>A writer check that fails skips the refresh, never guessing, and says so; so does a container left.
    /// </summary>
    [Fact]
    public void AFailedWriterCheck_OrAContainerLeft_SkipsTheRefresh_AndSaysSo()
    {
        WriteSeed(".bashrc", "seed\n");
        var outcome = HomeAdmissionOutcome.Refreshed;

        var failed = CapturingStderr(() => outcome = Admission(writers: _ =>
            throw new PenException("docker ps failed: Cannot connect to the Docker daemon")).RefreshIfIdle());

        Assert.Equal(HomeAdmissionOutcome.WritersUnknown, outcome);
        Assert.Contains("not refreshing the sandbox home: docker ps failed", failed);

        var left = CapturingStderr(() =>
            outcome = Admission(writers: key => [$"{key}-12345678-agent"]).RefreshIfIdle());

        Assert.Equal(HomeAdmissionOutcome.WritersLeft, outcome);
        Assert.Contains($"not refreshing the sandbox home: {_project.Key}-12345678-agent can still write", left);
        Assert.Null(ReadHome(".bashrc"));
        Assert.False(File.Exists(ManifestPath));
        Assert.Empty(Staging());
    }

    /// <summary>
    /// Starts in two worktrees of a repo at once: the second waits for the first to publish its session, then finds
    /// it running, so the home is refreshed once.
    /// </summary>
    [Fact]
    public void SimultaneousStarts_RefreshOnce()
    {
        WriteSeed(".bashrc", "seed\n");
        var refreshes = 0;
        var outcomes = new HomeAdmissionOutcome[2];
        var held = new List<FileLock>();
        using var bothTaking = new Barrier(2);

        void Start(int index)
        {
            bothTaking.SignalAndWait();
            using (HomeAdmission.Take(_runtime, TimeProvider.System, () => false))
            {
                outcomes[index] = Admission(writers: _ =>
                {
                    Interlocked.Increment(ref refreshes);
                    // Long enough that the other start is waiting by the time this one publishes.
                    Thread.Sleep(300);
                    return [];
                }).RefreshIfIdle();
                var session = OpenSession($"0000000{index}");
                lock (held)
                    held.Add(FileLock.TryTake(session.LockFile, exclusive: true)!);
            }
        }

        try
        {
            CapturingStderr(() =>
            {
                var threads = new[] { new Thread(() => Start(0)), new Thread(() => Start(1)) };
                foreach (var thread in threads)
                    thread.Start();
                foreach (var thread in threads)
                    thread.Join();
            });
        }
        finally
        {
            foreach (var taken in held)
                taken.Dispose();
        }

        Assert.Equal(1, refreshes);
        Assert.Equal(
            [HomeAdmissionOutcome.Refreshed, HomeAdmissionOutcome.SessionRunning],
            outcomes.Order());
        Assert.Equal("seed\n", ReadHome(".bashrc"));
    }

    [Fact]
    public void AStartStoppedWhileAnotherHoldsAdmission_GivesUp()
    {
        using var other = HomeAdmission.Take(_runtime, TimeProvider.System, () => false);

        var output = CapturingStderr(() =>
        {
            var error = Assert.Throws<PenException>(() =>
                HomeAdmission.Take(_runtime, TimeProvider.System, () => true));
            Assert.StartsWith("not starting: stopped while waiting for another session of this repo to start",
                error.Message);
        });

        Assert.Contains("waiting for another session of this repo to finish starting", output);
    }

    /// <summary>A refresh killed halfway leaves its pending record; the next idle start recovers it, says so, and
    /// finishes the refresh.</summary>
    [Fact]
    public void AnInterruptedRefresh_IsRecoveredByTheNextIdleStart()
    {
        WriteSeed(".bashrc", "bashrc\n");
        WriteSeed(".profile", "profile\n");
        var made = 0;

        CapturingStderr(() => Assert.Throws<InvalidOperationException>(() => Admission(looked: _ =>
        {
            if (++made == 2)
                throw new InvalidOperationException("killed");
        }).RefreshIfIdle()));

        Assert.True(File.Exists(PendingPath));
        Assert.Empty(Staging());

        var outcome = HomeAdmissionOutcome.SessionOpen;
        var output = CapturingStderr(() => outcome = Admission().RefreshIfIdle());

        Assert.Equal(HomeAdmissionOutcome.Refreshed, outcome);
        Assert.Contains("finished recording an interrupted update of the sandbox home", output);
        Assert.False(File.Exists(PendingPath));
        Assert.Equal("bashrc\n", ReadHome(".bashrc"));
        Assert.Equal("profile\n", ReadHome(".profile"));
    }

    [Fact]
    public void LeftoverStaging_IsRemovedBeforeARefresh()
    {
        var leftover = Path.Combine(_runtime, HomeAdmission.StagingPrefix + "0123456789ab");
        Directory.CreateDirectory(Path.Combine(leftover, "seed"));
        File.WriteAllText(Path.Combine(leftover, "seed", ".bashrc"), "old\n");

        _ = Admission().RefreshIfIdle();

        Assert.Empty(Staging());
        Assert.Null(ReadHome(".bashrc"));
    }

    /// <summary>A seed file that can't be read, and a path in the home that can't be looked at, only warn: the refresh
    /// goes on with the rest.</summary>
    [Fact]
    public void OrdinaryPathProblems_OnlyWarn()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root reads any file");
        var unreadable = WriteSeed(".unreadable", "secret\n");
        File.SetUnixFileMode(unreadable, UnixFileMode.None);
        WriteSeed(".tool/config", "tool\n");
        WriteSeed(".bashrc", "seed\n");
        var shut = Path.Combine(Home, ".tool");
        Directory.CreateDirectory(shut);
        File.SetUnixFileMode(shut, UnixFileMode.None);
        var outcome = HomeAdmissionOutcome.SessionOpen;
        string output;
        try
        {
            output = CapturingStderr(() => outcome = Admission().RefreshIfIdle());
        }
        finally
        {
            File.SetUnixFileMode(shut, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(HomeAdmissionOutcome.Refreshed, outcome);
        Assert.Equal("seed\n", ReadHome(".bashrc"));
        Assert.Null(ReadHome(".unreadable"));
        Assert.Contains(".unreadable", output);
        Assert.Contains("Pen couldn't look at the sandbox home's ~/.tool", output);
        Assert.Null(ReadHome(".tool/config"));
    }

    /// <summary>A manifest Pen can't trust stops the start, leaving the home and the manifest as they were.</summary>
    [Fact]
    public void AManifestPenCantUse_StopsTheStart()
    {
        WriteSeed(".bashrc", "seed\n");
        File.WriteAllText(ManifestPath, "not json");

        var error = Assert.Throws<PenException>(() => Admission().RefreshIfIdle());

        Assert.StartsWith("not starting: Pen can't use", error.Message);
        Assert.Equal("not json", File.ReadAllText(ManifestPath));
        Assert.Null(ReadHome(".bashrc"));
        Assert.Empty(Staging());
    }

    [Fact]
    public void ListRecords_FindsTheManifestPendingRecordTemporariesAndStaging_Only()
    {
        File.WriteAllText(ManifestPath, "{}");
        File.WriteAllText(PendingPath, "{}");
        File.WriteAllText(Path.Combine(_runtime, HomeRefresher.TemporaryPrefix + "abc"), "");
        Directory.CreateDirectory(Path.Combine(_runtime, HomeAdmission.StagingPrefix + "x", "seed"));
        File.WriteAllText(Path.Combine(_runtime, "project.lock"), "");

        var records = HomeAdmission.ListRecords(_runtime);

        Assert.Equal(
            new[]
            {
                HomeRefresher.TemporaryPrefix + "abc", HomeAdmission.StagingPrefix + "x", HomeRefresher.ManifestName,
                HomeRefresher.PendingName,
            }.Order(StringComparer.Ordinal),
            records.Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(HomeAdmission.RemoveRecords(_host, records));
        Assert.Empty(HomeAdmission.ListRecords(_runtime));
        Assert.True(File.Exists(Path.Combine(_runtime, "project.lock")));
    }

    [Fact]
    public void StagingIntoADestinationThatExists_IsRefused()
    {
        var destination = _t.Sub("staged");
        var staging = new SeedStaging(_host, SandboxTrees.Find(_host), SeedLimits.Default);

        Assert.Throws<IOException>(() => staging.StageSeed(destination));
    }

    /// <summary>The words for each kind of path a refresh left as it was name the path escaped, and the seed's and
    /// personal files' unreadable paths aren't repeated: staging warned of them.</summary>
    [Fact]
    public void Describe_EscapesThePath_AndLeavesStagingsOwnWarningsToIt()
    {
        Assert.Equal(
            "Pen couldn't look at the sandbox home's ~/.a\\nb, so it left it, and anything below it, as it was",
            HomeAdmission.Describe(new(HomeWarningKind.Inaccessible, ".a\nb")));
        Assert.Null(HomeAdmission.Describe(new(HomeWarningKind.SourceUnknown, ".bashrc") { Layer = HomeLayer.Seed }));
        Assert.NotNull(HomeAdmission.Describe(
            new(HomeWarningKind.SourceUnknown, ".gitconfig") { Layer = HomeLayer.Defaults }));
        foreach (var kind in Enum.GetValues<HomeWarningKind>().Where(kind => kind != HomeWarningKind.SourceUnknown))
            Assert.NotNull(HomeAdmission.Describe(new(kind, ".x")));
    }

    // Through a whole start, with a fake Docker.

    private (Exception? Error, string Output, string Calls) RunSession(
        string dockerBody = "exit 0\n",
        bool docker = false)
    {
        using var fake = new FakeDocker(_t, dockerBody);
        Exception? error = null;
        var output = CapturingStderr(() => error = Start(TimeProvider.System, docker));
        return (error, output, Calls());
    }

    /// <summary>Runs a start through <see cref="SessionRunner"/>, with --docker if <paramref name="docker"/>.</summary>
    /// <returns>What it threw, if anything.</returns>
    private Exception? Start(TimeProvider clock, bool docker = false, Action<SessionSignals>? signalsHeld = null) =>
        Record.Exception(() =>
            new SessionRunner(
                    new ProjectContext(_host, _project, UserConfiguration.Empty, ProjectConfiguration.Empty),
                    new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, clock)
                {
                    SignalsHeld = signalsHeld,
                }
                .Run(new(["true"]) { DockerSource = docker ? DockerSource.Flag : null }));

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                return false;
            Thread.Sleep(50);
        }
        return true;
    }

    private string Calls()
    {
        var calls = Path.Combine(_t.Path, "calls");
        return File.Exists(calls) ? File.ReadAllText(calls) : "";
    }

    /// <summary>How many writer checks the fake Docker was asked for: one for each start that found the home idle.
    /// </summary>
    private int WriterChecks() => Calls().Split('\n')
        .Count(line => line.StartsWith($"ps -a --filter name=^/?{_project.Key}- ", StringComparison.Ordinal));

    /// <summary>A clock that calls <paramref name="hook"/> once, the first time a start's session dir has its env
    /// written but not its start time: inside the write of its files, with compose.yaml still to come.</summary>
    private sealed class WhileWriting(string projectKey, string sessions, Action<SessionDir> hook) : TimeProvider
    {
        private int _ran;

        public override DateTimeOffset GetUtcNow()
        {
            if (Volatile.Read(ref _ran) == 0 && Directory.Exists(sessions))
            {
                foreach (var dir in Directory.GetDirectories(sessions))
                {
                    var session = new SessionDir(projectKey, dir);
                    if (File.Exists(session.EnvFile) && !File.Exists(session.StartedFile)
                        && Interlocked.Exchange(ref _ran, 1) == 0)
                    {
                        hook(session);
                    }
                }
            }
            return base.GetUtcNow();
        }
    }

    /// <summary>
    /// Two starts of the repo through <see cref="SessionRunner"/>, the second begun while the first writes its files:
    /// the first holds admission until it has published its session, so the second waits, then finds it running and
    /// doesn't refresh. The fake Docker holds each agent until both are running.
    /// </summary>
    [Fact]
    public void TwoStartsThroughTheRunner_RefreshOnce_TheSecondWaitingForTheFirstToPublish()
    {
        WriteSeed(".bashrc", "seed\n");
        var release = Path.Combine(_t.Path, "release");
        using var fake = new FakeDocker(_t, $$"""
            case "$*" in *" run --rm "*)
              i=0; while [ ! -e '{{release}}' ] && [ "$i" -lt 1200 ]; do sleep 0.1; i=$((i + 1)); done ;;
            esac
            exit 0

            """);
        var sessions = Path.Combine(_runtime, "sessions");
        Exception? second = null;
        Thread? secondStart = null;
        var heldWhileWriting = false;
        var captured = new StringWriter();
        var clock = new WhileWriting(_project.Key, sessions, _ =>
        {
            using (var probe = FileLock.TryTake(HomeAdmission.GetLockFile(_runtime), exclusive: true))
                heldWhileWriting = probe is null;
            secondStart = new Thread(() => second = Start(TimeProvider.System));
            secondStart.Start();
            // Until the second start waits at admission; a start that doesn't wait never says so, and the test then
            // fails on its writer checks.
            WaitUntil(() => captured.ToString().Contains("waiting for another session", StringComparison.Ordinal),
                TimeSpan.FromSeconds(60));
        });
        Exception? first = null;
        var stderr = Console.Error;
        Console.SetError(TextWriter.Synchronized(captured));
        try
        {
            var firstStart = new Thread(() => first = Start(clock));
            firstStart.Start();
            var bothRunning = WaitUntil(
                () => Calls().Split('\n').Count(line => line.Contains(" run --rm ", StringComparison.Ordinal)) == 2,
                TimeSpan.FromSeconds(120));
            File.WriteAllText(release, "");
            firstStart.Join();
            secondStart?.Join();
            Assert.True(bothRunning, Calls());
        }
        finally
        {
            Console.SetError(stderr);
        }
        var output = captured.ToString();

        Assert.Null(first);
        Assert.Null(second);
        Assert.True(heldWhileWriting);
        Assert.Equal(1, WriterChecks());
        Assert.Contains("waiting for another session of this repo to finish starting", output);
        Assert.Equal("seed\n", ReadHome(".bashrc"));
    }

    /// <summary>A docker session's start goes through admission too: it refreshes the idle home, with its own
    /// worktree-admin lock taken inside the write of its files, and the refreshed files are the user's, with modes
    /// that grant no more than read to others.</summary>
    [Fact]
    public void ADockerStart_RefreshesAnIdleHome_AsTheUsersOwnFiles()
    {
        WriteSeed(".bashrc", "seed\n");
        var script = WriteSeed(".local/bin/tool", "#!/bin/sh\n");
        File.SetUnixFileMode(script, File.GetUnixFileMode(script) | UnixFileMode.UserExecute
            | UnixFileMode.SetUser | UnixFileMode.OtherWrite);

        var (error, _, calls) = RunSession(docker: true);

        Assert.Null(error);
        Assert.Contains(" run --rm ", calls);
        Assert.Equal("seed\n", ReadHome(".bashrc"));
        var file = Native.Stat(Path.Combine(Home, ".bashrc"), follow: false);
        var tool = Native.Stat(Path.Combine(Home, ".local", "bin", "tool"), follow: false);
        Assert.Equal(Native.GetUid(), file?.Owner);
        Assert.Equal(Native.GetUid(), tool?.Owner);
        Assert.Equal((UnixFileMode)0b110_100_100, file?.Permissions);
        Assert.Equal((UnixFileMode)0b111_101_101, tool?.Permissions);
    }

    /// <summary>A docker session's start while a docker session of the repo runs uses the home as it stands.</summary>
    [Fact]
    public void ADockerStart_WhileADockerSessionRuns_DoesntRefresh()
    {
        WriteSeed(".bashrc", "seed\n");
        var running = OpenSession("12345678");
        File.WriteAllText(running.DockerMarker, "");
        File.WriteAllText(running.AttachableMarker, "");
        File.WriteAllText(running.StartedWithGit, Path.Combine(_project.Dir, ".git") + "\n");
        File.WriteAllText(running.ModulesFile, "");
        running.WriteTrustedRoots([]);
        ProxyTestFiles.WriteEvents(running);
        using var owner = FileLock.TryTake(running.LockFile, exclusive: true);

        var (error, _, calls) = RunSession(docker: true);

        Assert.Null(error);
        Assert.Contains(" run --rm ", calls);
        Assert.Null(ReadHome(".bashrc"));
        Assert.Equal(0, WriterChecks());
    }

    /// <summary>Ctrl-C while a start waits for another start's admission ends the wait, and the start; it's counted,
    /// and stops nothing else.</summary>
    [Fact]
    public void CtrlC_WhileWaitingForAdmission_EndsTheStart()
    {
        using var other = HomeAdmission.Take(_runtime, TimeProvider.System, () => false);
        using var fake = new FakeDocker(_t, "exit 0\n");
        var stderr = Console.Error;
        var captured = new StringWriter();
        var synchronized = TextWriter.Synchronized(captured);
        Console.SetError(synchronized);
        Exception? error = null;
        SessionSignals? held = null;
        try
        {
            var start = new Thread(() => error = Start(TimeProvider.System, signalsHeld: signals => held = signals));
            start.Start();
            Assert.True(WaitUntil(
                () => captured.ToString().Contains("waiting for another session", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30)));
            // What the SIGINT handler does: a real SIGINT would also reach the test host, which ends the run on one.
            held!.RequestInterrupt();
            Assert.True(start.Join(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            Console.SetError(stderr);
        }

        Assert.StartsWith("not starting: stopped while waiting for another session of this repo to start",
            Assert.IsType<PenException>(error).Message);
        Assert.Contains("press Ctrl-C to stop waiting", captured.ToString());
        Assert.DoesNotContain(" run --rm ", Calls());
    }

    [Fact]
    public void SigintsAreCounted_AndStopNothing()
    {
        using var signals = new SessionSignals(TimeProvider.System);

        signals.RequestInterrupt();
        signals.RequestInterrupt();

        Assert.Equal(2, signals.Interrupts);
        Assert.False(signals.Stopping);
    }

    /// <summary>The sources are staged under a directory only the user can open.</summary>
    [Fact]
    public void TheSourcesAreStagedPrivately()
    {
        WriteSeed(".bashrc", "seed\n");
        List<UnixFileMode> modes = [];

        _ = Admission(looked: _ =>
        {
            foreach (var staging in Staging())
                modes.Add(File.GetUnixFileMode(staging));
        }).RefreshIfIdle();

        Assert.NotEmpty(modes);
        Assert.All(modes, mode =>
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode));
    }

    /// <summary>A session whose Pen was killed is ended by the next start's recovery, which then finds the home idle
    /// and refreshes it; the admission lock is free once the session's files are written.</summary>
    [Fact]
    public void AStart_EndsAKilledOwnersSession_ThenRefreshesTheHome()
    {
        WriteSeed(".bashrc", "seed\n");
        var dead = OpenSession("12345678");
        File.WriteAllText(dead.StartedWithGit, Path.Combine(_project.Dir, ".git") + "\n");
        File.WriteAllText(dead.ModulesFile, "");
        ProxyTestFiles.WriteEvents(dead);

        var (error, output, calls) = RunSession();

        Assert.Null(error);
        Assert.Contains($"ending session {dead.Id}, whose pen exited without ending it", output);
        Assert.Equal("seed\n", ReadHome(".bashrc"));
        Assert.Contains(" run --rm ", calls);
        using var free = FileLock.TryTake(HomeAdmission.GetLockFile(_runtime), exclusive: true);
        Assert.NotNull(free);
    }

    /// <summary>A start while a shell is attached to a session whose Pen died skips staging and the refresh, and the
    /// session starts.</summary>
    [Fact]
    public void AStart_WhileASessionIsAttachedTo_StartsWithoutRefreshing()
    {
        WriteSeed(".bashrc", "seed\n");
        var attached = OpenSession("12345678");
        File.WriteAllText(attached.AttachableMarker, "");
        File.WriteAllText(attached.StartedWithGit, Path.Combine(_project.Dir, ".git") + "\n");
        File.WriteAllText(attached.ModulesFile, "");
        attached.WriteTrustedRoots([]);
        ProxyTestFiles.WriteEvents(attached);
        using var gate = FileLock.TryTakeExisting(attached.AttachGateFile, exclusive: false, out _);

        var (error, _, calls) = RunSession();

        Assert.Null(error);
        Assert.Null(ReadHome(".bashrc"));
        Assert.False(File.Exists(ManifestPath));
        var run = calls.IndexOf(" run --rm ", StringComparison.Ordinal);
        Assert.True(run >= 0);
        Assert.DoesNotContain($"ps -a --filter name=^/?{_project.Key}- ", calls[..run], StringComparison.Ordinal);
    }

    [Fact]
    public void AStart_WhoseWriterCheckFails_StartsWithoutRefreshing()
    {
        WriteSeed(".bashrc", "seed\n");

        var (error, output, calls) = RunSession("""
            case "$*" in "ps -a --filter name=^/?"*"- --format"*) echo "Cannot connect to the Docker daemon" >&2; exit 1 ;; esac
            exit 0

            """);

        Assert.Null(error);
        Assert.Contains("not refreshing the sandbox home:", output);
        Assert.Null(ReadHome(".bashrc"));
        Assert.Contains(" run --rm ", calls);
    }

    [Fact]
    public void AStart_WithAManifestPenCantUse_IsRefused_BeforeTheAgentRuns()
    {
        WriteSeed(".bashrc", "seed\n");
        File.WriteAllText(ManifestPath, "not json");

        var (error, _, calls) = RunSession();

        Assert.StartsWith("not starting: Pen can't use", Assert.IsType<PenException>(error).Message);
        Assert.DoesNotContain(" run --rm ", calls);
        Assert.Empty(SessionRegistry.FindOpen(_project.Key, _runtime));
        using var free = FileLock.TryTake(HomeAdmission.GetLockFile(_runtime), exclusive: true);
        Assert.NotNull(free);
    }

    [Fact]
    public void AStart_WithAnUnreadableSeedFile_Warns_AndStarts()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root reads any file");
        File.SetUnixFileMode(WriteSeed(".unreadable", "secret\n"), UnixFileMode.None);
        WriteSeed(".bashrc", "seed\n");

        var (error, output, calls) = RunSession();

        Assert.Null(error);
        Assert.Contains(".unreadable", output);
        Assert.Equal("seed\n", ReadHome(".bashrc"));
        Assert.Contains(" run --rm ", calls);
    }

    /// <summary>pen clean holds project.lock exclusive, so a start can't interleave with it: it's refused before
    /// admission, and the home isn't touched. Nor can a clean run while a start holds the lock shared.</summary>
    [Fact]
    public void ACleanAndAStart_NeverInterleave()
    {
        WriteSeed(".bashrc", "seed\n");
        using (FileLock.TryTake(SessionRegistry.GetProjectLockFile(_runtime), exclusive: true))
        {
            var (error, _, _) = RunSession();
            Assert.StartsWith("a pen clean or pen home reset is running in this project",
                Assert.IsType<PenException>(error).Message);
        }
        Assert.Null(ReadHome(".bashrc"));

        using var starting = SessionRegistry.TakeForSession(_runtime, _project);
        using var admitted = HomeAdmission.Take(_runtime, TimeProvider.System, () => false);
        using var docker = new FakeDocker(_t, "exit 0\n");
        Assert.Throws<PenException>(() => CapturingStderr(() =>
            new CleanCommand(_host, _project, new Answers(new StringReader("y\n"), IsTerminal: false),
                TimeProvider.System).Run()));
        Assert.True(Directory.Exists(Home));
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pen.Tests;

[Collection(nameof(LockAndProcessTests))]
public class SessionEndTests
{
    private static SessionDir Create(TempDir t, bool docker)
    {
        var repo = Git.Repo(t.Sub("repo"));
        var session = new SessionDir("pen-test-12345678", t.Sub("runtime", "sessions", "12345678"));
        File.WriteAllText(session.ComposeFile, "stack");
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={repo}\n");
        File.WriteAllText(session.StartedWithGit, Path.Combine(repo, ".git") + "\n");
        File.WriteAllText(session.ModulesFile, "");
        session.WriteServedRepos([]);
        session.WriteServedWorktrees([]);
        session.WriteTrustedRoots([Pin(repo)]);
        ProxyTestFiles.WriteConfig(session, new(["github.com"], open: false, deny: [], toolDomains: []));
        ProxyTestFiles.WriteEvents(session);
        if (docker) File.WriteAllText(session.DockerMarker, "");
        File.WriteAllText(Path.Combine(repo, ".git", "commondir"), "planted\n");
        return session;
    }

    /// <summary>
    /// compose.yaml marks a session open, and another session starting reads an open one's records: so they go after
    /// it. Each record is made undeletable in turn, and compose.yaml is already gone when that fails.
    /// </summary>
    [Theory]
    [InlineData("started-with-git")]
    [InlineData("modules")]
    [InlineData("restored-manifest.json")]
    [InlineData("served-repos")]
    [InlineData("served-worktrees")]
    [InlineData("trusted-roots")]
    [InlineData("docker")]
    [InlineData("proxy-last-start")]
    public void Delete_RemovesComposeYamlBeforeTheRecordsAnOpenSessionHas(string record)
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        File.WriteAllText(session.LockFile, "");
        // File.Delete fails on a directory.
        File.Delete(session.GetPath(record));
        Directory.CreateDirectory(Path.Combine(session.GetPath(record), "keep"));

        Assert.ThrowsAny<Exception>(() => SessionFiles.Delete(session));

        Assert.False(session.IsOpen());
        Assert.True(Directory.Exists(session.GetPath(record)));
        Assert.True(File.Exists(session.LockFile));
        Assert.False(File.Exists(session.EnvFile));
        Assert.True(Directory.Exists(session.EventsDir));
    }

    [Fact]
    public void Delete_LeavesOnlyTheEventLog()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        File.WriteAllText(session.LockFile, "");
        File.WriteAllText(session.RestoredManifest, "{}");

        SessionFiles.Delete(session);

        Assert.Equal([session.EventsDir], Directory.EnumerateFileSystemEntries(session.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedRemovalRetainsEverythingAndRetriesBeforeCheckingGit(bool docker)
    {
        using var t = new TempDir();
        var session = Create(t, docker);
        using var fake = new FakeDocker(t, """
            case "$1" in
              rm) echo 'removal failed' >&2; exit 1 ;;
              ps) if [ ! -f absent ]; then echo still-present; fi ;;
              compose) exit 0 ;;
              *) exit 99 ;;
            esac
            """);
        var planted = Path.Combine(t.Sub("repo", "sub"), ".git");
        Directory.CreateDirectory(planted);
        File.WriteAllText(Path.Combine(planted, "HEAD"), "ref: refs/heads/main\n");
        var error = Assert.Throws<PenException>(() => SessionTeardown.End(session, TimeProvider.System));
        Assert.Contains("retained for retry", error.Text());
        Assert.True(session.IsOpen());
        Assert.True(Directory.Exists(planted));
        Assert.True(File.Exists(session.EnvFile));
        Assert.True(File.Exists(session.ModulesFile));
        var commondir = Path.Combine(t.Path, "repo", ".git", "commondir");
        Assert.True(File.Exists(commondir));
        Assert.False(File.Exists(commondir + ".pen-quarantine"));
        var calls = File.ReadAllText(Path.Combine(t.Path, "calls"));
        Assert.DoesNotContain("compose", calls);
        if (docker) Assert.Contains("rm -f " + session.DindContainer, calls);

        // rm also fails for already-absent containers. A successful ps with
        // no match establishes absence, allowing recovery after a crash.
        File.WriteAllText(Path.Combine(t.Path, "absent"), "");
        SessionRecovery.FinishAbandoned("pen-test-12345678", Path.Combine(t.Path, "runtime"), TimeProvider.System);
        Assert.False(session.IsOpen());
        Assert.False(File.Exists(session.EnvFile));
        // Only a docker session's end checks .git; every session's moves aside a repo in the tree it didn't start with.
        Assert.Equal(!docker, File.Exists(commondir));
        Assert.Equal(docker, File.Exists(commondir + ".pen-quarantine"));
        Assert.False(Directory.Exists(planted));
        Assert.True(File.Exists(Path.Combine(planted + ".pen-quarantine", "HEAD.pen-quarantine")));
        Assert.True(Directory.Exists(session.EventsDir));
    }

    [Fact]
    public void DaemonQueryFailureDoesNotEstablishAbsence()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        using var fake = new FakeDocker(t, "echo 'daemon unavailable' >&2; exit 1\n");
        Assert.Throws<PenException>(() => SessionTeardown.End(session, TimeProvider.System));
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(Path.Combine(t.Path, "repo", ".git", "commondir")));
    }

    /// <summary>
    /// Both removals are tried whichever fails, the agent's first; one that fails (and whose absence ps doesn't
    /// establish) throws once both were tried, naming only it, before Git is checked or the stack stopped.
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("dind")]
    [InlineData("agent")]
    public void BothWritersMustStopBeforeGitCheck(string fail)
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        using var fake = new FakeDocker(t, fail switch
        {
            "dind" => """
                case "$1" in
                  rm) case "$3" in *-dind) exit 1 ;; *) exit 0 ;; esac ;;
                  ps) echo dind-still-present ;;
                  *) exit 99 ;;
                esac
                """,
            "agent" => """
                case "$1" in
                  rm) case "$3" in *-agent) exit 1 ;; *) exit 0 ;; esac ;;
                  ps) echo agent-still-present ;;
                  *) exit 99 ;;
                esac
                """,
            _ => """
                case "$1" in rm|compose) exit 0 ;; *) exit 99 ;; esac
                """,
        });
        if (fail != "none")
        {
            var error = Assert.Throws<PenException>(() => SessionTeardown.End(session, TimeProvider.System));
            Assert.True(File.Exists(Path.Combine(t.Path, "repo", ".git", "commondir")));
            var (failed, removed) = fail == "dind"
                ? (session.DindContainer, session.Container)
                : (session.Container, session.DindContainer);
            Assert.Contains($"couldn't establish that {failed} has stopped", error.Text());
            Assert.DoesNotContain(removed, error.Text());
            Assert.EndsWith($"session {session.Id} is retained for retry by the next pen command here; " +
                "Git has not been checked", error.Text());
            Assert.True(session.IsOpen());
            Assert.True(File.Exists(session.EnvFile));
        }
        else
        {
            SessionTeardown.End(session, TimeProvider.System);
            Assert.False(session.IsOpen());
            Assert.True(File.Exists(Path.Combine(t.Path, "repo", ".git", "commondir.pen-quarantine")));
        }
        var removals = File.ReadAllLines(Path.Combine(t.Path, "calls"))
            .Where(call => call.StartsWith("rm ", StringComparison.Ordinal)).ToList();
        Assert.Equal(["rm -f " + session.Container, "rm -f " + session.DindContainer,
            "rm -f " + session.ProxyDindContainer, "rm -f " + session.ProxyContainer], removals);
        Assert.Equal(fail == "none",
            File.ReadAllLines(Path.Combine(t.Path, "calls")).Any(call => call.StartsWith("compose ", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A fake docker that succeeds at everything, and at each writer removal, compose run and compose down records
    /// whether another process could take each lock: lines "phase lock mode held|free" in probes, the phase being
    /// "rm:container" or "run:project"/"down:project".
    /// </summary>
    private static string ProbingLocks(string runtime, string worktreeLock, string dindLock) => $$"""
        probe() {
          set -- "$1" project ex '{{runtime}}/project.lock' project sh '{{runtime}}/project.lock' \
            worktree ex '{{worktreeLock}}' worktree sh '{{worktreeLock}}' dind ex '{{dindLock}}'
          for lock in '{{runtime}}'/sessions/*/session.lock; do
            [ ! -e "$lock" ] || set -- "$@" "session:$(basename -- "$(dirname -- "$lock")")" sh "$lock"
          done
          python3 -c '
        import fcntl, sys
        args = sys.argv[2:]
        for i in range(0, len(args), 3):
            name, mode, path = args[i:i + 3]
            with open(path, "a") as f:
                try:
                    fcntl.flock(f, (fcntl.LOCK_EX if mode == "ex" else fcntl.LOCK_SH) | fcntl.LOCK_NB)
                    state = "free"
                except OSError:
                    state = "held"
            print(sys.argv[1], name, mode, state)
        ' "$@" >> probes
        }
        case "$1" in
          rm) probe "rm:$3" ;;
          compose)
            project=; previous=; sub=
            for arg; do
              if [ "$previous" = -p ]; then project=$arg; fi
              case "$arg" in run|down) [ -n "$sub" ] || sub=$arg ;; esac
              previous=$arg
            done
            [ -z "$sub" ] || probe "$sub:$project"
            ;;
        esac
        exit 0

        """;

    private static List<string> ReadProbes(TempDir t, string phase) =>
        [.. File.ReadAllLines(Path.Combine(t.Path, "probes"))
            .Where(line => line.StartsWith(phase + " ", StringComparison.Ordinal))
            .Select(line => line[(phase.Length + 1)..])];

    /// <summary>
    /// The live session's project and worktree locks (shared), its dind lock and its own session lock are all held
    /// while it runs, at each writer removal, and at compose down, which comes after the .git check; then released.
    /// </summary>
    [Fact]
    public void ALiveSessionsLocksAreHeldThroughItsTeardownAndCheck()
    {
        using var t = new TempDir();
        var host = t.Host();
        var repo = Git.Repo(t.Sub("repo"));
        var project = Project.Resolve(repo, host);
        var runtime = host.GetRuntimeDir(project.Key);
        var worktreeLock = SessionRegistry.GetWorktreeLockFile(runtime, project.Dir);
        var dindLock = SessionRegistry.GetDindLockFile(runtime, project.Dir);
        using var docker = new FakeDocker(t, ProbingLocks(runtime, worktreeLock, dindLock));
        var run = new SessionRunner(new ProjectContext(host, project, UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, TimeProvider.System);

        Assert.Equal(0, run.Run(new(["true"]) { DockerSource = DockerSource.Flag }));

        var session = new SessionDir(project.Key, Assert.Single(Directory.GetDirectories(Path.Combine(runtime, "sessions"))));
        var phases = File.ReadAllLines(Path.Combine(t.Path, "probes")).Select(line => line.Split(' ')[0]).Distinct().ToList();
        Assert.Equal(["run:" + session.ComposeProject, "rm:" + session.Container, "rm:" + session.DindContainer,
            "rm:" + session.ProxyDindContainer, "rm:" + session.ProxyContainer, "down:" + session.ComposeProject],
            phases);
        foreach (var phase in phases)
        {
            Assert.Equal([
                "project ex held", "project sh free", "worktree ex held", "worktree sh free", "dind ex held",
                $"session:{session.Id} sh held",
            ], ReadProbes(t, phase));
        }
        Assert.False(session.IsOpen());
        foreach (var path in new[] { SessionRegistry.GetProjectLockFile(runtime), worktreeLock, dindLock })
        {
            using var free = FileLock.TryTake(path, exclusive: true);
            Assert.NotNull(free);
        }
    }

    /// <summary>
    /// A SIGTERM during teardown doesn't end Pen: the signal handling spans the session's end. The fake compose down
    /// sends Pen (this process) SIGTERM and waits until the test's own handler has seen it, so the signal is dispatched
    /// while compose down runs; .NET hands every handler registered then the same signal, and since the test's handler
    /// doesn't cancel it, only the session's can keep the process alive. Nothing is left pending once the run returns.
    /// </summary>
    [Fact]
    public void ASigtermDuringTeardownDoesntEndPen()
    {
        using var t = new TempDir();
        var host = t.Host();
        var repo = Git.Repo(t.Sub("repo"));
        var project = Project.Resolve(repo, host);
        var seen = Path.Combine(t.Path, "sigterm-seen");
        using var observer = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => File.WriteAllText(seen, ""));
        using var docker = new FakeDocker(t, $$"""
            case " $* " in *" down "*)
              kill -TERM $PPID
              i=0; while [ ! -e '{{seen}}' ] && [ $i -lt 200 ]; do sleep 0.05; i=$((i+1)); done ;;
            esac
            exit 0

            """);
        var run = new SessionRunner(new ProjectContext(host, project, UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, TimeProvider.System);

        Assert.Equal(0, run.Run(new(["true"])));
        Assert.True(File.Exists(seen), "the SIGTERM was never handled");
        Assert.Contains(" down ", File.ReadAllText(Path.Combine(t.Path, "calls")), StringComparison.Ordinal);
    }

    /// <summary>
    /// An abandoned session is ended holding its session lock, under the locks the command holds at the time: a run's
    /// project and worktree locks shared, pen sign's worktree lock exclusive, pen clean's project lock exclusive.
    /// </summary>
    [Theory]
    [InlineData("run")]
    [InlineData("sign")]
    [InlineData("clean")]
    [InlineData("allow")]
    public void AnAbandonedSessionIsEndedUnderTheCommandsLocks(string command)
    {
        using var t = new TempDir();
        var host = t.Host();
        var repo = Git.Repo(t.Sub("repo"));
        var project = Project.Resolve(repo, host);
        var runtime = host.GetRuntimeDir(project.Key);
        var worktreeLock = SessionRegistry.GetWorktreeLockFile(runtime, project.Dir);
        var dead = new SessionDir(project.Key, Path.Combine(runtime, "sessions", "12345678"));
        Directory.CreateDirectory(dead.Path);
        File.WriteAllText(dead.ComposeFile, "stack");
        File.WriteAllText(dead.EnvFile, $"PROJECT_DIR={repo}\n");
        File.WriteAllText(dead.StartedWithGit, Path.Combine(repo, ".git") + "\n");
        File.WriteAllText(dead.ModulesFile, "");
        ProxyTestFiles.WriteEvents(dead);
        using var docker = new FakeDocker(t,
            ProbingLocks(runtime, worktreeLock, SessionRegistry.GetDindLockFile(runtime, project.Dir)));
        var answers = new Answers(new StringReader("n\n"), IsTerminal: true);

        var output = CapturingStderr(() => Record.Exception(() =>
        {
            switch (command)
            {
                case "run":
                    new SessionRunner(new ProjectContext(host, project, UserConfiguration.Empty, ProjectConfiguration.Empty),
                        answers, RecipeCatalog.Embedded, TimeProvider.System).Run(new(["true"]));
                    break;
                case "sign":
                    new SignCommand(host, project, TimeProvider.System).Run(null);
                    break;
                case "clean":
                    new CleanCommand(host, project, answers, TimeProvider.System).Run();
                    break;
                default:
                    EgressTarget.Resolve(host, new StartDir(repo), global: false).PrepareProjectAndRecover(host, TimeProvider.System);
                    break;
            }
        }));

        Assert.Contains($"ending session {dead.Id}, whose pen exited without ending it", output);
        Assert.False(dead.IsOpen());
        var expected = command switch
        {
            "run" => new[] { "project ex held", "project sh free", "worktree ex held", "worktree sh free" },
            "sign" => ["project ex held", "project sh free", "worktree ex held", "worktree sh held"],
            "clean" => ["project ex held", "project sh held", "worktree ex free", "worktree sh free"],
            _ => [],
        };
        foreach (var phase in new[] { "rm:" + dead.Container, "down:" + dead.ComposeProject })
        {
            var probes = ReadProbes(t, phase);
            Assert.Contains($"session:{dead.Id} sh held", probes);
            foreach (var line in expected)
                Assert.Contains(line, probes);
        }
    }

    /// <summary>
    /// pen clean, pen allow, pen deny (also with --global) and the blocked listing run no git, so an abandoned
    /// session's check that didn't finish only warns: the session stays pending for a check again, no git runs, and
    /// the command does its work.
    /// </summary>
    [Theory]
    [InlineData("clean")]
    [InlineData("allow")]
    [InlineData("allow --global")]
    [InlineData("deny")]
    [InlineData("deny --global")]
    [InlineData("listing")]
    public void AFailedCheckInAnAbandonedSession_OnlyWarns_InCommandsThatRunNoGit(string command)
    {
        using var t = new TempDir();
        var (host, project, dead) = AbandonedInProject(t);
        BreakCheck(dead);
        var (docker, gitCalls) = FakeHost(t, """
            case "$1" in
              rm|compose) exit 0 ;;
              volume)
                case "$2" in
                  inspect) case "$3" in *_home) exit 0 ;; *) exit 1 ;; esac ;;
                  ls|rm) exit 0 ;;
                  *) exit 99 ;;
                esac ;;
              *) exit 99 ;;
            esac

            """);
        using var _ = docker;

        var exit = -1;
        var stdout = "";
        var output = CapturingStderr(() => stdout = CapturingStdout(() => exit = RunCommandWithoutGit(command, host, project)));

        Assert.Equal(0, exit);
        Assert.Contains("git wasn't checked", output);
        Assert.True(dead.IsOpen());
        Assert.True(File.Exists(dead.EndCheckPendingMarker));
        Assert.False(File.Exists(gitCalls));
        switch (command)
        {
            case "clean":
                Assert.Contains($"volume rm {project.Key}_home", File.ReadAllLines(Path.Combine(t.Path, "calls")));
                Assert.Contains($"removed {project.Key}_home", output);
                break;
            case "listing":
                Assert.Contains("blocked.example", stdout);
                break;
            default:
                Assert.Contains("added.example", File.ReadAllText(EgressConfigPath(command, host, project)));
                break;
        }
    }

    /// <summary>
    /// An abandoned session whose writers can't be removed stops pen clean, pen allow, pen deny and the blocked
    /// listing before they change anything, keeping the session for a retry, and no git runs.
    /// </summary>
    [Theory]
    [InlineData("clean")]
    [InlineData("allow")]
    [InlineData("allow --global")]
    [InlineData("deny")]
    [InlineData("deny --global")]
    [InlineData("listing")]
    public void AFailedRemovalInAnAbandonedSession_StopsCommandsThatRunNoGit_BeforeTheyChangeAnything(string command)
    {
        using var t = new TempDir();
        var (host, project, dead) = AbandonedInProject(t);
        var (docker, gitCalls) = FakeHost(t, """
            case "$1" in
              rm) exit 1 ;;
              ps) echo still-present ;;
              *) exit 99 ;;
            esac

            """);
        using var _ = docker;

        var stdout = "";
        PenException? error = null;
        CapturingStderr(() => stdout = CapturingStdout(() =>
            error = Assert.Throws<PenException>(() => RunCommandWithoutGit(command, host, project))));

        Assert.Contains($"session {dead.Id} is retained for retry", error!.Text());
        Assert.True(dead.IsOpen());
        Assert.False(File.Exists(gitCalls));
        Assert.All(File.ReadAllLines(Path.Combine(t.Path, "calls")),
            call => Assert.True(call.StartsWith("rm ", StringComparison.Ordinal) || call.StartsWith("ps ", StringComparison.Ordinal), call));
        Assert.Equal("", stdout);
        if (command is not "clean" and not "listing")
            Assert.False(File.Exists(EgressConfigPath(command, host, project)));
    }

    /// <summary>
    /// An abandoned session whose protected files can't all be restored keeps its files, the good copies among them,
    /// through pen clean, pen allow, pen deny and the blocked listing, and no git runs; the next recovery, once the
    /// way is clear, restores them.
    /// </summary>
    [Theory]
    [InlineData("clean")]
    [InlineData("allow")]
    [InlineData("allow --global")]
    [InlineData("deny")]
    [InlineData("deny --global")]
    [InlineData("listing")]
    public void AnIncompleteRestoreInAnAbandonedSession_KeepsItsFiles_InCommandsThatRunNoGit(string command)
    {
        using var t = new TempDir();
        var (host, project, dead) = AbandonedInProject(t);
        ProtectedFiles.Save(dead, new MountPlanner(project.Dir, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan(), project.Dir, [], []);
        var config = Path.Combine(project.Dir, ".git", "config");
        var original = File.ReadAllText(config);
        File.AppendAllText(config, "[core]\n fsmonitor = /evil\n");
        var git = Path.GetDirectoryName(config)!;
        var runtime = host.GetRuntimeDir(project.Key);
        var (docker, gitCalls) = FakeHost(t, """
            case "$1" in
              rm|compose) exit 0 ;;
              volume)
                case "$2" in
                  inspect) case "$3" in *_home) exit 0 ;; *) exit 1 ;; esac ;;
                  ls|rm) exit 0 ;;
                  *) exit 99 ;;
                esac ;;
              *) exit 99 ;;
            esac

            """);
        using var _ = docker;

        File.SetUnixFileMode(git, UnixFileMode.None);
        try
        {
            var exit = -1;
            var output = CapturingStderr(() => CapturingStdout(() => exit = RunCommandWithoutGit(command, host, project)));

            Assert.Equal(0, exit);
            Assert.Contains("good copies", output);
            Assert.True(dead.IsOpen());
            Assert.True(File.Exists(dead.ProtectedManifest));
            Assert.True(Directory.Exists(dead.ProtectedDir));
            Assert.False(File.Exists(gitCalls));
            CapturingStderr(() =>
                Assert.False(SessionRecovery.FinishAbandoned(project.Key, runtime, TimeProvider.System).EveryCheckFinished));
        }
        finally { File.SetUnixFileMode(git, (UnixFileMode)0b111_101_101); }

        CapturingStderr(() =>
            Assert.True(SessionRecovery.FinishAbandoned(project.Key, runtime, TimeProvider.System).EveryCheckFinished));
        Assert.False(dead.IsOpen());
        Assert.Equal(original, File.ReadAllText(config));
        Assert.DoesNotContain("fsmonitor", File.ReadAllText(config));
    }

    /// <summary>
    /// A repo with an abandoned docker session in its runtime dir, which blocked blocked.example; no user config.toml
    /// yet.
    /// </summary>
    private static (HostEnv Host, Project Project, SessionDir Dead) AbandonedInProject(TempDir t)
    {
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var repo = Git.Repo(t.Sub("repo"));
        var project = Project.Resolve(repo, host);
        var dead = new SessionDir(project.Key, Path.Combine(host.GetRuntimeDir(project.Key), "sessions", "12345678"));
        Directory.CreateDirectory(dead.Path);
        File.WriteAllText(dead.ComposeFile, "stack");
        File.WriteAllText(dead.EnvFile, $"PROJECT_DIR={repo}\n");
        File.WriteAllText(dead.StartedWithGit, Path.Combine(repo, ".git") + "\n");
        File.WriteAllText(dead.ModulesFile, "");
        File.WriteAllText(dead.DockerMarker, "");
        ProxyTestFiles.WriteEvents(dead,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "blocked.example", Pen.Shared.Control.EgressReason.NotAllowed));
        return (host, project, dead);
    }

    private static int RunCommandWithoutGit(string command, HostEnv host, Project project)
    {
        var startDir = new StartDir(project.Dir);
        var catalog = RecipeCatalog.Embedded;
        var clock = TimeProvider.System;
        return command switch
        {
            "clean" => new CleanCommand(host, project, new Answers(new StringReader("y\n"), IsTerminal: true), clock).Run(),
            "allow" => new AllowCommand(host, startDir, catalog, clock).Run(["added.example"], global: false),
            "allow --global" => new AllowCommand(host, startDir, catalog, clock).Run(["added.example"], global: true),
            "deny" => new DenyCommand(host, startDir, catalog, clock).Run(["added.example"], global: false),
            "deny --global" => new DenyCommand(host, startDir, catalog, clock).Run(["added.example"], global: true),
            "listing" => new AllowCommand(host, startDir, catalog, clock).ListBlocked(
                new ProjectContext(host, project, UserConfiguration.Empty, ProjectConfiguration.Empty)),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
    }

    private static string EgressConfigPath(string command, HostEnv host, Project project) =>
        command.EndsWith("--global", StringComparison.Ordinal) ? host.UserConfigPath : project.ProjectConfigPath;

    private static string CapturingStdout(Action action)
    {
        var stdout = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try { action(); }
        finally { Console.SetOut(stdout); }
        return captured.ToString();
    }

    /// <summary>
    /// A session without the tools, tool-domains or modules records still ends: checked, reminded, its files deleted,
    /// and what it blocked reported against the policy in its proxy.json.
    /// </summary>
    [Fact]
    public void ASessionWithoutToolOrModuleRecords_Ends()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        File.Delete(session.ModulesFile);
        foreach (var record in new[] { session.ToolsFile, session.ToolDomainsFile })
            Assert.False(File.Exists(record));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-02T10:00:00Z", "blocked.example", Pen.Shared.Control.EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-02T10:00:01Z", "github.com", Pen.Shared.Control.EgressReason.NotAllowed));
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        var result = default(SessionEndResult);
        var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));

        Assert.True(result.CheckFinished);
        Assert.Equal(repo, result.ReminderDir);
        Assert.Single(RepoGitCalls(gitCalls));
        var blocked = Assert.Single(output.Split('\n'), line => line.Contains("blocked.example", StringComparison.Ordinal));
        Assert.Contains("pen allow", blocked);
        Assert.DoesNotContain("github.com", blocked);
        Assert.False(session.IsOpen());
        Assert.Equal([session.EventsDir], Directory.EnumerateFileSystemEntries(session.Path));
    }

    /// <summary>
    /// A writer removal that fails in one abandoned session stops the batch, with that session retained, before any
    /// reminder: whichever order the sessions are listed in.
    /// </summary>
    [Theory]
    [InlineData("12345678")]
    [InlineData("99999999")]
    public void AFailedRemovalInOneAbandonedSession_StopsTheBatchBeforeAnyReminder(string failing)
    {
        using var t = new TempDir();
        var first = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var second = Another(t, "99999999");
        var (docker, gitCalls) = FakeHost(t, $$"""
            case "$1" in
              rm) case "$3" in *-{{failing}}-agent) exit 1 ;; *) exit 0 ;; esac ;;
              ps) echo still-present ;;
              compose) exit 0 ;;
              *) exit 99 ;;
            esac

            """);
        using var _ = docker;

        var error = Assert.Throws<PenException>(() =>
            SessionRecovery.FinishAbandoned("pen-test-12345678", Path.Combine(t.Path, "runtime"), TimeProvider.System));

        Assert.Contains($"session {failing} is retained for retry", error.Text());
        Assert.True((failing == first.Id ? first : second).IsOpen());
        Assert.False(File.Exists(gitCalls));
    }

    /// <summary>
    /// A compose down that fails leaves the stack, so the files stay for a retry: whether docker can't be started once
    /// the agent is removed (the first rm replaces the fake with a file that can't be run), or compose down starts and
    /// exits non-zero (once).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedStackStop_RetainsTheFilesForARetry(bool startsButExitsNonZero)
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        var docker = Path.Combine(t.Path, "bin", "docker");
        using var fake = new FakeDocker(t, startsButExitsNonZero ? """
            case "$1" in
              rm) exit 0 ;;
              compose)
                if [ ! -f failed ]; then
                  : > failed
                  echo boom >&2
                  exit 1
                fi
                ;;
              *) exit 99 ;;
            esac
            """ : """
            case "$1" in
              rm)
                # Once the last writer, the proxy, is removed.
                case "$3" in *-proxy)
                  if [ ! -f broken ]; then
                    : > broken
                    printf 'not a program\n' > bin/unrunnable; chmod 755 bin/unrunnable; mv bin/unrunnable bin/docker
                  fi
                  ;;
                esac
                ;;
              compose) exit 0 ;;
              *) exit 99 ;;
            esac
            """);
        var working = File.ReadAllText(docker);

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        if (startsButExitsNonZero)
        {
            Assert.Contains($"stopping session {session.Id}'s stack failed: boom (it will be retried", output);
        }
        else
        {
            Assert.Contains($"stopping session {session.Id}'s stack failed: can't run docker: ", output);
            Assert.DoesNotContain("compose", File.ReadAllText(Path.Combine(t.Path, "calls")));
        }
        Assert.Contains("(it will be retried by the next pen command here)", output);
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(session.EnvFile));
        Assert.True(File.Exists(session.ModulesFile));
        // The check ran before the stack was stopped, now that the agent is gone.
        Assert.True(File.Exists(Path.Combine(t.Path, "repo", ".git", "commondir.pen-quarantine")));

        File.WriteAllText(docker, working);
        SessionRecovery.FinishAbandoned("pen-test-12345678", Path.Combine(t.Path, "runtime"), TimeProvider.System);
        Assert.False(session.IsOpen());
        Assert.False(File.Exists(session.EnvFile));
        Assert.Contains("compose", File.ReadAllText(Path.Combine(t.Path, "calls")));
    }

    /// <summary>
    /// The stack's compose down removes its volumes too, a docker session's shared /tmp and /var/tmp, before the
    /// session's files go.
    /// </summary>
    [Fact]
    public void TheStacksDown_RemovesItsVolumes()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        using var fake = new FakeDocker(t, """case "$1" in rm|compose) exit 0 ;; *) exit 99 ;; esac""" + "\n");

        CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        var down = Assert.Single(
            File.ReadAllLines(Path.Combine(t.Path, "calls")),
            call => call.StartsWith("compose ", StringComparison.Ordinal));
        Assert.EndsWith($" -p {session.ComposeProject} down -t 1 --remove-orphans -v", down);
        Assert.False(session.IsOpen());
    }

    [Fact]
    public void TheEndListsBlockedHostsFromBothEventLogFiles_AndKeepsThem()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        ProxyTestFiles.WriteEventFile(session, Pen.Shared.Control.EventLogFiles.Previous,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "old.example", Pen.Shared.Control.EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-01T10:00:01Z", "both.example", Pen.Shared.Control.EgressReason.NotAllowed));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-02T10:00:00Z", "both.example", Pen.Shared.Control.EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-02T10:00:01Z", "new.example", Pen.Shared.Control.EgressReason.NotAllowed));
        var (docker, _) = FakeHost(t);
        using var _ = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.Contains("old.example both.example new.example", output);
        Assert.False(session.IsOpen());
        Assert.True(File.Exists(Path.Combine(session.EventsDir, Pen.Shared.Control.EventLogFiles.Current)));
        Assert.True(File.Exists(Path.Combine(session.EventsDir, Pen.Shared.Control.EventLogFiles.Previous)));
    }

    /// <summary>
    /// The end's tripwire names a repo the agent made in the sandbox home its record names, after the .git check, and
    /// leaves it there: other sessions may be using the home.
    /// </summary>
    /// <summary>
    /// The end lists what the proxy's watcher moved aside and couldn't, from its event log, with the way to put each
    /// back, in an end recovery runs as in a live one; one whose watcher moved nothing says nothing of it.
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void TheEndListsWhatTheWatcherMovedAside_AndNothingWhenItMovedNothing(bool docker, bool recovered, bool moves)
    {
        using var t = new TempDir();
        var session = Create(t, docker);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        if (moves)
        {
            ProxyTestFiles.WriteEvents(session,
                ProxyTestFiles.Moved(repo, "sub/.git", "sub/.git.pen-quarantine"),
                ProxyTestFiles.NotMoved(repo, "stuck/.git", "permission was denied"));
        }
        var (fake, _) = FakeHost(t);
        using var _ = fake;

        var output = CapturingStderr(() =>
        {
            if (recovered)
                SessionRecovery.FinishAbandoned("pen-test-12345678", Path.Combine(t.Path, "runtime"), TimeProvider.System);
            else
                SessionTeardown.End(session, TimeProvider.System);
        });

        Assert.False(session.IsOpen());
        if (!moves)
        {
            Assert.DoesNotContain("moved aside", output);
            Assert.DoesNotContain("pen-quarantine", output);
            return;
        }
        Assert.Contains("pen: warning: while the session ran, the proxy found 2 repos the sandbox made in the project, " +
            "and moved aside those it could, so git on this machine doesn't use them.", output);
        Assert.Contains($"{repo}/sub/.git → {repo}/sub/.git.pen-quarantine", output);
        Assert.Contains($"{repo}/stuck/.git couldn't be moved: permission was denied", output);
        Assert.Contains($"mv -n '{repo}/sub/.git.pen-quarantine' '{repo}/sub/.git'", output);
    }

    [Fact]
    public void ARepoInTheSandboxHome_IsNamedAtTheEnd_AndLeftThere()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var home = t.Sub("state", "home");
        var repo = Path.Combine(t.Sub("state", "home", ".claude", "plugins", "x"), ".git");
        Directory.CreateDirectory(repo);
        File.AppendAllText(session.EnvFile, $"PEN_HOME={home}\n");
        var (docker, _) = FakeHost(t);
        using var _ = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.Contains($"pen: warning: the sandbox home {home} has Git repos the agent may have made:\n"
            + "  .claude/plugins/x/.git\n", output);
        Assert.True(Directory.Exists(repo));
        Assert.False(session.IsOpen());
    }

    [Fact]
    public void TheEndListsDeniedHostsApart_WithNoPenAllowForThem()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        ProxyTestFiles.WriteConfig(session, new([], open: true, deny: ["gist.github.com"], toolDomains: []));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-02T10:00:00Z", "gist.github.com", Pen.Shared.Control.EgressReason.Denied),
            ProxyTestFiles.Event("2026-11-02T10:00:01Z", "example.org", Pen.Shared.Control.EgressReason.OpenEgress,
                Pen.Shared.Control.EgressOutcome.Allowed),
            ProxyTestFiles.Event("2026-11-02T10:00:02Z", "1.1.1.1", Pen.Shared.Control.EgressReason.IpLiteral));
        var (docker, _) = FakeHost(t);
        using var _ = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.Contains("pen: denied by config: gist.github.com\n", output);
        Assert.Contains("pen: blocked (raw IP, private address, unresolvable name, another port or blocked earlier): 1.1.1.1\n",
            output);
        Assert.DoesNotContain("pen allow", output);
        Assert.DoesNotContain("example.org", output);
    }

    [Fact]
    public void ReadEgress_ReadsThePolicyInProxyJson()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        ProxyTestFiles.WriteConfig(session, new(["github.com", "127.0.0.1.nip.io"], open: true, deny: [], ["github.com"]));
        var egress = session.ReadEgress();
        Assert.True(egress.IsOpen);
        Assert.Equal(["github.com", "127.0.0.1.nip.io"], egress.NamedAllow);
        Assert.Empty(egress.Deny);
        Assert.Equal(["github.com"], egress.ToolDomains);

        ProxyTestFiles.WriteConfig(session, new(["github.com", "127.0.0.1.nip.io"], open: false, deny: ["gist.github.com"], []), revision: 2);
        egress = session.ReadEgress();
        Assert.False(egress.IsOpen);
        Assert.Equal(["github.com", "127.0.0.1.nip.io"], egress.Allow);
        Assert.Equal(["gist.github.com"], egress.Deny);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"Features":[],"Egress":{"ListenAddress":"internal"},"Events":{"Directory":"/e"},"Policy":{"Revision":1,"NamedAllow":["github.com","*"],"Open":false,"Deny":[],"ToolDomains":[]}}""")]
    public void ReadEgress_WithAMissingOrDamagedProxyJson_AllowsAndDeniesNothing(string text)
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        if (text.Length == 0)
            File.Delete(session.ProxyConfigPath);
        else
            File.WriteAllText(session.ProxyConfigPath, text);
        var egress = session.ReadEgress();
        Assert.Empty(egress.NamedAllow);
        Assert.Empty(egress.Deny);
        Assert.False(egress.IsOpen);
    }

    [Fact]
    public void TheEndInOpenEgressWithNoDeny_GroupsWhatsBlocked_AndLeavesOutWhatsAllowedByName()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        ProxyTestFiles.WriteConfig(session, new(["github.com", "127.0.0.1.nip.io"], open: true, deny: [], toolDomains: []));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-02T10:00:00Z", "localhost", Pen.Shared.Control.EgressReason.PrivateAddress),
            ProxyTestFiles.Event("2026-11-02T10:00:01Z", "127.0.0.1.nip.io", Pen.Shared.Control.EgressReason.PrivateAddress),
            ProxyTestFiles.Event("2026-11-02T10:00:02Z", "nx.invalid", Pen.Shared.Control.EgressReason.Unresolved, port: 80));
        var (docker, _) = FakeHost(t);
        using var _ = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        // Without the open-egress read, this would be the plain blocked line offering pen allow.
        Assert.Contains(
            "pen: blocked (raw IP, private address, unresolvable name, another port or blocked earlier): localhost, nx.invalid\n",
            output);
        Assert.DoesNotContain("pen allow", output);
        Assert.DoesNotContain("nip.io", output);
    }

    /// <summary>Docker that succeeds (or runs <paramref name="dockerBody"/>), and a git that logs its calls, says commit.gpgsign is on, so a reminder goes on to call git in the repo, and lists no config, so HostGit's listing of hooks before each call finds none.</summary>
    private static (FakeDocker Docker, string GitCalls) FakeHost(TempDir t, string? dockerBody = null)
    {
        var fake = new FakeDocker(t, dockerBody ?? """case "$1" in rm|compose) exit 0 ;; *) exit 99 ;; esac""" + "\n");
        var git = Path.Combine(t.Path, "bin", "git");
        var calls = Path.Combine(t.Path, "git-calls");
        File.WriteAllText(git, $"#!/bin/sh\nprintf '%s\\n' \"$*\" >> '{calls}'\ncase \"$*\" in *commit.gpgsign*) echo true; exit 0 ;; *config\\ -z\\ --list) exit 0 ;; esac\nexit 1\n");
        File.SetUnixFileMode(git, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (fake, calls);
    }

    /// <summary>Makes the session's record of its git state unreadable, which stops the check. Deleting it needs only the dir's mode.</summary>
    private static void BreakCheck(SessionDir session) =>
        File.SetUnixFileMode(session.StartedWithGit, UnixFileMode.None);

    private static string CapturingStderr(Action action)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try { action(); }
        finally { Console.SetError(stderr); }
        return captured.ToString();
    }

    /// <summary>A session as Create makes it, without the planted commondir, whose saved config has since changed or gone.</summary>
    private static (SessionDir Session, string Config) WithProtectedConfig(TempDir t)
    {
        var session = Create(t, docker: true);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        ProtectedFiles.Save(session, new MountPlanner(repo, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan(), repo, [], []);
        return (session, Path.Combine(repo, ".git", "config"));
    }

    [Fact]
    public void AChangedProtectedFile_IsRestoredWithAWarning_ItsCopiesRemoved_AndNoGitRuns()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        var original = File.ReadAllText(config);
        File.AppendAllText(config, "[core]\n fsmonitor = /evil\n");
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        var output = CapturingStderr(() => SessionRunner.EndAndRemind(session, TimeProvider.System));

        Assert.Equal(original, File.ReadAllText(config));
        Assert.Contains("pen: warning: this session left git files", output);
        Assert.Contains("config.pen-quarantine", output);
        Assert.False(Directory.Exists(session.ProtectedDir));
        Assert.Empty(RepoGitCalls(gitCalls));
    }

    [Fact]
    public void ADeletedProtectedFile_IsReported_AndNoGitRuns()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        File.Delete(config);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        var output = CapturingStderr(() => SessionRunner.EndAndRemind(session, TimeProvider.System));

        Assert.True(File.Exists(config));
        Assert.Contains(".git/config: it was deleted", output.Replace(t.Path + "/repo/", "", StringComparison.Ordinal));
        Assert.Empty(RepoGitCalls(gitCalls));
    }

    [Fact]
    public void ARestoreThatCantFinish_KeepsTheSessionsFiles_AndTheNextEndCompletesIt()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        var original = File.ReadAllText(config);
        File.AppendAllText(config, "[core]\n fsmonitor = /evil\n");
        var git = Path.GetDirectoryName(config)!;
        File.SetUnixFileMode(git, UnixFileMode.None);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;
        try
        {
            SessionEndResult result = default;
            var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));
            Assert.False(result.CheckFinished);
            Assert.Contains("good copies", output);
            Assert.True(session.IsOpen());
            Assert.True(File.Exists(session.ProtectedManifest));
            Assert.False(SessionRecovery.FinishAbandoned("pen-test-12345678", Path.Combine(t.Path, "runtime"), TimeProvider.System).EveryCheckFinished);
        }
        finally { File.SetUnixFileMode(git, (UnixFileMode)0b111_101_101); }

        Assert.True(SessionRecovery.FinishAbandoned("pen-test-12345678", Path.Combine(t.Path, "runtime"), TimeProvider.System).EveryCheckFinished);
        Assert.False(session.IsOpen());
        Assert.Equal(original, File.ReadAllText(config));
    }

    /// <summary>The way out Pen prints, run as printed (with Pen's retry, which is what pen true does first), after chmod 000 and a plant.</summary>
    [Fact]
    public void Replay_ThePrintedWayOutAfterChmod000_RestoresTheOriginal()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        var repo = Path.Combine(t.Path, "repo");
        var original = File.ReadAllText(config);
        var marker = Path.Combine(t.Path, "ran");
        var hook = Path.Combine(t.Path, "hook.sh");
        File.WriteAllText(hook, $"#!/bin/sh\ntouch '{marker}'\n");
        File.SetUnixFileMode(hook, (UnixFileMode)0b111_101_101);
        File.AppendAllText(config, $"[core]\n fsmonitor = {hook}\n");
        var git = Path.GetDirectoryName(config)!;
        File.SetUnixFileMode(git, UnixFileMode.None);
        var (docker, _) = FakeHost(t);
        using var _d = docker;
        string output;
        try { output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System)); }
        catch { File.SetUnixFileMode(git, (UnixFileMode)0b111_101_101); throw; }

        var runtime = Path.Combine(t.Path, "runtime");
        Assert.True(session.IsOpen());
        var marked = "as one line: ";
        var line = output.Split('\n').Single(l => l.Contains(marked, StringComparison.Ordinal));
        var command = line[(line.IndexOf(marked, StringComparison.Ordinal) + marked.Length)..];
        Assert.EndsWith(" && " + GitCheckWording.RetryCommand, command);
        Assert.True(output.IndexOf(marked, StringComparison.Ordinal) < output.IndexOf("rm -r", StringComparison.Ordinal));
        Assert.Contains("discards them", output);
        Assert.Contains(session.ProtectedDir, output);

        // pen, here, is what its retry starts with.
        var pen = Path.Combine(t.Path, "bin", "pen");
        File.WriteAllText(pen, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(pen, (UnixFileMode)0b111_101_101);
        var sh = Process.RunAndCaptureText(new ProcessStartInfo("sh", ["-c", command]) { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.Equal(0, sh.ExitStatus.ExitCode);
        Assert.True(SessionRecovery.FinishAbandoned("pen-test-12345678", runtime, TimeProvider.System).EveryCheckFinished);

        Assert.False(session.IsOpen());
        Assert.Equal(original, File.ReadAllText(config));
        File.Delete(Path.Combine(t.Path, "bin", "git")); // the real one, from here
        Git.Run(repo, "status");
        Assert.False(File.Exists(marker), "the planted fsmonitor ran");
    }

    /// <summary>A protected file the agent replaced by a directory: the printed command puts the directory back at the file's path.</summary>
    [Fact]
    public void Replay_ThePrintedWayOutForAProtectedFileReplacedByADirectory_PutsTheDirectoryBack()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        var original = File.ReadAllText(config);
        File.Delete(config);
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "inside"), "kept\n");
        var (docker, _) = FakeHost(t);
        using var _d = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.Equal(original, File.ReadAllText(config));
        const string marked = "rm -f ";
        var line = output.Split('\n').Single(l => l.Contains(marked, StringComparison.Ordinal));
        var command = line[line.IndexOf(marked, StringComparison.Ordinal)..];
        Assert.Equal($"rm -f '{config}' && mv -n '{config}.pen-quarantine' '{config}'", command);
        var sh = Process.RunAndCaptureText(new ProcessStartInfo("sh", ["-c", command]) { RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.Equal(0, sh.ExitStatus.ExitCode);
        Assert.Equal("kept\n", File.ReadAllText(Path.Combine(config, "inside")));
        Assert.False(Directory.Exists(config + ".pen-quarantine"));
    }

    [Fact]
    public void AProjectDirThatCantBeEntered_IsAFailure_NotAFileReportedRemoved()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        File.AppendAllText(config, "# planted\n");
        var repo = Path.Combine(t.Path, "repo");
        var (docker, _) = FakeHost(t);
        using var _d = docker;
        File.SetUnixFileMode(repo, UnixFileMode.None);
        try
        {
            var check = GitCheck.RunAtSessionEnd(repo, session);
            Assert.True(check.RestoreIncomplete);
            Assert.NotNull(check.Failure);
            Assert.Contains(repo, check.RestoreBlocked);
            Assert.Empty(check.Restored);
            Assert.True(File.Exists(session.ProtectedManifest));
        }
        finally { File.SetUnixFileMode(repo, (UnixFileMode)0b111_101_101); }
    }

    /// <summary>In a linked worktree whose .git file was forged, its own dir no longer resolves to the session's key: the printed command must go to the main checkout.</summary>
    [Fact]
    public void Replay_ThePrintedWayOutFromALinkedWorktree_RunsPenInTheMainCheckout()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var wt = Path.Combine(t.Path, "w t");
        Git.Run(repo, "worktree", "add", "-q", "-b", "wt", wt);
        var gitFile = Path.Combine(wt, ".git");
        var original = File.ReadAllText(gitFile);
        var key = Project.ComputeKey(repo);
        var runtime = t.Sub("runtime");
        ProjectRuntime.WriteProjectDir(runtime, repo);
        var session = new SessionDir(key, t.Sub("runtime", "sessions", "12345678"));
        File.WriteAllText(session.ComposeFile, "stack");
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={wt}\n");
        File.WriteAllText(session.StartedWithGit, Path.Combine(repo, ".git") + "\n");
        File.WriteAllText(session.ModulesFile, "");
        File.WriteAllText(session.DockerMarker, "");
        ProxyTestFiles.WriteEvents(session);
        ProtectedFiles.Save(session, new MountPlanner(wt, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan(), wt, [], []);

        File.WriteAllText(gitFile, "gitdir: /forged\n");
        File.SetUnixFileMode(wt, UnixFileMode.None);
        var host = new HostEnv(t.Sub("home"), 501, 20, "/nuget");
        var (docker, _) = FakeHost(t);
        using var _d = docker;
        string output;
        try { output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System)); }
        catch { File.SetUnixFileMode(wt, (UnixFileMode)0b111_101_101); throw; }
        Assert.True(session.IsOpen());

        const string marked = "as one line: ";
        var line = output.Split('\n').Single(l => l.Contains(marked, StringComparison.Ordinal));
        var command = line[(line.IndexOf(marked, StringComparison.Ordinal) + marked.Length)..];
        var where = Path.Combine(t.Path, "pen-ran-in");
        var pen = Path.Combine(t.Path, "bin", "pen");
        File.WriteAllText(pen, $"#!/bin/sh\npwd -P > '{where}'\n");
        File.SetUnixFileMode(pen, (UnixFileMode)0b111_101_101);
        var sh = Process.RunAndCaptureText(new ProcessStartInfo("sh", ["-c", command]) { WorkingDirectory = t.Path, RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.Equal(0, sh.ExitStatus.ExitCode);

        // pen, there, finds this session by its key, and starts by finishing it.
        var ranIn = File.ReadAllText(where).TrimEnd('\n');
        Assert.Equal(repo, ranIn);
        Assert.Equal(key, Project.Resolve(ranIn, host).Key);
        Assert.True(SessionRecovery.FinishAbandoned(key, runtime, TimeProvider.System).EveryCheckFinished);
        Assert.Equal(original, File.ReadAllText(gitFile));
        Assert.False(session.IsOpen());
    }

    [Fact]
    public void AProjectDirThatsGone_IsAFailure_AndNoReminderRuns()
    {
        using var t = new TempDir();
        var (session, _) = WithProtectedConfig(t);
        var repo = Path.Combine(t.Path, "repo");
        Directory.Move(repo, repo + "-moved");
        var (docker, gitCalls) = FakeHost(t);
        using var _d = docker;
        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));
        Assert.False(result.CheckFinished);
        Assert.Contains("isn't there any more", output);
        Assert.Empty(RepoGitCalls(gitCalls));
    }

    [Fact]
    public void AParentThatCantBeEntered_IsAFailure_AndNamesTheParent()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("holder", "p"));
        var holder = Path.Combine(t.Path, "holder");
        var check = default(CheckResult);
        var inner = repo;
        var innerSession = new SessionDir("k", t.Sub("runtime2", "sessions", "1"));
        File.WriteAllText(innerSession.StartedWithGit, Path.Combine(inner, ".git") + "\n");
        File.WriteAllText(innerSession.ModulesFile, "");
        ProtectedFiles.Save(innerSession, new MountPlanner(inner, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan(), inner, [], []);
        File.SetUnixFileMode(holder, UnixFileMode.None);
        try { check = GitCheck.RunAtSessionEnd(inner, innerSession); }
        finally { File.SetUnixFileMode(holder, (UnixFileMode)0b111_101_101); }
        Assert.True(check.RestoreIncomplete);
        Assert.NotNull(check.Failure);
        Assert.Contains(holder, check.RestoreBlocked);
        Assert.Empty(check.Restored);
        Assert.True(File.Exists(innerSession.ProtectedManifest));
    }

    [Fact]
    public void TheWayOut_QuotesAndSanitizesPaths()
    {
        var advice = GitCheckWording.KeptCopiesAdvice(new SessionDir("k", "/s/x\u001b[2Jy"), ["/p/a b'\n\u001b[2J"]).Format(MessageLevel.Note);
        Assert.DoesNotContain('\u001b', advice);
        Assert.Contains("printf", advice);
        var plain = GitCheckWording.KeptCopiesAdvice(new SessionDir("k", "/s/1"), ["/p/a b"]).Format(MessageLevel.Note);
        Assert.Contains("chmod u+rwx '/p/a b' && pen true", plain);
        Assert.Contains("deal with what's named above", GitCheckWording.KeptCopiesAdvice(new SessionDir("k", "/s/1"), []).Format(MessageLevel.Note));
    }

    [Fact]
    public void AnUnreadableRecordOfTheSessionsGit_KeepsItsCopiesToo()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        File.AppendAllText(config, "# changed\n");
        var (docker, _) = FakeHost(t);
        using var __ = docker;
        BreakCheck(session);
        var result = default(SessionEndResult);
        CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));
        Assert.False(result.CheckFinished);
        Assert.True(File.Exists(session.ProtectedManifest));
        Assert.True(session.IsOpen());
    }

    [Fact]
    public void ADamagedSessionEnv_KeepsTheCopies()
    {
        using var t = new TempDir();
        var (session, _) = WithProtectedConfig(t);
        File.WriteAllText(session.EnvFile, "");
        var (docker, _) = FakeHost(t);
        using var __ = docker;
        var result = default(SessionEndResult);
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));
        Assert.False(result.CheckFinished);
        Assert.True(result.EndCheckPending);
        Assert.Contains($"Once you've dealt with the copies pen kept, end the session with rm -r {Shell.Quote(session.Path)}", output);
        Assert.Contains($"Compare the copies in {Shell.Quote(session.ProtectedDir)}", output);
        Assert.DoesNotContain("checks Git again", output);
        Assert.DoesNotContain("good copies", output);
        Assert.True(File.Exists(session.ProtectedManifest));
    }

    [Fact]
    public void ACleanCheckRunsTheReminder_SoTheFakeGitSeesIt()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;
        Assert.True(SessionRunner.EndAndRemind(session, TimeProvider.System).CheckFinished);
        Assert.Single(RepoGitCalls(gitCalls));
    }

    /// <summary>The git calls in the repo, without the listing of hooks HostGit makes before each.</summary>
    private static List<string> RepoGitCalls(string gitCalls) =>
        File.Exists(gitCalls)
            ? File.ReadAllLines(gitCalls).Where(c => c.StartsWith("-C ", StringComparison.Ordinal) && !c.EndsWith(" config -z --list", StringComparison.Ordinal)).ToList()
            : [];

    /// <summary>A second dead docker session in the repo <see cref="Create"/> made.</summary>
    private static SessionDir Another(TempDir t, string id)
    {
        var repo = Path.Combine(t.Path, "repo");
        var session = new SessionDir("pen-test-12345678", t.Sub("runtime", "sessions", id));
        File.WriteAllText(session.ComposeFile, "stack");
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={repo}\n");
        File.WriteAllText(session.StartedWithGit, Path.Combine(repo, ".git") + "\n");
        File.WriteAllText(session.ModulesFile, "");
        File.WriteAllText(session.DockerMarker, "");
        ProxyTestFiles.WriteEvents(session);
        return session;
    }

    /// <summary>
    /// A session without Docker-in-Docker ends with no .git check, whose hazards the git filter refused as they were
    /// made: what the check would move aside stays, with no warning, and the session's end gives the signing reminder.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_EndsWithoutCheckingGit_AndGivesTheReminder()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));

        Assert.Equal(new SessionEndResult(CheckFinished: true, repo), result);
        Assert.True(File.Exists(Path.Combine(repo, ".git", "commondir")));
        Assert.DoesNotContain("warning", output);
        Assert.False(session.IsOpen());
        Assert.NotEmpty(RepoGitCalls(gitCalls));
    }

    /// <summary>
    /// A session without Docker-in-Docker ends by moving aside each repo in the project's tree it didn't start with, as
    /// its watcher would have: a .git made while the proxy was stopped, and a bare repo's layout in a directory that
    /// was there already. The project's own .git and worktree, a submodule's checkout, the clone it served while it's
    /// the same directory and a linked worktree's .git file holding what it held stay. It warns, saying a repo made on
    /// the host is moved too, and gives no reminder.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_MovesAsideTheReposInTheTreeItDidntStartWith()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        Git.Run(repo, "worktree", "add", "-q", Path.Combine(repo, "wt"));
        var lib = Git.Repo(t.Sub("lib"));
        Git.Run(repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", lib, "deps/lib");
        var clone = Git.Repo(t.Sub("repo", "clone"));
        var outside = Git.Repo(t.Sub("outside"));
        Git.Run(outside, "worktree", "add", "-q", Path.Combine(repo, "linked"));
        var linkedGitFile = Path.Combine(repo, "linked", ".git");
        session.WriteServedRepos([Pin(Path.Combine(clone, ".git"))]);
        File.WriteAllText(session.ServedWorktreesFile, $"{linkedGitFile}\0{File.ReadAllText(linkedGitFile)}\0");
        var planted = Git.Repo(t.Sub("repo", "sub"));
        Git.Run(planted, "config", "core.fsmonitor", "touch marker");
        var src = t.Sub("repo", "src");
        Directory.CreateDirectory(Path.Combine(src, "objects"));
        Directory.CreateDirectory(Path.Combine(src, "refs"));
        File.WriteAllText(Path.Combine(src, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(src, "config"), "[core]\n\tworktree = ..\n\tfsmonitor = touch marker\n");
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));

        Assert.Equal(new SessionEndResult(CheckFinished: true, ReminderDir: null), result);
        Assert.False(Directory.Exists(Path.Combine(planted, ".git")));
        Assert.True(File.Exists(Path.Combine(planted, ".git.pen-quarantine", "HEAD.pen-quarantine")));
        Assert.False(File.Exists(Path.Combine(src, "HEAD")));
        Assert.True(File.Exists(Path.Combine(src, "HEAD.pen-quarantine")));
        Assert.True(Directory.Exists(Path.Combine(repo, ".git")));
        Assert.True(File.Exists(Path.Combine(repo, "wt", ".git")));
        Assert.True(File.Exists(Path.Combine(repo, "deps", "lib", ".git")));
        Assert.True(Directory.Exists(Path.Combine(clone, ".git")));
        Assert.True(File.Exists(linkedGitFile));
        Assert.Contains("this session left git files", output);
        Assert.Contains("sub/.git → sub/.git.pen-quarantine", output);
        Assert.Contains("src/HEAD → src/HEAD.pen-quarantine", output);
        Assert.Contains("can't tell a repo made on this machine while the session ran", output);
        Assert.DoesNotContain("clone/", output);
        Assert.DoesNotContain("linked/", output);
        Assert.Empty(RepoGitCalls(gitCalls));
        Assert.False(session.IsOpen());
    }

    /// <summary>
    /// The end matches every spelling of .git the proxy's watcher does (<see cref="Pen.Shared.Git.DotGit"/>): a .git
    /// with a code point HFS+ ignores in its name, which a file system that ignores it opens as .git, is moved aside
    /// too.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_MovesAsideADotGitSpelledWithAnIgnoredCodePoint()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var odd = Path.Combine(t.Sub("repo", "sub"), ".g\u200Cit");
        Directory.CreateDirectory(odd);
        File.WriteAllText(Path.Combine(odd, "HEAD"), "ref: refs/heads/main\n");
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.False(Directory.Exists(odd));
        Assert.True(Directory.Exists(odd + ".pen-quarantine"));
        Assert.Contains(".pen-quarantine", output);
    }

    /// <summary>
    /// A served clone the host replaced while the session ran isn't the directory it served, and a linked worktree's
    /// .git file rewritten doesn't hold what it held: the end of a session without Docker-in-Docker moves both aside.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_MovesAsideAServedCloneReplacedAndAWorktreeFileRewritten()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        var clone = Git.Repo(t.Sub("repo", "clone"));
        session.WriteServedRepos([Pin(Path.Combine(clone, ".git"))]);
        Directory.Delete(clone, recursive: true);
        Git.Repo(t.Sub("repo", "clone"));
        var linkedGitFile = Path.Combine(t.Sub("repo", "linked"), ".git");
        File.WriteAllText(linkedGitFile, "gitdir: /elsewhere\n");
        File.WriteAllText(session.ServedWorktreesFile, $"{linkedGitFile}\0gitdir: /outside\n\0");
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.True(Directory.Exists(Path.Combine(clone, ".git.pen-quarantine")));
        Assert.True(File.Exists(linkedGitFile + ".pen-quarantine"));
        Assert.Contains("clone/.git → clone/.git.pen-quarantine", output);
    }

    /// <summary>
    /// A repo in a directory the agent made read-only and unlistable is still moved aside, the directory keeping the
    /// mode it was given, which the end reports.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_MovesAsideARepoInADirectoryShutToIt()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var sub = t.Sub("repo", "held", "sub");
        Git.Repo(sub);
        File.SetUnixFileMode(sub, UnixFileMode.UserExecute);
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        string output;
        try
        {
            output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));
        }
        finally
        {
            File.SetUnixFileMode(sub, (UnixFileMode)0b111_101_101);
        }

        Assert.True(Directory.Exists(Path.Combine(sub, ".git.pen-quarantine")));
        Assert.Contains("changed held/sub from mode 100", output);
        Assert.DoesNotContain("couldn't check all of", output);
    }

    /// <summary>
    /// A repo in a directory the agent shut (mode 000, or 400, which lists its names but can't reach them) is moved
    /// aside too: the directory is this user's, who could open it and then run git there, so the end opens it as the
    /// watcher does, and reports that.
    /// </summary>
    [Theory]
    [InlineData(UnixFileMode.None, "0")]
    [InlineData(UnixFileMode.UserRead, "400")]
    public void ASessionWithoutDocker_MovesAsideARepoInADirectoryItShutAltogether(UnixFileMode mode, string octal)
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var hide = t.Sub("repo", "hide");
        var planted = Git.Repo(Path.Combine(hide, "a"));
        Git.Run(planted, "config", "core.fsmonitor", "touch marker");
        File.SetUnixFileMode(hide, mode);
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        string output;
        try
        {
            output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));
        }
        finally
        {
            File.SetUnixFileMode(hide, (UnixFileMode)0b111_101_101);
        }

        Assert.True(Directory.Exists(Path.Combine(planted, ".git.pen-quarantine")));
        Assert.False(Directory.Exists(Path.Combine(planted, ".git")));
        Assert.Contains("hide/a/.git → hide/a/.git.pen-quarantine", output);
        Assert.Contains($"changed hide from mode {octal} to 500", output);
        Assert.DoesNotContain("couldn't check all of", output);
    }

    /// <summary>
    /// In a folder of linked worktrees, a worktree host Git added while the session ran, of a repo whose worktrees the
    /// session served, stays: named directly, or through a symlink in the directory of symlinks it served, as a
    /// workspace script makes. One through a symlink in another directory, one whose entry leads back to another
    /// worktree, and one of a repo it didn't serve are moved aside.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_KeepsALinkedWorktreeHostGitAdded_OfARepoItServed()
    {
        using var t = new TempDir();
        var ws = t.Sub("ws");
        var clone = Git.Repo(t.Sub("clones", "c"));
        var common = Path.Combine(clone, ".git");
        var links = t.Sub("links");
        var elsewhere = t.Sub("elsewhere");
        string Add(string name, string? linkDir)
        {
            var dir = Path.Combine(ws, name);
            Git.Run(clone, "worktree", "add", "-q", "-b", name, dir);
            var gitFile = Path.Combine(dir, ".git");
            if (linkDir is not null)
            {
                Directory.CreateSymbolicLink(Path.Combine(linkDir, name), Path.Combine(common, "worktrees", name));
                File.WriteAllText(gitFile, $"gitdir: {Path.Combine(linkDir, name)}\n");
            }
            return gitFile;
        }
        var served = Add("w1", links);
        var session = new SessionDir("pen-test-12345678", t.Sub("runtime", "sessions", "12345678"));
        File.WriteAllText(session.ComposeFile, "stack");
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={ws}\n");
        session.WriteServedRepos([]);
        session.WriteTrustedRoots([]);
        File.WriteAllText(session.ServedWorktreesFile, $"{served}\0{File.ReadAllText(served)}\0");
        session.WriteHostWorktreeDirs(new([common], [links]));
        ProxyTestFiles.WriteConfig(session, new(["github.com"], open: false, deny: [], toolDomains: []));
        ProxyTestFiles.WriteEvents(session);

        var direct = Add("w2", linkDir: null);
        var linked = Add("w3", links);
        var linkedElsewhere = Add("w4", elsewhere);
        var forged = Path.Combine(t.Sub("ws", "w5"), ".git");
        File.WriteAllText(forged, $"gitdir: {Path.Combine(common, "worktrees", "w2")}\n");
        var other = Git.Repo(t.Sub("clones", "o"));
        Git.Run(other, "worktree", "add", "-q", Path.Combine(ws, "x"));
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.True(File.Exists(served));
        Assert.True(File.Exists(direct));
        Assert.True(File.Exists(linked));
        Assert.False(File.Exists(linkedElsewhere));
        Assert.False(File.Exists(forged));
        Assert.False(File.Exists(Path.Combine(ws, "x", ".git")));
        Assert.Contains("w4/.git → w4/.git.pen-quarantine", output);
        Assert.Contains("w5/.git → w5/.git.pen-quarantine", output);
        Assert.Contains("x/.git → x/.git.pen-quarantine", output);
        // By the .git's own path: the temp dir's random name can end in "w2" or "w3".
        Assert.DoesNotContain("w2/.git", output);
        Assert.DoesNotContain("w3/.git", output);
        Assert.Contains("git worktree add of a repo whose worktrees the session didn't serve", output);
    }

    /// <summary>
    /// The agent shut the project dir itself (chmod 000) after planting a repo: the end opens it with u+rx, from its
    /// parent, as the pinned directory, reports that, and moves the repo aside, with no reminder and no git.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_WhoseAgentShutTheProjectDir_OpensItAndMovesTheRepoAside()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        var planted = Git.Repo(t.Sub("repo", "sub"));
        Git.Run(planted, "config", "core.fsmonitor", "touch marker");
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        SessionEndResult result = default;
        string output;
        File.SetUnixFileMode(repo, UnixFileMode.None);
        try
        {
            output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));
        }
        finally
        {
            File.SetUnixFileMode(repo, (UnixFileMode)0b111_101_101);
        }

        Assert.Equal(new SessionEndResult(CheckFinished: true, ReminderDir: null), result);
        Assert.False(Directory.Exists(Path.Combine(planted, ".git")));
        Assert.True(Directory.Exists(Path.Combine(planted, ".git.pen-quarantine")));
        Assert.Contains("sub/.git → sub/.git.pen-quarantine", output);
        Assert.Contains("changed . from mode 0 to 500", output);
        Assert.DoesNotContain("couldn't check all of", output);
        Assert.Empty(RepoGitCalls(gitCalls));
        Assert.False(session.IsOpen());
    }

    /// <summary>
    /// The agent can set the project dir's times through Docker's file sharing, and on macOS a modification time before
    /// its birth time sets the birth time too: the end still takes it for the directory it pinned, and moves the repo
    /// planted in it aside.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_WhoseAgentBackdatedTheProjectDir_StillChecksIt()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        var pinned = Pin(repo);
        var planted = Git.Repo(t.Sub("repo", "sub"));
        Git.Run(planted, "config", "core.fsmonitor", "touch marker");
        var touched = Process.RunAndCaptureText(new ProcessStartInfo("touch", ["-t", "199001010000", repo])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        Assert.True(touched.ExitStatus.ExitCode == 0, touched.StandardError);
        if (OperatingSystem.IsMacOS())
            Assert.NotEqual(pinned.BirthTime, Native.Stat(repo, follow: false)!.Value.BirthTime);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));

        Assert.Equal(new SessionEndResult(CheckFinished: true, ReminderDir: null), result);
        Assert.False(Directory.Exists(Path.Combine(planted, ".git")));
        Assert.True(Directory.Exists(Path.Combine(planted, ".git.pen-quarantine")));
        Assert.DoesNotContain("isn't the directory the session started with", output);
        Assert.Empty(RepoGitCalls(gitCalls));
        Assert.False(session.IsOpen());
    }

    /// <summary>
    /// A trusted root is the pinned directory by device and inode alone on macOS, whose birth time the agent can set;
    /// elsewhere the birth time tells it from a directory made where it was removed, which ext4 gives its inode.
    /// </summary>
    [Fact]
    public void ATrustedRootIsMatchedWithoutItsBirthTimeOnMacOSOnly()
    {
        var pin = new PinnedDir("/p", ".", Device: 1, Inode: 2, BirthTime: 3);
        var backdated = new FileStatus(1, 2, IsDirectory: true, IsSymlink: false, Links: 2, IsRegularFile: false,
            BirthTime: 1);
        var another = backdated with { Inode = 5, BirthTime = 3 };

        Assert.True(pin.IsSameRoot(backdated, macOS: true));
        Assert.False(pin.IsSameRoot(backdated, macOS: false));
        Assert.False(pin.IsSameRoot(another, macOS: true));
        Assert.False(pin.IsSameRoot(another, macOS: false));
        Assert.True(pin.IsSameRoot(backdated with { BirthTime = 3 }, macOS: false));
        Assert.False(pin.IsSame(backdated));
    }

    /// <summary>
    /// A .git spelled with an NTFS stream (.git:x) is moved aside under a name that isn't a spelling of .git, as the
    /// proxy's watcher names it, so the next start doesn't take the quarantined one for a repo.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_MovesAsideADotGitWithAStreamToANameThatIsntOne()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var sub = t.Sub("repo", "sub");
        var odd = Path.Combine(sub, ".git:x");
        Directory.CreateDirectory(odd);
        File.WriteAllText(Path.Combine(odd, "HEAD"), "ref: refs/heads/main\n");
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.False(Directory.Exists(odd));
        Assert.Equal(["dotgit.pen-quarantine"], Directory.EnumerateFileSystemEntries(sub).Select(Path.GetFileName));
        Assert.False(DotGit.IsDotGit("dotgit.pen-quarantine"));
        Assert.Contains("sub/.git:x → sub/dotgit.pen-quarantine", output);
        Assert.Contains($"mv -n '{Path.Combine(sub, "dotgit.pen-quarantine")}' '{odd}'", output);
    }

    /// <summary>
    /// A check of the tree that can't finish warns, naming why and what to fix, and still counts as finished, so pen
    /// commands that run git don't refuse for it; but the session stays open, and the next pen command checks the tree
    /// again, saying so, and reports the check still pending until what blocked it is fixed. Then it finishes, moves
    /// aside the repo it couldn't reach, and the session closes.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_WhoseTreeCheckCantFinish_StaysOpenUntilTheNextPenChecksItAgain()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "blocked.example", Pen.Shared.Control.EgressReason.NotAllowed),
            ProxyTestFiles.Moved(repo, "made/.git", "made/.git.pen-quarantine"));
        var blocker = Blocker.Plant(repo);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;
        var runtime = Path.Combine(t.Path, "runtime");

        try
        {
            SessionEndResult result = default;
            var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));

            Assert.True(result.CheckFinished);
            Assert.True(result.EndCheckPending);
            Assert.Null(result.ReminderDir);
            Assert.Contains("couldn't check all of", output);
            Assert.Contains(blocker.Why, output);
            Assert.Contains("no session starts here until that check finishes", output);
            Assert.Contains("a deny delete ACL (chmod -N on macOS) or a mount", output);
            Assert.Contains("session 12345678 is retained, and the next pen command here checks its working tree again", output);
            Assert.True(session.IsOpen());
            Assert.True(File.Exists(session.EndCheckPendingMarker));
            Assert.False(File.Exists(session.EndCheckRunningMarker));
            Assert.Contains("blocked.example", output);
            Assert.Contains("the proxy moved aside 1 repo the sandbox made", output);

            RecoveryResult again = default;
            output = CapturingStderr(() => again = SessionRecovery.FinishAbandoned("pen-test-12345678", runtime, TimeProvider.System));

            Assert.True(again.EveryCheckFinished);
            Assert.True(again.AnyEndCheckPending);
            Assert.False(again.AnyFullCheckPending);
            Assert.Contains("checking the working tree again for session 12345678", output);
            Assert.Contains("couldn't check all of", output);
            Assert.DoesNotContain("blocked.example", output);
            Assert.DoesNotContain("moved aside", output);
            Assert.True(session.IsOpen());
            Assert.True(File.Exists(session.EndCheckPendingMarker));
            Assert.False(File.Exists(session.EndCheckRunningMarker));
            Assert.Empty(RepoGitCalls(gitCalls));

            blocker.Remove();
            output = CapturingStderr(() => again = SessionRecovery.FinishAbandoned("pen-test-12345678", runtime, TimeProvider.System));

            Assert.True(again.EveryCheckFinished);
            Assert.False(again.AnyEndCheckPending);
            Assert.DoesNotContain("for repos the sandbox made", output);
            Assert.False(session.IsOpen());
            Assert.False(File.Exists(session.EndCheckPendingMarker));
            if (blocker.Planted is { } planted)
            {
                Assert.False(Directory.Exists(planted));
                Assert.True(Directory.Exists(planted + ".pen-quarantine"));
                Assert.Contains("shut/a/.git → shut/a/.git.pen-quarantine", output);
                Assert.Empty(RepoGitCalls(gitCalls));
            }
        }
        finally
        {
            blocker.Remove();
        }
    }

    /// <summary>
    /// The end of a session marks its check running before it removes the session's containers, a docker session's
    /// .git check as a check of the working tree alone, so a start in a project the check covers refuses meanwhile, and
    /// deletes the marker once the check is over, even when the session's files stay for a retry (here compose down
    /// fails).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheEndMarksItsCheckRunning_BeforeRemovingTheContainers_AndUnmarksItOnceItsOver(bool docker)
    {
        using var t = new TempDir();
        var session = Create(t, docker);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var seen = Path.Combine(t.Path, "marker-at-rm");
        var (fake, _) = FakeHost(t, $$"""
            case "$1" in
              rm) if [ -e '{{session.EndCheckRunningMarker}}' ]; then echo present >> '{{seen}}'; else echo absent >> '{{seen}}'; fi; exit 0 ;;
              compose) exit 1 ;;
              *) exit 99 ;;
            esac

            """);
        using var _ = fake;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

        var atRemovals = File.ReadAllLines(seen);
        Assert.Equal(docker ? 4 : 2, atRemovals.Length);
        Assert.All(atRemovals, line => Assert.Equal("present", line));
        Assert.True(result.CheckFinished);
        Assert.False(result.EndCheckPending);
        Assert.Contains("stopping session 12345678's stack failed", output);
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(session.EndCheckRunningMarker));
        Assert.False(File.Exists(session.EndCheckPendingMarker));
    }

    /// <summary>
    /// A rerun of a tree check that finishes deletes the pending marker an earlier end left, even when the session's
    /// files stay for a retry (here compose down fails), so the next start isn't refused for a check that's over.
    /// </summary>
    [Fact]
    public void ARerunTreeCheckThatFinishes_DeletesThePendingMarker_EvenWhenTheStackWontStop()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        File.WriteAllText(session.EndCheckPendingMarker, "");
        var (fake, _) = FakeHost(t, """
            case "$1" in
              rm) exit 0 ;;
              compose) exit 1 ;;
              *) exit 99 ;;
            esac

            """);
        using var _ = fake;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

        Assert.True(result.CheckFinished);
        Assert.False(result.EndCheckPending);
        Assert.Contains("stopping session 12345678's stack failed", output);
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(session.EndCheckPendingMarker));
        Assert.False(File.Exists(session.EndCheckRunningMarker));
        Assert.False(SessionRegistry.IsEndCheckUnsettled(session));
    }

    /// <summary>
    /// A check of the tree that can't finish, whose pending marker can't be written, keeps its running marker, so
    /// session starts still refuse until a check finishes.
    /// </summary>
    [Fact]
    public void ATreeCheckThatCantFinish_KeepsItsRunningMarker_WhenThePendingOneCantBeWritten()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        // A directory where the marker goes: writing it fails.
        Directory.CreateDirectory(session.EndCheckPendingMarker);
        var blocker = Blocker.Plant(repo);
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        try
        {
            SessionEndResult result = default;
            CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

            Assert.True(result.EndCheckPending);
            Assert.True(session.IsOpen());
            Assert.True(File.Exists(session.EndCheckRunningMarker));
            Assert.True(SessionRegistry.IsEndCheckUnsettled(session));
        }
        finally
        {
            blocker.Remove();
            // No later check opens the shut directory here.
            var shut = Path.Combine(repo, "shut");
            if (Directory.Exists(shut))
                File.SetUnixFileMode(shut, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// A session whose Pen was killed while its end checked the working tree has only the running marker: recovery ends
    /// it as an abandoned session, with all an end says (the sandbox home's tripwire and the blocked hosts), not as a
    /// rerun of a check that couldn't finish, and the session closes.
    /// </summary>
    [Fact]
    public void ASessionWhosePenWasKilledMidCheck_IsEndedAsAnAbandonedOne()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        File.WriteAllText(session.EndCheckRunningMarker, "");
        var home = t.Sub("state", "home");
        Directory.CreateDirectory(Path.Combine(home, ".claude", "x", ".git"));
        File.AppendAllText(session.EnvFile, $"PEN_HOME={home}\n");
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "blocked.example", Pen.Shared.Control.EgressReason.NotAllowed));
        var (docker, _) = FakeHost(t);
        using var fake = docker;
        var runtime = Path.Combine(t.Path, "runtime");

        RecoveryResult result = default;
        var output = CapturingStderr(() => result = SessionRecovery.FinishAbandoned("pen-test-12345678", runtime, TimeProvider.System));

        Assert.Contains("ending session 12345678, whose pen exited without ending it", output);
        Assert.Contains($"the sandbox home {home} has Git repos the agent may have made", output);
        Assert.Contains("blocked.example", output);
        Assert.True(result.EveryCheckFinished);
        Assert.False(result.AnyEndCheckPending);
        Assert.False(session.IsOpen());
        Assert.False(File.Exists(session.EndCheckRunningMarker));
    }

    /// <summary>
    /// What keeps the end's check of the tree from finishing, as this user: on macOS a shut directory, holding a
    /// planted repo, whose mode can't be changed (chflags uchg); elsewhere a directory whose name isn't valid UTF-8.
    /// </summary>
    private sealed class Blocker
    {
        private readonly string _dir;
        private bool _removed;

        private Blocker(string dir, string why, string? planted)
        {
            _dir = dir;
            Why = why;
            Planted = planted;
        }

        /// <summary>Gets what the warning says of it.</summary>
        public string Why { get; }

        /// <summary>Gets the planted .git the check can't reach until it's removed, or null for none.</summary>
        public string? Planted { get; }

        public static Blocker Plant(string repo)
        {
            if (OperatingSystem.IsMacOS())
            {
                var planted = Git.Repo(Path.Combine(repo, "shut", "a"));
                Git.Run(planted, "config", "core.fsmonitor", "touch marker");
                Sh(repo, "chmod 000 shut && chflags uchg shut");
                return new(repo, "pen can't list these directories", Path.Combine(planted, ".git"));
            }
            Sh(repo, "mkdir \"$(printf 'bad\\377dir')\"");
            return new(repo, "aren't valid UTF-8", null);
        }

        public void Remove()
        {
            if (_removed)
                return;
            _removed = true;
            if (OperatingSystem.IsMacOS())
                Sh(_dir, "chflags nouchg shut");
            else
                Sh(_dir, "rmdir \"$(printf 'bad\\377dir')\"");
        }

        private static void Sh(string dir, string script)
        {
            var psi = new ProcessStartInfo("sh", ["-c", script])
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var result = Process.RunAndCaptureText(psi);
            Assert.True(result.ExitStatus.ExitCode == 0, result.StandardError);
        }
    }

    /// <summary>
    /// A project dir that isn't the directory the session started in any more only warns: what the agent could write
    /// is elsewhere now, and a check here would never finish, so the session closes.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASession_WhoseProjectDirWasReplaced_WarnsAndCloses_WithoutPending(bool docker)
    {
        using var t = new TempDir();
        var session = Create(t, docker);
        var repo = Path.Combine(t.Path, "repo");
        Directory.Move(repo, Path.Combine(t.Path, "moved"));
        Git.Repo(t.Sub("repo"));
        var (fakeDocker, _) = FakeHost(t);
        using var fake = fakeDocker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

        Assert.False(result.EndCheckPending);
        Assert.Equal(!docker, result.CheckFinished);
        Assert.Contains("isn't the directory the session started with any more", output);
        Assert.Contains("Find where the directory went, and check the config and hooks of its git dirs (its own " +
            ".git, and those of the repos nested in it and of its submodules) before running git in them: none of " +
            "them was checked", output);
        Assert.Contains(docker ? "git wasn't checked" : "Inspect those directories by hand", output);
        Assert.DoesNotContain("is retained", output);
        Assert.False(session.IsOpen());
        Assert.False(File.Exists(session.EndCheckPendingMarker));
    }

    /// <summary>
    /// A project dir moved away during the session, with nothing in its place, warns and closes the session as a
    /// replaced one does: no pen command could reach the session to check it again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASession_WhoseProjectDirWasMovedAway_WarnsAndCloses_WithoutPending(bool docker)
    {
        using var t = new TempDir();
        var session = Create(t, docker);
        Directory.Move(Path.Combine(t.Path, "repo"), Path.Combine(t.Path, "moved"));
        var (fakeDocker, _) = FakeHost(t);
        using var fake = fakeDocker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

        Assert.False(result.EndCheckPending);
        Assert.Equal(!docker, result.CheckFinished);
        Assert.Contains("isn't there any more: it was moved or removed during the session", output);
        Assert.Contains("Git there, wherever it went, wasn't checked", output);
        Assert.Contains($"If it was moved, find where it went, and {GitCheckWording.MovedProjectAdvice}", output);
        Assert.DoesNotContain("is retained", output);
        Assert.False(session.IsOpen());
        Assert.False(File.Exists(session.EndCheckPendingMarker));
    }

    /// <summary>
    /// A docker session that saved protected files can't put them back through a project dir that isn't the directory
    /// it started in any more: it keeps them and stays open, though not pending, and says to end it with rm -r.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADockerSession_WithProtectedFiles_WhoseProjectDirIsGone_KeepsThemAndSaysHowToEndIt(bool replaced)
    {
        using var t = new TempDir();
        var (session, _) = WithProtectedConfig(t);
        var repo = Path.Combine(t.Path, "repo");
        Directory.Move(repo, Path.Combine(t.Path, "moved"));
        if (replaced)
            Git.Repo(t.Sub("repo"));
        var (fakeDocker, _) = FakeHost(t);
        using var fake = fakeDocker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

        Assert.False(result.EndCheckPending);
        Assert.False(result.CheckFinished);
        Assert.False(File.Exists(session.EndCheckPendingMarker));
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(session.ProtectedManifest));
        Assert.Contains($"rm -r {Shell.Quote(session.Path)}", output);
        Assert.Contains(Shell.Quote(session.ProtectedDir), output);
        Assert.DoesNotContain(GitCheckWording.RetryCommand, output);
        Assert.DoesNotContain("is retained", output);
        // Marked so for pen ps, with the dir that kept the copies from going back.
        Assert.Equal([repo], session.ReadKeptForCopies());
    }

    /// <summary>
    /// A docker session whose pinned project dir is only shut (chmod 000) is still the pinned directory, so a retry can
    /// put the protected files back: it gives the way out with chmod and pen true, not the advice for a gone dir.
    /// </summary>
    [Fact]
    public void ADockerSession_WithProtectedFiles_WhoseProjectDirIsShut_SaysHowToRetry()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        File.AppendAllText(config, "# planted\n");
        var repo = Path.Combine(t.Path, "repo");
        var (fakeDocker, _) = FakeHost(t);
        using var fake = fakeDocker;
        // As an earlier end that couldn't put the copies back through a gone dir left.
        session.WriteKeptForCopies([repo]);

        SessionEndResult result = default;
        string output;
        File.SetUnixFileMode(repo, UnixFileMode.None);
        try
        {
            output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));
        }
        finally { File.SetUnixFileMode(repo, (UnixFileMode)0b111_101_101); }

        Assert.True(result.EndCheckPending);
        Assert.True(File.Exists(session.EndCheckPendingMarker));
        Assert.Null(session.ReadKeptForCopies());
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(session.ProtectedManifest));
        Assert.Contains($"chmod u+rwx {Shell.Quote(repo)} && pen true", output);
        Assert.DoesNotContain("no pen command can", output);
        Assert.DoesNotContain($"you end it with rm -r", output);
    }

    /// <summary>
    /// A docker session in a linked worktree whose common git dir, outside the project, was moved away still checks the
    /// project's tree and puts back the protected files in it, skips everything in the lost git dir, and keeps the
    /// copies saved there, staying open without pending: checking again would meet the same.
    /// </summary>
    [Fact]
    public void ADockerSessionInALinkedWorktree_WhoseCommonDirWasMovedAway_StillChecksTheProjectsTree()
    {
        using var t = new TempDir();
        var (session, main, worktree, common) = LinkedWorktreeDockerSession(t);
        var gitFile = Path.Combine(worktree, ".git");
        var original = File.ReadAllText(gitFile);
        File.WriteAllText(gitFile, "gitdir: /elsewhere\n");
        var planted = Git.Repo(Path.Combine(worktree, "planted"));
        Directory.Move(main, Path.Combine(t.Path, "moved"));
        var (fakeDocker, _) = FakeHost(t);
        using var fake = fakeDocker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

        Assert.False(result.EndCheckPending);
        Assert.False(result.CheckFinished);
        Assert.Contains($"{common} isn't there any more", output);
        Assert.False(Directory.Exists(Path.Combine(planted, ".git")));
        Assert.True(Directory.Exists(Path.Combine(planted, ".git.pen-quarantine")));
        Assert.Equal(original, File.ReadAllText(gitFile));
        Assert.DoesNotContain("not put back", output);
        Assert.Contains("its directory isn't the one the session started with any more", output);
        Assert.Contains($"saved in {Shell.Quote(common)}, since that isn't the directory", output);
        Assert.Contains($"rm -r {Shell.Quote(session.Path)}", output);
        Assert.DoesNotContain("no pen command can", output);
        Assert.DoesNotContain("is retained", output);
        Assert.True(File.Exists(session.ProtectedManifest));
        Assert.False(File.Exists(session.EndCheckPendingMarker));
        Assert.True(session.IsOpen());
        Assert.Equal([common], session.ReadKeptForCopies());
    }

    /// <summary>
    /// A docker session in a linked worktree whose common git dir, outside the project, was moved away, and whose
    /// project's tree couldn't be fully checked, pends for that: the lost git dir excuses only itself.
    /// </summary>
    [Fact]
    public void ADockerSessionInALinkedWorktree_WhoseCommonDirWasMovedAway_StillPendsForWhatItCouldntCheckInTheTree()
    {
        using var t = new TempDir();
        var (session, main, worktree, _) = LinkedWorktreeDockerSession(t);
        var blocker = Blocker.Plant(worktree);
        Directory.Move(main, Path.Combine(t.Path, "moved"));
        var (fakeDocker, _) = FakeHost(t);
        using var fake = fakeDocker;

        try
        {
            SessionEndResult result = default;
            var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

            Assert.True(result.EndCheckPending);
            Assert.False(result.CheckFinished);
            Assert.Contains(blocker.Why, output);
            Assert.True(session.IsOpen());
            Assert.True(File.Exists(session.EndCheckPendingMarker));
        }
        finally
        {
            blocker.Remove();
            var shut = Path.Combine(worktree, "shut");
            if (Directory.Exists(shut))
                File.SetUnixFileMode(shut, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// A docker session in a linked worktree whose common git dir, outside the project, was replaced by another repo's
    /// changes nothing in it, and trusts no worktree of it in the tree: the protected files saved there aren't put back,
    /// so the session keeps its copies and stays open without pending, and a .git file of a worktree of the repo there
    /// now is moved aside.
    /// </summary>
    [Fact]
    public void ADockerSessionInALinkedWorktree_WhoseCommonDirWasReplaced_ChangesNothingThere_AndKeepsTheCopies()
    {
        using var t = new TempDir();
        var (session, main, worktree, common) = LinkedWorktreeDockerSession(t);
        Directory.Move(main, Path.Combine(t.Path, "moved"));
        Git.Repo(main);
        var config = Path.Combine(common, "config");
        File.AppendAllText(config, "[core]\n\thooksPath = /elsewhere\n");
        var configNow = File.ReadAllText(config);
        var sneaky = Path.Combine(worktree, "sneaky");
        Git.Run(main, "worktree", "add", "-q", sneaky);
        var (fakeDocker, _) = FakeHost(t);
        using var fake = fakeDocker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

        Assert.False(result.EndCheckPending);
        Assert.False(result.CheckFinished);
        Assert.Contains($"{common} isn't the directory the session started with any more", output);
        Assert.DoesNotContain(GitCheckWording.MovedProjectAdvice, output);
        Assert.Equal(configNow, File.ReadAllText(config));
        Assert.False(File.Exists(Path.Combine(sneaky, ".git")));
        Assert.Contains($"saved in {Shell.Quote(common)}, since that isn't the directory", output);
        Assert.DoesNotContain("not put back", output);
        Assert.True(File.Exists(session.ProtectedManifest));
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(session.EndCheckPendingMarker));
    }

    /// <summary>
    /// A docker session in a worktree inside its bare repo's dir, whose common git dir was replaced while the project
    /// dir stayed at its path (moved into another dir that a symlink at the git dir's path leads to), still pends for a
    /// failure in the project: the project dir is a root of its own, not part of the lost git dir.
    /// </summary>
    [Fact]
    public void ADockerSessionInAWorktreeInsideItsBareRepo_WhoseCommonDirWasReplaced_StillPendsForTheProject()
    {
        using var t = new TempDir();
        var common = Path.Combine(t.Path, "repo.git");
        Git.Run(t.Path, "init", "-q", "--bare", common);
        var worktree = Path.Combine(common, "main");
        Git.Run(common, "worktree", "add", "-q", "--orphan", worktree);
        var session = new SessionDir("pen-test-12345678", t.Sub("runtime", "sessions", "12345678"));
        File.WriteAllText(session.ComposeFile, "stack");
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={worktree}\n");
        File.WriteAllText(session.StartedWithGit, common + "\n");
        File.WriteAllText(session.ModulesFile, "");
        session.WriteServedRepos([]);
        session.WriteServedWorktrees([]);
        session.WriteTrustedRoots([Pin(worktree), Pin(common)]);
        File.WriteAllText(session.DockerMarker, "");
        ProtectedFiles.Save(session,
            new MountPlanner(worktree, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan(), worktree, [], []);
        // The project dir is still the pinned one at its path, but its .git file's directory now leads elsewhere, so
        // that file can't be put back.
        Directory.Move(common, Path.Combine(t.Path, "moved"));
        var other = t.Sub("other");
        Directory.Move(Path.Combine(t.Path, "moved", "main"), Path.Combine(other, "main"));
        File.CreateSymbolicLink(common, other);
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: /elsewhere\n");
        var (fakeDocker, _) = FakeHost(t);
        using var fake = fakeDocker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionTeardown.End(session, TimeProvider.System));

        Assert.Contains($"{common} isn't the directory the session started with any more", output);
        Assert.Contains("its directory now leads somewhere else", output);
        Assert.True(result.EndCheckPending);
        Assert.True(File.Exists(session.EndCheckPendingMarker));
        Assert.True(session.IsOpen());
    }

    /// <summary>
    /// Makes a docker session in a linked worktree of a repo outside it, which pinned both and saved its protected
    /// files.
    /// </summary>
    private static (SessionDir Session, string Main, string Worktree, string Common) LinkedWorktreeDockerSession(
        TempDir t)
    {
        var main = Git.Repo(t.Sub("main"));
        var worktree = Path.Combine(t.Path, "wt");
        Git.Run(main, "worktree", "add", "-q", worktree);
        var common = Path.Combine(main, ".git");
        var session = new SessionDir("pen-test-12345678", t.Sub("runtime", "sessions", "12345678"));
        File.WriteAllText(session.ComposeFile, "stack");
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={worktree}\n");
        File.WriteAllText(session.StartedWithGit, common + "\n");
        File.WriteAllText(session.ModulesFile, "");
        session.WriteServedRepos([]);
        session.WriteServedWorktrees([]);
        session.WriteTrustedRoots([Pin(worktree), Pin(common)]);
        File.WriteAllText(session.DockerMarker, "");
        ProtectedFiles.Save(session,
            new MountPlanner(worktree, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan(), worktree, [], []);
        return (session, main, worktree, common);
    }

    [Fact]
    public void TheKeptCopiesGoneAdvice_NamesTheReplacedDirectories()
    {
        var session = new SessionDir("k", "/s/1");

        var one = GitCheckWording.KeptCopiesGoneAdvice(session, ["/r/a b"]).Headline;
        var two = GitCheckWording.KeptCopiesGoneAdvice(session, ["/p", "/r/.git"]).Headline;

        Assert.Contains("saved in '/r/a b', since that isn't the directory the session started with", one);
        Assert.Contains("saved in '/p' and '/r/.git', since those aren't the directories the session started with", two);
        Assert.Contains("rm -r '/s/1'", one);
    }

    /// <summary>
    /// A session without Docker-in-Docker from a Pen without the git filter's records, whose agent could write the git
    /// dirs, gets the full check: the planted commondir is moved aside.
    /// </summary>
    [Fact]
    public void ASessionAnOlderPenStarted_GetsTheFullCheck()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        File.Delete(session.TrustedRootsFile);
        File.Delete(session.ServedReposFile);
        File.Delete(session.ServedWorktreesFile);
        var commondir = Path.Combine(t.Path, "repo", ".git", "commondir");
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        Assert.True(session.NeedsFullCheck);
        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.False(File.Exists(commondir));
        Assert.True(File.Exists(commondir + GitQuarantine.Suffix));
        Assert.Contains("this session left git files", output);
        Assert.False(session.IsOpen());
    }

    /// <summary>
    /// Only a docker session, or one from a Pen without the git filter's records, keeps the session-end bookkeeping, and
    /// only those are found for pausing and baselines.
    /// </summary>
    [Fact]
    public void NeedsFullCheck_IsADockerSessionOrOneWithoutTrustedRoots()
    {
        using var t = new TempDir();
        var runtime = t.Sub("runtime");
        SessionDir Open(string id, bool docker, bool pinned)
        {
            var session = new SessionDir("pen-test-12345678", t.Sub("runtime", "sessions", id));
            File.WriteAllText(session.ComposeFile, "stack");
            if (docker) File.WriteAllText(session.DockerMarker, "");
            if (pinned) session.WriteTrustedRoots([]);
            return session;
        }
        var filtered = Open("11111111", docker: false, pinned: true);
        var older = Open("22222222", docker: false, pinned: false);
        var dockerSession = Open("33333333", docker: true, pinned: true);

        Assert.False(filtered.NeedsFullCheck);
        Assert.True(older.NeedsFullCheck);
        Assert.True(dockerSession.NeedsFullCheck);
        Assert.Equal(
            new[] { older.Path, dockerSession.Path }.Order(StringComparer.Ordinal),
            SessionRegistry.FindOpenFullyChecked("pen-test-12345678", runtime).Select(s => s.Path).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Another session's agent can move a project nested in its own and put a symlink in its place, leading outside
    /// every project. The end of a session without Docker-in-Docker then renames, removes and chmods nothing where the
    /// symlink leads, and warns, naming the project and that it was moved or replaced.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_WhoseProjectWasSwappedForASymlink_ChangesNothingWhereItLeads()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        var victim = t.Sub("victim");
        var planted = Git.Repo(Path.Combine(victim, "r"));
        var shut = t.Sub("victim", "shut");
        Git.Repo(Path.Combine(shut, "s"));
        File.SetUnixFileMode(shut, UnixFileMode.UserExecute);
        File.CreateSymbolicLink(Path.Combine(victim, "into-git"), Path.Combine(planted, ".git"));
        Directory.Move(repo, repo + ".moved");
        File.CreateSymbolicLink(repo, victim);
        var (docker, gitCalls) = FakeHost(t);
        using var fake = docker;

        SessionEndResult result = default;
        string output;
        try
        {
            output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));
        }
        finally
        {
            File.SetUnixFileMode(shut, (UnixFileMode)0b111_101_101);
        }

        Assert.True(Directory.Exists(Path.Combine(planted, ".git")));
        Assert.True(File.Exists(Path.Combine(planted, ".git", "HEAD")));
        Assert.True(Directory.Exists(Path.Combine(shut, "s", ".git")));
        Assert.True(PathChecks.IsLink(Path.Combine(victim, "into-git")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(victim, "*" + GitQuarantine.Suffix + "*", SearchOption.AllDirectories));
        Assert.Contains("couldn't check all of", output);
        Assert.Contains($"{repo} isn't the directory the session started with any more", output);
        Assert.Contains("moved or replaced during the session", output);
        Assert.DoesNotContain("from mode", output);
        Assert.Equal(new SessionEndResult(CheckFinished: true, ReminderDir: null), result);
        Assert.Empty(RepoGitCalls(gitCalls));
        Assert.False(session.IsOpen());
    }

    /// <summary>
    /// A symlink in the project's place that leads to the project itself, moved, is the pinned directory: the check
    /// runs, and moves aside a repo planted there, and warns that the git dirs below it weren't checked.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_WhoseProjectIsReachedThroughASymlinkToItself_IsChecked()
    {
        using var t = new TempDir();
        var session = Create(t, docker: false);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        Git.Repo(Path.Combine(repo, "sub"));
        Directory.Move(repo, repo + ".moved");
        File.CreateSymbolicLink(repo, repo + ".moved");
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.True(Directory.Exists(Path.Combine(repo + ".moved", "sub", ".git" + GitQuarantine.Suffix)));
        Assert.DoesNotContain("moved or replaced", output);
        Assert.Contains($"pen: warning: {repo} is a symlink to the project dir, which was moved during the session.",
            output, StringComparison.Ordinal);
        Assert.Contains(GitCheckWording.MovedProjectAdvice, output, StringComparison.Ordinal);
    }

    /// <summary>
    /// A docker session whose project was swapped for a symlink to another repo puts no saved file back through it and
    /// moves nothing there: it warns that git wasn't checked, naming the project, and keeps its copies.
    /// </summary>
    [Fact]
    public void ADockerSession_WhoseProjectWasSwappedForASymlink_WritesAndMovesNothingWhereItLeads()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        File.AppendAllText(config, "[integration]\n x = y\n");
        var repo = Path.Combine(t.Path, "repo");
        var victim = Git.Repo(t.Sub("victim"));
        var victimConfig = Path.Combine(victim, ".git", "config");
        var victimConfigText = File.ReadAllText(victimConfig);
        File.WriteAllText(Path.Combine(victim, ".git", "commondir"), "planted\n");
        Directory.Move(repo, repo + ".moved");
        File.CreateSymbolicLink(repo, victim);
        var (docker, gitCalls) = FakeHost(t);
        using var fake = docker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));

        Assert.Equal(victimConfigText, File.ReadAllText(victimConfig));
        Assert.True(File.Exists(Path.Combine(victim, ".git", "commondir")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(victim, "*" + GitQuarantine.Suffix + "*", SearchOption.AllDirectories));
        Assert.False(result.CheckFinished);
        Assert.Contains("git wasn't checked", output);
        Assert.Contains($"{repo} isn't the directory the session started with any more", output);
        Assert.Empty(RepoGitCalls(gitCalls));
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(session.ProtectedManifest));
    }

    /// <summary>Pins <paramref name="gitDir"/> as a session's start does a served clone's.</summary>
    private static PinnedDir Pin(string gitDir)
    {
        var found = Native.Stat(gitDir, follow: false) ?? throw new InvalidOperationException("no stat");
        return new(gitDir, gitDir, found.Device, found.Inode, found.BirthTime);
    }

    /// <summary>
    /// A session without Docker-in-Docker that has protected copies (as a docker session would) isn't one whose end
    /// puts them back: only a docker session's does.
    /// </summary>
    [Fact]
    public void ASessionWithoutDocker_PutsNothingBack()
    {
        using var t = new TempDir();
        var (session, config) = WithProtectedConfig(t);
        File.Delete(session.DockerMarker);
        File.AppendAllText(config, "[integration]\n x = y\n");
        var changed = File.ReadAllText(config);
        var (docker, _) = FakeHost(t);
        using var fake = docker;

        var output = CapturingStderr(() => SessionTeardown.End(session, TimeProvider.System));

        Assert.Equal(changed, File.ReadAllText(config));
        Assert.DoesNotContain("warning", output);
        Assert.False(session.IsOpen());
    }

    [Fact]
    public void ACheckThatMovedSomethingGetsNoReminder()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;
        Assert.True(SessionRunner.EndAndRemind(session, TimeProvider.System).CheckFinished);
        Assert.False(File.Exists(gitCalls));
    }

    // Enumeration order isn't controllable, so the broken session takes each
    // place in turn: whichever order the file system lists them, both arise.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OneDeadSessionsFailedCheckStopsEveryReminder(bool breakFirst)
    {
        using var t = new TempDir();
        var first = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var second = Another(t, "99999999");
        BreakCheck(breakFirst ? first : second);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        var ok = true;
        var output = CapturingStderr(() => ok = SessionRecovery.FinishAbandoned("pen-test-12345678", Path.Combine(t.Path, "runtime"), TimeProvider.System).EveryCheckFinished);

        Assert.False(ok);
        Assert.Contains("git wasn't checked", output);
        Assert.False(File.Exists(gitCalls));
        // The one whose check couldn't finish stays open for the next command to check again.
        Assert.Equal(breakFirst, first.IsOpen());
        Assert.Equal(!breakFirst, second.IsOpen());
    }

    [Fact]
    public void CleanDeadSessionsAllGetTheirReminders()
    {
        using var t = new TempDir();
        var first = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        var second = Another(t, "99999999");
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        Assert.True(SessionRecovery.FinishAbandoned("pen-test-12345678", Path.Combine(t.Path, "runtime"), TimeProvider.System).EveryCheckFinished);

        Assert.Equal(2, RepoGitCalls(gitCalls).Count);
        Assert.False(first.IsOpen());
        Assert.False(second.IsOpen());
    }

    [Fact]
    public void APausedRebaseIsReportedAtSessionEnd_AndLeftInPlace()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        var todo = Path.Combine(t.Sub("repo", ".git", "rebase-merge"), "git-rebase-todo");
        File.WriteAllText(todo, "exec evil\n");
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        var ok = false;
        var output = CapturingStderr(() => ok = SessionRunner.EndAndRemind(session, TimeProvider.System).CheckFinished);

        Assert.True(ok); // it doesn't stop Pen's own git, which continues nothing
        Assert.Contains(".git/rebase-merge: a paused rebase", output);
        Assert.Contains("exec evil", output);
        Assert.Equal("exec evil\n", File.ReadAllText(todo));
        Assert.Single(RepoGitCalls(gitCalls));
    }

    [Fact]
    public void AFailedCheckWarnsRunsNoGit_StopsTheStack_AndKeepsTheSessionPending()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        BreakCheck(session);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;

        SessionEndResult result = default;
        var output = CapturingStderr(() => result = SessionRunner.EndAndRemind(session, TimeProvider.System));

        Assert.False(result.CheckFinished);
        Assert.True(result.EndCheckPending);
        Assert.Contains("git wasn't checked: don't run git here", output);
        Assert.Contains("permission denied", output);
        Assert.Contains("session 12345678 is retained, and the next pen command here checks Git again; no session " +
            "starts here until that check finishes", output);
        Assert.False(File.Exists(gitCalls));
        Assert.Contains("compose", File.ReadAllText(Path.Combine(t.Path, "calls")));
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(session.EnvFile));
        Assert.True(File.Exists(session.EndCheckPendingMarker));
        Assert.False(File.Exists(session.EndCheckRunningMarker));
    }

    /// <summary>
    /// A dead docker session whose check can't finish stays open, marked pending, and the next pen command's recovery
    /// checks Git again, without repeating the blocked hosts, the repos the proxy moved aside or the sandbox home's
    /// warning, until a check finishes: then the marker goes, the session closes and the next command gets through.
    /// </summary>
    [Fact]
    public void AFailedCheckInADeadSession_StaysPending_UntilARerunFinishes()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        var home = t.Sub("state", "home");
        Directory.CreateDirectory(Path.Combine(t.Sub("state", "home", ".claude", "plugins", "x"), ".git"));
        File.AppendAllText(session.EnvFile, $"PEN_HOME={home}\n");
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "blocked.example", Pen.Shared.Control.EgressReason.NotAllowed),
            ProxyTestFiles.Moved(repo, "made/.git", "made/.git.pen-quarantine"));
        BreakCheck(session);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;
        var runtime = Path.Combine(t.Path, "runtime");

        RecoveryResult recovered = default;
        var output = CapturingStderr(() => recovered = SessionRecovery.FinishAbandoned("pen-test-12345678", runtime, TimeProvider.System));

        Assert.False(recovered.EveryCheckFinished);
        Assert.True(recovered.AnyEndCheckPending);
        Assert.True(recovered.AnyFullCheckPending);
        Assert.Contains("ending session 12345678, whose pen exited without ending it", output);
        Assert.Contains("git wasn't checked", output);
        Assert.Contains("blocked.example", output);
        Assert.Contains("the proxy moved aside 1 repo the sandbox made", output);
        Assert.Contains("the sandbox home", output);
        Assert.False(File.Exists(gitCalls));
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(session.EndCheckPendingMarker));

        output = CapturingStderr(() => recovered = SessionRecovery.FinishAbandoned("pen-test-12345678", runtime, TimeProvider.System));

        Assert.False(recovered.EveryCheckFinished);
        Assert.True(recovered.AnyEndCheckPending);
        Assert.True(recovered.AnyFullCheckPending);
        Assert.Contains("checking Git again for session 12345678, whose end couldn't finish checking it", output);
        Assert.Contains("git wasn't checked", output);
        Assert.DoesNotContain("blocked.example", output);
        Assert.DoesNotContain("moved aside", output);
        Assert.DoesNotContain("the sandbox home", output);
        Assert.False(File.Exists(gitCalls));
        Assert.True(session.IsOpen());
        Assert.True(File.Exists(session.EndCheckPendingMarker));
        Assert.False(File.Exists(session.EndCheckRunningMarker));

        File.SetUnixFileMode(session.StartedWithGit, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        output = CapturingStderr(() => recovered = SessionRecovery.FinishAbandoned("pen-test-12345678", runtime, TimeProvider.System));

        Assert.True(recovered.EveryCheckFinished);
        Assert.False(recovered.AnyEndCheckPending);
        Assert.Contains("checking Git again for session 12345678", output);
        Assert.DoesNotContain("git wasn't checked", output);
        Assert.DoesNotContain("blocked.example", output);
        Assert.DoesNotContain("moved aside", output);
        Assert.False(session.IsOpen());
        Assert.False(File.Exists(session.EndCheckPendingMarker));

        // Nothing is left to retry, so the next command gets through.
        var calls = File.ReadAllText(Path.Combine(t.Path, "calls"));
        Assert.True(SessionRecovery.FinishAbandoned("pen-test-12345678", runtime, TimeProvider.System).EveryCheckFinished);
        Assert.Equal(calls, File.ReadAllText(Path.Combine(t.Path, "calls")));
    }

    [Fact]
    public void SignRefusesAfterADeadSessionsCheckFailed()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        // Nothing for Sign's own check to move, so only its guard can refuse.
        File.Delete(Path.Combine(t.Path, "repo", ".git", "commondir"));
        BreakCheck(session);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;
        var repo = Path.Combine(t.Path, "repo");
        var host = t.Host();
        var project = Project.Resolve(repo, host);
        var moved = Path.Combine(host.GetRuntimeDir(project.Key), "sessions", "12345678");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(session.Path, moved);

        var error = Assert.Throws<PenException>(() => new SignCommand(host, project, TimeProvider.System).Run(null));

        Assert.Contains("not signing: deal with the warning", error.Message);
        Assert.False(File.Exists(gitCalls));
    }

    [Fact]
    public void SignRefusesAnUnlistableDirectoryAndRunsNoGit()
    {
        using var t = new TempDir();
        Create(t, docker: true);
        var repo = Path.Combine(t.Path, "repo");
        File.Delete(Path.Combine(repo, ".git", "commondir"));
        var sub = t.Sub("repo", "sub");
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;
        var host = t.Host();
        var project = Project.Resolve(repo, host);
        File.SetUnixFileMode(sub, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            PenException? error = null;
            var output = CapturingStderr(() => error = Assert.Throws<PenException>(() => new SignCommand(host, project, TimeProvider.System).Run(null)));
            Assert.Contains("not signing: deal with the files", error!.Message);
            Assert.Contains("git wasn't checked", output);
            Assert.Contains("sub", output);
            Assert.False(File.Exists(gitCalls));
        }
        finally { File.SetUnixFileMode(sub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void WhatCouldntBeMovedGetsTheNotCheckedWarningAndNoGit()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        var git = Path.Combine(t.Path, "repo", ".git");
        File.SetUnixFileMode(git, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var (docker, gitCalls) = FakeHost(t);
            using var _ = docker;
            var ok = true;
            var output = CapturingStderr(() => ok = SessionRunner.EndAndRemind(session, TimeProvider.System).CheckFinished);
            Assert.False(ok);
            Assert.Contains("COULD NOT MOVE", output);
            Assert.Contains("git wasn't checked", output);
            Assert.False(File.Exists(gitCalls));
            Assert.True(session.IsOpen());
            Assert.True(File.Exists(session.EndCheckPendingMarker));
        }
        finally { File.SetUnixFileMode(git, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void AFailedCheckStillReportsWhatItMovedBeforeStopping()
    {
        // No known file-system state stops the walk midway, so this covers only
        // the printing: both warnings, what moved first.
        var moved = new List<Quarantined> { new Quarantined.Moved("/p/.git/commondir", "/p/.git/commondir.pen-quarantine", "why") };
        var output = CapturingStderr(() => GitCheckReport.Print("/p", new CheckResult { Moved = moved, Failure = "reason" }, afterSession: true));
        Assert.Contains("mv -n '/p/.git/commondir.pen-quarantine' '/p/.git/commondir'", output);
        Assert.Contains("git wasn't checked: don't run git here (/p)", output);
        Assert.Contains("reason", output);
        Assert.True(output.IndexOf("mv -n '", StringComparison.Ordinal) < output.IndexOf("wasn't checked", StringComparison.Ordinal));
    }

    [Fact]
    public void ARunStopsAfterADeadSessionsCheckFailed_AndTheNextOneProceeds()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        BreakCheck(session);
        var (docker, gitCalls) = FakeHost(t);
        using var _ = docker;
        var repo = Path.Combine(t.Path, "repo");
        var host = t.Host();
        var project = Project.Resolve(repo, host);
        var sessions = Path.Combine(host.GetRuntimeDir(project.Key), "sessions");
        Directory.CreateDirectory(sessions);
        Directory.Move(session.Path, Path.Combine(sessions, "12345678"));
        var run = new SessionRunner(new ProjectContext(host, project, UserConfiguration.Empty, ProjectConfiguration.Empty), new Answers(Console.In, Native.IsATty(0)), RecipeCatalog.Embedded, TimeProvider.System);

        var error = Assert.Throws<PenException>(() => run.Run(new(["true"]) { DockerSource = DockerSource.Flag }));

        Assert.Contains("not starting", error.Message);
        Assert.False(File.Exists(gitCalls));
        Assert.Equal(["12345678"], Directory.GetDirectories(sessions).Select(Path.GetFileName));
        var calls = Path.Combine(t.Path, "calls");
        Assert.All(File.ReadAllLines(calls), c => Assert.True(c.StartsWith("rm ", StringComparison.Ordinal) || c.StartsWith("compose ", StringComparison.Ordinal), c));

        // Its check stays pending until it can finish. Once it can, the next run's recovery checks it again and
        // closes the session, so the run gets past that point. The fake docker has no images, so it stops at the
        // first image call.
        error = Assert.Throws<PenException>(() => run.Run(new(["true"]) { DockerSource = DockerSource.Flag }));
        Assert.Contains("not starting", error.Message);
        Assert.False(File.Exists(gitCalls));
        File.SetUnixFileMode(Path.Combine(sessions, "12345678", "started-with-git"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var next = Record.Exception(() => run.Run(new(["true"]) { DockerSource = DockerSource.Flag }));
        Assert.DoesNotContain("not starting", next?.Message ?? "");
        Assert.DoesNotContain(Directory.GetDirectories(sessions), dir => File.Exists(Path.Combine(dir, "compose.yaml")));
        Assert.Contains(File.ReadAllLines(calls), c => !c.StartsWith("rm ", StringComparison.Ordinal) && !c.StartsWith("compose ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A start refuses while a session's pending check of the working tree is being rerun by another Pen, which holds
    /// the session's lock, so recovery skips it and reports nothing: it says the check is still running, pointing at
    /// no warning, since this Pen printed none.
    /// </summary>
    [Fact]
    public void ARunRefuses_WhileAPendingSessionsLockIsHeldByAnotherPen() =>
        ARunRefuses_WhileASessionsLockIsHeldByAnotherPen(session => session.EndCheckPendingMarker);

    /// <summary>
    /// A start refuses while another Pen is ending a session here, whose check of the working tree is running: its
    /// lock is held, so recovery skips it, and its end hasn't got as far as writing a pending marker.
    /// </summary>
    [Fact]
    public void ARunRefuses_WhileAnotherPenIsEndingASessionHere() =>
        ARunRefuses_WhileASessionsLockIsHeldByAnotherPen(session => session.EndCheckRunningMarker);

    /// <summary>
    /// A start refuses while another Pen is ending a docker session here, whose check of Git is running, as for a
    /// check of the working tree, saying what it checks.
    /// </summary>
    [Fact]
    public void ARunRefuses_WhileAnotherPenIsEndingADockerSessionHere() =>
        ARunRefuses_WhileASessionsLockIsHeldByAnotherPen(session => session.EndCheckRunningMarker, docker: true);

    private static void ARunRefuses_WhileASessionsLockIsHeldByAnotherPen(Func<SessionDir, string> marker,
        bool docker = false)
    {
        using var t = new TempDir();
        var session = Create(t, docker);
        File.WriteAllText(marker(session), "");
        var (fake, gitCalls) = FakeHost(t);
        using var fakeDocker = fake;
        var host = t.Host();
        var project = Project.Resolve(Path.Combine(t.Path, "repo"), host);
        var sessions = Path.Combine(host.GetRuntimeDir(project.Key), "sessions");
        Directory.CreateDirectory(sessions);
        Directory.Move(session.Path, Path.Combine(sessions, "12345678"));
        session = new SessionDir(project.Key, Path.Combine(sessions, "12345678"));
        File.WriteAllText(session.LockFile, "");
        using var held = FileLock.TryTakeExisting(session.LockFile, exclusive: true, out _);
        Assert.NotNull(held);
        var run = new SessionRunner(new ProjectContext(host, project, UserConfiguration.Empty, ProjectConfiguration.Empty), new Answers(Console.In, Native.IsATty(0)), RecipeCatalog.Embedded, TimeProvider.System);

        var error = Assert.Throws<PenException>(() => run.Run(new(["true"])));

        Assert.Equal($"""
            pen: error: not starting: pen is still checking {(docker ? "Git" : "the working tree")} at the end of session 12345678
              hint: wait for that session's end to finish, then run pen again
            """, error.Text());
        Assert.True(session.IsOpen());
        Assert.False(File.Exists(gitCalls));
    }

    /// <summary>The tree warning tells how to put a repo back only when one was moved.</summary>
    [Fact]
    public void TreeWarning_OffersToPutBackOnlyWhatWasMoved()
    {
        var failed = new Quarantined.Failed("/p/a/.git", "couldn't");
        var moved = new Quarantined.Moved("/p/b/.git", "/p/b/.git.pen-quarantine", "why");

        var none = GitCheckWording.TreeWarning("/p", [failed]);
        var some = GitCheckWording.TreeWarning("/p", [moved]);

        Assert.Contains("so it moves those aside too.", none.Details[^1]);
        Assert.DoesNotContain("put it back", none.Details[^1]);
        Assert.EndsWith("If one is yours, inspect it, then put it back as above.", some.Details[^1]);
    }

    /// <summary>
    /// While a dead docker session's check is pending, a session without Docker-in-Docker doesn't start in the project,
    /// or in a folder holding it, since a repo its sandbox planted where the check couldn't look would be served; once
    /// a rerun of the check finishes, it does. (This one then stops at the image, which the fake docker hasn't got.)
    /// </summary>
    [Fact]
    public void ARunWithoutDocker_RefusesWhileADeadSessionsCheckIsPending_HereAndInAFolderHoldingIt()
    {
        using var t = new TempDir();
        var session = Create(t, docker: true);
        BreakCheck(session);
        var (docker, _) = FakeHost(t);
        using var _d = docker;
        var repo = Path.Combine(t.Path, "repo");
        var host = t.Host();
        var project = Project.Resolve(repo, host);
        var sessions = Path.Combine(host.GetRuntimeDir(project.Key), "sessions");
        Directory.CreateDirectory(sessions);
        Directory.Move(session.Path, Path.Combine(sessions, "12345678"));
        var run = new SessionRunner(new ProjectContext(host, project, UserConfiguration.Empty, ProjectConfiguration.Empty), new Answers(Console.In, Native.IsATty(0)), RecipeCatalog.Embedded, TimeProvider.System);

        string? message = null;
        var output = CapturingStderr(() => message = Record.Exception(() => run.Run(new(["true"])))?.Message);

        Assert.Equal("not starting: pen couldn't finish checking the project's Git after an earlier session", message);
        Assert.Contains("git wasn't checked", output);

        // A start in a folder holding the project refuses for it too.
        Assert.Equal(["12345678"], SessionRegistry.FindEndCheckOverlapping(host, "pen-ws-11111111", t.Path).Select(s => s.Id));

        File.SetUnixFileMode(Path.Combine(sessions, "12345678", "started-with-git"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        message = null;
        CapturingStderr(() => message = Record.Exception(() => run.Run(new(["true"])))?.Message);

        Assert.DoesNotContain("not starting", message ?? "");
        Assert.Empty(SessionRegistry.FindEndCheckOverlapping(host, "pen-ws-11111111", t.Path));
    }
}

using System.Diagnostics;

namespace Pen.Tests;

[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH; the console is replaced
public class AgentRunnerTests
{
    /// <summary>
    /// A fake docker whose rm -f notes the removal. Its compose run exits 0 at once, or, with a wait file, notes
    /// that it's running and waits for the removal (as compose waits on its container), then exits 3.
    /// </summary>
    private const string Docker = """
        case "$*" in
          "rm -f "*) : > removed; exit 0 ;;
        esac
        case " $* " in
          *" run --rm "*)
            [ -e wait ] || exit 0
            : > running; i=0; while [ ! -e removed ] && [ $i -lt 400 ]; do sleep 0.05; i=$((i+1)); done; exit 3 ;;
        esac
        exit 0

        """;

    /// <summary>Long enough for a stop's asynchronous container removal to have reached the fake docker.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);

    /// <summary>A session dir under runtime/ in <paramref name="t"/>, which is its runtime dir.</summary>
    private static SessionDir NewSession(TempDir t) => new("pen-repo-0123abcd", t.Sub("runtime", "sessions", "s1"));

    private static string Calls(TempDir t) => Path.Combine(t.Path, "calls");

    private static (int Exit, string Stderr) RunCapturingStderr(Func<int> run)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            var exit = run();
            return (exit, captured.ToString());
        }
        finally
        {
            Console.SetError(stderr);
        }
    }

    [Fact]
    public void SecretsReachTheCommandLineByNameOnly()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        using var signals = new SessionSignals(TimeProvider.System);
        var session = NewSession(t);

        var exit = new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System)
            .Run(["true"], "tok_secret", [new("FOO", "foo_secret")]);

        Assert.Equal(0, exit);
        // -T only when stdin or stdout isn't a terminal, as under a test runner.
        var notTty = Native.IsATty(0) && Native.IsATty(1) ? "" : " -T";
        var call = Assert.Single(File.ReadAllLines(Calls(t)), call => call.StartsWith("compose ", StringComparison.Ordinal));
        Assert.EndsWith($" run --rm --name {session.Container}{notTty} -e GH_TOKEN -e FOO agent true", call,
            StringComparison.Ordinal);
        Assert.DoesNotContain("_secret", call, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHostsColortermReachesTheAgent()
    {
        var env = AgentRunner.WithHostTerminal([new("FOO", "foo")],
            name => name == "COLORTERM" ? "truecolor" : null);

        Assert.Equal([new("COLORTERM", "truecolor"), new("FOO", "foo")], env);
    }

    [Fact]
    public void TheUsersEnvKeepsItsColorterm_AndAnUnsetOneIsntAdded()
    {
        IReadOnlyList<KeyValuePair<string, string>> user = [new("COLORTERM", "24bit")];

        Assert.Same(user, AgentRunner.WithHostTerminal(user, _ => "truecolor"));
        Assert.Empty(AgentRunner.WithHostTerminal([], _ => null));
        Assert.Empty(AgentRunner.WithHostTerminal([], _ => ""));
    }

    [Fact]
    public void AnAgentThatCantStartIsReportedAndReturnsOne()
    {
        using var t = new TempDir();
        using var signals = new SessionSignals(TimeProvider.System);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", t.Sub("empty")); // no docker
        try
        {
            var (exit, stderr) = RunCapturingStderr(() =>
                new AgentRunner(NewSession(t), new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []));

            Assert.Equal(1, exit);
            Assert.Equal("pen: error: docker not found: is it installed and on PATH?\n", stderr);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedRunReportsTheErrorsTheProxyLogged(bool proxyFailed)
    {
        using var t = new TempDir();
        var session = NewSession(t);
        var logs = proxyFailed
            ? """
                echo '{"EventId":1,"LogLevel":"Information","Category":"Pen.Proxy","Message":"pen-proxy started"}'
                echo '{"EventId":4,"LogLevel":"Critical","Category":"Pen.Proxy","Message":"pen-proxy start failed: bad"}'
                echo 'pen-proxy start: fs.suid_dumpable is 1 on the host; it must be 0 or 2' >&2
                """
            : """
                echo '{"EventId":1,"LogLevel":"Information","Category":"Pen.Proxy","Message":"pen-proxy started"}'
                """;
        using var fake = new FakeDocker(t, $$"""
            case " $* " in
              *" run --rm "*) exit 1 ;;
              " logs --tail 50 {{session.ProxyContainer}} ")
                {{logs}}
                ;;
            esac
            """);
        using var signals = new SessionSignals(TimeProvider.System);

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []));

        Assert.Equal(1, exit);
        Assert.Equal(proxyFailed
            ? "pen: the session's proxy reported:\n  pen-proxy start failed: bad\n"
                + "  pen-proxy start: fs.suid_dumpable is 1 on the host; it must be 0 or 2\n"
            : "", stderr);
    }

    [Fact]
    public void AFailedDockerRunReportsTheErrorsProxyDindLoggedToo()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        File.WriteAllText(session.DockerMarker, "");
        Directory.CreateDirectory(session.ProxyDindConfigDir);
        File.WriteAllText(session.ProxyDindConfigPath, "{}");
        const string Failed = """echo '{"EventId":4,"LogLevel":"Error","Message":"lost /repo/.git"}'""";
        using var fake = new FakeDocker(t, $$"""
            case " $* " in
              *" run --rm "*) exit 1 ;;
              " logs --tail 50 {{session.ProxyContainer}} ") {{Failed}} ;;
              " logs --tail 50 {{session.ProxyDindContainer}} ") {{Failed}} ;;
            esac
            """);
        using var signals = new SessionSignals(TimeProvider.System);
        var env = new Dictionary<string, string> { ["PEN_UID"] = "501", ["PEN_GID"] = "20" };

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(session, env, signals, TimeProvider.System).Run(["true"], null, []));

        Assert.Equal(1, exit);
        Assert.Equal("pen: the session's proxy reported:\n  lost /repo/.git\n"
            + "pen: the session's proxy-dind reported:\n  lost /repo/.git\n", stderr);
    }

    [Fact]
    public void TheProxysErrorsAreTheLastFew_AndEscapedWhenShown()
    {
        var stdout = string.Concat(Enumerable.Range(1, 12).Select(i =>
            $$"""{"LogLevel":"Error","Message":"error {{i}}"}""" + "\n"));
        var errors = AgentRunner.SelectProxyErrors(stdout + "{\"LogLevel\":\"Warning\",\"Message\":\"w\"}\nnot json\n", "");
        Assert.Equal(Enumerable.Range(3, 10).Select(i => $"error {i}"), errors);
        Assert.Equal(["a\u001b[2Jb"], AgentRunner.SelectProxyErrors("", "a\u001b[2Jb\n"));
    }

    [Fact]
    public void TheProxyStartsOnceTheAgentsContainerRuns()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        using var fake = new FakeDocker(t, $$"""
            case " $* " in
              *" run --rm "*)
                i=0; while [ ! -e proxy-up ] && [ $i -lt 200 ]; do sleep 0.05; i=$((i+1)); done
                [ -e proxy-up ] || exit 9
                exit 0 ;;
              " ps -a --filter name=^/?{{session.Container}}$ --filter status=running "*)
                n=$(cat polls 2>/dev/null || echo 0); n=$((n + 1)); echo $n > polls
                # Running from the third look on.
                [ $n -lt 3 ] || echo {{session.Container}}
                exit 0 ;;
              *" up -d --no-deps proxy ") : > proxy-up; exit 0 ;;
            esac
            exit 0
            """);
        using var signals = new SessionSignals(TimeProvider.System);

        var exit = new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []);

        Assert.Equal(0, exit);
        Assert.Equal("3", File.ReadAllText(Path.Combine(t.Path, "polls")).Trim());
        var calls = ReadCallLines(t);
        Assert.EndsWith($" -p {session.ComposeProject} up -d --no-deps proxy",
            Assert.Single(calls, call => call.Contains(" up ", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.True(File.Exists(session.ProxyStartedMarker), "the proxy's start is recorded");
    }

    [Fact]
    public void AProxyStartThatCantBeRecordedEndsTheSession_SayingWhy()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        // Something in the way of the marker.
        Directory.CreateDirectory(session.ProxyStartedMarker);
        using var fake = new FakeDocker(t, $$"""
            case " $* " in
              *" run --rm "*)
                i=0; while [ ! -e removed ] && [ $i -lt 200 ]; do sleep 0.05; i=$((i+1)); done
                exit 137 ;;
              " ps -a --filter name=^/?{{session.Container}}$ --filter status=running "*) echo {{session.Container}}; exit 0 ;;
              " rm -f {{session.Container}} ") : > removed; exit 0 ;;
            esac
            exit 0
            """);
        using var signals = new SessionSignals(TimeProvider.System);

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []));

        Assert.Equal(137, exit);
        Assert.StartsWith(
            "pen: error: couldn't record that the session's proxy started, so the session is ending: ", stderr);
        Assert.Contains($"rm -f {session.Container}", ReadCallLines(t));
    }

    [Fact]
    public void AProxyThatWontStartEndsTheSession_SayingWhy()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        using var fake = new FakeDocker(t, $$"""
            case " $* " in
              *" run --rm "*)
                i=0; while [ ! -e removed ] && [ $i -lt 200 ]; do sleep 0.05; i=$((i+1)); done
                exit 137 ;;
              " ps -a --filter name=^/?{{session.Container}}$ --filter status=running "*) echo {{session.Container}}; exit 0 ;;
              *" up -d --no-deps proxy ") echo 'Error response from daemon: no such image' >&2; exit 1 ;;
              " rm -f {{session.Container}} ") : > removed; exit 0 ;;
            esac
            exit 0
            """);
        using var signals = new SessionSignals(TimeProvider.System);

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []));

        Assert.Equal(137, exit);
        Assert.StartsWith("pen: error: couldn't start the session's proxy, so the session is ending: Error response from daemon: no such image\n",
            stderr);
        Assert.Contains($"rm -f {session.Container}", ReadCallLines(t));
        Assert.False(File.Exists(session.ProxyStartedMarker), "a proxy that didn't start is recorded as started");
    }

    [Fact]
    public void AnAgentThatExitsBeforeItsProxyStartsIsntBlamedOnTheProxy()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        // The agent's entrypoint fails as the proxy starts, so compose run removes its container and up can't join
        // its PID namespace.
        using var fake = new FakeDocker(t, $$"""
            case " $* " in
              *" run --rm "*)
                i=0; while [ ! -e gone ] && [ $i -lt 200 ]; do sleep 0.05; i=$((i+1)); done
                sleep 0.2; exit 1 ;;
              " ps -a --filter name=^/?{{session.Container}}$ --filter status=running "*)
                [ -e gone ] || echo {{session.Container}}; exit 0 ;;
              *" up -d --no-deps proxy ")
                : > gone
                echo 'Error response from daemon: No such container: {{session.Container}}' >&2; exit 1 ;;
            esac
            exit 0
            """);
        using var signals = new SessionSignals(TimeProvider.System);

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []));

        Assert.Equal(1, exit);
        Assert.DoesNotContain("proxy", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain($"rm -f {session.Container}", ReadCallLines(t));
    }

    [Fact]
    public void AStopWhileProxyDindStartsEndsTheSessionWithoutAnError()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        File.WriteAllText(session.DockerMarker, "");
        Directory.CreateDirectory(session.ProxyDindConfigDir);
        File.WriteAllText(session.ProxyDindConfigPath, "{}");
        using var fake = new FakeDocker(t, """
            case " $* " in
              *" up -d --wait --no-deps dind "*) exit 0 ;;
              *" up -d --no-deps proxy-dind "*) sleep 1; echo boom >&2; exit 1 ;;
            esac
            exit 0
            """);
        using var signals = new SessionSignals(TimeProvider.System);
        var env = new Dictionary<string, string> { ["PEN_UID"] = "501", ["PEN_GID"] = "20" };
        var stop = new Thread(() =>
        {
            Thread.Sleep(300);
            signals.RequestStop();
        });
        stop.Start();

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(session, env, signals, TimeProvider.System).Run(["true"], null, []));
        stop.Join();

        Assert.Equal(1, exit);
        Assert.Equal("pen: stopped before the session started\n", stderr);
    }

    [Fact]
    public void AStopBeforeTheStartNeverStartsTheAgent()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        using var signals = new SessionSignals(TimeProvider.System);
        signals.RequestStop();

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(NewSession(t), new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []));
        Thread.Sleep(Settle);

        Assert.Equal(1, exit);
        Assert.Equal("pen: stopped before the session started\n", stderr);
        Assert.False(File.Exists(Calls(t)), "docker was run");
    }

    [Fact]
    public void AStopWhileTheAgentRunsRemovesItsContainer()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        File.WriteAllText(Path.Combine(t.Path, "wait"), "");
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromSeconds(5) };
        var session = NewSession(t);
        var running = Path.Combine(t.Path, "running");
        var stopper = new Thread(() =>
        {
            var waited = Stopwatch.StartNew();
            while (!File.Exists(running) && waited.Elapsed < TimeSpan.FromSeconds(20))
                Thread.Sleep(10);
            signals.RequestStop();
        });
        stopper.Start();

        var exit = new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []);
        stopper.Join();

        Assert.True(File.Exists(running), "the agent never started");
        Assert.Equal(3, exit); // compose ended on its own once the container went, before any signal
        Assert.EndsWith($"rm -f {session.Container}\n", File.ReadAllText(Calls(t)), StringComparison.Ordinal);
    }

    [Fact]
    public void AStopAfterTheAgentEndedTouchesNothing()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };

        var exit = new AgentRunner(NewSession(t), new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []);
        signals.RequestStop(); // a hangup during teardown, say
        Thread.Sleep(Settle);

        Assert.Equal(0, exit);
        var calls = File.ReadAllLines(Calls(t));
        Assert.Single(calls, call => call.Contains(" run --rm ", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, call => call.StartsWith("rm ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A fake docker whose compose run exits 129 at once, as compose does when the terminal's hangup reaches it,
    /// leaving the container running unless there's a stopped file, or paused with a paused file (where docker exec
    /// fails). Its docker wait gives the agent's status, 5 or what a status file holds, once the agent has been
    /// stopped, or with a wait-for-removal file, 137 once rm -f has run.
    /// </summary>
    private static string HungUpCompose(SessionDir session) => $$"""
        case " $* " in
          *" run --rm "*) exit 129 ;;
          " ps -a --filter name=^/?{{session.Container}}$ "*)
            state=running; [ ! -e paused ] || state=paused; [ ! -e stopped ] || state=exited
            case " $* " in *" --filter status=$state "*) echo {{session.Container}} ;; esac; exit 0 ;;
          " exec -u 0 {{session.Container}} "*) [ ! -e paused ] || exit 1; : > agent-stopped; exit 0 ;;
          " wait {{session.Container}} ")
            if [ -e gone ]; then echo "Error response from daemon: No such container" >&2; exit 1; fi
            if [ -e wait-for-removal ]; then
              i=0; while [ ! -e removed ] && [ $i -lt 400 ]; do sleep 0.05; i=$((i+1)); done; echo 137; exit 0
            fi
            i=0; while [ ! -e agent-stopped ] && [ $i -lt 400 ]; do sleep 0.05; i=$((i+1)); done
            if [ -e status ]; then cat status; else echo 5; fi; exit 0 ;;
          " rm -f "*) : > removed; exit 0 ;;
        esac
        exit 0

        """;

    private static string[] ReadCallLines(TempDir t) => File.ReadAllLines(Calls(t));

    [Fact]
    public void ComposeExitingUnderAContainerKeptForAttachedProcesses_StopsTheAgentAndEndsWithItsStatus()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        using var fake = new FakeDocker(t, HungUpCompose(session));
        using var attached = FileLock.TryTake(session.AttachGateFile, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []));

        Assert.Equal(5, exit);
        Assert.Equal("", stderr);
        Assert.True(signals.Stopping);
        var calls = ReadCallLines(t);
        Assert.Contains($"exec -u 0 {session.Container} /usr/local/bin/pen-entrypoint --stop-agent", calls);
        Assert.Contains($"wait {session.Container}", calls);
        Assert.DoesNotContain(calls, call => call.StartsWith("rm ", StringComparison.Ordinal));
    }

    /// <summary>An agent that exited 0 ends the session with 0, not with compose's status.</summary>
    [Fact]
    public void AWaitedStatusOfZeroIsTheSessions()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        using var fake = new FakeDocker(t, HungUpCompose(session));
        File.WriteAllText(Path.Combine(t.Path, "status"), "0\n");
        using var attached = FileLock.TryTake(session.AttachGateFile, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };

        var exit = new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []);

        Assert.Equal(0, exit);
        Assert.Contains($"wait {session.Container}", ReadCallLines(t));
    }

    /// <summary>
    /// A docker session's container paused by pen worktree add or remove is still waited for, and the agent is stopped
    /// once it's unpaused, rather than teardown removing it under the attached processes.
    /// </summary>
    [Fact]
    public void ComposeExitingUnderAPausedContainerKeptForAttachedProcesses_WaitsForIt()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        File.WriteAllText(session.DockerMarker, "");
        using var fake = new FakeDocker(t, HungUpCompose(session));
        var paused = Path.Combine(t.Path, "paused");
        File.WriteAllText(paused, "");
        using var attached = FileLock.TryTake(session.AttachGateFile, exclusive: false);
        using var pausing = FileLock.TryTake(SessionPause.GetAdminLockFile(session.RuntimeDir), exclusive: true);
        Assert.NotNull(pausing);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };
        var execWhilePaused = true;
        var unpauser = new Thread(() =>
        {
            var waited = Stopwatch.StartNew();
            while (!(File.Exists(Calls(t)) && ReadCallLines(t).Contains($"wait {session.Container}"))
                && waited.Elapsed < TimeSpan.FromSeconds(20))
            {
                Thread.Sleep(10);
            }
            Thread.Sleep(Settle);
            execWhilePaused = ReadCallLines(t).Any(call => call.StartsWith("exec ", StringComparison.Ordinal));
            File.Delete(paused);
            pausing.Dispose();
        });
        unpauser.Start();

        var exit = new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []);
        unpauser.Join();

        Assert.False(execWhilePaused, "the agent was stopped while the session was paused");
        Assert.Equal(5, exit);
        var calls = ReadCallLines(t);
        Assert.Single(calls, call => call.StartsWith("exec ", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, call => call.StartsWith("rm ", StringComparison.Ordinal));
    }

    /// <summary>Without attached processes, compose's exit ends the session at once, with no docker call.</summary>
    [Fact]
    public void ComposeExitingWithoutAttachedProcessesEndsTheSessionAsBefore()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        using var fake = new FakeDocker(t, HungUpCompose(session));
        File.WriteAllText(session.AttachGateFile, "");
        using var signals = new SessionSignals(TimeProvider.System);

        var exit = new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []);

        Assert.Equal(129, exit);
        Assert.False(signals.Stopping);
        // The proxy's start looks for the container running; only the wait for attached processes looks for it paused.
        Assert.DoesNotContain(ReadCallLines(t), call =>
            call.Contains("status=paused", StringComparison.Ordinal) || call.StartsWith("exec ", StringComparison.Ordinal)
                || call.StartsWith("wait ", StringComparison.Ordinal));
    }

    /// <summary>A container that has stopped (compose's normal exit) leaves nothing to wait for.</summary>
    [Fact]
    public void ComposeExitingAfterTheContainerStoppedEndsTheSessionAsBefore()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        using var fake = new FakeDocker(t, HungUpCompose(session));
        File.WriteAllText(Path.Combine(t.Path, "stopped"), "");
        using var attached = FileLock.TryTake(session.AttachGateFile, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System);

        var exit = new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []);

        Assert.Equal(129, exit);
        Assert.False(signals.Stopping);
        Assert.DoesNotContain(ReadCallLines(t), call =>
            call.StartsWith("exec ", StringComparison.Ordinal) || call.StartsWith("wait ", StringComparison.Ordinal));
    }

    /// <summary>A container removed before docker wait saw it: the session ends with compose's status, quietly.</summary>
    [Fact]
    public void AContainerGoneBeforeTheWaitEndsTheSessionWithComposesStatus()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        using var fake = new FakeDocker(t, HungUpCompose(session));
        File.WriteAllText(Path.Combine(t.Path, "gone"), "");
        using var attached = FileLock.TryTake(session.AttachGateFile, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };

        var (exit, stderr) = RunCapturingStderr(() =>
            new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []));

        Assert.Equal(129, exit);
        Assert.Equal("", stderr);
        Assert.Contains($"wait {session.Container}", ReadCallLines(t));
    }

    /// <summary>
    /// The hangup that killed compose stops nothing more once it reaches Pen; a second removes the container, which
    /// ends the wait with the status compose would have given.
    /// </summary>
    [Fact]
    public void WhileWaitingASecondStopRemovesTheContainer()
    {
        using var t = new TempDir();
        var session = NewSession(t);
        using var fake = new FakeDocker(t, HungUpCompose(session));
        File.WriteAllText(Path.Combine(t.Path, "wait-for-removal"), "");
        using var attached = FileLock.TryTake(session.AttachGateFile, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromSeconds(5) };
        var removedAfterFirst = true;
        var stopper = new Thread(() =>
        {
            var waited = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(t.Path, "agent-stopped")) && waited.Elapsed < TimeSpan.FromSeconds(20))
                Thread.Sleep(10);
            signals.RequestStop();
            Thread.Sleep(Settle);
            removedAfterFirst = File.Exists(Path.Combine(t.Path, "removed"));
            signals.RequestStop();
        });
        stopper.Start();

        var exit = new AgentRunner(session, new Dictionary<string, string>(), signals, TimeProvider.System).Run(["true"], null, []);
        stopper.Join();

        Assert.False(removedAfterFirst, "the first stop removed the container");
        Assert.Equal(137, exit);
        Assert.Single(ReadCallLines(t), call => call.StartsWith("exec ", StringComparison.Ordinal));
        Assert.Equal($"rm -f {session.Container}", ReadCallLines(t)[^1]);
    }
}

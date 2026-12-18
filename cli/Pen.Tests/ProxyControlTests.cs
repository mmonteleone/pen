using System.Diagnostics;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>
/// <see cref="ProxyControl"/> against a fake docker whose <c>compose exec … pen-proxy control</c> runs a scripted
/// bridge: bridge1.sh for the first exec, bridge2.sh for the second, and so on, each logging the lines it reads to
/// received1, received2 and so on. Its <c>compose ps</c> prints the next line of states (running once they run
/// out), and its <c>docker ps</c> of the agent's container prints agent-state (running without one).
/// </summary>
[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH
public class ProxyControlTests
{
    private const string Docker = """
        case "$*" in
          *" ps --all --format {{.State}} proxy")
            n=$(cat ps-count 2>/dev/null || echo 0); n=$((n + 1)); echo $n > ps-count
            if [ -e states ] && [ "$(wc -l < states)" -ge $n ]; then sed -n "${n}p" states; else echo running; fi
            exit 0 ;;
          "ps --all --filter name=^/?pen-repo-0123abcd-s1-agent\$ --format {{.State}}")
            n=$(cat agent-count 2>/dev/null || echo 0); n=$((n + 1)); echo $n > agent-count
            if [ -e agent-state ]; then cat agent-state; else echo running; fi
            exit 0 ;;
          *" exec -T -u 501:20 proxy pen-proxy control")
            n=$(cat exec-count 2>/dev/null || echo 0); n=$((n + 1)); echo $n > exec-count
            script=bridge$n.sh
            [ -e "$script" ] || script=bridgelast.sh
            RECEIVED=received$n exec sh "$script" ;;
        esac
        exit 1

        """;

    /// <summary>A bridge to a well-behaved pen-proxy: it logs each line and answers it.</summary>
    private const string Serving = """
        while IFS= read -r line; do
          printf '%s\n' "$line" >> "$RECEIVED"
          case $line in
            *'"type":"hello"'*) echo '{"type":"hello","version":1}' ;;
            *'"type":"set-policy"'*)
              revision=$(printf '%s' "$line" | sed 's/.*"revision":\([0-9]*\).*/\1/')
              echo "{\"type\":\"applied\",\"revision\":$revision}" ;;
            *'"type":"status"'*)
              echo '{"type":"status","ready":true,"components":[{"name":"control","state":"ready"}],"policyRevision":0,"counters":{"x":1}}' ;;
            *'"type":"subscribe"'*) echo '{"type":"subscribed"}' ;;
          esac
        done

        """;

    /// <summary>Answers the hello, then logs the next line and leaves the rest to <paramref name="then"/>.</summary>
    private static string AfterHello(string then) => $$"""
        IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
        echo '{"type":"hello","version":1}'
        IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
        {{then}}

        """;

    private static readonly ProxyControlTiming Quick = new(
        Exchange: TimeSpan.FromSeconds(10),
        Answer: TimeSpan.FromSeconds(10),
        Restart: TimeSpan.FromSeconds(10),
        Poll: TimeSpan.FromMilliseconds(20),
        Grace: TimeSpan.FromSeconds(2));

    private static readonly EgressPolicy Policy = new([".github.com"], open: false, deny: ["evil.github.com"], []);

    private static SessionDir Session(TempDir t) =>
        new("pen-repo-0123abcd", t.Sub("runtime", "sessions", "s1"));

    private static ProxyControl Connect(TempDir t, ProxyControlTiming? timing = null)
    {
        var session = Session(t);
        return new ProxyControl(
            new ComposeClient(session, new Dictionary<string, string>()), "501:20", "s1", session.Container,
            session.ProxyStartedMarker, timing ?? Quick, TimeProvider.System);
    }

    private static void WriteBridge(TempDir t, string name, string script) =>
        File.WriteAllText(Path.Combine(t.Path, $"bridge{name}.sh"), script);

    private static string[] Received(TempDir t, int exec) =>
        File.ReadAllLines(Path.Combine(t.Path, $"received{exec}"));

    private static int Count(TempDir t, string counter) =>
        File.Exists(Path.Combine(t.Path, counter)) ? int.Parse(File.ReadAllText(Path.Combine(t.Path, counter))) : 0;

    [Fact]
    public void SetPolicy_SendsTheWholePolicy_AsTheHostUser_AndReturnsOnceApplied()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", Serving);
        using var control = Connect(t);

        var inForce = control.SetPolicy(Policy, 5);

        Assert.Equal(5, inForce);
        Assert.Equal(
            [
                """{"type":"hello","version":1}""",
                """
                {"type":"set-policy","revision":5,"policy":{"namedAllow":[".github.com"],"open":false,"deny":["evil.github.com"],"toolDomains":[]}}
                """,
            ],
            Received(t, 1));
        var call = Assert.Single(File.ReadAllLines(Path.Combine(t.Path, "calls")));
        Assert.EndsWith(" -p pen-repo-0123abcd-s1 exec -T -u 501:20 proxy pen-proxy control", call,
            StringComparison.Ordinal);
    }

    [Fact]
    public void KeepsOneBridgeForSeveralRequests()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", Serving);
        using var control = Connect(t);

        control.SetPolicy(Policy, 1);
        var status = control.ReadStatus();
        control.SetPolicy(Policy, 2);

        Assert.True(status.Ready);
        Assert.Equal([new("control", "ready")], status.Components);
        Assert.Equal(1, status.Counters["x"]);
        Assert.Equal(1, Count(t, "exec-count"));
        Assert.Equal(4, Received(t, 1).Length);
    }

    /// <summary>A status read once has the exchange's deadline for a new bridge's hello, and for the status, which
    /// it says is overdue past its own deadline.</summary>
    [Fact]
    public void ReadStatusOnce_WaitsTheExchangeForTheHello_AndForTheStatus_SayingWhenItsOverdue()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """
            IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
            sleep 0.5
            echo '{"type":"hello","version":1}'
            IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
            sleep 5

            """);
        using var control = Connect(t, Quick with
        {
            Exchange = TimeSpan.FromSeconds(1), Answer = TimeSpan.FromMilliseconds(250),
            Grace = TimeSpan.FromMilliseconds(100),
        });
        var elapsed = Stopwatch.StartNew();
        var overdue = new List<TimeSpan>();

        var error = Assert.Throws<PenException>(() => control.ReadStatusOnce(() => overdue.Add(elapsed.Elapsed)));

        Assert.Equal("the proxy of the session s1 didn't answer within 1 s", error.Message);
        Assert.Equal(2, Received(t, 1).Length);
        var at = Assert.Single(overdue);
        Assert.True(at < TimeSpan.FromSeconds(1.2), $"said it was overdue after {at}");
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2.5), $"took {elapsed.Elapsed}");
    }

    /// <summary>The exchange's deadline for the status runs from its request, not from when it went overdue.</summary>
    [Fact]
    public void ReadStatusOnce_GivesTheStatusTheExchangeFromItsRequest_NotFromWhenItWentOverdue()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """
            IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
            sleep 0.5
            echo '{"type":"hello","version":1}'
            IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
            sleep 5

            """);
        using var control = Connect(t, Quick with
        {
            Exchange = TimeSpan.FromSeconds(1), Answer = TimeSpan.FromMilliseconds(800),
            Grace = TimeSpan.FromMilliseconds(100),
        });
        var elapsed = Stopwatch.StartNew();

        Assert.Throws<PenException>(() => control.ReadStatusOnce(() => { }));

        // The hello takes 0.5 s and the status 1 s from its request; counted from when it went overdue, 1.8 s.
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2.0), $"took {elapsed.Elapsed}");
    }

    /// <summary>A status that comes once it's overdue, within the exchange, is the status, even when the caller
    /// takes longer than that over the overdue status.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1500)]
    public void ReadStatusOnce_TakesAStatusThatComesOnceOverdue(int callerTakesMs)
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""
            sleep 0.5
            echo '{"type":"status","ready":true,"components":[],"policyRevision":0,"counters":{}}'
            sleep 5
            """));
        using var control = Connect(t, Quick with
        {
            Exchange = TimeSpan.FromSeconds(1), Answer = TimeSpan.FromMilliseconds(100),
            Grace = TimeSpan.FromMilliseconds(100),
        });
        var overdue = 0;

        var status = control.ReadStatusOnce(() =>
        {
            overdue++;
            Thread.Sleep(callerTakesMs);
        });

        Assert.True(status.Ready);
        Assert.Equal(1, overdue);
    }

    [Fact]
    public void SetPolicy_RefusesAnAppliedRevisionThatIsntTheOneSent()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""echo '{"type":"applied","revision":4}'"""));
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.Equal("the proxy of the session s1 applied revision 4 of the policy, not 5", error.Message);
    }

    [Fact]
    public void SetPolicy_TakesAStaleRevisionError_WhenTheProxyHoldsANewerOne()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""
            echo '{"type":"error","code":"stale-revision","message":"old","revision":9}'
            """));
        using var control = Connect(t);

        Assert.Equal(9, control.SetPolicy(Policy, 5));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void SetPolicy_RefusesAStaleRevisionError_NamingThatRevisionOrAnOlderOne(long held)
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello($$"""
            echo '{"type":"error","code":"stale-revision","message":"old","revision":{{held}}}'
            """));
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.Equal("the proxy of the session s1 refused it: old (stale-revision)", error.Message);
    }

    [Fact]
    public void SetPolicy_RefusesARevisionConflict_WhereAnotherPolicyHoldsThatRevision()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""
            echo '{"type":"error","code":"revision-conflict","message":"another","revision":5}'
            """));
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.Equal("the proxy of the session s1 refused it: another (revision-conflict)", error.Message);
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("501", "20")]
    public void ForSession_RunsTheBridgeAsTheSessionsUser_RootUnderRootlessDocker(string uid, string gid)
    {
        var env = new Dictionary<string, string> { ["PEN_UID"] = uid, ["PEN_GID"] = gid };

        Assert.Equal($"{uid}:{gid}", ProxyControl.ReadUser(env));
    }

    [Fact]
    public void BridgeCommand_AsRoot_DropsEveryCapabilityBeforeRunningTheBridge()
    {
        Assert.Equal(
            [
                "/bin/setpriv", "--reuid=0", "--regid=0", "--clear-groups",
                "--inh-caps=-all", "--ambient-caps=-all", "--bounding-set=-all",
                "--securebits=+noroot,+noroot_locked,+no_setuid_fixup,+no_setuid_fixup_locked,+keep_caps_locked",
                "--no-new-privs", "--", "/usr/local/bin/pen-proxy", "control",
            ],
            ProxyControl.BridgeCommand("0:0"));
    }

    [Theory]
    [InlineData("501:20")]
    [InlineData("1000:0")]
    [InlineData("10:10")]
    public void BridgeCommand_AsAnotherUser_RunsTheBridgeAsItIs(string user) =>
        Assert.Equal(["pen-proxy", "control"], ProxyControl.BridgeCommand(user));

    [Theory]
    [InlineData(null, "20", "PEN_UID")]
    [InlineData("501", null, "PEN_GID")]
    [InlineData("-1", "20", "PEN_UID")]
    [InlineData("501", "4294967295", "PEN_GID")]
    [InlineData(" 501", "20", "PEN_UID")]
    [InlineData("501", "2O", "PEN_GID")]
    public void ForSession_RefusesAnEnvWithoutValidIds(string? uid, string? gid, string named)
    {
        var env = new Dictionary<string, string>();
        if (uid is not null)
            env["PEN_UID"] = uid;
        if (gid is not null)
            env["PEN_GID"] = gid;

        var error = Assert.Throws<PenException>(() => ProxyControl.ReadUser(env));

        Assert.Equal($"the session's env has no valid {named}", error.Message);
    }

    [Fact]
    public void AnErrorFromTheProxyIsEscaped()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""
            printf '%s\n' '{"type":"error","code":"invalid-policy","message":"bad\u001b[31m\nentry"}'
            """));
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.DoesNotContain('\u001b', error.Message);
        Assert.DoesNotContain('\n', error.Message);
        Assert.StartsWith("the proxy of the session s1 refused it: bad", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunningProxyThatSendsALineThatIsntAReply_FailsTheCallOnceTheBoundIsUp_NeverCountingAsApplied()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""echo 'applied 5'"""));
        using var control = Connect(t, Quick with { Restart = TimeSpan.FromMilliseconds(500) });

        var error = Assert.Throws<PenException>(() => control.SetPolicyIfRunning(Policy, 5));

        Assert.Equal(
            "couldn't reach the proxy of the session s1: it sent something that isn't a control reply: applied 5",
            error.Message);
        Assert.True(Count(t, "exec-count") > 1, "it didn't retry");
    }

    [Fact]
    public void QuotesTheStartOfALineThatIsntAReply_Escaped()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""printf '\033[31m%0300d\n' 0"""));
        using var control = Connect(t, Quick with { Restart = TimeSpan.FromMilliseconds(200) });

        var error = Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.DoesNotContain('\u001b', error.Message);
        Assert.EndsWith(new string('0', 195) + "…", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('0', 196), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesAProxyOfAnotherVersion()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """read -r line; echo '{"type":"hello","version":2}'""");
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.ReadStatus());

        Assert.Equal("the proxy of the session s1 speaks control protocol 2, and this pen 1", error.Message);
        Assert.Equal(1, Count(t, "exec-count"));
    }

    [Fact]
    public void KillsTheBridgeWhenAnAnswerIsLate()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""echo $$ > bridge.pid; exec sleep 30"""));
        using var control = Connect(t, Quick with { Exchange = TimeSpan.FromMilliseconds(500) });
        var started = Stopwatch.GetTimestamp();

        var error = Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.Equal("the proxy of the session s1 didn't answer within 0.5 s", error.Message);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10));
        var pid = int.Parse(File.ReadAllText(Path.Combine(t.Path, "bridge.pid")));
        Assert.True(SpinWait.SpinUntil(() => !IsRunning(pid), TimeSpan.FromSeconds(10)), "the bridge lives on");
        Assert.Equal(1, Count(t, "exec-count"));
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("exit 137")]
    [InlineData("""echo 'pen-proxy: the connection to the control socket /run/pen-proxy/control.sock failed' >&2; exit 3""")]
    [InlineData("exit 0")]
    public void WhenTheProxyGoesAway_ReopensAndResendsThePolicyInForce_First(string goingAway)
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        // The first bridge serves the policy, then ends at the next request; the second serves everything.
        WriteBridge(t, "1", $$"""
            IFS= read -r line; echo '{"type":"hello","version":1}'
            IFS= read -r line; echo '{"type":"applied","revision":5}'
            IFS= read -r line
            {{goingAway}}
            """);
        WriteBridge(t, "last", Serving);
        using var control = Connect(t);
        control.SetPolicy(Policy, 5);

        var status = control.ReadStatus();

        Assert.True(status.Ready);
        Assert.Equal(2, Count(t, "exec-count"));
        var second = Received(t, 2);
        Assert.Equal(3, second.Length);
        Assert.StartsWith("""{"type":"set-policy","revision":5,""", second[1], StringComparison.Ordinal);
        Assert.Equal("""{"type":"status"}""", second[2]);
    }

    [Fact]
    public void AProxyHoldingANewerRevisionAfterAReopen_CountsAsResent()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "1", """
            IFS= read -r line; echo '{"type":"hello","version":1}'
            IFS= read -r line; echo '{"type":"applied","revision":5}'
            exit 137
            """);
        WriteBridge(t, "last", AfterHello("""
            echo '{"type":"error","code":"stale-revision","message":"old","revision":7}'
            IFS= read -r line
            echo '{"type":"status","ready":false,"components":[],"policyRevision":7,"counters":{}}'
            """));
        using var control = Connect(t);
        control.SetPolicy(Policy, 5);

        Assert.Equal(7, control.ReadStatus().PolicyRevision);
    }

    [Fact]
    public void AStateCheckThatHangs_IsBounded()
    {
        using var t = new TempDir();
        const string PsCase = "*\" ps --all --format {{.State}} proxy\")\n";
        using var fake = new FakeDocker(t, Docker.Replace(PsCase, PsCase + "    sleep 30\n", StringComparison.Ordinal));
        WriteBridge(t, "last", """
            echo 'Error response from daemon: Container 0123 is restarting, wait until the container is running' >&2
            exit 1
            """);
        using var control = Connect(t, Quick with
        {
            Exchange = TimeSpan.FromMilliseconds(300), Restart = TimeSpan.FromMilliseconds(500),
        });
        var started = Stopwatch.GetTimestamp();

        Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10), "the state check wasn't bounded");
    }

    [Fact]
    public void SetPolicy_IsntPrecededByTheOldPolicyAfterAReopen()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "1", """
            IFS= read -r line; echo '{"type":"hello","version":1}'
            IFS= read -r line; echo '{"type":"applied","revision":5}'
            IFS= read -r line; exit 137
            """);
        WriteBridge(t, "last", Serving);
        using var control = Connect(t);
        control.SetPolicy(Policy, 5);

        Assert.Equal(6, control.SetPolicy(Policy, 6));

        var second = Received(t, 2);
        Assert.Equal(2, second.Length);
        Assert.StartsWith("""{"type":"set-policy","revision":6,""", second[1], StringComparison.Ordinal);
    }

    [Fact]
    public void RetriesWhileDockerSaysTheContainerIsRestarting()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "1", """
            echo 'Error response from daemon: Container 0123 is restarting, wait until the container is running' >&2
            exit 1
            """);
        WriteBridge(t, "2", """
            echo "pen-proxy: pen-proxy isn't listening on /run/pen-proxy/control.sock" >&2
            exit 1
            """);
        WriteBridge(t, "last", Serving);
        File.WriteAllLines(Path.Combine(t.Path, "states"), ["restarting", "restarting", "running"]);
        using var control = Connect(t);

        Assert.Equal(5, control.SetPolicy(Policy, 5));

        Assert.Equal(3, Count(t, "exec-count"));
        Assert.True(Count(t, "ps-count") >= 3);
    }

    [Fact]
    public void GivesUpAtOnceWhenThereIsNoProxy()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """echo 'service "proxy" is not running' >&2; exit 1""");
        File.WriteAllLines(Path.Combine(t.Path, "states"), [""]);
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.Equal("couldn't reach the proxy of the session s1: it isn't running", error.Message);
        Assert.Equal(1, Count(t, "exec-count"));
    }

    [Theory]
    [InlineData("exited")]
    [InlineData("dead")]
    public void AProxyThatStoppedWhileTheAgentRuns_LeavesTheSessionWithoutANetwork(string state)
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """echo 'service "proxy" is not running' >&2; exit 1""");
        File.WriteAllLines(Path.Combine(t.Path, "states"), [state]);
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.SetPolicyIfRunning(Policy, 5));

        Assert.Equal("the proxy of the session s1 has stopped, so the session has no network", error.Message);
        Assert.Equal("end the session and start it again", error.Hint);
        Assert.Equal(1, Count(t, "exec-count"));
    }

    [Fact]
    public void SetPolicyIfRunning_LeavesAProxyNotCreatedYetToProxyJson()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """echo 'service "proxy" is not running' >&2; exit 1""");
        File.WriteAllLines(Path.Combine(t.Path, "states"), [""]);
        using var control = Connect(t);

        Assert.Null(control.SetPolicyIfRunning(Policy, 5));
        Assert.Equal(1, Count(t, "exec-count"));
    }

    [Fact]
    public void SetPolicyIfRunning_TakesAMissingProxyOncePenStartedOne_AsRemoved_LeavingNoNetwork()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """echo 'service "proxy" is not running' >&2; exit 1""");
        File.WriteAllLines(Path.Combine(t.Path, "states"), [""]);
        File.WriteAllBytes(Session(t).ProxyStartedMarker, []);
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.SetPolicyIfRunning(Policy, 5));

        Assert.Equal("the proxy of the session s1 has stopped, so the session has no network", error.Message);
        Assert.Equal(1, Count(t, "exec-count"));
        Assert.Equal(1, Count(t, "agent-count"));
    }

    [Fact]
    public void SetPolicyIfRunning_TakesAMissingProxyOncePenStartedOne_AsTheSessionEnding_OnceTheAgentHasStopped()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        // Teardown removes the agent's container, then the proxy's.
        WriteBridge(t, "last", """echo 'service "proxy" is not running' >&2; exit 1""");
        File.WriteAllLines(Path.Combine(t.Path, "states"), [""]);
        File.WriteAllText(Path.Combine(t.Path, "agent-state"), "\n");
        File.WriteAllBytes(Session(t).ProxyStartedMarker, []);
        using var control = Connect(t);

        Assert.Null(control.SetPolicyIfRunning(Policy, 5));
        Assert.Equal(1, Count(t, "exec-count"));
    }

    [Theory]
    [InlineData("restarting", "exited")]
    [InlineData("restarting", "")]
    [InlineData("exited", "")]
    [InlineData("dead", "removing")]
    public void SetPolicyIfRunning_GivesUpAtOnceOnAProxyWhoseAgentHasStopped(string state, string agentState)
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """
            echo 'Error response from daemon: Container 0123 is restarting, wait until the container is running' >&2
            exit 1
            """);
        // Docker tries to restart a proxy whose PID namespace has gone with the agent's container, and fails.
        File.WriteAllLines(Path.Combine(t.Path, "states"), Enumerable.Repeat(state, 10_000));
        File.WriteAllText(Path.Combine(t.Path, "agent-state"), agentState + "\n");
        using var control = Connect(t, Quick with { Restart = TimeSpan.FromSeconds(30) });
        var started = Stopwatch.GetTimestamp();

        Assert.Null(control.SetPolicyIfRunning(Policy, 5));

        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10), "it waited for the proxy");
        Assert.Equal(1, Count(t, "exec-count"));
    }

    [Fact]
    public void SetPolicyIfRunning_TakesAFailureOnceTheAgentHasStopped_AsTheSessionEnding()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        // Teardown has removed compose.yaml.
        WriteBridge(t, "last", """echo 'open compose.yaml: no such file or directory' >&2; exit 1""");
        File.WriteAllText(Path.Combine(t.Path, "agent-state"), "\n");
        using var control = Connect(t);

        Assert.Null(control.SetPolicyIfRunning(Policy, 5));
        Assert.Equal(1, Count(t, "agent-count"));
    }

    [Fact]
    public void SetPolicyIfRunning_StillFailsOtherwiseWhileTheAgentRuns()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """echo 'OCI runtime exec failed: pen-proxy: not found' >&2; exit 126""");
        using var control = Connect(t, Quick with { Restart = TimeSpan.FromMilliseconds(500) });

        var error = Assert.Throws<PenException>(() => control.SetPolicyIfRunning(Policy, 5));

        Assert.Equal(
            "couldn't reach the proxy of the session s1: OCI runtime exec failed: pen-proxy: not found",
            error.Message);
        Assert.True(Count(t, "agent-count") >= 1);
    }

    /// <summary>What Docker writes to the exec's stdout when the container's processes have gone, before it
    /// reports the container stopped.</summary>
    private const string ExecInAStoppedContainer = """
        printf 'OCI runtime exec failed: exec failed: cannot exec in a stopped state: unknown\r\n'
        exit 126
        """;

    [Fact]
    public void SetPolicyIfRunning_TakesAnExecErrorOnStdout_OnceTheAgentHasStopped_AsTheSessionEnding()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", ExecInAStoppedContainer);
        // Docker still says the proxy runs at first.
        File.WriteAllLines(Path.Combine(t.Path, "states"), ["running", "exited"]);
        File.WriteAllText(Path.Combine(t.Path, "agent-state"), "exited\n");
        using var control = Connect(t);

        Assert.Null(control.SetPolicyIfRunning(Policy, 5));
        Assert.Equal(2, Count(t, "exec-count"));
    }

    [Fact]
    public void SetPolicyIfRunning_TakesAnExecErrorOnStdout_FromAProxyThatStoppedWhileTheAgentRuns_AsNoNetwork()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", ExecInAStoppedContainer);
        File.WriteAllLines(Path.Combine(t.Path, "states"), ["exited"]);
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.SetPolicyIfRunning(Policy, 5));

        Assert.Equal("the proxy of the session s1 has stopped, so the session has no network", error.Message);
        Assert.Equal(1, Count(t, "exec-count"));
    }

    [Fact]
    public void SetPolicyIfRunning_RetriesAnExecErrorOnStdout_WhileTheProxyRuns_ThenFails()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", ExecInAStoppedContainer);
        using var control = Connect(t, Quick with { Restart = TimeSpan.FromMilliseconds(500) });

        var error = Assert.Throws<PenException>(() => control.SetPolicyIfRunning(Policy, 5));

        Assert.Equal(
            "couldn't reach the proxy of the session s1: it sent something that isn't a control reply: " +
            "OCI runtime exec failed: exec failed: cannot exec in a stopped state: unknown\\r",
            error.Message);
        Assert.True(Count(t, "exec-count") > 1, "it didn't retry");
    }

    [Fact]
    public void SetPolicyIfRunning_WaitsForAProxyOnItsWay()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "1", """echo 'service "proxy" is not running' >&2; exit 1""");
        WriteBridge(t, "last", Serving);
        File.WriteAllLines(Path.Combine(t.Path, "states"), ["created", "restarting", "running"]);
        using var control = Connect(t);

        Assert.Equal(5, control.SetPolicyIfRunning(Policy, 5));
        Assert.Equal(2, Count(t, "exec-count"));
    }

    [Fact]
    public void GivesUpWhenTheProxyDoesntComeBackInTime()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """
            echo 'Error response from daemon: Container 0123 is restarting, wait until the container is running' >&2
            exit 1
            """);
        File.WriteAllLines(Path.Combine(t.Path, "states"), Enumerable.Repeat("restarting", 10_000));
        using var control = Connect(t, Quick with { Restart = TimeSpan.FromMilliseconds(500) });

        var error = Assert.Throws<PenException>(() => control.SetPolicy(Policy, 5));

        Assert.StartsWith("couldn't reach the proxy of the session s1: Error response from daemon: Container 0123 " +
            "is restarting", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABridgeThatKeepsFailingWhileTheProxyRuns_IsRetriedWithinTheBound()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", """echo 'OCI runtime exec failed: pen-proxy: not found' >&2; exit 126""");
        using var control = Connect(t, Quick with { Restart = TimeSpan.FromMilliseconds(500) });

        var error = Assert.Throws<PenException>(() => control.ReadStatus());

        Assert.Equal(
            "couldn't reach the proxy of the session s1: OCI runtime exec failed: pen-proxy: not found",
            error.Message);
        Assert.True(Count(t, "exec-count") > 1, "it didn't retry");
    }

    [Fact]
    public void ReadStatus_TakesAnExecErrorOnStdout_FromAProxyThatStopped_AsStopped()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", ExecInAStoppedContainer);
        File.WriteAllLines(Path.Combine(t.Path, "states"), ["exited"]);
        using var control = Connect(t);

        var error = Assert.Throws<PenException>(() => control.ReadStatus());

        Assert.Equal("the proxy of the session s1 has stopped, so the session has no network", error.Message);
    }

    [Fact]
    public void Subscribe_ReadsEventsAndDropCounts_WithoutWaitingPastTheTimeout()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""
            echo '{"type":"subscribed"}'
            echo '{"type":"event","event":{"kind":"policy-applied","revision":3}}'
            echo '{"type":"dropped","count":2}'
            while IFS= read -r line; do :; done
            : > closed
            """));
        using var control = Connect(t);

        using (var stream = control.Subscribe())
        {
            Assert.Equal(
                new ProxyStreamRead.Event(new PolicyApplied(3)), stream.Read(TimeSpan.FromSeconds(10)));
            Assert.Equal(new ProxyStreamRead.Dropped(2), stream.Read(TimeSpan.FromSeconds(10)));
            Assert.IsType<ProxyStreamRead.Idle>(stream.Read(TimeSpan.FromMilliseconds(100)));
        }

        Assert.Equal("""{"type":"subscribe"}""", Received(t, 1)[1]);
        // Closing the stream closed the bridge's stdin, which ends it.
        Assert.True(File.Exists(Path.Combine(t.Path, "closed")));
    }

    [Fact]
    public void Subscribe_EndsWhenTheProxyCloses()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""echo '{"type":"subscribed"}'; exit 137"""));
        using var control = Connect(t);
        using var stream = control.Subscribe();

        Assert.Equal(new ProxyStreamRead.Ended("pen-proxy closed the stream"), stream.Read(TimeSpan.FromSeconds(10)));
        Assert.IsType<ProxyStreamRead.Ended>(stream.Read(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Subscribe_ReadsEachRequestsReplyAmongTheEvents_PairedWithTheRequest()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""
            echo '{"type":"subscribed"}'
            IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
            echo '{"type":"event","event":{"kind":"policy-applied","revision":3}}'
            echo '{"type":"asking"}'
            IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
            echo '{"type":"error","code":"ask-ended","message":"no"}'
            while IFS= read -r line; do :; done
            """));
        using var control = Connect(t);
        using var stream = control.Subscribe();

        stream.Send(new ControlRequest.Ask());
        Assert.Equal(new ProxyStreamRead.Event(new PolicyApplied(3)), stream.Read(TimeSpan.FromSeconds(10)));
        Assert.Equal(
            new ProxyStreamRead.Reply(new ControlRequest.Ask(), new ControlReply.Asking()),
            stream.Read(TimeSpan.FromSeconds(10)));
        var answer = new ControlRequest.Answer(4, AskVerdict.Once);
        stream.Send(answer);
        var reply = Assert.IsType<ProxyStreamRead.Reply>(stream.Read(TimeSpan.FromSeconds(10)));
        Assert.Equal(answer, reply.Request);
        Assert.Equal(ControlErrors.AskEnded, Assert.IsType<ControlReply.Error>(reply.Body).Code);
        Assert.Equal(["""{"type":"ask"}""", """{"type":"answer","id":4,"verdict":"once"}"""], Received(t, 1)[2..]);
    }

    [Fact]
    public void Subscribe_EndsTheStream_WhenARequestGoesUnansweredPastTheExchangeTimeout()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""
            echo '{"type":"subscribed"}'
            while IFS= read -r line; do :; done
            """));
        using var control = Connect(t, Quick with { Exchange = TimeSpan.FromMilliseconds(300) });
        using var stream = control.Subscribe();

        stream.Send(new ControlRequest.Ask());
        var started = Stopwatch.StartNew();
        var read = stream.Read(TimeSpan.FromSeconds(10));
        while (read is ProxyStreamRead.Idle && started.Elapsed < TimeSpan.FromSeconds(10))
            read = stream.Read(TimeSpan.FromSeconds(10));

        Assert.IsType<ProxyStreamRead.Ended>(read);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"it waited {started.Elapsed}");
    }

    [Fact]
    public void Subscribe_TakesAReplyThatCameInTime_ThoughItsReadPastTheExchangeTimeout()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, Docker);
        WriteBridge(t, "last", AfterHello("""
            echo '{"type":"subscribed"}'
            IFS= read -r line; printf '%s\n' "$line" >> "$RECEIVED"
            echo '{"type":"asking"}'
            while IFS= read -r line; do :; done
            """));
        using var control = Connect(t, Quick with { Exchange = TimeSpan.FromMilliseconds(300) });
        using var stream = control.Subscribe();

        stream.Send(new ControlRequest.Ask());
        // The caller is busy past the deadline, while the reply waits in the bridge.
        Thread.Sleep(TimeSpan.FromMilliseconds(800));

        Assert.Equal(
            new ProxyStreamRead.Reply(new ControlRequest.Ask(), new ControlReply.Asking()),
            stream.Read(TimeSpan.Zero));
        Assert.IsType<ProxyStreamRead.Idle>(stream.Read(TimeSpan.FromMilliseconds(100)));
        Assert.False(stream.HasEnded);
    }
}

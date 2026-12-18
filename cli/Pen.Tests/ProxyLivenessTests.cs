using System.Diagnostics;
using System.Globalization;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>
/// <see cref="ProxyLiveness"/> against a fake docker: its <c>compose exec … pen-proxy control</c> answers a status
/// with the line in status (none while hang exists, so the exchange times out; ending at once while gone exists),
/// its <c>inspect</c> prints containers, whose statuses its <c>pause</c> and <c>unpause</c> change, its
/// <c>events --until</c>, Docker's replay, prints events, and its live <c>events</c> stream of a container follows
/// stream-container, noting its PID in stream-pid-container. Each look is one call to
/// <see cref="ProxyLiveness.Check"/>, on a clock the test moves, and each <c>inspect</c> moves too by the ticks in
/// inspect-takes, if any; the first <c>inspect</c> by a check of the proxy that inspect-sleeps-proxy names takes 3 s.
/// </summary>
[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH; the console is replaced
public class ProxyLivenessTests
{
    private const string Key = "pen-repo-0123abcd";
    private const string Agent = Key + "-s1-agent";
    private const string Proxy = Key + "-s1-proxy";
    private const string Dind = Key + "-s1-dind";
    private const string ProxyDind = Key + "-s1-proxy-dind";

    private const string Docker = """
        case "$*" in
          *" exec -T -u 501:20 proxy-dind pen-proxy control")
            while IFS= read -r line; do
              case $line in
                *'"type":"hello"'*) echo '{"type":"hello","version":1}' ;;
                *'"type":"status"'*) cat dind-status ;;
              esac
            done
            exit 0 ;;
          *" exec -T -u 501:20 proxy pen-proxy control")
            while IFS= read -r line; do
              case $line in
                *'"type":"hello"'*) echo '{"type":"hello","version":1}' ;;
                *'"type":"status"'*)
                  [ -e gone ] && exit 1
                  [ -e hang ] && { sleep 10; exit 1; }
                  [ -e slow ] && sleep 0.8
                  cat status ;;
              esac
            done
            exit 0 ;;
          "inspect --type container --format "*)
            [ -e containers ] || { echo "Cannot connect to the Docker daemon" >&2; exit 1; }
            [ -e "inspect-sleeps-$7" ] && { rm "inspect-sleeps-$7"; sleep 3; }
            [ -e inspect-takes ] && cat inspect-takes >> took
            cat containers
            [ -e containers-next ] && mv containers-next containers
            exit 0 ;;
          "pause "*|"unpause "*)
            [ -e "refuse-$1" ] && { echo "Error response from daemon: refused" >&2; exit 1; }
            [ -e "slow-$1" ] && sleep 5
            [ -e pause-takes ] && cat pause-takes >> took
            from=running; to=paused; [ "$1" = unpause ] && { from=paused; to=running; }
            grep -q "^/$2 $from " containers || { echo "Error response from daemon: $2 isn't $from" >&2; exit 1; }
            sed "s#^/$2 $from #/$2 $to #" containers > containers.tmp && mv containers.tmp containers
            exit 0 ;;
          "restart -t 0 "*) [ -e on-restart ] && sh on-restart; exit 0 ;;
          "events --since "*" --until "*) cat events 2>/dev/null; exit 0 ;;
          "events --since "*)
            name=${5#container=}
            echo $$ > "stream-pid-$name"
            touch "stream-$name"
            exec tail -n +1 -f "stream-$name" ;;
          "rm -f "*) exit 0 ;;
          "ps -a --filter "*) exit 0 ;;
        esac
        exit 1

        """;

    /// <summary>When the proxy's first run started, by Docker's clock.</summary>
    private const string FirstStart = "2026-12-11T10:00:01.25Z";

    private const string Ready =
        """{"type":"status","ready":true,"components":[{"name":"watcher","state":"ready"}],"policyRevision":0,"counters":{}}""";

    private static readonly ProxyLivenessTiming Timing = new(
        Interval: TimeSpan.FromSeconds(1),
        RestartAfter: TimeSpan.FromSeconds(3),
        QuietFor: TimeSpan.FromSeconds(3),
        PauseLimit: TimeSpan.FromSeconds(90),
        CatchUpLimit: TimeSpan.FromMinutes(20),
        Stops: 3,
        DockerTimeout: TimeSpan.FromSeconds(10),
        FirstAnswerWithin: TimeSpan.FromSeconds(15),
        Late: TimeSpan.FromMilliseconds(500),
        LateGrace: TimeSpan.FromSeconds(5));

    /// <summary>When the proxy's <paramref name="run"/>th run started, by Docker's clock, as docker inspect gives it.
    /// </summary>
    private static string StartOf(int run) => $"2026-12-11T10:00:{run:D2}.25Z";

    /// <summary><see cref="StartOf"/> and <paramref name="later"/>, in nanoseconds since the Unix epoch, as Docker's
    /// events give it.</summary>
    private static long NanosOf(int run, TimeSpan later) =>
        (new DateTimeOffset(2026, 12, 11, 10, 0, run, TimeSpan.Zero) - DateTimeOffset.UnixEpoch + later).Ticks * 100
            + 250_000_000;

    /// <summary>A stream's line for a start of <paramref name="container"/>'s <paramref name="run"/>th run, which
    /// Docker records just after its StartedAt.</summary>
    private static string StartEvent(int run, string container = Proxy) =>
        $"{NanosOf(run, TimeSpan.FromMilliseconds(5)).ToString(CultureInfo.InvariantCulture)} start {container} \n";

    /// <summary>Stream lines for exits of <paramref name="container"/> with <paramref name="statuses"/> before the
    /// <paramref name="run"/>th run.</summary>
    private static string DieEvents(int run, int[] statuses, string container = Proxy) =>
        string.Concat(statuses.Select((status, i) =>
            FormattableString.Invariant($"{NanosOf(run, TimeSpan.FromMilliseconds(-100 * (statuses.Length - i)))}") +
            $" die {container} {status}\n"));

    /// <summary>Docker's replay of exits of <paramref name="container"/> with <paramref name="statuses"/>.</summary>
    private static string ReplayedExits(int[] statuses, string container = Proxy) =>
        string.Concat(statuses.Select(status => $"die {container} {status}\n"));

    /// <summary>A stream's line for an out-of-memory kill in <paramref name="container"/> just before the
    /// <paramref name="run"/>th run, which Docker records before the exit it brings about.</summary>
    private static string OomEvent(int run, string container = Proxy) =>
        FormattableString.Invariant($"{NanosOf(run, TimeSpan.FromMilliseconds(-150))} oom {container} \n");

    private static string ReadyWith(long stalls) =>
        $$"""{"type":"status","ready":true,"components":[{"name":"watcher","state":"ready"}],"policyRevision":0,"counters":{},"stalls":{{stalls}}}""";

    /// <summary>The control channel's deadlines in most scenes: no longer for the status than for a hello, so it's
    /// never overdue.</summary>
    private static readonly ProxyControlTiming ControlTiming = new(Exchange: TimeSpan.FromMilliseconds(300),
        Answer: TimeSpan.FromMilliseconds(300), Restart: TimeSpan.Zero, Poll: TimeSpan.FromMilliseconds(20),
        Grace: TimeSpan.FromMilliseconds(200));

    /// <summary>Deadlines like a session's: a status is overdue well before the exchange is up.</summary>
    private static readonly ProxyControlTiming OverdueTiming = ControlTiming with
    {
        Exchange = TimeSpan.FromMilliseconds(1500),
    };

    private sealed class Scene : IDisposable
    {
        private readonly TempDir _t = new();
        private readonly FakeDocker _docker;
        private readonly TextWriter _stderr = Console.Error;
        private readonly StringWriter _captured = new();
        private int _run = 1;
        private int _dindRun = 1;

        public Scene(
            bool docker = false, string? runningSince = FirstStart, bool readyOnce = true, bool baseline = true,
            ProxyLivenessTiming? timing = null, ProxyControlTiming? control = null, bool withDind = false,
            bool restartedBeforeStream = false, bool start = true, PinnedDir? project = null)
        {
            _docker = new FakeDocker(_t, Docker, readyProxyDind: false);
            Clock = new(PathOf("took"));
            Session = new SessionDir(Key, _t.Sub("runtime", "sessions", "s1"));
            if (docker)
                File.WriteAllText(Session.DockerMarker, "");
            Containers(agent: "running", proxy: runningSince is null ? null : "running", started: runningSince,
                dind: docker ? "running" : null);
            // What Docker replays to a stream opened from each proxy's first start.
            File.WriteAllText(PathOf($"stream-{Proxy}"), StartEvent(1));
            File.WriteAllText(PathOf($"stream-{ProxyDind}"), StartEvent(1, ProxyDind));
            if (restartedBeforeStream)
            {
                // The proxy ran again between the baseline's inspect and the stream's opening, on a host so busy
                // that Docker's replay to the stream has lost all before the second start, the exit included.
                _run = 2;
                File.WriteAllText(PathOf("containers-next"),
                    File.ReadAllText(PathOf("containers")).Replace(FirstStart, StartOf(2), StringComparison.Ordinal));
                File.WriteAllText(PathOf($"stream-{Proxy}"), StartEvent(2));
            }
            Status(Ready);
            DindStatus(Ready);
            Console.SetError(_captured);
            var channel = new ProxyControl(
                new ComposeClient(Session, new Dictionary<string, string>()), "501:20", "s1", Session.Container,
                Session.ProxyStartedMarker, control ?? ControlTiming, Clock);
            var holds = new PauseHolds(Session.ProxyPausedMarker);
            if (withDind)
            {
                Directory.CreateDirectory(Session.ProxyDindConfigDir);
                File.WriteAllText(Session.ProxyDindConfigPath, "{}");
            }
            Liveness = new ProxyLiveness(Session, channel, timing ?? Timing, Clock, holds, project: project);
            if (withDind)
            {
                var dindChannel = new ProxyControl(
                    new ComposeClient(Session, new Dictionary<string, string>()), "501:20", "s1",
                    Session.DindContainer, Session.ProxyDindStartedMarker, control ?? ControlTiming, Clock,
                    ProxyControl.DindService);
                DindLiveness = new ProxyLiveness(Session, dindChannel, timing ?? Timing, Clock, holds, dind: true);
            }
            if (!baseline)
                File.Move(PathOf("containers"), PathOf("containers.held"));
            if (!start)
                return;
            Liveness.ReadBaseline();
            if (readyOnce && !Liveness.Check())
                throw new InvalidOperationException("the first look failed");
            if (!baseline)
                File.Move(PathOf("containers.held"), PathOf("containers"));
        }

        public SessionDir Session { get; }

        public ManualClock Clock { get; }

        public ProxyLiveness Liveness { get; }

        /// <summary>Gets the check of the session's proxy-dind, sharing what it holds paused with
        /// <see cref="Liveness"/>, when the scene has one.</summary>
        public ProxyLiveness? DindLiveness { get; }

        public string Stderr => _captured.ToString();

        public string[] Calls => File.ReadAllLines(Path.Combine(_t.Path, "calls"));

        public bool Called(string call) => Calls.Contains(call, StringComparer.Ordinal);

        public string PathOf(string name) => Path.Combine(_t.Path, name);

        /// <summary>Makes a directory beside the scene, pinned as a session's start pins its project dir.</summary>
        public static PinnedDir Pin(TempDir t, params string[] names)
        {
            var dir = t.Sub(names);
            var found = Native.Stat(dir, follow: false) ?? throw new InvalidOperationException("no stat");
            return new(dir, ".", found.Device, found.Inode, found.BirthTime);
        }

        public void Containers(
            string? agent, string? proxy, string? started = FirstStart, string? dind = null, int proxyExit = 0,
            int restarts = 0, bool outOfMemory = false)
        {
            var lines = new List<string>();
            if (agent is not null)
                lines.Add($"/{Agent} {agent} T0 0 0 false");
            if (proxy is not null)
                lines.Add($"/{Proxy} {proxy} {started} {proxyExit} {restarts} {(outOfMemory ? "true" : "false")}");
            if (dind is not null)
            {
                lines.AddRange(
                    [$"/{Dind} {dind} T0 0 0 false", $"/{ProxyDind} running {StartOf(_dindRun)} 0 0 false"]);
            }
            File.WriteAllText(PathOf("containers"), string.Join("\n", lines) + "\n");
        }

        public string StatusOf(string name) =>
            File.ReadAllLines(PathOf("containers")).Single(line => line.StartsWith($"/{name} ",
                StringComparison.Ordinal)).Split(' ')[1];

        public void Status(string line) => File.WriteAllText(PathOf("status"), line + "\n");

        public void DindStatus(string line) => File.WriteAllText(PathOf("dind-status"), line + "\n");

        public void Behind(string component, string state, string detail) =>
            Status($$$"""{"type":"status","ready":false,"components":[{"name":"{{{component}}}","state":"{{{state}}}","detail":"{{{detail}}}"}],"policyRevision":0,"counters":{}}""");

        /// <summary>Has each docker inspect take <paramref name="by"/> on the clock.</summary>
        public void InspectTakes(TimeSpan by) =>
            File.WriteAllText(PathOf("inspect-takes"), by.Ticks.ToString(CultureInfo.InvariantCulture) + "\n");

        /// <summary>Has each pause or unpause of a container take <paramref name="by"/> on the clock.</summary>
        public void PausesTake(TimeSpan by) =>
            File.WriteAllText(PathOf("pause-takes"), by.Ticks.ToString(CultureInfo.InvariantCulture) + "\n");

        /// <summary>Has the status come 0.8 s after it's asked for, or at once.</summary>
        public void Slow(bool slow)
        {
            if (slow)
                File.WriteAllText(PathOf("slow"), "");
            else
                File.Delete(PathOf("slow"));
        }

        /// <summary>Has the status never come, the bridge hanging, or come at once.</summary>
        public void Hang(bool hang)
        {
            if (hang)
                File.WriteAllText(PathOf("hang"), "");
            else
                File.Delete(PathOf("hang"));
        }

        public void Gone(bool gone)
        {
            if (gone)
                File.WriteAllText(PathOf("gone"), "");
            else
                File.Delete(PathOf("gone"));
        }

        /// <summary>Has the proxy run again, having exited with <paramref name="statuses"/>, which both the live stream
        /// of its events and Docker's replay show.</summary>
        public void RanAgain(params int[] statuses) => RanAgain(replayed: statuses, streamed: statuses);

        /// <summary>Has the proxy run again, the live stream of its events showing the start and exits with
        /// <paramref name="streamed"/>, and Docker's replay exits with <paramref name="replayed"/>.</summary>
        /// <param name="replayed">The exits Docker's replay shows.</param>
        /// <param name="streamed">The exits the live stream shows.</param>
        /// <param name="streamedStart">Whether the live stream shows the start, as it does but on a host too busy to
        /// deliver it in time.</param>
        /// <param name="outOfMemory">Whether both show an out-of-memory kill before the exits.</param>
        public void RanAgain(int[] replayed, int[] streamed, bool streamedStart = true, bool outOfMemory = false)
        {
            _run++;
            Containers(agent: StatusOf(Agent), proxy: "running", started: StartOf(_run),
                dind: File.Exists(Session.DockerMarker) ? StatusOf(Dind) : null);
            File.WriteAllText(PathOf("events"), (outOfMemory ? $"oom {Proxy} \n" : "") + ReplayedExits(replayed));
            File.AppendAllText(PathOf($"stream-{Proxy}"), (outOfMemory ? OomEvent(_run) : "")
                + DieEvents(_run, streamed) + (streamedStart ? StartEvent(_run) : ""));
        }

        /// <summary>Has the live stream of the proxy's events show the start of its current run, as a stream that
        /// catches up late does.</summary>
        public void StreamCurrentStart() => File.AppendAllText(PathOf($"stream-{Proxy}"), StartEvent(_run));

        /// <summary>Has Docker's replay show <paramref name="replay"/>, and the live stream of the proxy's events
        /// append <paramref name="streamed"/>, as they are.</summary>
        public void Events(string replay, string streamed)
        {
            File.WriteAllText(PathOf("events"), replay);
            File.AppendAllText(PathOf($"stream-{Proxy}"), streamed);
        }

        /// <summary>Has the proxy-dind run again, the live stream of its events showing the start and exits with
        /// <paramref name="streamed"/>, and Docker's replay exits with <paramref name="replayed"/>.</summary>
        public void DindRanAgain(int[] replayed, int[] streamed)
        {
            _dindRun++;
            Containers(agent: StatusOf(Agent), proxy: StatusOf(Proxy), started: StartOf(_run), dind: StatusOf(Dind));
            File.WriteAllText(PathOf("events"), ReplayedExits(replayed, ProxyDind));
            File.AppendAllText(PathOf($"stream-{ProxyDind}"),
                DieEvents(_dindRun, streamed, ProxyDind) + StartEvent(_dindRun, ProxyDind));
        }

        /// <summary>Gets the PID of the live stream of <paramref name="container"/>'s events.</summary>
        /// <remarks>Waits up to 5 s for the fake docker to note it.</remarks>
        public int StreamPid(string container)
        {
            var path = PathOf($"stream-pid-{container}");
            var waited = Stopwatch.StartNew();
            while (true)
            {
                var text = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
                if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                    return pid;
                if (waited.Elapsed > TimeSpan.FromSeconds(5))
                    throw new TimeoutException($"no stream of {container}'s events was noted");
                Thread.Sleep(20);
            }
        }

        /// <summary>Gets whether any look read Docker's replay of the proxy's events.</summary>
        public bool ReadReplay => Calls.Any(call => call.StartsWith("events ", StringComparison.Ordinal)
            && call.Contains(" --until ", StringComparison.Ordinal));

        public void Dispose()
        {
            DindLiveness?.Dispose();
            Liveness.Dispose();
            Console.SetError(_stderr);
            _docker.Dispose();
            _t.Dispose();
        }
    }

    [Fact]
    public void AReadyProxyLeavesTheAgentAlone()
    {
        using var scene = new Scene();

        Assert.True(scene.Liveness.Check());
        Assert.True(scene.Liveness.Check());

        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("pause", StringComparison.Ordinal));
        Assert.Equal("", scene.Stderr);
    }

    [Fact]
    public void AWatcherBehindPausesTheAgentQuietly_ThenSaysWhy_AndUnpausesItOnceReady_WithoutCounting()
    {
        using var scene = new Scene();
        scene.Behind("watcher", "unhealthy", "behind: notifications are waiting");

        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.True(File.Exists(scene.Session.ProxyPausedMarker));
        Assert.Equal("", scene.Stderr);
        scene.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(scene.Liveness.Check());
        Assert.Contains("pen: paused the agent until the session's proxy is ready again: the proxy's watcher is " +
            "catching up with changes in the project", scene.Stderr, StringComparison.Ordinal);

        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.False(File.Exists(scene.Session.ProxyPausedMarker));
        Assert.Contains("pen: the agent carries on: the session's proxy is ready again\n", scene.Stderr,
            StringComparison.Ordinal);
        Assert.DoesNotContain("stopped", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AShortLagSaysNothing()
    {
        using var scene = new Scene();
        scene.Behind("watcher", "starting", "");
        Assert.True(scene.Liveness.Check());
        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());

        Assert.True(scene.Called($"pause {Agent}"));
        Assert.True(scene.Called($"unpause {Agent}"));
        Assert.Equal("", scene.Stderr);
    }

    [Fact]
    public void AProxyThatDoesntAnswerPausesTheAgentAtOnce_AndItsRestartCounts()
    {
        using var scene = new Scene();
        scene.Gone(true);

        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Contains("pen: paused the agent until the session's proxy is ready again: the session's proxy isn't " +
            "answering", scene.Stderr, StringComparison.Ordinal);

        scene.Gone(false);
        scene.RanAgain(137);
        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.True(scene.Called($"events --since {FirstStart} --filter container={Proxy} --filter event=die " +
            "--filter event=start --filter event=oom --format {{.TimeNano}} {{.Action}} {{.Actor.Attributes.name}} " +
            "{{index .Actor.Attributes \"exitCode\"}}"));
        Assert.False(scene.ReadReplay);
        Assert.Contains("pen: the agent carries on: the session's proxy is ready again after it stopped, and pen " +
            "ends the session if that happens 2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>Docker's inspect says a proxy was killed for its memory limit only until it runs again, moments
    /// later, and its oom event says so after.</summary>
    [Fact]
    public void AProxyKilledForItsMemoryLimit_IsSaidToHaveRunOutOfMemory_AndTheStopCounts()
    {
        using var scene = new Scene();
        scene.Gone(true);
        scene.Containers(agent: "running", proxy: "restarting", proxyExit: 137, outOfMemory: true);

        Assert.True(scene.Liveness.Check());
        Assert.Contains("pen: paused the agent until the session's proxy is ready again: the session's proxy ran out " +
            "of memory (its limit is 1 GiB), and is restarting", scene.Stderr, StringComparison.Ordinal);

        scene.Gone(false);
        scene.RanAgain(replayed: [137], streamed: [137], outOfMemory: true);
        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.False(scene.ReadReplay);
        Assert.Contains("pen: the agent carries on: the session's proxy is ready again after it ran out of memory " +
            "(its limit is 1 GiB), and pen ends the session if that happens 2 more times", scene.Stderr,
            StringComparison.Ordinal);
        Assert.Contains("hint: if it keeps happening, start the session in a folder with fewer repos",
            scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>A proxy found running again already: the kill is told from its events, Docker's replay where the
    /// stream can't say, and the session that ends at it says so.</summary>
    [Fact]
    public void AnOutOfMemoryKillFoundInDockersReplay_IsNamedWhenItEndsTheSession()
    {
        using var scene = new Scene();
        for (var stop = 1; stop <= 3; stop++)
        {
            scene.Gone(true);
            Assert.True(scene.Liveness.Check());
            scene.Gone(false);
            scene.RanAgain(replayed: [137], streamed: [137], streamedStart: false, outOfMemory: stop == 3);
            Assert.Equal(stop < 3, scene.Liveness.Check());
        }

        Assert.True(scene.ReadReplay);
        Assert.Contains("pen: error: the session's proxy stopped 3 times (the last time, the session's proxy ran out " +
            "of memory: its limit is 1 GiB), so the session is ending", scene.Stderr, StringComparison.Ordinal);
        Assert.Contains("hint: start the session in a folder with fewer repos; if it happens with few, report it as " +
            "a bug in Pen", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>A stall counts whatever the exits say, but they're still read for an out-of-memory kill.</summary>
    [Fact]
    public void AStalledProxyKilledForItsMemoryLimitBeforeTheNextLook_IsSaidToHaveRunOutOfMemory_CountingOnce()
    {
        using var scene = new Scene();
        scene.Status(ReadyWith(stalls: 1));
        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        scene.Status(ReadyWith(stalls: 0));
        scene.RanAgain(replayed: [137], streamed: [137], outOfMemory: true);

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Contains("pen: the agent carries on: the session's proxy is ready again after it ran out of memory " +
            "(its limit is 1 GiB), and pen ends the session if that happens 2 more times", scene.Stderr,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AnExitThatIsntAnOutOfMemoryKill_IsntSaidToBeOne()
    {
        using var scene = new Scene();
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(137);

        Assert.True(scene.Liveness.Check());

        Assert.DoesNotContain("memory", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>A status that's overdue pauses the agent at once; one that comes by the exchange's deadline
    /// unpauses it, without counting a stop, however often.</summary>
    [Fact]
    public void AnOverdueStatusPausesTheAgent_AndOneThatComesByTheDeadlineUnpausesIt_WithoutCounting()
    {
        using var scene = new Scene(control: OverdueTiming);
        scene.Slow(true);

        for (var look = 0; look < 3; look++)
        {
            scene.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(scene.Liveness.Check());
            Assert.Equal("running", scene.StatusOf(Agent));
        }

        Assert.Equal(3, scene.Calls.Count(call => call == $"pause {Agent}"));
        Assert.Equal(3, scene.Calls.Count(call => call == $"unpause {Agent}"));
        Assert.False(File.Exists(scene.Session.ProxyPausedMarker));
        Assert.Equal("", scene.Stderr);
    }

    [Fact]
    public void AStatusThatDoesntComeByTheDeadlineCounts()
    {
        using var scene = new Scene(control: OverdueTiming);
        scene.Hang(true);

        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Single(scene.Calls, call => call == $"pause {Agent}");
        Assert.Contains("the session's proxy isn't answering", scene.Stderr, StringComparison.Ordinal);

        scene.Hang(false);
        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOverdueStatusThatSaysTheProxyWasHeldUpCounts()
    {
        using var scene = new Scene(control: OverdueTiming);
        scene.Slow(true);
        scene.Status(ReadyWith(stalls: 1));

        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Contains("the session's proxy was held up", scene.Stderr, StringComparison.Ordinal);

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TheThirdStopEndsTheSession_SayingWhy()
    {
        using var scene = new Scene();
        for (var stop = 1; stop <= 3; stop++)
        {
            scene.Gone(true);
            Assert.True(scene.Liveness.Check());
            scene.Gone(false);
            scene.RanAgain(stop == 2 ? ProxyExitCodes.Failed : 137);
            Assert.Equal(stop < 3, scene.Liveness.Check());
        }

        Assert.Contains("pen: error: the session's proxy stopped 3 times, so the session is ending", scene.Stderr,
            StringComparison.Ordinal);
        Assert.True(scene.Called($"rm -f {Agent}"));
        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Contains("1 more time\n", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void RestartsToMountAnExportAgainDontCount()
    {
        using var scene = new Scene();
        for (var stop = 1; stop <= 4; stop++)
        {
            scene.Behind("git-filter", "unhealthy", "lost /work/sub");
            Assert.True(scene.Liveness.Check());
            scene.Gone(true);
            Assert.True(scene.Liveness.Check());
            scene.Gone(false);
            scene.Status(Ready);
            scene.RanAgain(ProxyExitCodes.Remount, ProxyExitCodes.Remount);
            Assert.True(scene.Liveness.Check());
        }

        Assert.DoesNotContain("mounting it again", scene.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
        Assert.Equal("running", scene.StatusOf(Agent));
    }

    /// <summary>A remount, as each checkout that replaces a served directory causes, pauses the agent without a word
    /// unless it lasts <see cref="ProxyLivenessTiming.QuietFor"/>.</summary>
    [Fact]
    public void ARemountSaysNothing_UnlessItLastsPastQuietFor()
    {
        using var scene = new Scene();
        scene.Behind("git-filter", "unhealthy", "lost /work/sub");
        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        scene.Clock.Advance(TimeSpan.FromSeconds(2.9));
        Assert.True(scene.Liveness.Check());
        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());
        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Equal("", scene.Stderr);

        scene.Behind("git-filter", "unhealthy", "lost /work/sub");
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(scene.Liveness.Check());
        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());

        Assert.Equal("pen: paused the agent until the session's proxy is ready again: the git filter's mount at " +
            "/work/sub is gone (host Git removed, replaced or moved it), and the proxy is mounting it again\n" +
            "pen: the agent carries on: the session's proxy is ready again\n", scene.Stderr);
    }

    [Fact]
    public void InADockerSession_RemountsCountOnceTheyExceedTheSessionsShare()
    {
        using var scene = new Scene(docker: true, timing: Timing with { FreeRemounts = 2 });
        for (var stop = 1; stop <= 3; stop++)
        {
            scene.Behind("git-filter", "unhealthy", "lost /work/sub");
            Assert.True(scene.Liveness.Check());
            scene.Status(Ready);
            Assert.True(scene.Liveness.Check());
            if (stop < 3)
                Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
        }

        Assert.Contains("ready again after it stopped, and pen ends the session if that happens 2 more times",
            scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>The agent can have the proxy protect a path again (through another spelling of a protected file on a
    /// host that folds names, or by making a protected path that was gone), so in any session those restarts count
    /// once there have been more than the session's share.</summary>
    [Fact]
    public void RestartsToProtectAPathAgainCountOnceTheyExceedTheSessionsShare_InAnySession()
    {
        using var scene = new Scene(timing: Timing with { FreeRemounts = 2 });
        for (var stop = 1; stop <= 3; stop++)
        {
            scene.Gone(true);
            Assert.True(scene.Liveness.Check());
            scene.Gone(false);
            scene.Status(Ready);
            scene.RanAgain(ProxyExitCodes.Reprotect);
            Assert.True(scene.Liveness.Check());
            if (stop < 3)
                Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
        }

        Assert.Contains("ready again after it stopped, and pen ends the session if that happens 2 more times",
            scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AProtectedPathTheProxyLostPausesTheAgent_SayingSoOnceItLastsPastQuietFor()
    {
        using var scene = new Scene(timing: Timing with { FreeRemounts = 1 });
        scene.Behind("protect", "unhealthy", "lost /work/.mcp.json");
        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        scene.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(scene.Liveness.Check());
        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());
        Assert.Equal("running", scene.StatusOf(Agent));
        scene.Behind("protect", "unhealthy", "to protect /work/.envrc");
        Assert.True(scene.Liveness.Check());
        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());

        Assert.StartsWith("pen: paused the agent until the session's proxy is ready again: /work/.mcp.json, which " +
            "you protect, was replaced, removed or moved, and the proxy is protecting it again\n" +
            "pen: the agent carries on: the session's proxy is ready again\n", scene.Stderr, StringComparison.Ordinal);
        Assert.Contains("ready again after it stopped, and pen ends the session if that happens 2 more times",
            scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AProxyRestartingToProtectAPathAgainSaysSo_AndDoesntCountWithinTheSessionsShare()
    {
        using var scene = new Scene();
        scene.Gone(true);
        scene.Containers(agent: "running", proxy: "restarting", proxyExit: ProxyExitCodes.Reprotect);
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(ProxyExitCodes.Remount, ProxyExitCodes.Reprotect);

        Assert.True(scene.Liveness.Check());

        Assert.Contains("pen: paused the agent until the session's proxy is ready again: a path you protect was " +
            "replaced, removed or moved, or is back, and the proxy restarted to protect it again", scene.Stderr,
            StringComparison.Ordinal);
        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void ADockerSessionsProxyDindNotReadyPausesTheAgentAndDind_AndTheyStayPausedWhileEitherProxyIsntReady()
    {
        using var scene = new Scene(docker: true, withDind: true);
        var dind = scene.DindLiveness!;
        Assert.True(dind.Check());

        scene.DindStatus("""{"type":"status","ready":false,"components":[{"name":"git-filter","state":"unhealthy","detail":"lost /work/sub"}],"policyRevision":0,"counters":{}}""");
        Assert.True(dind.Check());
        Assert.Equal(["paused", "paused"], [scene.StatusOf(Agent), scene.StatusOf(Dind)]);
        scene.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(dind.Check());
        Assert.Contains("pen: paused the agent until the session's proxy-dind is ready again: the git filter's mount " +
            "at /work/sub is gone", scene.Stderr, StringComparison.Ordinal);

        scene.Behind("watcher", "unhealthy", "behind: notifications are waiting");
        Assert.True(scene.Liveness.Check());
        scene.DindStatus(Ready);
        Assert.True(dind.Check());
        Assert.Equal(["paused", "paused"], [scene.StatusOf(Agent), scene.StatusOf(Dind)]);
        Assert.True(File.Exists(scene.Session.ProxyPausedMarker));

        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());
        Assert.Equal(["running", "running"], [scene.StatusOf(Agent), scene.StatusOf(Dind)]);
        Assert.False(File.Exists(scene.Session.ProxyPausedMarker));
        Assert.Single(scene.Calls, call => call == $"pause {Agent}");
        Assert.Single(scene.Calls, call => call == $"unpause {Agent}");
    }

    [Fact]
    public void ADockerSessionsChecksCountTheirStopsTogether()
    {
        using var scene = new Scene(docker: true, withDind: true);
        var dind = scene.DindLiveness!;
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(137);
        Assert.True(scene.Liveness.Check());
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);

        scene.DindStatus(ReadyWith(stalls: 1));
        Assert.True(dind.Check());
        scene.DindStatus(Ready);
        Assert.True(dind.Check());

        Assert.Contains("the agent carries on: the session's proxy-dind is ready again after it stopped, and pen " +
            "ends the session if the session's proxy and proxy-dind stop 1 more time between them", scene.Stderr,
            StringComparison.Ordinal);

        scene.DindStatus(ReadyWith(stalls: 2));
        Assert.True(dind.Check());
        Assert.False(dind.Check());
        Assert.Contains("pen: error: the session's proxy and proxy-dind stopped 3 times between them, so the session " +
            "is ending", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AProxyRestartingToMountAnExportAgainSaysSoOnceItLastsPastQuietFor_AndDoesntCount()
    {
        using var scene = new Scene();
        scene.Gone(true);
        scene.Containers(agent: "running", proxy: "restarting", proxyExit: ProxyExitCodes.Remount);
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(ProxyExitCodes.Remount);

        Assert.True(scene.Liveness.Check());

        Assert.Contains("pen: paused the agent until the session's proxy is ready again: host Git removed, replaced " +
            "or moved a directory the git filter serves, and the proxy restarted to mount it again", scene.Stderr,
            StringComparison.Ordinal);
        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AProxyThatRestartedToMountAnExportAgainBeforeTheLookSaysSoOnceItLastsPastQuietFor()
    {
        using var scene = new Scene();
        scene.Gone(true);
        scene.RanAgain(ProxyExitCodes.Remount);
        Assert.True(scene.Liveness.Check());
        Assert.Equal("", scene.Stderr);
        scene.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(scene.Liveness.Check());

        Assert.Contains("host Git removed, replaced or moved a directory the git filter serves", scene.Stderr,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { ProxyExitCodes.Remount, 137 })]
    [InlineData(new int[0])]
    public void ARestartWithAnyOtherExit_OrWhoseExitsCantBeFound_Counts(int[] statuses)
    {
        using var scene = new Scene();
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(statuses);

        Assert.True(scene.Liveness.Check());

        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>Docker's replay holds only its last 256 events, which a busy host can fill in moments: the live
    /// stream, open since the proxy first started, still has the exit, for what's said and for the count.</summary>
    [Fact]
    public void ARemountTheStreamRecorded_DoesntCount_ThoughDockersReplayHasLostIt()
    {
        using var scene = new Scene();
        scene.Gone(true);
        scene.RanAgain(replayed: [], streamed: [ProxyExitCodes.Remount]);
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Contains("the proxy restarted to mount it again", scene.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
        Assert.False(scene.ReadReplay);
    }

    [Fact]
    public void AnyOtherExitTheStreamRecordedCounts()
    {
        using var scene = new Scene();
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(replayed: [ProxyExitCodes.Remount], streamed: [ProxyExitCodes.Remount, 137]);

        Assert.True(scene.Liveness.Check());

        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
        Assert.False(scene.ReadReplay);
    }

    [Fact]
    public void ARunTheStreamRecordedNoExitBeforeCounts()
    {
        using var scene = new Scene();
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(replayed: [ProxyExitCodes.Remount], streamed: []);

        Assert.True(scene.Liveness.Check());

        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
        Assert.False(scene.ReadReplay);
    }

    /// <summary>A stream that hasn't read the current run's start within the catch-up wait may not have read the exit
    /// before it either: Docker's replay decides.</summary>
    [Fact]
    public void AStreamThatDoesntCatchUp_LeavesItToDockersReplay()
    {
        using var scene = new Scene();
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(replayed: [137], streamed: [ProxyExitCodes.Remount], streamedStart: false);

        Assert.True(scene.Liveness.Check());

        Assert.True(scene.ReadReplay);
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>A stream that reads the current run's start within the catch-up wait, which a busy host can delay,
    /// decides.</summary>
    [Fact]
    public void AStreamThatCatchesUpWithinTheWait_Decides()
    {
        using var scene = new Scene();
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(replayed: [137], streamed: [ProxyExitCodes.Remount], streamedStart: false);
        var late = new Thread(() =>
        {
            Thread.Sleep(300);
            scene.StreamCurrentStart();
        });
        late.Start();

        var took = Stopwatch.StartNew();
        Assert.True(scene.Liveness.Check());
        late.Join();

        Assert.False(scene.ReadReplay);
        Assert.InRange(took.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1.9));
        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>A proxy that ran again before its stream was live may have exited in a gap Docker's replay to the
    /// stream lost, so the stream says nothing of a stop from the run before; Docker's replay at the stop decides.
    /// </summary>
    [Fact]
    public void AStreamOpenedAfterTheProxyRanAgain_LeavesTheRunsBeforeToDockersReplay()
    {
        using var scene = new Scene(restartedBeforeStream: true);
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(replayed: [137, ProxyExitCodes.Remount], streamed: [ProxyExitCodes.Remount]);

        Assert.True(scene.Liveness.Check());

        Assert.True(scene.ReadReplay);
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>Docker's container filter matches names by prefix, so the proxy's events carry its proxy-dind's too,
    /// which say nothing of the proxy, in the stream and in the replay.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnotherContainersExits_AreIgnored(bool streamed)
    {
        using var scene = new Scene(docker: true, runningSince: streamed ? FirstStart : "T1");
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.Events(replay: "", streamed: DieEvents(2, [137], ProxyDind) + StartEvent(2, ProxyDind));
        scene.RanAgain(replayed: [ProxyExitCodes.Remount], streamed: [ProxyExitCodes.Remount]);
        scene.Events(replay: ReplayedExits([137], ProxyDind) + ReplayedExits([ProxyExitCodes.Remount]), streamed: "");

        Assert.True(scene.Liveness.Check());

        Assert.Equal(!streamed, scene.ReadReplay);
        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>A stream that ended, wrote what it never writes, or couldn't be opened (here, as the proxy's start
    /// isn't a time) can't be trusted to hold every exit, so Docker's replay decides, as before there was a stream,
    /// and goes on doing so.</summary>
    [Theory]
    [InlineData("ended")]
    [InlineData("unreadable")]
    [InlineData("unopened")]
    public void AStreamThatFailedLeavesItToDockersReplay(string how)
    {
        using var scene = new Scene(runningSince: how == "unopened" ? "T1" : FirstStart);
        switch (how)
        {
            case "ended":
                using (var stream = Process.GetProcessById(scene.StreamPid(Proxy)))
                    stream.Kill();
                break;
            case "unreadable":
                File.AppendAllText(scene.PathOf($"stream-{Proxy}"), "garbage\n");
                break;
        }

        for (var stop = 1; stop <= 2; stop++)
        {
            scene.Gone(true);
            Assert.True(scene.Liveness.Check());
            scene.Gone(false);
            scene.RanAgain(replayed: [ProxyExitCodes.Remount], streamed: [137]);
            Assert.True(scene.Liveness.Check());
        }

        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
        Assert.True(scene.ReadReplay);
        Assert.Equal(how != "unopened", scene.Calls.Any(call => call.StartsWith("events ", StringComparison.Ordinal)
            && !call.Contains(" --until ", StringComparison.Ordinal)));
    }

    [Fact]
    public void DisposingTheCheckStopsTheStream()
    {
        var scene = new Scene();
        int pid;
        try
        {
            pid = scene.StreamPid(Proxy);
            Assert.True(IsRunning(pid));
        }
        finally
        {
            scene.Dispose();
        }

        var deadline = Stopwatch.StartNew();
        while (IsRunning(pid) && deadline.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(20);
        Assert.False(IsRunning(pid));
    }

    [Fact]
    public void ADockerSessionsProxyDindHasAStreamOfItsOwn()
    {
        using var scene = new Scene(docker: true, withDind: true);
        var dind = scene.DindLiveness!;
        dind.ReadBaseline();
        Assert.True(dind.Check());
        Assert.Contains(scene.Calls, call => call.StartsWith(
            $"events --since {FirstStart} --filter container={ProxyDind} --filter event=die",
            StringComparison.Ordinal));

        scene.DindStatus("""{"type":"status","ready":false,"components":[{"name":"git-filter","state":"unhealthy","detail":"lost /work/sub"}],"policyRevision":0,"counters":{}}""");
        Assert.True(dind.Check());
        scene.DindRanAgain(replayed: [137], streamed: [ProxyExitCodes.Remount]);
        scene.DindStatus(Ready);
        Assert.True(dind.Check());

        Assert.Equal(["running", "running"], [scene.StatusOf(Agent), scene.StatusOf(Dind)]);
        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
        Assert.False(scene.ReadReplay);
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

    [Fact]
    public void AProxyThatDidntAnswerCounts_ThoughItDidntRunAgain()
    {
        // Stopped with SIGSTOP and let go on, or its control bridges killed.
        using var scene = new Scene();
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);

        Assert.True(scene.Liveness.Check());

        Assert.False(scene.ReadReplay);
        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Contains("ready again after it stopped, and pen ends the session if that happens 2 more times",
            scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AProxyHeldUpSinceTheLastLookPausesTheAgentAtOnce_SayingSo_AndCounts()
    {
        using var scene = new Scene();
        scene.Status(ReadyWith(stalls: 1));

        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Contains("pen: paused the agent until the session's proxy is ready again: the session's proxy was " +
            "held up (stopped, or starved of CPU)", scene.Stderr, StringComparison.Ordinal);

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TheThirdStallEndsTheSession_AsEachStallCountsOnce()
    {
        using var scene = new Scene();
        for (var stall = 1; stall <= 3; stall++)
        {
            scene.Status(ReadyWith(stall));
            Assert.True(scene.Liveness.Check());
            Assert.Equal(stall < 3, scene.Liveness.Check());
        }

        Assert.Contains("pen: error: the session's proxy stopped 3 times, so the session is ending", scene.Stderr,
            StringComparison.Ordinal);
        Assert.True(scene.Called($"rm -f {Agent}"));
    }

    [Fact]
    public void StallsDuringAStopCountWithIt_Once()
    {
        using var scene = new Scene();
        scene.Status(ReadyWith(stalls: 1));
        Assert.True(scene.Liveness.Check());
        scene.Behind("watcher", "unhealthy", "behind: notifications are waiting");
        Assert.True(scene.Liveness.Check());
        scene.Status(ReadyWith(stalls: 3));
        Assert.True(scene.Liveness.Check());
        scene.Status(ReadyWith(stalls: 3));

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Single(scene.Stderr.Split('\n'), line => line.Contains("after it stopped", StringComparison.Ordinal));
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void ANewRunsStallsCount()
    {
        using var scene = new Scene();
        scene.Status(ReadyWith(stalls: 2));
        Assert.True(scene.Liveness.Check());
        Assert.True(scene.Liveness.Check());

        scene.Status(ReadyWith(stalls: 1));
        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
    }

    [Fact]
    public void AfterALookOfItsOwnCameLate_StallsAndUnansweredLooksDontCount_ButStillPause()
    {
        using var scene = new Scene();
        // The host slept: the wall clock went on, the monotonic clock didn't.
        scene.Clock.Sleep(TimeSpan.FromMinutes(20));
        scene.Status(ReadyWith(stalls: 1));
        Assert.True(scene.Liveness.Check());
        Assert.Equal("running", scene.StatusOf(Agent));
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        scene.Gone(false);

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);

        // Past the grace, they count again.
        scene.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(scene.Liveness.Check());
        for (var look = 0; look < 5; look++)
        {
            scene.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(scene.Liveness.Check());
        }
        scene.Status(ReadyWith(stalls: 2));
        Assert.True(scene.Liveness.Check());
        Assert.True(scene.Liveness.Check());
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void ALookHeldUpByTheMonotonicClockIsLateToo()
    {
        using var scene = new Scene();
        scene.Clock.Advance(TimeSpan.FromSeconds(2));
        scene.Status(ReadyWith(stalls: 1));

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
    }

    [Fact]
    public void AProxyThatStaysUnansweringIsRestarted_OnceItHasHadItsTime()
    {
        using var scene = new Scene();
        File.WriteAllText(scene.PathOf("hang"), "");

        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(scene.Liveness.Check());
        Assert.False(scene.Called($"restart -t 0 {Proxy}"));
        scene.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(scene.Liveness.Check());
        Assert.True(scene.Called($"restart -t 0 {Proxy}"));
        Assert.Single(scene.Calls, call => call == $"restart -t 0 {Proxy}");
        Assert.True(scene.Liveness.Check());
        Assert.Single(scene.Calls, call => call == $"restart -t 0 {Proxy}");
    }

    /// <summary>A stop that began when the status went overdue is dated from then, not from the end of the look
    /// that waited on for it: the restart doesn't wait a look longer for the time that look took.</summary>
    [Fact]
    public void AProxyThatDoesntAnswerIsRestartedAtTheFirstLookRestartAfterItsStatusWentOverdue()
    {
        using var scene = new Scene(control: OverdueTiming);
        scene.Hang(true);
        scene.PausesTake(TimeSpan.FromSeconds(3.5));

        Assert.True(scene.Liveness.Check());

        Assert.True(scene.Called($"restart -t 0 {Proxy}"));
    }

    [Fact]
    public void AProxyThatHasExitedIsStartedAgainAtOnce()
    {
        using var scene = new Scene();
        scene.Gone(true);
        scene.Containers(agent: "running", proxy: "exited");

        Assert.True(scene.Liveness.Check());

        Assert.True(scene.Called($"restart -t 0 {Proxy}"));
        Assert.Contains("the session's proxy has stopped", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void APauseThatFailsWhileTheProxyDoesntAnswerRestartsItAndTriesAgain()
    {
        using var scene = new Scene();
        File.WriteAllText(scene.PathOf("refuse-pause"), "");
        File.WriteAllText(scene.PathOf("on-restart"), "rm refuse-pause\n");
        scene.Gone(true);

        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.True(scene.Called($"restart -t 0 {Proxy}"));
        Assert.DoesNotContain("error", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AStopThatTurnsOutToNeedTheUserIsSaidAgain()
    {
        using var scene = new Scene();
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.Behind("watcher", "starting", "");
        Assert.True(scene.Liveness.Check());
        scene.Behind("watcher", "unhealthy", WatcherDetails.Unwatched);
        Assert.True(scene.Liveness.Check());
        Assert.True(scene.Liveness.Check());

        Assert.Contains("pen: the agent stays paused until the session's proxy is ready again: the proxy can't watch " +
            "the whole project: the inotify instances or watches it needs have run out", scene.Stderr,
            StringComparison.Ordinal);
        Assert.Equal(2, scene.Stderr.Split('\n').Count(line => line.Contains("paused", StringComparison.Ordinal)));
    }

    [Fact]
    public void ARemovedProxyEndsTheSession()
    {
        using var scene = new Scene();
        scene.Gone(true);
        scene.Containers(agent: "running", proxy: null);

        Assert.False(scene.Liveness.Check());

        Assert.Contains("pen: error: the session's proxy was removed, so the session is ending", scene.Stderr,
            StringComparison.Ordinal);
        Assert.True(scene.Called($"rm -f {Agent}"));
    }

    [Fact]
    public void InADockerSessionDindIsPausedToo_AndUnpausedFirst()
    {
        using var scene = new Scene(docker: true);
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Dind));
        scene.Gone(false);

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Dind));
        var calls = scene.Calls.ToList();
        Assert.True(calls.IndexOf($"pause {Agent}") < calls.IndexOf($"pause {Dind}"));
        Assert.True(calls.IndexOf($"unpause {Dind}") < calls.IndexOf($"unpause {Agent}"));
    }

    [Fact]
    public void AnAgentPausedAlreadyIsLeftToWhoeverPausedIt()
    {
        using var scene = new Scene();
        scene.Containers(agent: "paused", proxy: "running");
        scene.Behind("watcher", "unhealthy", "behind: scanning the whole tree");
        Assert.True(scene.Liveness.Check());
        Assert.False(File.Exists(scene.Session.ProxyPausedMarker));
        scene.Status(Ready);

        Assert.True(scene.Liveness.Check());

        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("unpause", StringComparison.Ordinal));
        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.DoesNotContain("error", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void InADockerSessionADindThatDoesntRunIsLeftAlone()
    {
        using var scene = new Scene(docker: true);
        scene.Containers(agent: "running", proxy: "running", dind: "exited");
        scene.Gone(true);

        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Equal("exited", scene.StatusOf(Dind));
        Assert.DoesNotContain("error", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void APauseThatDoesntFinishEndsTheSession_WithoutHangingTheLook()
    {
        using var scene = new Scene(timing: Timing with { DockerTimeout = TimeSpan.FromMilliseconds(500) });
        File.WriteAllText(scene.PathOf("slow-pause"), "");
        scene.Behind("watcher", "unhealthy", "behind: scanning the whole tree");
        var started = DateTime.UtcNow;

        Assert.False(scene.Liveness.Check());

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4.5));
        Assert.Contains("pen: error: couldn't pause the agent while the session's proxy isn't ready", scene.Stderr,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentUnpausedByAnotherWhileTheProxyIsntReadyIsPausedAgain()
    {
        using var scene = new Scene();
        scene.Behind("watcher", "unhealthy", "behind: scanning the whole tree");
        Assert.True(scene.Liveness.Check());
        scene.Containers(agent: "running", proxy: "running");

        Assert.True(scene.Liveness.Check());

        Assert.Equal(2, scene.Calls.Count(call => call == $"pause {Agent}"));
        Assert.Equal("paused", scene.StatusOf(Agent));
    }

    [Fact]
    public void AnAgentThatCantBePausedEndsTheSession()
    {
        using var scene = new Scene();
        File.WriteAllText(scene.PathOf("refuse-pause"), "");
        scene.Behind("watcher", "unhealthy", "behind: scanning the whole tree");

        Assert.False(scene.Liveness.Check());

        Assert.Contains("pen: error: couldn't pause the agent while the session's proxy isn't ready, so the session " +
            "is ending", scene.Stderr, StringComparison.Ordinal);
        Assert.True(scene.Called($"rm -f {Agent}"));
    }

    [Theory]
    [InlineData("watcher", "unhealthy", WatcherDetails.Unwatched, "raise fs.inotify.max_user_instances")]
    [InlineData("egress", "unhealthy", "failed", "start the session again")]
    [InlineData("git-filter", "starting", "", "start the session again")]
    [InlineData("watcher", "unhealthy", "too many .git files to check again: more than 4096 kept or waiting",
        "start the session in a folder with fewer submodules and linked worktrees")]
    public void AProxyThatStaysUnreadyEndsTheSessionAtTheLimit(
        string component, string state, string detail, string hint)
    {
        using var scene = new Scene();
        scene.Behind(component, state, detail);
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(90));
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.False(scene.Liveness.Check());

        Assert.Contains("pen: error: the session's proxy hasn't been ready for 90 seconds, so the session is ending",
            scene.Stderr, StringComparison.Ordinal);
        Assert.Contains($"hint: {hint}", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A <c>.git</c> the watcher can't move aside pauses the agent at once, saying which, and ends the session once a
    /// look finds it still there <see cref="ProxyLivenessTiming.MoveAsideLimit"/> after the first did, not before, in a
    /// docker session too, whose check of proxy-dind finds that proxy ready meanwhile.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGitTheWatcherCantMoveAside_PausesTheAgent_AndEndsTheSessionAtItsLimit(bool docker)
    {
        using var scene = new Scene(docker: docker, withDind: docker);
        // Not ready for something else first: the limit runs from when the .git was first found.
        scene.Behind("watcher", "unhealthy", "behind: notifications are waiting");
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(20));
        scene.Behind("watcher", "unhealthy", "couldn't move a .git aside: vendor/lib2/.git (permission was denied)");

        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Contains("pen: paused the agent until the session's proxy is ready again: the proxy's watcher " +
            "couldn't move aside vendor/lib2/.git (permission was denied)", scene.Stderr, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(10), ProxyLivenessTiming.Default.MoveAsideLimit);
        Assert.Equal(TimeSpan.FromSeconds(10), Timing.MoveAsideLimit);
        for (var i = 0; i < 9; i++)
        {
            scene.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(scene.Liveness.Check());
            if (scene.DindLiveness is { } dind)
                Assert.True(dind.Check());
        }
        Assert.False(scene.Called($"rm -f {Agent}"));
        Assert.Equal("paused", scene.StatusOf(Agent));
        scene.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.False(scene.Liveness.Check());

        Assert.True(scene.Called($"rm -f {Agent}"));
        Assert.Contains("pen: error: the proxy's watcher couldn't move aside vendor/lib2/.git (permission was " +
            "denied) for 10 seconds, so the session is ending", scene.Stderr, StringComparison.Ordinal);
        Assert.Contains("hint: the session's end check tries again to move it aside, and says what to do if it " +
            "can't", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A project dir moved away, or with another directory at its path, isn't the one the session pinned: the next
    /// look pauses the agent and ends the session, naming it, whatever the proxy says.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProjectDirMovedOrReplaced_PausesTheAgentAndEndsTheSessionAtOnce(bool replaced)
    {
        using var t = new TempDir();
        var project = Scene.Pin(t, "project");
        using var scene = new Scene(project: project);
        Directory.Move(project.Path, project.Path + ".moved");
        if (replaced)
            Directory.CreateDirectory(project.Path);

        Assert.False(scene.Liveness.Check());

        Assert.True(scene.Called($"pause {Agent}"));
        Assert.True(scene.Called($"rm -f {Agent}"));
        Assert.Contains($"pen: error: {project.Path} was moved or replaced during the session, so the session is " +
            "ending", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A project dir moved away with a symlink to it left at its path isn't the one the session pinned either: the
    /// rename can have taken the agent's mounts away, so the next look ends the session.
    /// </summary>
    [Fact]
    public void AProjectDirMovedWithASymlinkToItLeftInItsPlace_EndsTheSession()
    {
        using var t = new TempDir();
        var project = Scene.Pin(t, "project");
        using var scene = new Scene(project: project);
        Directory.Move(project.Path, project.Path + ".moved");
        File.CreateSymbolicLink(project.Path, project.Path + ".moved");

        Assert.False(scene.Liveness.Check());

        Assert.True(scene.Called($"pause {Agent}"));
        Assert.True(scene.Called($"rm -f {Agent}"));
        Assert.Contains($"pen: error: {project.Path} was moved or replaced during the session, so the session is " +
            "ending", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AProjectDirStillThePinnedOne_LeavesTheAgentAlone()
    {
        using var t = new TempDir();
        var project = Scene.Pin(t, "project");
        using var scene = new Scene(project: project);
        File.WriteAllText(Path.Combine(project.Path, "file"), "");
        Directory.CreateDirectory(Path.Combine(project.Path, "sub"));

        Assert.True(scene.Liveness.Check());
        Assert.True(scene.Liveness.Check());

        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("pause", StringComparison.Ordinal));
        Assert.Equal("", scene.Stderr);
    }

    /// <summary>The project dir a session pinned in its trusted-roots is the one checked; a session an older Pen
    /// started recorded none, and nothing is.</summary>
    [Fact]
    public void TheProjectDirCheckedIsTheOneTheSessionPinned_AndNoneForAnOlderSession()
    {
        using var t = new TempDir();
        var session = new SessionDir(Key, t.Sub("runtime", "sessions", "s1"));
        var project = Scene.Pin(t, "project");
        var env = new Dictionary<string, string> { ["PROJECT_DIR"] = project.Path };

        Assert.Null(ProxyLiveness.FindPin(session, env));

        var common = Scene.Pin(t, "common");
        session.WriteTrustedRoots([project, common]);

        var found = ProxyLiveness.FindPin(session, env);
        Assert.Equal((project.Path, project.Device, project.Inode, project.BirthTime),
            (found?.Path, found?.Device, found?.Inode, found?.BirthTime));
        Assert.Null(ProxyLiveness.FindPin(session, new Dictionary<string, string>()));
    }

    /// <summary>
    /// The project dir is the pinned one only while its device, its inode and, but on macOS, where the agent can set
    /// it, its birth time are the ones pinned: a look that finds any of them differ ends the session.
    /// </summary>
    [Theory]
    [InlineData("device")]
    [InlineData("inode")]
    [InlineData("birth time")]
    public void AProjectDirDifferingFromItsPinInAnyOfThem_EndsTheSession(string differs)
    {
        using var t = new TempDir();
        var pin = Scene.Pin(t, "project");
        var project = differs switch
        {
            "device" => pin with { Device = pin.Device + 1 },
            "inode" => pin with { Inode = pin.Inode + 1 },
            _ => pin with { BirthTime = (pin.BirthTime ?? 0) + 1 },
        };
        var ends = differs != "birth time" || !OperatingSystem.IsMacOS();
        using var scene = new Scene(project: project, readyOnce: false);

        Assert.Equal(!ends, scene.Liveness.Check());

        Assert.Equal(ends, scene.Called($"rm -f {Agent}"));
        Assert.Equal(ends, scene.Stderr.Contains($"{pin.Path} was moved or replaced", StringComparison.Ordinal));
    }

    /// <summary>A stat of the project dir that fails for a reason other than nothing being there (a directory on the
    /// way that can't be searched) tells nothing: the session goes on, and a later look checks again.</summary>
    [Fact]
    public void AProjectDirThatCantBeLookedAt_LeavesTheAgentAlone_UntilALookCan()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "root searches any directory");
        using var t = new TempDir();
        var project = Scene.Pin(t, "parent", "project");
        var parent = Path.Combine(t.Path, "parent");
        using var scene = new Scene(project: project);
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            Assert.Null(Native.Stat(project.Path, follow: false, out var missing));
            Assert.False(missing);

            Assert.True(scene.Liveness.Check());
            Assert.True(scene.Liveness.Check());
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.False(scene.Called($"rm -f {Agent}"));
        Assert.Equal("", scene.Stderr);
        Directory.Move(project.Path, project.Path + ".moved");

        Assert.False(scene.Liveness.Check());

        Assert.True(scene.Called($"rm -f {Agent}"));
    }

    /// <summary>The checks a session starts with: its proxy's checks the project dir the session pinned in its
    /// trusted-roots, and a docker session's proxy-dind's checks none.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSessionsProxyCheckIsGivenThePinnedProjectDir_AndProxyDindsNone(bool docker)
    {
        using var t = new TempDir();
        var session = new SessionDir(Key, t.Sub("runtime", "sessions", "s1"));
        var project = Scene.Pin(t, "project");
        session.WriteTrustedRoots([Scene.Pin(t, "common"), project]);
        if (docker)
        {
            File.WriteAllText(session.DockerMarker, "");
            Directory.CreateDirectory(session.ProxyDindConfigDir);
            File.WriteAllText(session.ProxyDindConfigPath, "{}");
        }
        var env = new Dictionary<string, string>
        {
            ["PROJECT_DIR"] = project.Path,
            ["PEN_UID"] = "501",
            ["PEN_GID"] = "20",
        };

        var (proxy, dind) = ProxyLiveness.Create(session, env, TimeProvider.System);
        using var proxyCheck = proxy;
        using var dindCheck = dind;

        Assert.Equal((project.Path, project.Device, project.Inode, project.BirthTime),
            (proxy.Project?.Path, proxy.Project?.Device, proxy.Project?.Inode, proxy.Project?.BirthTime));
        Assert.Equal(docker, dind is not null);
        Assert.Null(dind?.Project);
    }

    [Theory]
    [InlineData("unhealthy", "behind: scanning the whole tree")]
    [InlineData("unhealthy", "behind: busy without a checkpoint")]
    [InlineData("unhealthy", WatcherDetails.Refused)]
    [InlineData("starting", "")]
    public void AWatcherScanningOrCatchingUpKeepsTheAgentPausedPastTheLimit_UpToItsOwn(string state, string detail)
    {
        using var scene = new Scene();
        scene.Behind("watcher", state, detail);
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromMinutes(10));

        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.DoesNotContain("error", scene.Stderr, StringComparison.Ordinal);

        scene.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.False(scene.Liveness.Check());

        Assert.Contains("pen: error: the session's proxy hasn't been ready for 20 minutes, so the session is ending",
            scene.Stderr, StringComparison.Ordinal);
        Assert.True(scene.Called($"rm -f {Agent}"));
    }

    /// <summary>The last look that takes it as starting is the last whose next look, a second later and waiting up to
    /// 0.6 s for an answer (a hello, then the status), then 0.5 s for its pause, pauses the agent within the 15 s.
    /// </summary>
    [Fact]
    public void BeforeTheProxyFirstAnswers_OneThatDoesntIsStartingInItsFirstRun_UpToTheDeadline()
    {
        using var scene = new Scene(readyOnce: false);
        scene.Gone(true);

        Assert.True(scene.Liveness.Check());
        for (var look = 0; look < 12; look++)
        {
            scene.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(scene.Liveness.Check());
        }
        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("restart", StringComparison.Ordinal));
        Assert.Equal("", scene.Stderr);

        scene.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Contains("the session's proxy isn't answering", scene.Stderr, StringComparison.Ordinal);
        // Neither its first start nor a late look: it counts.
        scene.Gone(false);
        Assert.True(scene.Liveness.Check());
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>The window counts the time left for the status once it's overdue, before the pause: 10 s in, a look
    /// whose status goes overdue is the last before 11.7 s less the rest of the exchange (15 s less a second, 1.8 s
    /// and 0.5 s less 1.2 s).</summary>
    [Theory]
    [InlineData(10.0, "running")]
    [InlineData(11.0, "paused")]
    public void BeforeTheProxyFirstAnswers_TheWindowCountsWhatsLeftOfTheExchangeOnceTheStatusIsOverdue(
        double seconds, string agent)
    {
        using var scene = new Scene(readyOnce: false, control: OverdueTiming);
        scene.Hang(true);
        scene.Clock.Advance(TimeSpan.FromSeconds(seconds));

        Assert.True(scene.Liveness.Check());

        Assert.Equal(agent, scene.StatusOf(Agent));
    }

    /// <summary>The window counts the docker inspect that tells the proxy's first run goes on: 12.2 s in, a look
    /// whose inspect takes 0.6 s is the last before 12.9 s (15 s less a second, 0.6 s and 0.5 s).</summary>
    [Theory]
    [InlineData(12.2, "running")]
    [InlineData(12.5, "paused")]
    public void BeforeTheProxyFirstAnswers_TheWindowCountsTheLooksReadOfTheContainers(double seconds, string agent)
    {
        using var scene = new Scene(readyOnce: false);
        scene.Gone(true);
        scene.InspectTakes(TimeSpan.FromSeconds(0.6));
        scene.Clock.Advance(TimeSpan.FromSeconds(seconds));

        Assert.True(scene.Liveness.Check());

        Assert.Equal(agent, scene.StatusOf(Agent));
    }

    /// <summary>The window counts the longest the status may take, besides the hello: with 2 s for it, the last look
    /// that takes the proxy as starting is at 11 s (15 s less a second, 2.3 s and 0.5 s).</summary>
    [Fact]
    public void BeforeTheProxyFirstAnswers_TheWindowCountsTheStatusDeadline()
    {
        using var scene = new Scene(readyOnce: false, control: ControlTiming with { Answer = TimeSpan.FromSeconds(2) });
        scene.Gone(true);

        Assert.True(scene.Liveness.Check());
        for (var look = 0; look < 11; look++)
        {
            scene.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(scene.Liveness.Check());
        }
        Assert.Equal("running", scene.StatusOf(Agent));

        scene.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
    }

    [Theory]
    [InlineData("running", 2, 0)]
    [InlineData("running", 1, 1)]
    [InlineData("restarting", 1, 0)]
    [InlineData("exited", 1, 0)]
    public void BeforeTheProxyFirstAnswers_OneThatHasRunAgainOrStoppedIsPausedAtOnce_AndCounts(
        string status, int run, int restarts)
    {
        // As when the agent kills pen-proxy as soon as it runs.
        using var scene = new Scene(readyOnce: false);
        scene.Gone(true);
        scene.Containers(agent: "running", proxy: status, started: StartOf(run), restarts: restarts, proxyExit: 137);

        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));

        scene.Gone(false);
        scene.RanAgain(137);
        Assert.True(scene.Liveness.Check());
        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void OnceTheProxyHasAnswered_OneThatDoesntIsNeverTakenAsStarting()
    {
        using var scene = new Scene(readyOnce: false);
        scene.Behind("watcher", "starting", "");
        Assert.True(scene.Liveness.Check());
        scene.Gone(true);

        Assert.True(scene.Liveness.Check());

        Assert.Contains("the session's proxy isn't answering", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AStopWhoseBaselineCouldntBeReadCounts()
    {
        using var scene = new Scene(baseline: false);
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(137);

        Assert.True(scene.Liveness.Check());

        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void ABaselineThatCouldntBeReadIsReadAtTheNextReadyLook()
    {
        using var scene = new Scene(baseline: false);
        Assert.True(scene.Liveness.Check());
        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.Status(Ready);
        scene.RanAgain(ProxyExitCodes.Remount);

        Assert.True(scene.Liveness.Check());

        Assert.DoesNotContain("after it stopped", scene.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void BeforeTheProxyIsFirstReady_AWatcherStillScanningPausesTheAgent()
    {
        using var scene = new Scene(readyOnce: false);
        scene.Behind("watcher", "starting", "");

        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());
        Assert.Equal("running", scene.StatusOf(Agent));
    }

    /// <summary>A look that pauses the agent for the proxy starting or its watcher scanning has the next come soon,
    /// for up to <see cref="ProxyLivenessTiming.QuietFor"/>, so a start holds the agent only about as long as the
    /// proxy takes to be ready; then, and once it's ready, looks come at the interval.</summary>
    [Theory]
    [InlineData("host")]
    [InlineData("watcher")]
    public void WhileTheProxyStartsOrScans_TheNextLookComesSoon_ForUpToQuietFor(string component)
    {
        using var scene = new Scene(readyOnce: false);
        Assert.Equal(Timing.Interval, scene.Liveness.NextLookIn);
        scene.Behind(component, "starting", "");

        Assert.True(scene.Liveness.Check());
        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Equal(Timing.SoonAfterStarting, scene.Liveness.NextLookIn);
        scene.Clock.Advance(TimeSpan.FromSeconds(2.9));
        Assert.True(scene.Liveness.Check());
        Assert.Equal(Timing.SoonAfterStarting, scene.Liveness.NextLookIn);
        scene.Clock.Advance(TimeSpan.FromSeconds(0.1));
        Assert.True(scene.Liveness.Check());
        Assert.Equal(Timing.Interval, scene.Liveness.NextLookIn);

        scene.Status(Ready);
        Assert.True(scene.Liveness.Check());
        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Equal(Timing.Interval, scene.Liveness.NextLookIn);
    }

    [Theory]
    [InlineData("behind")]
    [InlineData("remount")]
    [InlineData("unanswered")]
    [InlineData("stalled")]
    public void AnyOtherStop_HasTheNextLookComeAtTheInterval(string how)
    {
        using var scene = new Scene();
        switch (how)
        {
            case "behind":
                scene.Behind("watcher", "unhealthy", "behind: notifications are waiting");
                break;
            case "remount":
                scene.Behind("git-filter", "unhealthy", "lost /work/sub");
                break;
            case "unanswered":
                scene.Gone(true);
                break;
            case "stalled":
                scene.Status(ReadyWith(stalls: 1));
                break;
        }

        Assert.True(scene.Liveness.Check());

        Assert.Equal("paused", scene.StatusOf(Agent));
        Assert.Equal(Timing.Interval, scene.Liveness.NextLookIn);
    }

    /// <summary>A look is late only well past the interval since the last, however soon it was due, so the looks
    /// that come soon while the proxy starts don't excuse a stall the proxy then reports.</summary>
    [Fact]
    public void ALookAnIntervalAfterOneDueSoonIsntLate_SoAStallThenCounts()
    {
        using var scene = new Scene();
        scene.Behind("watcher", "starting", "");
        Assert.True(scene.Liveness.Check());
        scene.Clock.Advance(TimeSpan.FromSeconds(1.2));
        scene.Status(ReadyWith(stalls: 1));
        Assert.True(scene.Liveness.Check());

        Assert.True(scene.Liveness.Check());

        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Contains("2 more times", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>A docker inspect that fails tells nothing of the proxy's first run, so it doesn't end the grace: that
    /// look takes the proxy to be starting, and so does the next, which finds its first run going on.</summary>
    [Fact]
    public void BeforeTheProxyFirstAnswers_AnInspectThatFailsLeavesItStarting()
    {
        using var scene = new Scene(readyOnce: false);
        scene.Gone(true);
        File.Move(scene.PathOf("containers"), scene.PathOf("containers.held"));
        Assert.True(scene.Liveness.Check());
        File.Move(scene.PathOf("containers.held"), scene.PathOf("containers"));
        scene.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.True(scene.Liveness.Check());

        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("pause", StringComparison.Ordinal));
        Assert.Equal("running", scene.StatusOf(Agent));
        Assert.Equal("", scene.Stderr);
    }

    /// <summary>Inspects that keep failing leave the proxy taken to be starting only within the window: 12 s in, as
    /// when Docker answers (15 s less a second, 0.6 s and 0.5 s).</summary>
    [Fact]
    public void BeforeTheProxyFirstAnswers_InspectsThatKeepFailingLeaveItStartingOnlyUpToTheDeadline()
    {
        using var scene = new Scene(readyOnce: false);
        scene.Gone(true);
        File.Move(scene.PathOf("containers"), scene.PathOf("containers.held"));
        Assert.True(scene.Liveness.Check());
        for (var look = 0; look < 12; look++)
        {
            scene.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(scene.Liveness.Check());
        }
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("pause", StringComparison.Ordinal));

        scene.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(scene.Liveness.Check());

        Assert.Contains($"pause {Agent}", scene.Calls);
        Assert.Contains("the session's proxy isn't answering", scene.Stderr, StringComparison.Ordinal);
    }

    /// <summary>Each check reads its baseline on a thread of its own, so starting them returns at once, and a slow
    /// baseline of the session's proxy doesn't hold up its proxy-dind's.</summary>
    [Fact]
    public void StartAll_ReadsEachBaselineOnItsChecksOwnThread()
    {
        using var scene = new Scene(docker: true, withDind: true, start: false);
        File.WriteAllText(scene.PathOf($"inspect-sleeps-{Proxy}"), "");
        var env = new Dictionary<string, string> { ["PEN_UID"] = "501", ["PEN_GID"] = "20" };
        var took = Stopwatch.StartNew();

        using (ProxyLiveness.StartAll(scene.Session, env, scene.Clock))
        {
            Assert.True(took.Elapsed < TimeSpan.FromSeconds(1), $"took {took.Elapsed}");
            scene.StreamPid(ProxyDind);
            Assert.False(File.Exists(scene.PathOf($"stream-pid-{Proxy}")));
            scene.StreamPid(Proxy);
        }
    }

    /// <summary>A check disposed while it reads its baseline neither opens the stream nor looks.</summary>
    [Fact]
    public void ACheckDisposedWhileItReadsItsBaselineNeverLooks()
    {
        using var scene = new Scene(start: false);
        File.WriteAllText(scene.PathOf($"inspect-sleeps-{Proxy}"), "");
        ProxyLiveness.Launch(scene.Liveness);
        var waited = Stopwatch.StartNew();
        while (File.Exists(scene.PathOf($"inspect-sleeps-{Proxy}")) && waited.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(20);

        scene.Liveness.Dispose();

        Assert.Contains(scene.Calls, call => call.StartsWith("inspect ", StringComparison.Ordinal));
        Assert.DoesNotContain(scene.Calls, call => call.Contains(" exec ", StringComparison.Ordinal)
            || call.StartsWith("events ", StringComparison.Ordinal));
    }

    /// <summary>A look that finds the proxy ready opens the stream its baseline couldn't without waiting for it to
    /// catch up; later ready looks read it, and once it has caught up within the wait, from its opening, it decides;
    /// otherwise Docker's replay does.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReadyLookOpensTheStreamWithoutWaiting_AndLaterOnesFollowItUntilItCatchesUp(bool caughtUp)
    {
        using var scene = new Scene(baseline: false);
        File.WriteAllText(scene.PathOf($"stream-{Proxy}"), "");
        var took = Stopwatch.StartNew();
        Assert.True(scene.Liveness.Check());
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(1), $"took {took.Elapsed}");
        if (!caughtUp)
        {
            for (var look = 0; look < 2; look++)
            {
                scene.Clock.Advance(TimeSpan.FromSeconds(1));
                Assert.True(scene.Liveness.Check());
            }
        }
        scene.StreamCurrentStart();
        Thread.Sleep(500);
        Assert.True(scene.Liveness.Check());

        scene.Gone(true);
        Assert.True(scene.Liveness.Check());
        scene.Gone(false);
        scene.RanAgain(replayed: [137], streamed: [ProxyExitCodes.Remount]);
        Assert.True(scene.Liveness.Check());

        Assert.Equal(!caughtUp, scene.ReadReplay);
        Assert.Equal(!caughtUp, scene.Stderr.Contains("2 more times", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("exited")]
    [InlineData(null)]
    public void AnAgentThatHasStoppedEndsTheLooking(string? agent)
    {
        using var scene = new Scene();
        scene.Gone(true);
        scene.Containers(agent: agent, proxy: "exited");

        Assert.False(scene.Liveness.Check());

        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("restart", StringComparison.Ordinal)
            || call.StartsWith("rm", StringComparison.Ordinal));
        Assert.False(File.Exists(scene.Session.ProxyPausedMarker));
        Assert.Equal("", scene.Stderr);
    }

    [Fact]
    public void TheProblemSaidIsTheMostPressing_WithTheProxysWordsEscaped()
    {
        var problem = ProxyLiveness.Diagnose(
        [
            new("watcher", "unhealthy", "behind: scanning the whole tree"),
            new("git-filter", "unhealthy", "lost /work/s\u001b[2Jub"),
            new("egress", "starting"),
        ]);

        Assert.Equal(ProxyLiveness.ProblemKind.Remount, problem.Kind);
        Assert.DoesNotContain("\u001b", problem.Text, StringComparison.Ordinal);
        Assert.True(ProxyLiveness.Diagnose([new("protect", "unhealthy", "lost /work/.e\u001bnvrc")]) is
            { Kind: ProxyLiveness.ProblemKind.Remount, Reprotect: true } protect
            && !protect.Text.Contains('\u001b', StringComparison.Ordinal));
        Assert.Equal(ProxyLiveness.ProblemKind.Other,
            ProxyLiveness.Diagnose([new("protect", "unhealthy", "can't read its target's mounts")]).Kind);
        Assert.Equal(ProxyLiveness.ProblemKind.Unwatched, ProxyLiveness.Diagnose(
            [new("watcher", "unhealthy", WatcherDetails.PartlyWatched), new("host", "starting")]).Kind);
        Assert.Equal(ProxyLiveness.ProblemKind.Other,
            ProxyLiveness.Diagnose([new("egress", "unhealthy", "failed"), new("watcher", "starting")]).Kind);
        Assert.Equal(ProxyLiveness.ProblemKind.Starting, ProxyLiveness.Diagnose([new("host", "starting")]).Kind);
        Assert.Equal(ProxyLiveness.ProblemKind.Scanning,
            ProxyLiveness.Diagnose([new("host", "starting"), new("watcher", "starting")]).Kind);
    }

    [Fact]
    public void AWatchRefusedForWantOfPermissionIsTheWatcherCatchingUp_NotInotifyRunningOut()
    {
        var problem = ProxyLiveness.Diagnose([new("watcher", "unhealthy", WatcherDetails.Refused)]);

        Assert.Equal(ProxyLiveness.ProblemKind.Behind, problem.Kind);
        Assert.Contains("permissions changed", problem.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("inotify", problem.Text, StringComparison.Ordinal);
        Assert.Null(problem.Hint);
    }

    [Fact]
    public void TooManyGitFilesIsTheProjectsToSee_WithTheLimitAndAHintOfItsOwn()
    {
        var problem = ProxyLiveness.Diagnose(
            [new("watcher", "unhealthy", $"{WatcherDetails.TooManyGitFiles}: more than 4096 kept or waiting")]);

        Assert.Equal(ProxyLiveness.ProblemKind.Other, problem.Kind);
        Assert.Equal("the project holds more .git files (submodules' and linked worktrees') than the proxy's " +
            $"watcher checks again ({WatcherDetails.MaxTracked})", problem.Text);
        Assert.Equal("start the session in a folder with fewer submodules and linked worktrees", problem.Hint);
    }

    /// <summary>A clock that moves only when the test says, or by the ticks fake commands append to
    /// <paramref name="took"/>, the wall clock with it unless the host sleeps.</summary>
    private sealed class ManualClock(string took) : TimeProvider
    {
        private long _now = 1_000_000;
        private long _slept;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            TakeTook();
            return Interlocked.Read(ref _now);
        }

        public override DateTimeOffset GetUtcNow()
        {
            TakeTook();
            return DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _now) + Interlocked.Read(ref _slept));
        }

        private void TakeTook()
        {
            if (!File.Exists(took))
                return;
            foreach (var line in File.ReadAllLines(took))
                Interlocked.Add(ref _now, long.Parse(line, CultureInfo.InvariantCulture));
            File.Delete(took);
        }

        public void Advance(TimeSpan by) => Interlocked.Add(ref _now, by.Ticks);

        /// <summary>Moves the wall clock alone, as a host that sleeps does where the monotonic clock stops.</summary>
        public void Sleep(TimeSpan by) => Interlocked.Add(ref _slept, by.Ticks);
    }
}

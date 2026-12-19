using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pen.IntegrationTests;

/// <summary>pen watch on a terminal and the requests a session's proxy holds while it asks: refused at once without
/// it, let through by a session grant that a restarted proxy keeps, refused at once by pen deny or by pen watch
/// ending, and refused when nobody answers in time.</summary>
public sealed class EgressAskSessionTests(EgressAskSessionTests.Fixture fixture)
    : IClassFixture<EgressAskSessionTests.Fixture>
{
    [Fact(DisplayName = "without pen watch, a host no rule allows is refused at once, never held")]
    public void RefusedAtOnceWithoutWatch()
    {
        var request = fixture.WithoutWatch;

        Assert.True(
            request.ConnectCode == "403" && request.Seconds < 10
                && !fixture.AskedHosts.Contains(Fixture.WithoutWatchHost),
            $"{request}; asked: {string.Join(", ", fixture.AskedHosts)}");
    }

    [Fact(DisplayName = "with pen watch asking, the request waits, pen watch notifies, and s lets it through")]
    public void SessionAnswerLetsItThrough()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        var request = fixture.Granted;

        Assert.True(
            request.ConnectCode == "200" && request.Seconds >= Fixture.AnswerDelay.TotalSeconds
                && fixture.Outcome(Fixture.GrantedHost) == "allowed"
                && fixture.Notified,
            $"{request}; outcome {fixture.Outcome(Fixture.GrantedHost)}; pen watch:\n{fixture.WatchOutput}");
    }

    [Fact(DisplayName = "...and pen allow lists the grant under the session")]
    public void AllowListsTheGrant() =>
        Assert.True(
            fixture.AllowListing.Output.Contains("alone, until it ends:", StringComparison.OrdinalIgnoreCase)
                && fixture.AllowListing.StdoutLines.Any(line => line.Trim() == Fixture.GrantedHost),
            fixture.AllowListing.Describe());

    [Fact(DisplayName = "...and the session's proxy.json allows it, so a restarted proxy lets it through unasked")]
    public void GrantSurvivesProxyRestart() =>
        Assert.True(
            fixture.ProxyRestarted && fixture.NamedAllowAfterRestart.Contains(Fixture.GrantedHost)
                && fixture.AfterRestart.ConnectCode is "200" or "503" && !fixture.AskedAfterRestart,
            $"restarted {fixture.ProxyRestarted}; named allow {string.Join(", ", fixture.NamedAllowAfterRestart)}; " +
            $"{fixture.AfterRestart}; asked again {fixture.AskedAfterRestart}");

    [Fact(DisplayName = "pen deny refuses a held request at once")]
    public void DenyRefusesAHeldRequest()
    {
        var request = fixture.Denied;

        Assert.True(
            request.ConnectCode == "403" && fixture.DenyToRefusal < TimeSpan.FromSeconds(10)
                && fixture.Outcome(Fixture.DeniedHost) == "denied",
            $"{request}; {fixture.DenyToRefusal} after pen deny; outcome {fixture.Outcome(Fixture.DeniedHost)}; " +
            $"pen deny: {fixture.Deny.Describe()}");
    }

    [Fact(DisplayName = "a held request nobody answers is refused after 45 s")]
    public void UnansweredTimesOut()
    {
        var request = fixture.TimedOut;

        Assert.True(
            request.ConnectCode == "403" && request.Seconds is >= 40 and < 60
                && fixture.Outcome(Fixture.TimedOutHost) == "timeout",
            $"{request}; outcome {fixture.Outcome(Fixture.TimedOutHost)}");
    }

    [Fact(DisplayName = "Ctrl-C ends pen watch, which refuses a held request at once")]
    public void EndingWatchRefusesAHeldRequest()
    {
        var request = fixture.Interrupted;

        Assert.True(
            request.ConnectCode == "403" && fixture.InterruptToRefusal < TimeSpan.FromSeconds(10)
                && fixture.Outcome(Fixture.InterruptedHost) == "no-askers" && fixture.Watch.ExitCode == 0,
            $"{request}; {fixture.InterruptToRefusal} after SIGINT; outcome " +
            $"{fixture.Outcome(Fixture.InterruptedHost)}; pen watch: {fixture.Watch.Describe()}");
    }

    /// <summary>A curl through the session's proxy, from the agent's container: what it got and how long it
    /// took.</summary>
    internal sealed record Request(string Line, string ConnectCode, double Seconds)
    {
        public static Request Parse(CommandResult result)
        {
            var parts = result.CapturedStdout.Split(' ');
            var seconds = parts.Length == 3
                ? double.Parse(parts[2], CultureInfo.InvariantCulture)
                : double.NaN;
            return new(result.Describe(), parts.ElementAtOrDefault(1) ?? "", seconds);
        }

        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"CONNECT {ConnectCode} after {Seconds:0.0} s: {Line}");
    }

    /// <summary>Runs one session and, beside it, pen watch on a terminal that answers s for one host and is
    /// interrupted at the end; then restarts the session's proxy.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        public const string WithoutWatchHost = "without-watch.example.com";

        /// <summary>A host the proxy can reach, so the grant's request goes through.</summary>
        public const string GrantedHost = "example.com";

        public const string TimedOutHost = "unanswered.example.org";

        public const string DeniedHost = "denied.example.org";

        public const string InterruptedHost = "interrupted.example.org";

        /// <summary>How long after an ask appears the terminal answers it: past pen watch's 1 s guard, which drops
        /// a line typed as an ask appears.</summary>
        public static readonly TimeSpan AnswerDelay = TimeSpan.FromSeconds(2);

        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(60);

        private readonly Dictionary<long, string> _askHosts = [];
        private readonly Dictionary<string, string> _outcomes = new(StringComparer.Ordinal);
        private string _watchLog = "";
        private string _sessionDir = "";
        private BackgroundSession _session = null!;

        internal Request WithoutWatch { get; private set; } = null!;

        internal Request Granted { get; private set; } = null!;

        internal CommandResult AllowListing { get; private set; } = null!;

        internal Request TimedOut { get; private set; } = null!;

        internal Request Denied { get; private set; } = null!;

        internal CommandResult Deny { get; private set; } = null!;

        internal TimeSpan DenyToRefusal { get; private set; }

        internal Request Interrupted { get; private set; } = null!;

        internal TimeSpan InterruptToRefusal { get; private set; }

        internal PtyResult Watch { get; private set; } = null!;

        internal string WatchOutput => File.Exists(_watchLog) ? File.ReadAllText(_watchLog) : "";

        /// <summary>Gets whether pen watch sent its desktop notification as OSC 777 and then rang the bell, for the
        /// project the fixture runs in: the form pen watch chooses for TERM=xterm-256color outside iTerm2 and
        /// tmux, which <see cref="Prepare"/> sets.</summary>
        internal bool Notified =>
            WatchOutput.Contains(
                $"\e]777;notify;pen watch;a request in {Path.GetFileName(Project.Dir)} is waiting for an answer\a\a",
                StringComparison.Ordinal);

        internal bool ProxyRestarted { get; private set; }

        internal IReadOnlyList<string> NamedAllowAfterRestart { get; private set; } = [];

        internal Request AfterRestart { get; private set; } = null!;

        internal bool AskedAfterRestart { get; private set; }

        /// <summary>Gets the hosts the proxy asked about, from its event log.</summary>
        internal IReadOnlyCollection<string> AskedHosts => _askHosts.Values;

        /// <summary>Gets how the ask for <paramref name="host"/> ended, from the proxy's event log.</summary>
        internal string? Outcome(string host) => _outcomes.GetValueOrDefault(host);

        protected override void Prepare()
        {
            Home.MakeToolFree();
            _watchLog = Path.Combine(Scratch, "watch.log");
            var watchPid = Path.Combine(Scratch, "watch.pid");
            _session = Track(BackgroundSession.Start(Cli, Key, "run", "sh", "-c",
                "until [ -e /tmp/pen-it-done ]; do sleep 0.2; done"));
            _session.RunAsAgent("sh", "-c", "until [ -e /run/pen/state/ready ]; do sleep 0.1; done");
            _sessionDir = IntegrationProject.FindLastSession(RuntimeDir);
            if (!Polling.WaitUntil(() => File.Exists(Path.Combine(_sessionDir, "proxy-started")), WaitTimeout))
                throw new InvalidOperationException($"the session's proxy didn't start: {_session.Pen.OutputSoFar}");

            using (var request = Curl(WithoutWatchHost, TimeSpan.FromSeconds(30)))
                WithoutWatch = Request.Parse(request.WaitForExit());

            // The ask puts the request and the session it's from on lines of their own, and takes a single key.
            var pty = new Pty { LogFile = _watchLog, PidFile = watchPid, TimeoutSeconds = 300 }
                .SendOn($@"CONNECT {Regex.Escape(GrantedHost)}:443\s+from the session", "s", AnswerDelay);
            // The terminal's kind decides the notification's form, so pin it whatever terminal runs the tests.
            var watchCli = Cli.WithEnvironment("TERM", "xterm-256color")
                .WithEnvironment("TERM_PROGRAM", null)
                .WithEnvironment("LC_TERMINAL", null)
                .WithEnvironment("TMUX", null);
            var watch = Task.Run(() => pty.Run(watchCli, "watch"));
            try
            {
                WaitForWatch("requests no rule allows wait for an answer", watch);

                using (var request = Curl(GrantedHost, TimeSpan.FromSeconds(90)))
                    Granted = Request.Parse(request.WaitForExit());
                AllowListing = Cli.Run("allow").RequireSuccess();

                // Shown once the grant's line is read: nobody answers it.
                using var unanswered = Curl(TimedOutHost, TimeSpan.FromSeconds(120));
                WaitForAsk(TimedOutHost);

                using (var held = Curl(DeniedHost, TimeSpan.FromSeconds(120)))
                {
                    WaitForAsk(DeniedHost);
                    var clock = Stopwatch.StartNew();
                    Deny = Cli.Run("deny", DeniedHost).RequireSuccess();
                    var result = held.WaitForExit();
                    DenyToRefusal = clock.Elapsed;
                    Denied = Request.Parse(result);
                }

                TimedOut = Request.Parse(unanswered.WaitForExit());

                using (var held = Curl(InterruptedHost, TimeSpan.FromSeconds(120)))
                {
                    WaitForAsk(InterruptedHost);
                    var clock = Stopwatch.StartNew();
                    // As Ctrl-C on the terminal: SIGINT to pen, the terminal's foreground process.
                    new HostCommand("kill", ["-s", "INT", File.ReadAllText(watchPid).Trim()]).Run().RequireSuccess();
                    var result = held.WaitForExit();
                    InterruptToRefusal = clock.Elapsed;
                    Interrupted = Request.Parse(result);
                }
            }
            finally
            {
                if (!watch.IsCompleted && File.Exists(watchPid))
                    new HostCommand("kill", ["-s", "INT", File.ReadAllText(watchPid).Trim()]).Run();
                Watch = watch.GetAwaiter().GetResult();
            }
            ReadOutcomes();

            RestartProxy();

            _session.RunAsAgent("touch", "/tmp/pen-it-done");
            _session.WaitForExit();
        }

        /// <summary>Restarts the session's proxy with no pen watch running, then requests the granted host until the
        /// agent, paused while the proxy restarts, gets an answer the proxy didn't refuse.</summary>
        private void RestartProxy()
        {
            var proxy = Docker.ListRunningNames().First(name => name.StartsWith(Key + "-", StringComparison.Ordinal)
                && name.EndsWith("-proxy", StringComparison.Ordinal));
            var startedAt = Docker.Run("inspect", "-f", "{{.State.StartedAt}}", proxy).RequireSuccess().CapturedStdout;
            var askedBefore = CountAsks(GrantedHost);
            Docker.Run("restart", proxy).RequireSuccess();
            ProxyRestarted = Docker.Run("inspect", "-f", "{{.State.StartedAt}}", proxy).CapturedStdout != startedAt;

            Request? last = null;
            Polling.WaitUntil(() =>
            {
                using var curl = Curl(GrantedHost, TimeSpan.FromSeconds(20));
                last = Request.Parse(curl.WaitForExit());
                // The exec fails while the agent's container is paused; the proxy answers 503 where nothing gets out.
                return last.ConnectCode is "200" or "503";
            }, WaitTimeout);
            AfterRestart = last!;
            AskedAfterRestart = CountAsks(GrantedHost) > askedBefore;
            using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(_sessionDir, "proxy", "proxy.json")));
            NamedAllowAfterRestart = [.. config.RootElement.GetProperty("Policy").GetProperty("NamedAllow")
                .EnumerateArray().Select(entry => entry.GetString() ?? "")];
        }

        /// <summary>Starts a curl for https://<paramref name="host"/> through the proxy in the agent's container,
        /// printing the HTTP code, the CONNECT code and the seconds it took.</summary>
        private RunningCommand Curl(string host, TimeSpan limit)
        {
            var user = string.Create(CultureInfo.InvariantCulture,
                $"{IntegrationEnvironment.AgentUid}:{IntegrationEnvironment.AgentGid}");
            var seconds = ((int)limit.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            return new HostCommand(IntegrationEnvironment.DockerPath, [
                "exec", "-u", user, _session.Container, "curl", "-s", "-I", "-o", "/dev/null", "--max-time", seconds,
                "-w", "%{http_code} %{http_connect} %{time_total}", $"https://{host}"])
            {
                Timeout = limit + TimeSpan.FromSeconds(30),
            }.Start();
        }

        private void WaitForWatch(string text, Task<PtyResult> watch)
        {
            if (!Polling.WaitUntil(() => WatchOutput.Contains(text, StringComparison.Ordinal) || watch.IsCompleted,
                    WaitTimeout)
                || !WatchOutput.Contains(text, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"pen watch never said \"{text}\":\n{WatchOutput}");
            }
        }

        private void WaitForAsk(string host)
        {
            if (!Polling.WaitUntil(() => CountAsks(host) > 0, WaitTimeout))
            {
                throw new InvalidOperationException(
                    $"the proxy never asked about {host}; pen watch:\n{WatchOutput}");
            }
        }

        private int CountAsks(string host) =>
            ReadEvents().Count(body => body.GetProperty("kind").GetString() == "egress-asked"
                && body.GetProperty("host").GetString() == host);

        /// <summary>Reads the asks and how each ended from the proxy's event log.</summary>
        private void ReadOutcomes()
        {
            Polling.WaitUntil(() => ReadEvents().Count(IsAskEnded) >= ReadEvents().Count(IsAsked), WaitTimeout);
            foreach (var body in ReadEvents())
            {
                if (IsAsked(body))
                    _askHosts[body.GetProperty("id").GetInt64()] = body.GetProperty("host").GetString() ?? "";
                else if (IsAskEnded(body) && _askHosts.TryGetValue(body.GetProperty("id").GetInt64(), out var host))
                    _outcomes[host] = body.GetProperty("outcome").GetString() ?? "";
            }
        }

        private static bool IsAsked(JsonElement body) => body.GetProperty("kind").GetString() == "egress-asked";

        private static bool IsAskEnded(JsonElement body) =>
            body.GetProperty("kind").GetString() == "egress-ask-ended";

        /// <summary>Reads the event log, as far as it's whole: the proxy may be writing its last line.</summary>
        private IReadOnlyList<JsonElement> ReadEvents()
        {
            try
            {
                return ProxyEventLog.ReadEvents(_sessionDir);
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }
}

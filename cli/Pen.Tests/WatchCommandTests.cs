using System.Collections.Concurrent;
using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>
/// pen watch against a fake docker whose proxies serve the control channel
/// (<see cref="FakeDocker.ServingProxyControl"/>): each test scripts a session's events by appending to
/// &lt;project&gt;.events&lt;n&gt; and types answers on a stdin it controls.
/// </summary>
[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH, and the console is captured
public class WatchCommandTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private const string Asking = ": requests no rule allows wait for an answer";

    /// <summary>pen watch, asking and notifying, of the start directory's sessions.</summary>
    private static readonly WatchInvocation Here = new(All: false, NoAsk: false, NoNotify: false, Verbose: false);

    /// <summary>pen watch --all, asking and notifying.</summary>
    private static readonly WatchInvocation Everywhere = new(All: true, NoAsk: false, NoNotify: false, Verbose: false);

    /// <summary>A running session of <paramref name="project"/> whose proxy has started, unless it hasn't.</summary>
    private static (SessionDir Session, FileLock Lock) Running(TempDir t, HostEnv host, Project project,
        string id = "11111111", bool proxyStarted = true, string? projectDir = null)
    {
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var s = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", id));
        File.WriteAllText(s.ComposeFile, "");
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={projectDir ?? project.Dir}\nPEN_UID=501\nPEN_GID=20\n");
        ProxyTestFiles.WriteConfig(s, EgressPolicyResolver.FromSources([["github.com"]], EgressDomains.Merge([]), []));
        if (proxyStarted)
            File.WriteAllText(s.ProxyStartedMarker, "");
        return (s, FileLock.TryTake(s.LockFile, exclusive: true)!);
    }

    private static HostEnv Host(TempDir t)
    {
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        return host;
    }

    private static string Line(ProxyEvent body) =>
        JsonSerializer.Serialize<ControlReply>(new ControlReply.Event(body), ControlJson.Default.ControlReply);

    private static EgressAsked Asked(long id, string host, DateTimeOffset? now = null)
    {
        var time = now ?? DateTimeOffset.UtcNow;
        return new(id, time, "172.18.0.3", "CONNECT", host, 443, time.AddSeconds(45));
    }

    private static EgressAskEnded Ended(long id, AskOutcome outcome) => new(id, DateTimeOffset.UtcNow, outcome);

    /// <summary>Has the proxy of <paramref name="s"/> send <paramref name="events"/> on its
    /// <paramref name="bridge"/>-th bridge.</summary>
    private static void Emit(TempDir t, SessionDir s, int bridge, params ProxyEvent[] events) =>
        File.AppendAllText(Path.Combine(t.Path, $"{s.ComposeProject}.events{bridge}"),
            string.Concat(events.Select(body => Line(body) + "\n")));

    private static void Emit(TempDir t, SessionDir s, params ProxyEvent[] events) => Emit(t, s, 1, events);

    /// <summary>Has the proxy of <paramref name="s"/> send <paramref name="events"/> right after its subscribed
    /// reply, before it reads the ask, on its first bridge.</summary>
    private static void EmitBeforeAsking(TempDir t, SessionDir s, params ProxyEvent[] events) =>
        File.WriteAllText(Path.Combine(t.Path, $"{s.ComposeProject}.before1"),
            string.Concat(events.Select(body => Line(body) + "\n")));

    /// <summary>Has the proxy of <paramref name="s"/> list <paramref name="events"/> right after its asking reply,
    /// on its first bridge.</summary>
    private static void ListWhenAsked(TempDir t, SessionDir s, params ProxyEvent[] events) =>
        File.WriteAllText(Path.Combine(t.Path, $"{s.ComposeProject}.asking1"),
            string.Concat(events.Select(body => Line(body) + "\n")));

    private static string[] Received(TempDir t, SessionDir s)
    {
        var path = Path.Combine(t.Path, $"{s.ComposeProject}.received");
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }

    private static string[] Answers(TempDir t, SessionDir s) =>
        [.. Received(t, s).Where(line => line.Contains("\"type\":\"answer\"", StringComparison.Ordinal))];

    /// <summary>The headline of the prompt for <paramref name="host"/>'s ask.</summary>
    /// <summary>Gets the headline of the prompt for <paramref name="host"/>'s ask and the line under it that says
    /// which session asks and how long it's held, joined by a newline.</summary>
    private static string PromptLine(string stderr, string host)
    {
        var lines = stderr.Split('\n');
        var at = Enumerable.Range(0, lines.Length - 1).Single(i =>
            lines[i].EndsWith($"CONNECT {host}:443", StringComparison.Ordinal)
            && lines[i + 1].StartsWith(" from the session", StringComparison.Ordinal));
        return lines[at] + "\n" + lines[at + 1];
    }

    private static int Count(string text, string part) =>
        (text.Length - text.Replace(part, "", StringComparison.Ordinal).Length) / part.Length;

    private static int Bridges(TempDir t, SessionDir s)
    {
        var path = Path.Combine(t.Path, $"{s.ComposeProject}.bridges");
        return File.Exists(path) ? int.Parse(File.ReadAllText(path).Trim()) : 0;
    }

    [Theory]
    [InlineData(new string[] { "watch" }, false, false, false, false)]
    [InlineData(new string[] { "watch", "--all" }, true, false, false, false)]
    [InlineData(new string[] { "watch", "--no-ask" }, false, true, false, false)]
    [InlineData(new string[] { "watch", "--no-ask", "--all" }, true, true, false, false)]
    [InlineData(new string[] { "watch", "--no-notify" }, false, false, true, false)]
    [InlineData(new string[] { "watch", "--verbose" }, false, false, false, true)]
    [InlineData(new string[] { "watch", "--all", "--no-notify", "--no-ask", "--verbose" }, true, true, true, true)]
    public void ItsCommandLine_TakesAllNoAskNoNotifyAndVerbose(
        string[] args, bool all, bool noAsk, bool noNotify, bool verbose) =>
        Assert.Equal(new WatchInvocation(all, noAsk, noNotify, verbose),
            CommandParser.Parse(args, () => null, RecipeCatalog.Embedded));

    [Fact]
    public void ItsCommandLine_RefusesAnythingElse() =>
        Assert.Equal(2, Assert.Throws<PenException>(() =>
            CommandParser.Parse(["watch", "s1"], () => null, RecipeCatalog.Embedded)).ExitCode);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void OnlyShowing_SendsNoAsk_AndWritesEachDecisionOnALine_EscapingTheAgentsText(bool terminal, bool noAsk)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var hostile = "evil\u001b[2J.example\npen: error: fake";
        using var watching = new Watching(
            host, project.Dir, new(All: false, NoAsk: noAsk, NoNotify: false, Verbose: true), terminal);
        watching.WaitForErr($"watching the session {s.Id} in ");

        var now = DateTimeOffset.UtcNow;
        Emit(t, s,
            new EgressDecided(now, "172.18.0.3", "GET\u001b", hostile, 80, EgressOutcome.Refused,
                EgressReason.NotAllowed),
            Asked(1, "held.example"),
            Ended(1, AskOutcome.Timeout),
            new EgressDecided(now, "172.18.0.3", "CONNECT", "held.example", 443, EgressOutcome.Refused,
                EgressReason.NotAllowed, HeldMilliseconds: 45_000),
            new EgressDecided(now, "172.18.0.3", "CONNECT", "github.com", 443, EgressOutcome.Allowed,
                EgressReason.NamedAllow));
        watching.WaitForOut("github.com:443");
        Assert.Equal(0, watching.Stop());

        var lines = watching.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, lines.Length);
        Assert.DoesNotContain('\u001b', watching.Stdout);
        Assert.EndsWith(
            $"  {s.Id}  repo  {Out.Field("GET\u001b")} {Out.Field(hostile)}:80  refused (not-allowed)", lines[0]);
        Assert.Contains($"  {s.Id}  repo  CONNECT held.example:443  held until ", lines[1]);
        Assert.EndsWith("  CONNECT held.example:443  ask ended (timeout)", lines[2]);
        Assert.EndsWith("  CONNECT held.example:443  refused (not-allowed), held 45.0 s", lines[3]);
        Assert.EndsWith("  CONNECT github.com:443  allowed (named-allow)", lines[4]);
        Assert.Contains(Received(t, s), line => line.Contains("\"type\":\"subscribe\"", StringComparison.Ordinal));
        Assert.DoesNotContain(Received(t, s), line => line.Contains("\"type\":\"ask\"", StringComparison.Ordinal));
        Assert.Equal(!terminal, watching.Stderr.Contains("stdin isn't a terminal", StringComparison.Ordinal));
        Assert.DoesNotContain(Asking, watching.Stderr);
        Assert.DoesNotContain("--verbose", watching.Stderr);
    }

    [Fact]
    public void WithoutVerbose_ARequestARuleLetThrough_GetsNoLine_ButEveryOtherDecisionDoes()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(
            host, project.Dir, new(All: false, NoAsk: true, NoNotify: false, Verbose: false), terminal: true);
        watching.WaitForErr($"watching the session {s.Id} in ");

        var now = DateTimeOffset.UtcNow;
        EgressDecided Decided(string host, EgressOutcome outcome, EgressReason reason, long held = 0) =>
            new(now, "172.18.0.3", "CONNECT", host, 443, outcome, reason, held);
        Emit(t, s,
            Decided("named.example", EgressOutcome.Allowed, EgressReason.NamedAllow),
            Decided("open.example", EgressOutcome.Allowed, EgressReason.OpenEgress),
            Decided("refused.example", EgressOutcome.Refused, EgressReason.NotAllowed),
            Decided("denied.example", EgressOutcome.Refused, EgressReason.Denied),
            Decided("down.example", EgressOutcome.Unreachable, EgressReason.ConnectFailed),
            Decided("once.example", EgressOutcome.Allowed, EgressReason.AllowedOnce, held: 2_000),
            Decided("granted.example", EgressOutcome.Allowed, EgressReason.NamedAllow, held: 3_000),
            Decided("last.example", EgressOutcome.Refused, EgressReason.IpLiteral));
        watching.WaitForOut("last.example:443");
        Assert.Equal(0, watching.Stop());

        var lines = watching.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(6, lines.Length);
        Assert.DoesNotContain("named.example", watching.Stdout);
        Assert.DoesNotContain("open.example", watching.Stdout);
        Assert.EndsWith("  CONNECT refused.example:443  refused (not-allowed)", lines[0]);
        Assert.EndsWith("  CONNECT denied.example:443  refused (denied)", lines[1]);
        Assert.EndsWith("  CONNECT down.example:443  unreachable (connect-failed)", lines[2]);
        Assert.EndsWith("  CONNECT once.example:443  allowed (allowed-once), held 2.0 s", lines[3]);
        Assert.EndsWith("  CONNECT granted.example:443  allowed (named-allow), held 3.0 s", lines[4]);
        Assert.EndsWith("  CONNECT last.example:443  refused (ip-literal)", lines[5]);
        Assert.Contains(
            "pen: requests a rule lets through aren't shown: pen watch --verbose shows them", watching.Stderr);
    }

    [Theory]
    [InlineData("o", "once", "letting CONNECT api.example.com:443 through once")]
    [InlineData(" O ", "once", "letting CONNECT api.example.com:443 through once")]
    [InlineData("", "refuse", "refusing CONNECT api.example.com:443")]
    public void OAndAnEmptyLine_AnswerTheAskOnScreen_OnItsSessionsStream(string typed, string verdict, string said)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(7, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        var prompt = watching.Stderr;
        Assert.Contains($"the session {s.Id} in ", prompt);
        // The host once, in the headline, and each choice on a line indented one space.
        Assert.Equal(1, Count(prompt, "api.example.com"));
        Assert.Contains("\n [o] let this request through once\n", prompt);
        Assert.Contains("\n [s] allow this host in this session\n", prompt);
        Assert.Contains("\n [p] allow it in this project's .pen/config.toml\n", prompt);
        Assert.Contains($"\n [g] allow it in {host.Display(host.UserConfigPath)}, for every project\n", prompt);
        Assert.Contains("\n [d] deny this host in this session\n", prompt);
        Assert.Contains("\n [⏎] refuse this request\n", prompt);

        watching.Type(typed);
        watching.WaitUntil(() => Answers(t, s).Length > 0, "the answer");
        watching.WaitForErr(said);
        // The ask is labelled as one; what an answer did is a plain note.
        Assert.StartsWith("pen: ask: ", PromptLine(watching.Stderr, "api.example.com"));
        Assert.Contains($"\npen: {said}\n", watching.Stderr);
        Assert.Equal($"{{\"type\":\"answer\",\"id\":7,\"verdict\":\"{verdict}\"}}", Assert.Single(Answers(t, s)));
        // The answer took it off the screen: nothing is waiting now.
        watching.Type("o");
        watching.WaitForErr("nothing is waiting for an answer");
        Assert.Single(Answers(t, s));
    }

    [Fact]
    public void AnAnswerForAnAskThatHasEnded_SaysItWasDecidedFirst()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        File.WriteAllText(Path.Combine(t.Path, $"{s.ComposeProject}.ended-7"), "");
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(7, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        watching.Type("o");
        watching.WaitForErr("CONNECT api.example.com:443 in the session 11111111 was decided before the answer came");
    }

    [Theory]
    [InlineData("s")]
    [InlineData("d")]
    public void SAndD_GrantTheHostInTheAskingSessionAlone(string typed)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        var (other, otherLock) = Running(t, host, project, id: "22222222");
        using var __ = otherLock;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr($"watching the session {s.Id} in {host.Display(project.Dir)}{Asking}");
        watching.WaitForErr($"watching the session {other.Id} in {host.Display(project.Dir)}{Asking}");

        Emit(t, s, Asked(3, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        watching.Type(typed);
        var allow = typed == "s";
        watching.WaitForErr($"{(allow ? "allowed" : "denied")} api.example.com in the session {s.Id} until it ends");

        var grants = s.ReadEgressGrants();
        Assert.Equal(allow ? ["api.example.com"] : [], grants.Allow);
        Assert.Equal(allow ? [] : ["api.example.com"], grants.Deny);
        Assert.Equal(allow, s.ReadEgress().NamedAllow.Contains("api.example.com"));
        Assert.Equal(!allow, s.ReadEgress().Deny.Contains("api.example.com"));
        Assert.Contains(Received(t, s), line => line.Contains("\"set-policy\"", StringComparison.Ordinal)
            && line.Contains("api.example.com", StringComparison.Ordinal));
        // The proxy rules the held request again once the policy is in force: no answer is sent.
        Assert.Empty(Answers(t, s));
        Assert.False(File.Exists(other.EgressGrantsFile));
        Assert.DoesNotContain(Received(t, other), line => line.Contains("\"set-policy\"", StringComparison.Ordinal));
    }

    [Fact]
    public void P_WritesTheAskingSessionsCheckout_NotTheStartDirectorys()
    {
        using var t = new TempDir();
        var host = Host(t);
        var start = Project.Resolve(t.Sub("start"), host);
        var asking = Project.Resolve(t.Sub("asking"), host);
        var (s, l) = Running(t, host, asking);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, start.Dir, Everywhere, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com"));
        // The choice names the project's config by the project on the line above it, the asking session's.
        watching.WaitForErr(
            $"\n from the session {s.Id} in {host.Display(asking.Dir)}, 45 s left\n [o] let this request through once" +
            "\n [s] allow this host in this session\n [p] allow it in this project's .pen/config.toml\n");
        watching.Type("p");
        watching.WaitForErr($"applied to 1 running session in {host.Display(asking.Dir)}");

        Assert.Contains($"pen: added to {host.Display(asking.ProjectConfigPath)}: api.example.com", watching.Stderr);
        Assert.Contains("\"api.example.com\"", File.ReadAllText(asking.ProjectConfigPath));
        Assert.False(Directory.Exists(start.PenDir));
        // Approved for that checkout, so its session's policy takes it.
        Assert.Contains("api.example.com", s.ReadEgress().NamedAllow);
        Assert.Empty(Answers(t, s));
    }

    [Fact]
    public void P_RefusesWhenTheSessionsDirNoLongerResolvesToItsProject_AndTheAskStaysOnScreen()
    {
        using var t = new TempDir();
        var host = Host(t);
        var recorded = Project.Resolve(t.Sub("recorded"), host);
        var elsewhere = Project.Resolve(t.Sub("elsewhere"), host);
        // The session belongs to recorded's project, but its PROJECT_DIR now resolves to another one.
        var (s, l) = Running(t, host, recorded, projectDir: elsewhere.Dir);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, null, Everywhere, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        watching.Type("p");
        watching.WaitForErr($"not saving api.example.com: {host.Display(elsewhere.Dir)} is no longer the checkout " +
            $"the session {s.Id} started in");
        Assert.False(Directory.Exists(elsewhere.PenDir));
        Assert.False(Directory.Exists(recorded.PenDir));

        // Still on screen, so another answer is for it.
        watching.Type("o");
        watching.WaitUntil(() => Answers(t, s).Length > 0, "the answer");
        Assert.Contains("\"id\":1,\"verdict\":\"once\"", Assert.Single(Answers(t, s)));
    }

    [Fact]
    public void P_RefusesWhenTheSessionsDirIsGone()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("gone"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        Directory.Delete(project.Dir);
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, null, Everywhere, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        watching.Type("p");
        watching.WaitForErr("is no longer the checkout the session 11111111 started in: ");
        Assert.False(Directory.Exists(project.Dir));
    }

    [Fact]
    public void G_WritesTheUsersConfig_AndAppliesItEverywhere()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        var other = Project.Resolve(t.Sub("other"), host);
        var (o, otherLock) = Running(t, host, other, id: "22222222");
        using var __ = otherLock;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        watching.Type("g");
        watching.WaitForErr("applied to 2 running sessions");

        Assert.Contains($"pen: added to {host.Display(host.UserConfigPath)}: api.example.com", watching.Stderr);
        Assert.Contains("\"api.example.com\"", File.ReadAllText(host.UserConfigPath));
        Assert.Contains("api.example.com", s.ReadEgress().NamedAllow);
        Assert.Contains("api.example.com", o.ReadEgress().NamedAllow);
        Assert.False(Directory.Exists(project.PenDir));
    }

    [Fact]
    public void ALineNotReadWellAfterTheAskWasShown_IsDropped_NeverApplied()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        // The clock stands still, so a line typed now is read at the instant the ask is shown, not after it.
        var clock = new ManualClock();
        using var watching = new Watching(host, project.Dir, Here, terminal: true, clock);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com", clock.GetUtcNow()));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        const string Dropped = "dropped a line typed before or as CONNECT api.example.com:443 was shown: answer again";
        watching.Type("o");
        watching.WaitForErr(Dropped);

        // Within the guard after it was shown: still dropped.
        clock.Advance(TimeSpan.FromMilliseconds(200));
        watching.Type("o");
        watching.WaitUntil(() => Count(watching.Stderr, Dropped) == 2, "the second line dropped");
        Assert.Empty(Answers(t, s));

        // Past it: applied.
        clock.Advance(WatchCommand.AnswerGuard);
        watching.Type("o");
        watching.WaitUntil(() => Answers(t, s).Length > 0, "the answer");
        Assert.Contains("\"id\":1,\"verdict\":\"once\"", Assert.Single(Answers(t, s)));
        Assert.Equal(2, Count(watching.Stderr, Dropped));
    }

    private const string Notification = "\u001b]777;notify;";

    [Fact]
    public void AnAskShown_RingsAndNotifies_NamingOnlyTheProject_AtMostOnceEvery5Seconds()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var clock = new ManualClock();
        // Stderr is a terminal; NO_COLOR keeps the messages plain, and doesn't turn notifications off.
        Out.UseTerminals(stdoutIsTerminal: false, stderrIsTerminal: true, noColor: "1", term: null);
        Out.UseNotification(NotificationKind.Osc777, inTmux: false);
        try
        {
            using var watching = new Watching(host, project.Dir, Here, terminal: true, clock);
            watching.WaitForErr(Asking);
            Assert.DoesNotContain(Notification, watching.Stderr);

            Emit(t, s, Asked(1, "first.example", clock.GetUtcNow()));
            watching.WaitForErr("CONNECT first.example:443\n from the session");
            Assert.Equal(1, Count(watching.Stderr, Notification));
            Assert.Contains(
                "\u001b]777;notify;pen watch;a request in repo is waiting for an answer\u0007\u0007", watching.Stderr);

            // Shown within 5 s of the last: none.
            clock.Advance(WatchCommand.AnswerGuard + TimeSpan.FromMilliseconds(1));
            watching.Type("");
            watching.WaitForErr("refusing CONNECT first.example:443");
            Emit(t, s, Asked(2, "second.example", clock.GetUtcNow()));
            watching.WaitForErr("CONNECT second.example:443\n from the session");
            Assert.Equal(1, Count(watching.Stderr, Notification));

            // Shown 5 s or more after it: one more.
            clock.Advance(WatchCommand.AnswerGuard + TimeSpan.FromMilliseconds(1));
            watching.Type("");
            watching.WaitForErr("refusing CONNECT second.example:443");
            clock.Advance(WatchCommand.NotifyInterval);
            Emit(t, s, Asked(3, "third.example", clock.GetUtcNow()));
            watching.WaitForErr("CONNECT third.example:443\n from the session");
            Assert.Equal(2, Count(watching.Stderr, Notification));
            Assert.Equal(0, watching.Stop());
        }
        finally
        {
            Out.UseTerminals(stdoutIsTerminal: false, stderrIsTerminal: false, noColor: null, term: null);
            Out.UseNotification(NotificationKind.Osc777, inTmux: false);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheNotification_NamesTheProjectSanitizedAndCut_OrASessionWithoutOne(bool recorded)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var name = "my;re\u0007po" + new string('x', 70);
        var (s, l) = Running(t, host, project, projectDir: Path.Combine(t.Path, "elsewhere", name));
        using var _ = l;
        if (!recorded)
            File.WriteAllText(s.EnvFile, "PEN_UID=501\nPEN_GID=20\n");
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        Out.UseTerminals(stdoutIsTerminal: false, stderrIsTerminal: true, noColor: "1", term: null);
        Out.UseNotification(NotificationKind.Osc777, inTmux: false);
        try
        {
            using var watching = new Watching(host, null, Everywhere, terminal: true);
            watching.WaitForErr(Asking);

            Emit(t, s, Asked(1, "held.example"));
            watching.WaitForErr("CONNECT held.example:443\n from the session");
            // 7 characters, then x's up to one short of the most, and "…".
            var where = recorded
                ? "my,repo" + new string('x', OutputStyle.MaxNotificationNameLength - 8) + "…"
                : "a session";
            Assert.Contains($"\u001b]777;notify;pen watch;a request in {where} is waiting for an answer\u0007\u0007",
                watching.Stderr);
            Assert.Equal(1, Count(watching.Stderr, Notification));
            Assert.Equal(0, watching.Stop());
        }
        finally
        {
            Out.UseTerminals(stdoutIsTerminal: false, stderrIsTerminal: false, noColor: null, term: null);
        }
    }

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, false)]
    public void WithNoNotifyOrNoAsk_OrStderrOrStdinNotATerminal_NothingRingsOrNotifies(
        bool noNotify, bool noAsk, bool stderrIsTerminal, bool stdinIsTerminal)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        Out.UseTerminals(stdoutIsTerminal: false, stderrIsTerminal: stderrIsTerminal, noColor: "1", term: null);
        try
        {
            using var watching = new Watching(
                host, project.Dir, new(All: false, NoAsk: noAsk, NoNotify: noNotify, Verbose: true),
                stdinIsTerminal);
            watching.WaitForErr($"watching the session {s.Id} in ");

            Emit(t, s, Asked(1, "held.example"),
                new EgressDecided(DateTimeOffset.UtcNow, "172.18.0.3", "CONNECT", "github.com", 443,
                    EgressOutcome.Allowed, EgressReason.NamedAllow));
            if (noAsk || !stdinIsTerminal)
                watching.WaitForOut("github.com:443");
            else
                watching.WaitForErr("CONNECT held.example:443\n from the session");
            Assert.Equal(0, watching.Stop());
            Assert.DoesNotContain('\u0007', watching.Stderr);
            Assert.DoesNotContain('\u001b', watching.Stderr);
        }
        finally
        {
            Out.UseTerminals(stdoutIsTerminal: false, stderrIsTerminal: false, noColor: null, term: null);
        }
    }

    [Fact]
    public void ALineTypedWhileNothingWaits_IsNotKeptForTheNextAsk()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        watching.Type("o");
        watching.WaitForErr("nothing is waiting for an answer");
        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        Thread.Sleep(300);
        Assert.Empty(Answers(t, s));
    }

    [Fact]
    public void AnAskEndingUnderThePrompt_SaysHow_AndStaysOnScreenForTheNextLine()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        // Unanswered: o does nothing, and takes it off the screen.
        Emit(t, s, Asked(1, "first.example"));
        watching.WaitForErr("CONNECT first.example:443\n from the session");
        Emit(t, s, Ended(1, AskOutcome.Timeout));
        watching.WaitForErr(
            "pen: ask: CONNECT first.example:443\n nobody answered in time, so it was refused");
        watching.WaitForErr("hint: [s/p/g/d] still saves a rule for the next try; ⏎ moves on");
        watching.Type("o");
        watching.WaitForErr("nothing to let through: CONNECT first.example:443 is no longer held");
        watching.Type("o");
        watching.WaitForErr("nothing is waiting for an answer");

        // Decided by a policy: it stays too, and s says the policy allows it already.
        Emit(t, s, Asked(2, "second.example"));
        watching.WaitForErr("CONNECT second.example:443\n from the session");
        Emit(t, s, Ended(2, AskOutcome.Allowed));
        watching.WaitForErr(
            "CONNECT second.example:443\n a policy now allows it, so it went on");
        watching.WaitForErr("hint: [p/g/d] still saves a rule");
        watching.Type("s");
        watching.WaitForErr("a policy allows second.example in the session 11111111 already");
        Assert.False(File.Exists(s.EgressGrantsFile));

        // Unanswered, then a rule saved for it.
        Emit(t, s, Asked(3, "third.example"));
        watching.WaitForErr("CONNECT third.example:443\n from the session");
        Emit(t, s, Ended(3, AskOutcome.Timeout));
        watching.WaitForErr("CONNECT third.example:443\n nobody answered");
        watching.Type("s");
        watching.WaitForErr("CONNECT third.example:443 is no longer held: the rule applies from the agent's next try");
        Assert.Equal(["third.example"], s.ReadEgressGrants().Allow);

        // Unanswered, then an empty line moves on to the one waiting behind it.
        Emit(t, s, Asked(4, "fourth.example"));
        watching.WaitForErr("CONNECT fourth.example:443\n from the session");
        Emit(t, s, Ended(4, AskOutcome.Timeout), Asked(5, "fifth.example"));
        watching.WaitForErr("1 more waiting behind CONNECT fourth.example:443");
        Assert.DoesNotContain("CONNECT fifth.example:443\n from the session", watching.Stderr);
        watching.Type("");
        watching.WaitForErr("CONNECT fifth.example:443\n from the session");
        watching.Type("");
        watching.WaitUntil(() => Answers(t, s).Length > 0, "the answer");
        Assert.Contains("\"id\":5,\"verdict\":\"refuse\"", Assert.Single(Answers(t, s)));
    }

    [Fact]
    public void AnAskTimingOutUnderThePrompt_StaysOnScreen_AndALineThenIsForIt_NotTheOneWaiting()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var clock = new ManualClock();
        using var watching = new Watching(host, project.Dir, Here, terminal: true, clock);
        watching.WaitForErr(Asking);

        // The proxy's clock is ten minutes behind the host's: the asks' time left counts from when they came.
        var proxyNow = clock.GetUtcNow().AddMinutes(-10);
        Emit(t, s, Asked(1, "first.example", proxyNow));
        watching.WaitForErr("CONNECT first.example:443\n from the session");
        Assert.EndsWith(", 45 s left", PromptLine(watching.Stderr, "first.example"));
        clock.Advance(TimeSpan.FromSeconds(20));
        Emit(t, s, Asked(2, "second.example", proxyNow.AddSeconds(20)));
        watching.WaitForErr("1 more waiting behind CONNECT first.example:443");

        // Its end is lost, so it times out here, past its hold; the second has 14 s left.
        clock.Advance(TimeSpan.FromSeconds(31));
        watching.WaitForErr(
            "pen: ask: CONNECT first.example:443\n nobody answered in time, so it was refused");
        Thread.Sleep(300);
        Assert.DoesNotContain("CONNECT second.example:443\n from the session", watching.Stderr);

        watching.Type("s");
        watching.WaitForErr("CONNECT first.example:443 is no longer held: the rule applies from the agent's next try");
        Assert.Equal(["first.example"], s.ReadEgressGrants().Allow);
        watching.WaitForErr("CONNECT second.example:443\n from the session");
        Assert.EndsWith(", 14 s left", PromptLine(watching.Stderr, "second.example"));
        Assert.Empty(Answers(t, s));
    }

    [Fact]
    public void ANewAsk_NeverReplacesAnEndedOneOnScreen()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "first.example"));
        watching.WaitForErr("CONNECT first.example:443\n from the session");
        Emit(t, s, Ended(1, AskOutcome.Once));
        watching.WaitForErr("CONNECT first.example:443\n answered elsewhere: let through once");
        Emit(t, s, Asked(2, "second.example"), Asked(3, "third.example"));
        watching.WaitForErr("2 more waiting behind CONNECT first.example:443");
        Thread.Sleep(300);
        Assert.DoesNotContain("CONNECT second.example:443\n from the session", watching.Stderr);

        // The line is for the ask on screen: d denies first.example, not second.example.
        watching.Type("d");
        watching.WaitForErr($"denied first.example in the session {s.Id} until it ends");
        Assert.Equal(["first.example"], s.ReadEgressGrants().Deny);
        watching.WaitForErr("CONNECT second.example:443\n from the session");
        Assert.EndsWith(" s left, 1 more waiting", PromptLine(watching.Stderr, "second.example"));
        Assert.Empty(Answers(t, s));
    }

    [Theory]
    [InlineData("s")]
    [InlineData("p")]
    [InlineData("g")]
    public void AnAskAPolicyDenied_OffersNoAllow_AndAnAllowForItSavesNothing(string typed)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        Emit(t, s, Ended(1, AskOutcome.Denied));
        watching.WaitForErr(
            "CONNECT api.example.com:443\n a policy now denies it, so it was refused");
        watching.WaitForErr(" hint: ⏎ moves on");
        Assert.DoesNotContain("still saves a rule", watching.Stderr);
        watching.Type(typed);
        watching.WaitForErr("not saving api.example.com: a policy denies it in the session 11111111, and a deny " +
            "wins over every allow");

        Assert.DoesNotContain("allowed api.example.com", watching.Stderr);
        Assert.DoesNotContain("the rule applies", watching.Stderr);
        Assert.False(File.Exists(s.EgressGrantsFile));
        Assert.False(File.Exists(project.ProjectConfigPath));
        Assert.False(File.Exists(host.UserConfigPath));
    }

    [Theory]
    [InlineData("s", false)]
    [InlineData("p", false)]
    [InlineData("g", false)]
    [InlineData("p", true)]
    [InlineData("g", true)]
    public void AnAllowAConfigDenyCovers_WarnsThatTheDenyWins_AndNeverClaimsItTakesEffect(string typed, bool ended)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        File.WriteAllText(host.UserConfigPath, "deny = [\".example.com\"]\n");
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        if (ended)
        {
            Emit(t, s, Ended(1, AskOutcome.Timeout));
            watching.WaitForErr("nobody answered in time");
        }
        watching.Type(typed);
        watching.WaitForErr($"api.example.com is also denied by {host.Display(host.UserConfigPath)}; deny wins");
        if (typed == "s")
        {
            watching.WaitForErr($"added api.example.com to what the session {s.Id} allows until it ends, but a deny " +
                "still wins over it");
            Assert.Equal(["api.example.com"], s.ReadEgressGrants().Allow);
        }
        if (ended)
        {
            watching.WaitForErr(
                "CONNECT api.example.com:443 is no longer held, and the deny still refuses the agent's next try");
        }
        Assert.DoesNotContain("allowed api.example.com", watching.Stderr);
        Assert.DoesNotContain("the rule applies", watching.Stderr);
    }

    [Fact]
    public void P_WarnsOfADenyInTheAskingSessionsCheckout()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        Directory.CreateDirectory(project.PenDir);
        File.WriteAllText(project.ProjectConfigPath, "deny = [\"api.example.com\"]\n");
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, null, Everywhere, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        watching.Type("p");
        watching.WaitForErr(
            $"api.example.com is also denied by {host.Display(project.ProjectConfigPath)}; deny wins");
    }

    [Fact]
    public void S_WhoseProxyDoesntApplyIt_SaysItsSaved_AndTheAskLeavesTheScreen()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.RefusingPolicies("bad policy") + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");
        watching.Type("s");
        watching.WaitForErr("the session's proxy applies it once it restarts");
        Assert.Contains($"allowed api.example.com in the session {s.Id} until it ends", watching.Stderr);
        Assert.Contains($"couldn't apply it to the running session {s.ComposeProject}: ", watching.Stderr);
        Assert.DoesNotContain("couldn't allow", watching.Stderr);
        Assert.Equal(["api.example.com"], s.ReadEgressGrants().Allow);
        Assert.Contains("api.example.com", s.ReadEgress().NamedAllow);
        watching.Type("o");
        watching.WaitForErr("nothing is waiting for an answer");
    }

    [Fact]
    public void AnswersElsewhere_AreSaidAsSuch()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        Emit(t, s, Asked(1, "first.example"), Asked(2, "second.example"), Asked(3, "third.example"));
        watching.WaitForErr("CONNECT first.example:443\n from the session");
        Emit(t, s, Ended(1, AskOutcome.Once));
        watching.WaitForErr("CONNECT first.example:443\n answered elsewhere: let through once");
        watching.Type("");
        watching.WaitForErr("CONNECT second.example:443\n from the session");
        Assert.EndsWith(" s left, 1 more waiting", PromptLine(watching.Stderr, "second.example"));
        Emit(t, s, Ended(2, AskOutcome.Refused));
        watching.WaitForErr("CONNECT second.example:443\n answered elsewhere: refused");
        watching.Type("");
        watching.WaitForErr("CONNECT third.example:443\n from the session");
        Assert.EndsWith(" s left", PromptLine(watching.Stderr, "third.example"));
        Assert.Empty(Answers(t, s));
    }

    [Fact]
    public void TheAskingListIsAuthoritative_AnAskSeenBeforeItAndNotListedIsNeverShown()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        EmitBeforeAsking(t, s, Asked(5, "early.example"));
        ListWhenAsked(t, s, Asked(6, "listed.example"));
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);

        watching.WaitForErr("CONNECT listed.example:443\n from the session");
        Emit(t, s, Asked(7, "later.example"));
        watching.Type("o");
        watching.WaitForErr("CONNECT later.example:443\n from the session");
        watching.Type("o");
        watching.WaitUntil(() => Answers(t, s).Length == 2, "both answers");
        Assert.Contains("\"id\":6,", Answers(t, s)[0]);
        Assert.Contains("\"id\":7,", Answers(t, s)[1]);
        Assert.DoesNotContain("early.example", watching.Stderr);
    }

    [Fact]
    public void AListedAsk_ShowsTheProxysDeadline_NeverACountdownFromWhenPenWatchTookIt()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        // Opened 40 s before pen watch asked: 5 s are left, not 45.
        var listed = Asked(6, "listed.example", DateTimeOffset.UtcNow.AddSeconds(-40));
        ListWhenAsked(t, s, listed);
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);

        watching.WaitForErr("CONNECT listed.example:443\n from the session");
        Assert.EndsWith($", held until {WatchLines.FormatTime(listed.Deadline)}",
            PromptLine(watching.Stderr, "listed.example"));
        watching.Type("o");
        watching.WaitUntil(() => Answers(t, s).Length > 0, "the answer");

        // One that opens later counts down from when it came.
        Emit(t, s, Asked(7, "later.example"));
        watching.WaitForErr("CONNECT later.example:443\n from the session");
        Assert.EndsWith(", 45 s left", PromptLine(watching.Stderr, "later.example"));
    }

    [Theory]
    [InlineData(true, "nothing to let through: CONNECT api.example.com:443 is no longer held")]
    [InlineData(false, "nothing to refuse: CONNECT api.example.com:443 is no longer held")]
    public void AnAnswerOnAStreamThatHasEnded_SaysTheRequestIsNoLongerHeld_NeverThatItWasAnswered(
        bool once, string said)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var env = s.ReadEnv();
        using var watched = new WatchedSession(s, env, host);
        using (var control = ProxyControl.ForSession(s, env, TimeProvider.System))
            watched.Attach(control.Subscribe(), ask: false);
        var stream = watched.Stream!;
        // The stream ends in the same look as the answer, before pen watch has said so.
        File.AppendAllText(Path.Combine(t.Path, $"{s.ComposeProject}.events1"), "close\n");
        var deadline = DateTime.UtcNow + Patience;
        while (stream.Read(TimeSpan.FromMilliseconds(100)) is not ProxyStreamRead.Ended)
            Assert.True(DateTime.UtcNow < deadline, "the stream didn't end");
        var ask = new WatchedAsk(watched, stream, Asked(1, "api.example.com"), 1, 0, listed: false);

        var stderr = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            Assert.True(WatchCommand.AnswerProxy(ask, once ? AskVerdict.Once : AskVerdict.Refuse));
        }
        finally
        {
            Console.SetError(stderr);
        }

        Assert.Contains(said, captured.ToString());
        Assert.DoesNotContain("letting", captured.ToString());
        Assert.DoesNotContain("refusing", captured.ToString());
        Assert.Empty(watched.Answering);
        Assert.Empty(Answers(t, s));
    }

    [Fact]
    public void LinesWrittenUnderAnAsk_AreFollowedByOneNamingItAgain_WithTheLettersThatAnswerIt()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);
        var hostile = "api\u001b[2J.example";
        var reminder = $"pen: ask: waiting: CONNECT {Out.Field(hostile)}:443 [o/⏎]";

        Emit(t, s, Asked(7, hostile));
        watching.WaitForErr($"CONNECT {Out.Field(hostile)}:443\n from the session");
        // Nothing was written under it yet.
        Thread.Sleep(300);
        Assert.DoesNotContain(reminder, watching.Stderr);

        var now = DateTimeOffset.UtcNow;
        // Requests a rule let through get no line without --verbose, so they don't scroll the ask away.
        Emit(t, s, Enumerable.Range(1, 3).Select(ProxyEvent (n) => new EgressDecided(now, "172.18.0.3", "CONNECT",
            $"allowed{n}.example", 443, EgressOutcome.Allowed, EgressReason.NamedAllow)).ToArray());
        Thread.Sleep(300);
        Assert.DoesNotContain("allowed", watching.Stdout);
        Assert.DoesNotContain(reminder, watching.Stderr);

        Emit(t, s, Enumerable.Range(1, 3).Select(ProxyEvent (n) => new EgressDecided(now, "172.18.0.3", "CONNECT",
            $"site{n}.example", 443, EgressOutcome.Refused, EgressReason.Denied)).ToArray());
        watching.WaitForOut("site3.example:443");
        watching.WaitForErr(reminder);
        Thread.Sleep(300);
        var reminders = Count(watching.Stderr, reminder);
        Assert.InRange(reminders, 1, 3);

        // Nothing more written: no more reminders, and the ask on screen is still the one a line answers.
        Thread.Sleep(300);
        Assert.Equal(reminders, Count(watching.Stderr, reminder));
        watching.Type("o");
        watching.WaitUntil(() => Answers(t, s).Length > 0, "the answer");
        Assert.Contains("\"id\":7,\"verdict\":\"once\"", Assert.Single(Answers(t, s)));
        Assert.DoesNotContain('\u001b', watching.Stderr);
    }

    [Fact]
    public void ASessionStartingAndEndingWhileWatching_IsPickedUpAndDropped()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr("no session is running in this directory yet: pen watch shows each one that starts");

        // Running, but its proxy hasn't started: nothing to subscribe to yet.
        var (s, l) = Running(t, host, project, proxyStarted: false);
        Thread.Sleep(WatchCommand.ScanInterval * 2);
        Assert.Equal(0, Bridges(t, s));
        File.WriteAllText(s.ProxyStartedMarker, "");
        watching.WaitForErr($"watching the session {s.Id} in {host.Display(project.Dir)}{Asking}");
        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");

        l.Dispose();
        watching.WaitForErr($"the session {s.Id} in {host.Display(project.Dir)} has ended");
        // Its ask stays on screen, but nothing can be allowed in the session now.
        watching.WaitForErr("hint: [p/g] still saves a rule for the next try; ⏎ moves on");
        watching.Type("s");
        watching.WaitForErr($"the session {s.Id} has ended, so there's nothing to allow api.example.com in");
        Assert.False(File.Exists(s.EgressGrantsFile));
        watching.Type("o");
        watching.WaitForErr("nothing is waiting for an answer");
        Assert.Empty(Answers(t, s));
        Assert.Equal(1, Bridges(t, s));
    }

    [Fact]
    public void AStreamThatEndsWhileTheSessionRuns_EndsItsAsks_AndIsSubscribedAgain()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);
        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForErr("CONNECT api.example.com:443\n from the session");

        File.AppendAllText(Path.Combine(t.Path, $"{s.ComposeProject}.events1"), "close\n");
        watching.WaitForErr($"the connection to the proxy of the session {s.Id} ended (pen-proxy closed the stream), " +
            "and its asks with it");
        watching.WaitForErr("CONNECT api.example.com:443\n " +
            "the connection to the session's proxy ended, so it's no longer held");
        watching.WaitForErr($"watching the session {s.Id} in {host.Display(project.Dir)} again{Asking}");
        Assert.Equal(2, Bridges(t, s));

        // An ask on the new stream is answered there, once the ended one is off the screen.
        watching.Type("");
        Emit(t, s, 2, Asked(1, "again.example"));
        watching.WaitForErr("CONNECT again.example:443\n from the session");
        watching.Type("o");
        watching.WaitUntil(() => Answers(t, s).Length > 0, "the answer");
        Assert.Contains("\"id\":1,\"verdict\":\"once\"", Assert.Single(Answers(t, s)));
    }

    [Theory]
    [InlineData(ControlErrors.Malformed, "only showing: its proxy can't hold requests")]
    [InlineData(ControlErrors.NoEgress, "only showing: its proxy serves no egress")]
    public void AProxyThatCantHoldRequests_IsOnlyShown(string code, string said)
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        File.WriteAllText(Path.Combine(t.Path, $"{s.ComposeProject}.ask-reply"),
            $"{{\"type\":\"error\",\"code\":\"{code}\",\"message\":\"no\"}}\n");
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(said);

        Emit(t, s, Asked(1, "api.example.com"));
        watching.WaitForOut("CONNECT api.example.com:443  held until ");
        Assert.DoesNotContain("asks: ", watching.Stderr);
    }

    [Fact]
    public void AHostNoRuleCanName_IsShownEscaped_AndOffersOnlyOnceAndRefuse()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr(Asking);

        var hostile = "evil\u001b]0;x\u0007.example\n  s  allow everything";
        Emit(t, s, Asked(1, hostile));
        watching.WaitForErr($"CONNECT {Out.Field(hostile)}:443\n from the session");
        Assert.DoesNotContain('\u001b', watching.Stderr);
        Assert.DoesNotContain('\u0007', watching.Stderr);
        Assert.DoesNotContain("\n  s  ", watching.Stderr);
        watching.Type("s");
        watching.WaitForErr("answer o, or an empty line to refuse");
        Assert.False(File.Exists(s.EgressGrantsFile));
        watching.Type("");
        watching.WaitUntil(() => Answers(t, s).Length > 0, "the answer");
        Assert.Contains("\"verdict\":\"refuse\"", Assert.Single(Answers(t, s)));
    }

    [Fact]
    public void OutsideAProject_WithoutAll_Refuses_WithAHintToAddIt()
    {
        using var t = new TempDir();
        var host = Host(t);
        var command = new WatchCommand(host, new StartDir(null), new Answers(new StringReader(""), false),
            RecipeCatalog.Embedded, TimeProvider.System);
        var error = Assert.Throws<PenException>(() => command.Watch(Here, () => true));
        Assert.Contains("--all", error.Hint);
    }

    [Fact]
    public void WithAll_ItRunsFromAnywhere()
    {
        using var t = new TempDir();
        var host = Host(t);
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, null, Everywhere, terminal: true);
        watching.WaitForErr("no session is running yet: pen watch shows each one that starts");
        Assert.Equal(0, watching.Stop());
    }

    [Fact]
    public void EndOfStdin_EndsItWhileItAsks()
    {
        using var t = new TempDir();
        var host = Host(t);
        var project = Project.Resolve(t.Sub("repo"), host);
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        using var watching = new Watching(host, project.Dir, Here, terminal: true);
        watching.WaitForErr("no session is running");
        watching.EndInput();
        watching.WaitForErr("stdin has ended, so pen watch has too");
        Assert.Equal(0, watching.Stop());
    }

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow;
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override DateTimeOffset GetUtcNow() => Start + TimeSpan.FromTicks(GetTimestamp());

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>The system's clock, but for the time <see cref="Skip"/> moves its timestamps on by.</summary>
    private sealed class TypingClock : TimeProvider
    {
        private long _skipped;

        public override long TimestampFrequency => System.TimestampFrequency;

        public override long GetTimestamp() => System.GetTimestamp() + Interlocked.Read(ref _skipped);

        public void Skip(TimeSpan by) =>
            Interlocked.Add(ref _skipped, (long)(by.TotalSeconds * TimestampFrequency));
    }

    /// <summary>A stdin the test types lines into.</summary>
    private sealed class Typist : TextReader
    {
        private readonly BlockingCollection<string?> _lines = [];

        public void Type(string line) => _lines.Add(line);

        public void End() => _lines.Add(null);

        public override string? ReadLine() => _lines.Take();
    }

    /// <summary>pen watch running on a thread of its own, its stdout and stderr captured, until stopped.</summary>
    private sealed class Watching : IDisposable
    {
        private readonly StringWriter _out = new();
        private readonly StringWriter _err = new();
        private readonly TextWriter _syncOut;
        private readonly TextWriter _syncErr;
        private readonly TextWriter _savedOut = Console.Out;
        private readonly TextWriter _savedErr = Console.Error;
        private readonly Typist _typist = new();
        private readonly TimeProvider _clock;
        private readonly Thread _thread;
        private volatile bool _stop;
        private bool _stopped;
        private int _exit = -1;
        private Exception? _failure;

        public Watching(HostEnv host, string? startDir, WatchInvocation invocation, bool terminal,
            TimeProvider? clock = null)
        {
            _syncOut = TextWriter.Synchronized(_out);
            _syncErr = TextWriter.Synchronized(_err);
            Console.SetOut(_syncOut);
            Console.SetError(_syncErr);
            _clock = clock ?? new TypingClock();
            var command = new WatchCommand(host, new StartDir(startDir), new Answers(_typist, terminal),
                RecipeCatalog.Embedded, _clock);
            _thread = new Thread(() =>
            {
                try
                {
                    _exit = command.Watch(invocation, () => _stop);
                }
                catch (Exception e)
                {
                    _failure = e;
                }
            });
            _thread.Start();
        }

        public string Stdout
        {
            get
            {
                lock (_syncOut)
                    return _out.ToString();
            }
        }

        public string Stderr
        {
            get
            {
                lock (_syncErr)
                    return _err.ToString();
            }
        }

        /// <summary>Types <paramref name="line"/>; on the default clock, past <see cref="WatchCommand.AnswerGuard"/>
        /// since anything shown so far, as a person reading it would.</summary>
        public void Type(string line)
        {
            (_clock as TypingClock)?.Skip(WatchCommand.AnswerGuard + TimeSpan.FromMilliseconds(1));
            _typist.Type(line);
        }

        public void EndInput() => _typist.End();

        public void WaitUntil(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow + Patience;
            while (!condition())
            {
                if (_failure is not null)
                    throw new InvalidOperationException("pen watch failed", _failure);
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"timed out waiting for {what}\nstderr:\n{Stderr}\nstdout:\n{Stdout}");
                Thread.Sleep(20);
            }
        }

        public void WaitForErr(string text) =>
            WaitUntil(() => Stderr.Contains(text, StringComparison.Ordinal), $"\"{text}\" on stderr");

        public void WaitForOut(string text) =>
            WaitUntil(() => Stdout.Contains(text, StringComparison.Ordinal), $"\"{text}\" on stdout");

        public int Stop()
        {
            if (!_stopped)
            {
                _stopped = true;
                _stop = true;
                var joined = _thread.Join(Patience);
                Console.SetOut(_savedOut);
                Console.SetError(_savedErr);
                _typist.End();
                Assert.True(joined, "pen watch didn't stop");
            }
            if (_failure is not null)
                throw new InvalidOperationException("pen watch failed", _failure);
            return _exit;
        }

        public void Dispose()
        {
            if (_stopped)
                return;
            _stopped = true;
            _stop = true;
            _thread.Join(Patience);
            Console.SetOut(_savedOut);
            Console.SetError(_savedErr);
            _typist.End();
        }
    }
}

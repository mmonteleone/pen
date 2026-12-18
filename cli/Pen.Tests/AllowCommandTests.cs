using Pen.Shared.Control;

namespace Pen.Tests;

[Collection(nameof(LockAndProcessTests))]
public class AllowCommandTests
{
    [Fact]
    public void RepeatingSavedDomainsRetriesAFailedLiveUpdateWithoutEditingConfig()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var s = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", "12345678"));
        File.WriteAllText(s.ComposeFile, "");
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={project.Dir}\nPEN_UID=501\nPEN_GID=20\n");
        ProxyTestFiles.WriteConfig(s);
        using var sessionLock = FileLock.TryTake(s.LockFile, exclusive: true);
        using var fake = new FakeDocker(
            t, "if [ ! -f retry ]; then\n" + FakeDocker.RefusingPolicies("busy") + "exit 1\nfi\n" +
                FakeDocker.ServingProxyControl);
        Assert.Equal(1, new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).Run(["retry.example"], global: true));
        var config = File.ReadAllText(host.UserConfigPath);
        var written = File.GetLastWriteTimeUtc(host.UserConfigPath);
        File.WriteAllText(Path.Combine(t.Path, "retry"), "");
        Assert.Equal(0, new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).Run(["retry.example"], global: true));
        Assert.Equal(config, File.ReadAllText(host.UserConfigPath));
        Assert.Equal(written, File.GetLastWriteTimeUtc(host.UserConfigPath));
        Assert.Contains("retry.example", s.ReadEgress().NamedAllow);
        // Each run opens one control channel to the proxy.
        Assert.Equal(2, CountControlCalls(t));
        Assert.Equal(3, s.ReadProxyConfig()!.Policy.Revision);
    }

    private static string Add(string text, params string[] domains) =>
        ConfigEdit.AddToList(text, "x.toml", ConfigKind.User, ConfigListKey.Allow, domains, RecipeCatalog.Embedded).Text;

    [Fact]
    public void AddsToAMultiLineArray_KeepingCommentsAndIndent()
    {
        var text = """
            # top
            allow = [
                "a.io",  # why a
                # "off.io",
            ]

            [github]
            acme = "tok"
            """;
        Assert.Equal("""
            # top
            allow = [
                "a.io",  # why a
                # "off.io",
                "b.io",
                ".c.io",
            ]

            [github]
            acme = "tok"
            """, Add(text, "b.io", ".c.io"));
    }

    [Fact]
    public void AddsACommaToALastItemWithout_AndHandlesABracketAfterIt()
    {
        Assert.Equal("allow = [\n  \"a.io\", # c\n  \"b.io\",\n]\n", Add("allow = [\n  \"a.io\" # c\n]\n", "b.io"));
        Assert.Equal("allow = [\"a.io\",\n  \"b.io\",\n  \"c.io\",\n]\n", Add("allow = [\"a.io\",\n  \"b.io\"]\n", "c.io"));
    }

    [Fact]
    public void AddsToTheTemplatesCommentedArray()
    {
        var text = Embedded.ReadText("templates/config.toml");
        var result = Add(text, "b.io");
        Assert.Contains("  # \".example.org\",\n  \"b.io\",\n]", result);
        Assert.Equal(["b.io"], ConfigParser.ParseUser(result, "x", RecipeCatalog.Embedded).Allow);
    }

    [Fact]
    public void ExpandsAOneLineArray()
    {
        Assert.Equal("allow = [\n  \"a.io\",\n  'b.io',\n  \"c.io\",\n] # end\n", Add("allow = [\"a.io\", 'b.io'] # end\n", "c.io"));
        Assert.Equal("allow = [\n  \"c.io\",\n]\n", Add("allow = []\n", "c.io"));
    }

    [Fact]
    public void AddsANewArrayAboveTheFirstTableAndItsComments()
    {
        Assert.Equal("# head\n\nallow = [\n  \"b.io\",\n]\n\n# about github\n[github]\nacme = \"t\"\n",
            Add("# head\n\n# about github\n[github]\nacme = \"t\"\n", "b.io"));
        Assert.Equal("[github]\nacme = \"t\"\n".Insert(0, "allow = [\n  \"b.io\",\n]\n\n"), Add("[github]\nacme = \"t\"\n", "b.io"));
        Assert.Equal("allow = [\n  \"b.io\",\n]\n\n", Add("", "b.io"));
    }

    [Fact]
    public void KeepsAProjectFilesOtherKeys_PortsIncluded()
    {
        var text = "github_owner = \"acme\"\ndocker = true\nports = [3000, 5173]\nallow = [\"a.io\"]\n";
        var result = ConfigEdit.AddToList(text, ".pen/config.toml", ConfigKind.Project, ConfigListKey.Allow, ["b.io"], RecipeCatalog.Embedded).Text;
        Assert.Equal(text.Replace("[\"a.io\"]", "[\n  \"a.io\",\n  \"b.io\",\n]"), result);
        Assert.Equal([3000, 5173], ConfigParser.ParseProject(result, "x", RecipeCatalog.Embedded).Ports);
    }

    [Fact]
    public void KeepsCrLf() =>
        Assert.Equal("allow = [\r\n  \"a.io\",\r\n  \"b.io\",\r\n]\r\n", Add("allow = [\r\n  \"a.io\",\r\n]\r\n", "b.io"));

    [Fact]
    public void SkipsWhatsAllowed_AndRefusesABrokenFile()
    {
        var text = "allow = [\"a.io\"]\n";
        var edit = ConfigEdit.AddToList(text, "x", ConfigKind.User, ConfigListKey.Allow, ["A.io", "a.io"], RecipeCatalog.Embedded);
        Assert.Same(text, edit.Text);
        Assert.Empty(edit.Added);
        Assert.StartsWith("x.toml: unknown key", Assert.Throws<PenException>(() => Add("allw = 1\n", "b.io")).Message);
    }

    [Fact]
    public void AnAllowThatIsntAListIsReported_NotEdited() =>
        Assert.StartsWith("x.toml: allow must be a list", Assert.Throws<PenException>(() => Add("allow = \"a.io\"\n", "b.io")).Message);

    [Fact]
    public void DefaultsListsEveryDefaultDomain_WithSectionComments_WithoutTheFileHeader()
    {
        var text = AllowCommand.FormatDefaults();
        Assert.StartsWith("# --- GitHub", text);
        Assert.DoesNotContain("One domain per line", text, StringComparison.Ordinal);
        Assert.Equal(Allowlist.ParseList(Embedded.ReadText("proxy/allowlist.txt")), Allowlist.ParseList(text));
        Assert.EndsWith("\n", text);
        Assert.False(text.EndsWith("\n\n"));
    }

    [Fact]
    public void BlockedAcrossLogs_NewestFirst()
    {
        string[] older =
        [
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "old.io", EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-01T10:00:01Z", "github.com", EgressReason.NamedAllow, EgressOutcome.Allowed),
            ProxyTestFiles.Event("2026-11-01T10:00:02Z", "example.com", EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-01T10:00:03Z", "down.io", EgressReason.ConnectFailed, EgressOutcome.Unreachable),
        ];
        string[] newer =
        [
            ProxyTestFiles.Event("2026-11-05T09:00:00Z", "plain.io", EgressReason.NotAllowed, port: 80),
            ProxyTestFiles.Event("2026-11-05T09:10:00Z", "GET /x HTTP/1.1", EgressReason.Unsupported),
            ProxyTestFiles.Event("2026-11-05T09:30:00Z", "example.com", EgressReason.Denied),
        ];
        var hosts = BlockedDomainQuery.FindLatest([.. ProxyEvents.FindBlocked([.. older, .. newer])])
            .Select(b => b.Host).ToList();
        Assert.Equal(["example.com", "plain.io", "old.io"], hosts);
    }

    // Live apply of allow and deny.

    private static EgressPolicy Egress(string[] allow, string[] deny) =>
        EgressPolicyResolver.FromSources([allow], EgressDomains.Merge(deny), []);

    /// <summary>A running session in <paramref name="project"/>, with the proxy.json it started with.</summary>
    private static (SessionDir Session, FileLock Lock) Running(TempDir t, HostEnv host, Project project,
        string id = "12345678")
    {
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var s = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", id));
        File.WriteAllText(s.ComposeFile, "");
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={project.Dir}\nPEN_UID=501\nPEN_GID=20\n");
        ProxyTestFiles.WriteConfig(s, Egress(["github.com"], []));
        return (s, FileLock.TryTake(s.LockFile, exclusive: true)!);
    }

    /// <summary>Applies the config files to one session and says how it went, as pen allow and pen deny do.</summary>
    /// <returns>Whether its proxy applied them.</returns>
    private static bool Apply(HostEnv host, SessionDir s)
    {
        var result = new SessionAclUpdater(host, RecipeCatalog.Embedded, TimeProvider.System).Update(s);
        EgressMessages.WriteUpdate(s, result);
        return result is AclUpdateResult.Applied;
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

    /// <summary>
    /// The control channels the fake opened: each is one docker call. A failed one is followed by a check whether the
    /// agent's container has stopped, which isn't one.
    /// </summary>
    private static int CountControlCalls(TempDir t)
    {
        var calls = Path.Combine(t.Path, "calls");
        if (!File.Exists(calls))
            return 0;
        var lines = File.ReadAllLines(calls)
            .Where(call => !call.StartsWith("ps --all --filter name=^/?", StringComparison.Ordinal)).ToList();
        Assert.All(lines, call => Assert.EndsWith(" exec -T -u 501:20 proxy pen-proxy control", call));
        return lines.Count;
    }

    /// <summary>The set-policy lines the fake's proxy received, in order.</summary>
    private static string[] ReceivedPolicies(TempDir t) =>
        [.. File.ReadAllLines(Path.Combine(t.Path, "received")).Where(line => line.Contains("\"set-policy\""))];

    [Fact]
    public void Apply_GivesANewSessionTheUsersStarAndBothDenyLists_InProxyJsonAndOneSetPolicy()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "allow = [\"*\", \"typed.example\"]\ndeny = [\"pastebin.com\"]\n");
        var project = Project.Resolve(t.Sub("repo"), host);
        Directory.CreateDirectory(project.PenDir);
        File.WriteAllText(project.ProjectConfigPath, "deny = [\"gist.github.com\"]\n");
        var (s, l) = Running(t, host, project);
        using var _ = l;
        var before = Native.Stat(s.ProxyConfigPath, follow: false)!.Value.Inode;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var err = CapturingStderr(() => Assert.True(Apply(host, s)));
        Assert.Equal("", err);
        Assert.Equal(1, CountControlCalls(t));
        var config = s.ReadProxyConfig()!;
        // The next revision, written through a rename, so the proxy's mount of the dir sees the new file whole.
        Assert.Equal(2, config.Policy.Revision);
        Assert.NotEqual(before, Native.Stat(s.ProxyConfigPath, follow: false)!.Value.Inode);
        Assert.False(File.Exists(Path.Combine(s.ProxyConfigDir, "proxy.json.tmp")));
        // The domains allowed by name stay listed, as they'd reach a private address that "*" doesn't.
        var named = EgressDomains.MergeNamed(Allowlist.ParseList(Embedded.ReadText("proxy/allowlist.txt")), ["typed.example"]);
        Assert.Equal(named, config.Policy.NamedAllow);
        Assert.True(config.Policy.Open);
        Assert.Equal(["pastebin.com", "gist.github.com"], config.Policy.Deny);
        // The whole policy, as proxy.json holds it, with its revision.
        var sent = Assert.Single(ReceivedPolicies(t));
        Assert.StartsWith("{\"type\":\"set-policy\",\"revision\":2,\"policy\":{\"namedAllow\":[", sent);
        Assert.Contains("\"typed.example\"],\"open\":true,\"deny\":[\"pastebin.com\",\"gist.github.com\"],\"toolDomains\":[]}}", sent);
    }

    [Fact]
    public void Apply_WhenTheProxyRefusesThePolicy_ReportsWhy()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "deny = [\"pastebin.com\"]\n");
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.RefusingPolicies("bad policy") + "exit 1\n");
        var err = CapturingStderr(() => Assert.False(Apply(host, s)));
        Assert.Contains($"couldn't apply it to the running session {s.ComposeProject}: the proxy of the session " +
            $"{s.ComposeProject} refused it: bad policy (invalid-policy)", err);
        Assert.Equal(1, CountControlCalls(t));
        // proxy.json holds what was sent, so a restarted proxy starts from it.
        Assert.Equal(["pastebin.com"], s.ReadEgress().Deny);
    }

    /// <summary>A fake whose proxy container is gone from under the exec, in <paramref name="proxyState"/>, and whose
    /// agent's container is in <paramref name="agentState"/>.</summary>
    private static string ProxyGone(string proxyState, string agentState) => $$$"""
        case "$*" in
          *" exec -T -u "*" proxy pen-proxy control") echo 'service "proxy" is not running' >&2; exit 1 ;;
          *" ps --all --format {{.State}} proxy") echo '{{{proxyState}}}'; exit 0 ;;
          "ps --all --filter name="*"-agent\$ --format {{.State}}") echo '{{{agentState}}}'; exit 0 ;;
        esac
        exit 1

        """;

    [Fact]
    public void Apply_WhenTheProxyHasStoppedWhileTheAgentRuns_SaysTheSessionHasNoNetwork()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, ProxyGone("exited", "running"));
        var err = CapturingStderr(() => Assert.False(Apply(host, s)));
        Assert.Contains($"couldn't apply it to the running session {s.ComposeProject}: the proxy of the session " +
            $"{s.ComposeProject} has stopped, so the session has no network (end the session and start it again)", err);
    }

    [Theory]
    [InlineData("restarting", "exited")]
    [InlineData("exited", "")]
    [InlineData("", "running")]
    public void Apply_ToASessionThatIsEndingOrHasNoProxyYet_CountsAsApplied(string proxyState, string agentState)
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "deny = [\"pastebin.com\"]\n");
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, ProxyGone(proxyState, agentState));
        var err = CapturingStderr(() => Assert.True(Apply(host, s)));
        Assert.DoesNotContain("couldn't apply", err, StringComparison.Ordinal);
        // A proxy that starts from now on reads it.
        Assert.Equal(["pastebin.com"], s.ReadEgress().Deny);
    }

    [Fact]
    public void Apply_ToASessionWithoutProxyJson_ReportsIt_AndCallsNothing()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        File.Delete(s.ProxyConfigPath);
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var err = CapturingStderr(() => Assert.False(Apply(host, s)));
        Assert.Contains($"couldn't apply it to the running session {s.ComposeProject}: its proxy.json is missing or damaged", err);
        Assert.Equal(0, CountControlCalls(t));
        Assert.False(File.Exists(s.ProxyConfigPath));
    }

    [Fact]
    public void ApplyToRunningSessions_WhenDockerCantStart_ReportsEachSessionAndTriesThemAll()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "deny = [\"pastebin.com\"]\n");
        var project = Project.Resolve(t.Sub("repo"), host);
        var (first, firstLock) = Running(t, host, project, id: "11111111");
        using var _ = firstLock;
        var (second, secondLock) = Running(t, host, project, id: "22222222");
        using var __ = secondLock;
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", t.Sub("no-docker"));
        try
        {
            IReadOnlyList<AclUpdateResult> results = [];
            var err = CapturingStderr(() => results = new EgressTarget.InProject(project)
                .ApplyToRunningSessions(host, new SessionAclUpdater(host, RecipeCatalog.Embedded, TimeProvider.System)));
            Assert.Equal(2, results.Count);
            Assert.All(results, result => Assert.IsType<AclUpdateResult.Failed>(result));
            foreach (var s in new[] { first, second })
            {
                Assert.Contains($"couldn't apply it to the running session {s.ComposeProject}: docker not found: is it installed and on PATH?", err);
                Assert.Equal(["pastebin.com"], s.ReadEgress().Deny);
            }
            Assert.DoesNotContain("applied to", err);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    }

    [Fact]
    public void Apply_WaitsForAnotherHoldingTheSessionsAclLock()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var other = FileLock.TryTake(s.AclLockFile, exclusive: true)!;
        using var release = new Timer(_ => other.Dispose(), null, 500, Timeout.Infinite);
        var err = CapturingStderr(() => Assert.True(Apply(host, s)));
        Assert.Contains($"waiting for another pen allow or pen deny applying to the running session {s.ComposeProject}", err);
        Assert.Equal(1, CountControlCalls(t));
        // Not one of the files whose presence says what the session is.
        Assert.True(s.IsOpen());
        SessionFiles.Delete(s);
        Assert.False(File.Exists(s.AclLockFile));
    }

    [Fact]
    public void Apply_ReadsTheConfigOnlyOnceItHoldsTheSessionsAclLock()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var other = FileLock.TryTake(s.AclLockFile, exclusive: true)!;
        bool applied = false;
        var apply = new Thread(() => CapturingStderr(() => applied = Apply(host, s)));
        apply.Start();
        Thread.Sleep(500);
        File.WriteAllText(host.UserConfigPath, "deny = [\"pastebin.com\"]\n");
        other.Dispose();
        apply.Join();
        Assert.True(applied);
        Assert.Equal(["pastebin.com"], s.ReadEgress().Deny);
    }

    [Fact]
    public void Apply_HoldsTheSessionsAclLockUntilTheProxyHasAppliedThePolicy()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        // The control channel says it has started, then waits (up to 10 seconds) for the test to let it go on.
        var pause = """
            case "$*" in *" pen-proxy control")
              : > started
              i=0
              while [ ! -f go ] && [ "$i" -lt 100 ]; do sleep 0.1; i=$((i + 1)); done
              ;;
            esac

            """;
        using var fake = new FakeDocker(t, pause + FakeDocker.ServingProxyControl + "exit 1\n");
        var applied = false;
        var apply = new Thread(() => CapturingStderr(() => applied = Apply(host, s)));
        apply.Start();
        var started = Path.Combine(t.Path, "started");
        for (var waited = 0; !File.Exists(started) && waited < 200; waited++)
            Thread.Sleep(50);
        try
        {
            Assert.True(File.Exists(started));
            using var other = FileLock.TryTake(s.AclLockFile, exclusive: true);
            Assert.Null(other);
        }
        finally
        {
            File.WriteAllText(Path.Combine(t.Path, "go"), "");
            apply.Join();
        }
        Assert.True(applied);
        Assert.Equal(1, CountControlCalls(t));
        using var after = FileLock.TryTake(s.AclLockFile, exclusive: true);
        Assert.NotNull(after);
    }

    // Live apply through the commands, so the batch, its messages and the exit code are pinned together.

    [Fact]
    public void Run_ToASessionWithoutToolsOrToolDomains_GivesItNoToolDomains()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        // The user's tools now are not what the session started with: a live update never reads them.
        File.WriteAllText(host.UserConfigPath, "tools = [\"claude\"]\nallow = [\"typed.example\"]\n");
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        Assert.False(File.Exists(s.ToolsFile));
        Assert.False(File.Exists(s.ToolDomainsFile));
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var err = CapturingStderr(() => Assert.Equal(0,
            new DenyCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).Run(["pastebin.com"], global: true)));
        Assert.Equal($"pen: added to {host.Display(host.UserConfigPath)}: pastebin.com\n" +
            "pen: applied to 1 running session\n", err);
        var policy = s.ReadEgress();
        Assert.Equal(EgressDomains.MergeNamed(
                Allowlist.ParseList(Embedded.ReadText("proxy/allowlist.txt")), ["typed.example"]),
            policy.NamedAllow);
        Assert.DoesNotContain(policy.NamedAllow, domain => domain.Contains("anthropic", StringComparison.Ordinal));
        Assert.Empty(policy.ToolDomains);
        Assert.Equal(["pastebin.com"], policy.Deny);
        Assert.False(policy.IsOpen);
        Assert.False(File.Exists(s.ToolsFile));
        Assert.False(File.Exists(s.ToolDomainsFile));
        Assert.Equal(1, CountControlCalls(t));
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("deny")]
    public void Run_WhenOneSessionFails_AppliesToTheRest_ReportsEachInOrder_AndFails(string command)
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var dir = t.Sub("repo");
        var project = Project.Resolve(dir, host);
        var (first, firstLock) = Running(t, host, project, id: "11111111");
        using var _ = firstLock;
        var (second, secondLock) = Running(t, host, project, id: "22222222");
        using var __ = secondLock;
        var (third, thirdLock) = Running(t, host, project, id: "33333333");
        using var ___ = thirdLock;
        File.WriteAllText(second.ProxyConfigPath, "{}");
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var exit = 0;
        var err = CapturingStderr(() => exit = command == "deny"
            ? new DenyCommand(host, new StartDir(dir), RecipeCatalog.Embedded, TimeProvider.System).Run(["pastebin.com"], global: false)
            : new AllowCommand(host, new StartDir(dir), RecipeCatalog.Embedded, TimeProvider.System).Run(["pastebin.com"], global: false));
        Assert.Equal(1, exit);
        Assert.Equal("pen: added to .pen/config.toml: pastebin.com\n" +
            $"pen: error: couldn't apply it to the running session {second.ComposeProject}: its proxy.json is missing or damaged\n" +
            "pen: applied to 2 running sessions in this directory\n", err);
        Assert.Equal("{}", File.ReadAllText(second.ProxyConfigPath));
        Assert.Equal(2, CountControlCalls(t));
        foreach (var s in new[] { first, third })
        {
            var policy = s.ReadEgress();
            Assert.Equal(command == "deny" ? ["pastebin.com"] : [], policy.Deny);
            Assert.Equal(command == "allow", policy.NamedAllow.Contains("pastebin.com"));
        }
    }

    [Fact]
    public void Run_ToASessionWhoseEnvHasNoProjectDir_ReportsIt_AndTouchesNothing()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        File.WriteAllText(s.EnvFile, "OTHER=1\n");
        var before = File.ReadAllText(s.ProxyConfigPath);
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var err = CapturingStderr(() => Assert.Equal(1,
            new DenyCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).Run(["pastebin.com"], global: true)));
        Assert.Equal($"pen: added to {host.Display(host.UserConfigPath)}: pastebin.com\n" +
            $"pen: error: couldn't apply it to the running session {s.ComposeProject}: its session.env is missing\n", err);
        Assert.Equal(before, File.ReadAllText(s.ProxyConfigPath));
        Assert.False(File.Exists(Path.Combine(t.Path, "calls")));
        Assert.False(File.Exists(s.AclLockFile));
    }

    /// <summary>A clock whose every timestamp read is <c>step</c> later than the one before.</summary>
    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        public int Reads { get; private set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => step.Ticks * Reads++;
    }

    [Fact]
    public void Run_WhenAnotherKeepsHoldingTheSessionsAclLock_GivesUpAfterAMinute_WithoutWriting()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        var before = File.ReadAllText(s.ProxyConfigPath);
        using var other = FileLock.TryTake(s.AclLockFile, exclusive: true)!;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var clock = new SteppingClock(TimeSpan.FromSeconds(1));
        var err = CapturingStderr(() => Assert.Equal(1,
            new DenyCommand(host, new StartDir(null), RecipeCatalog.Embedded, clock).Run(["pastebin.com"], global: true)));
        Assert.Equal($"pen: added to {host.Display(host.UserConfigPath)}: pastebin.com\n" +
            $"pen: waiting for another pen allow or pen deny applying to the running session {s.ComposeProject}\n" +
            $"pen: error: couldn't apply it to the running session {s.ComposeProject}: another pen allow or pen deny is still applying to it\n" +
            "  hint: try again\n", err);
        // Read at the start, then after each try: at 0, 1, ... 61 seconds. 60 is a minute, not past it, so it gives up at
        // 61, the first read past a minute.
        Assert.Equal(62, clock.Reads);
        Assert.Equal(before, File.ReadAllText(s.ProxyConfigPath));
        Assert.False(File.Exists(Path.Combine(t.Path, "calls")));
    }

    [Fact]
    public void Run_WhenTheProxyRefusesThePolicy_ReportsWhy_AndFails()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.RefusingPolicies("bad policy") + "exit 1\n");
        var err = CapturingStderr(() => Assert.Equal(1,
            new DenyCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).Run(["pastebin.com"], global: true)));
        Assert.Equal($"pen: added to {host.Display(host.UserConfigPath)}: pastebin.com\n" +
            $"pen: error: couldn't apply it to the running session {s.ComposeProject}: the proxy of the session " +
            $"{s.ComposeProject} refused it: bad policy (invalid-policy)\n", err);
        Assert.Equal(1, CountControlCalls(t));
    }

    [Fact]
    public void ListingWithTheStar_ShowsWhatOpenEgressBlockedApart_AsTheEndLinesDo_WithoutPenAllow()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var session = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", "12345678"));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "gist.github.com", EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-01T10:00:01Z", "example.com", EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-01T10:00:02Z", "1.2.3.4", EgressReason.IpLiteral),
            ProxyTestFiles.Event("2026-11-01T10:00:03Z", "github.com", EgressReason.NotAllowed));
        var user = ConfigParser.ParseUser("allow = [\"*\"]\n", "u", RecipeCatalog.Embedded);
        var projectConfig = ConfigParser.ParseProject("deny = [\"gist.github.com\"]\n", "p", RecipeCatalog.Embedded);
        var stdout = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try { new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).ListBlocked(new ProjectContext(host, project, user, projectConfig)); }
        finally { Console.SetOut(stdout); }
        var lines = captured.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // example.com resolved privately, say, or was blocked before egress opened: "*" covers it, but it's listed.
        Assert.Equal("BLOCKED IN THIS PROJECT'S SESSIONS (RAW IP, PRIVATE ADDRESS, UNRESOLVABLE NAME, ANOTHER PORT OR BLOCKED EARLIER), NEWEST FIRST:", lines[0]);
        Assert.StartsWith("  1.2.3.4 ", lines[1]);
        Assert.StartsWith("  example.com ", lines[2]);
        Assert.Equal("DENIED BY CONFIG, BLOCKED IN THIS PROJECT'S SESSIONS, NEWEST FIRST:", lines[3]);
        Assert.StartsWith("  gist.github.com ", lines[4]);
        Assert.Equal(5, lines.Length); // github.com is allowed by name, a default
        Assert.DoesNotContain("pen allow", captured.ToString());
    }

    [Fact]
    public void ListingWithDenyButNoStar_ShowsRawIpsApart_AsTheEndLinesDo()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var session = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", "12345678"));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "1.2.3.4", EgressReason.IpLiteral),
            ProxyTestFiles.Event("2026-11-01T10:00:01Z", "example.com", EgressReason.NotAllowed));
        var user = ConfigParser.ParseUser("deny = [\"pastebin.com\"]\n", "u", RecipeCatalog.Embedded);
        var stdout = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try { new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).ListBlocked(new ProjectContext(host, project, user, ProjectConfiguration.Empty)); }
        finally { Console.SetOut(stdout); }
        Assert.Equal(
            "BLOCKED IN THIS PROJECT'S SESSIONS, NEWEST FIRST:\n" +
            $"  example.com  {new DateTimeOffset(2026, 11, 1, 10, 0, 1, TimeSpan.Zero).ToLocalTime():yyyy-MM-dd HH:mm}\n" +
            "\n" +
            "BLOCKED IN THIS PROJECT'S SESSIONS (RAW IP), NEWEST FIRST:\n" +
            $"  1.2.3.4  {new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero).ToLocalTime():yyyy-MM-dd HH:mm}\n",
            captured.ToString());
    }

    [Fact]
    public void ListingWithoutTheStar_ShowsDeniedApart_AndOffersPenAllowForTheRest()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var session = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", "12345678"));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "api.github.com", EgressReason.Denied),
            ProxyTestFiles.Event("2026-11-01T10:00:01Z", "example.com", EgressReason.NotAllowed));
        var user = ConfigParser.ParseUser("deny = [\"api.github.com\"]\n", "u", RecipeCatalog.Embedded);
        var stdout = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        var stderr = CapturingStderr(() =>
        {
            try { new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).ListBlocked(new ProjectContext(host, project, user, ProjectConfiguration.Empty)); }
            finally { Console.SetOut(stdout); }
        });
        var text = captured.ToString();
        Assert.Equal("pen: to allow the blocked domains listed:\n  hint: pen allow example.com   (add --global for all projects)\n", stderr);
        Assert.Contains("DENIED BY CONFIG, BLOCKED IN THIS PROJECT'S SESSIONS, NEWEST FIRST:\n  api.github.com ", text);
        Assert.DoesNotContain("pen allow api.github.com", text);
    }

    [Fact]
    public void ListingADeniedHostThatIsntAllowed_ShowsItOnlyUnderDenied_WithoutPenAllow()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var session = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", "12345678"));
        ProxyTestFiles.WriteEvents(session,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "pastebin.com", EgressReason.Denied));
        var user = ConfigParser.ParseUser("deny = [\"pastebin.com\"]\n", "u", RecipeCatalog.Embedded);
        var stdout = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try { new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).ListBlocked(new ProjectContext(host, project, user, ProjectConfiguration.Empty)); }
        finally { Console.SetOut(stdout); }
        var lines = captured.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("DENIED BY CONFIG, BLOCKED IN THIS PROJECT'S SESSIONS, NEWEST FIRST:", lines[0]);
        Assert.StartsWith("  pastebin.com ", lines[1]);
        Assert.Equal(2, lines.Length);
        Assert.DoesNotContain("pen allow", captured.ToString());
    }

    // Adding to deny, and what pen allow adds.

    private static string AddDeny(string text, params string[] domains) =>
        ConfigEdit.AddToList(text, "x.toml", ConfigKind.User, ConfigListKey.Deny, domains, RecipeCatalog.Embedded).Text;

    [Fact]
    public void AddToList_CreatesADenyArray_LeavingAllowAlone()
    {
        var text = "allow = [\"a.io\"]\n\n[github]\nacme = \"t\"\n";
        var result = AddDeny(text, "gist.github.com");
        Assert.Equal("allow = [\"a.io\"]\n\ndeny = [\n  \"gist.github.com\",\n]\n\n[github]\nacme = \"t\"\n", result);
        var config = ConfigParser.ParseUser(result, "x", RecipeCatalog.Embedded);
        Assert.Equal(["a.io"], config.Allow);
        Assert.Equal(["gist.github.com"], config.Deny);
    }

    [Fact]
    public void AddToList_AddsToAnExistingDenyArray_SkippingWhatsDenied_NotWhatsAllowed()
    {
        var text = "allow = [\"b.io\"]\ndeny = [\"a.io\"]\n";
        var edit = ConfigEdit.AddToList(text, "x", ConfigKind.Project, ConfigListKey.Deny, ["A.io", "b.io"], RecipeCatalog.Embedded);
        Assert.Equal(["b.io"], edit.Added);
        Assert.Equal("allow = [\"b.io\"]\ndeny = [\n  \"a.io\",\n  \"b.io\",\n]\n", edit.Text);
        Assert.Same(text, ConfigEdit.AddToList(text, "x", ConfigKind.Project, ConfigListKey.Deny, ["a.io"], RecipeCatalog.Embedded).Text);
    }

    [Fact]
    public void AddToList_TakesTheStarInAllow()
    {
        var result = Add("allow = [\"a.io\"]\n", "*");
        Assert.Equal("allow = [\n  \"a.io\",\n  \"*\",\n]\n", result);
        Assert.Equal(["a.io", "*"], ConfigParser.ParseUser(result, "x", RecipeCatalog.Embedded).Allow);
    }

    [Fact]
    public void AddToList_MessagesNameTheKey()
    {
        Assert.StartsWith("x.toml: deny must be a list", Assert.Throws<PenException>(() => AddDeny("deny = \"a.io\"\n", "b.io")).Message);
        // A domain the file can't hold makes the re-parse fail, which the check reports for that key.
        Assert.Equal("x.toml: couldn't add to deny automatically; add \"*\" by hand",
            Assert.Throws<PenException>(() => AddDeny("", "*")).Message);
    }

    [Fact]
    public void DenyWins_NamesEachFileWhoseDenyCoversTheDomain_ButNotForTheStar()
    {
        List<ConfigDenyList> denies =
        [
            new("~/.config/pen/config.toml", ["pastebin.com", ".example.org"]),
            new(".pen/config.toml", ["pastebin.com"]),
        ];
        Assert.Equal(
            [
                "pastebin.com is also denied by ~/.config/pen/config.toml and .pen/config.toml; deny wins",
                "a.example.org is also denied by ~/.config/pen/config.toml; deny wins",
                ".example.org is also denied by ~/.config/pen/config.toml; deny wins",
                "example.org is also denied by ~/.config/pen/config.toml; deny wins",
            ],
            AllowCommand.FormatDenyWins(denies, ["pastebin.com", "a.example.org", ".example.org", "example.org", ".pastebin.com", "*"]));
    }

    [Fact]
    public void RunWarnsWhenADenyStillCoversTheDomain()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "deny = [\".pastebin.com\"]\n");
        var err = CapturingStderr(() => Assert.Equal(0, new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).Run(["api.pastebin.com", "ok.example"], global: true)));
        Assert.Contains($"pen: warning: api.pastebin.com is also denied by {host.Display(host.UserConfigPath)}; deny wins\n", err);
        Assert.DoesNotContain("ok.example is also", err);
        Assert.Equal(["api.pastebin.com", "ok.example"], ConfigLoader.LoadUser(host.ConfigDir, "x", RecipeCatalog.Embedded).Allow);
    }

    [Fact]
    public void AGlobalAllowFromAProject_RecordsItsRuntimeDir_WarnsOfItsDeny_AndApprovesNothing()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var dir = t.Sub("repo");
        var project = Project.Resolve(dir, host);
        Directory.CreateDirectory(project.PenDir);
        File.WriteAllText(project.ProjectConfigPath, "deny = [\"x.example\"]\n");
        var err = CapturingStderr(() => Assert.Equal(0, new AllowCommand(host, new StartDir(dir), RecipeCatalog.Embedded, TimeProvider.System).Run(["x.example"], global: true)));
        Assert.Equal($"pen: added to {host.Display(host.UserConfigPath)}: x.example\n" +
            "pen: warning: x.example is also denied by .pen/config.toml; deny wins\n", err);
        Assert.Equal(project.RepoDir + "\n", File.ReadAllText(Path.Combine(host.GetRuntimeDir(project.Key), ProjectRuntime.ProjectDirFile)));
        Assert.Equal(["x.example"], ConfigLoader.LoadUser(host.ConfigDir, "x", RecipeCatalog.Embedded).Allow);
        Assert.Equal("deny = [\"x.example\"]\n", File.ReadAllText(project.ProjectConfigPath));
        Assert.False(TrustStore.For(host, project).CoversDomain("x.example"));
    }

    [Fact]
    public void AGlobalAllowFromAProject_EndsThatProjectsDeadSessions()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var dir = t.Sub("repo");
        var project = Project.Resolve(dir, host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var s = new SessionDir(project.Key, Path.Combine(host.GetRuntimeDir(project.Key), "sessions", "12345678"));
        Directory.CreateDirectory(s.Path);
        File.WriteAllText(s.ComposeFile, "");
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={project.Dir}\n");
        using var fake = new FakeDocker(t, """case "$1" in rm|compose|ps) exit 0 ;; *) exit 99 ;; esac""" + "\n");
        var err = CapturingStderr(() => Assert.Equal(0, new AllowCommand(host, new StartDir(dir), RecipeCatalog.Embedded, TimeProvider.System).Run(["x.example"], global: true)));
        Assert.Contains("whose pen exited without ending it", err);
        Assert.False(s.IsOpen());
        Assert.False(File.Exists(s.ComposeFile));
    }

    [Fact]
    public void AProjectAllowOutsideAProjectFails_WithoutEditingAnything()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        Assert.Throws<PenException>(() => new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System).Run(["x.example"], global: false));
        Assert.False(File.Exists(host.UserConfigPath));
    }

    [Fact]
    public void AProjectStarIsApprovedLikeAnyDomainPenAllowWrites()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        Assert.False(TrustStore.For(host, project).CoversDomain("*"));
        var addition = AllowCommand.AddAllowed(host, new EgressTarget.InProject(project), ["*"], RecipeCatalog.Embedded);
        Assert.Equal(".pen/config.toml", addition.Where);
        Assert.Equal(["*"], addition.Added);
        Assert.Equal(["*"], ConfigLoader.LoadProject(project.PenDir, ".pen", RecipeCatalog.Embedded).Allow);
        Assert.True(TrustStore.For(host, project).CoversDomain("*"));
    }

    [Fact]
    public void GlobHint_ForArgumentsNamedLikeFilesHere_IgnoringCase()
    {
        using var t = new TempDir();
        var dir = t.Sub("cwd");
        File.WriteAllText(Path.Combine(dir, "README.md"), "");
        Directory.CreateDirectory(Path.Combine(dir, "src.io"));
        Assert.Null(EgressMessages.FormatGlobHint("allow", dir, ["example.com"], ".pen/config.toml"));
        Assert.Equal("readme.md names a file here: did your shell expand *? quote it: pen allow '*'; " +
            "it was added to .pen/config.toml: remove it there if it isn't a domain",
            EgressMessages.FormatGlobHint("allow", dir, ["readme.md", "example.com"], ".pen/config.toml"));
        Assert.Equal("readme.md src.io name files here: did your shell expand *? pen deny takes domains, not '*'; " +
            "they were added to ~/.config/pen/config.toml: remove them there if they aren't domains",
            EgressMessages.FormatGlobHint("deny", dir, ["readme.md", "src.io"], "~/.config/pen/config.toml"));
        Assert.Null(EgressMessages.FormatGlobHint("allow", Path.Combine(dir, "missing"), ["readme.md"], "x"));
    }

    // Session grants (pen watch's s and d).

    private static AclUpdateResult Grant(HostEnv host, SessionDir s, string name, GrantKind kind) =>
        new SessionAclUpdater(host, RecipeCatalog.Embedded, TimeProvider.System).Grant(s, name, kind);

    [Fact]
    public void Grant_AddsTheHostToTheSessionAlone_AndAppliesItAsAnUpdateDoes()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        var (other, otherLock) = Running(t, host, project, id: "22222222");
        using var __ = otherLock;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");

        Assert.IsType<AclUpdateResult.Applied>(Grant(host, s, "granted.example", GrantKind.Allow));
        Assert.IsType<AclUpdateResult.Applied>(Grant(host, s, "refused.example", GrantKind.Deny));
        // Granting it again changes nothing in the file, but applies once more.
        Assert.IsType<AclUpdateResult.Applied>(Grant(host, s, "granted.example", GrantKind.Allow));

        Assert.Equal(["granted.example"], s.ReadEgressGrants().Allow);
        Assert.Equal(["refused.example"], s.ReadEgressGrants().Deny);
        Assert.Contains("granted.example", s.ReadEgress().NamedAllow);
        Assert.Equal(["refused.example"], s.ReadEgress().Deny);
        Assert.Equal(4, s.ReadProxyConfig()!.Policy.Revision);
        Assert.Equal(3, ReceivedPolicies(t).Length);
        // The other session gets nothing.
        Assert.False(File.Exists(other.EgressGrantsFile));
        Assert.DoesNotContain("granted.example", other.ReadEgress().NamedAllow);
    }

    [Fact]
    public void AGrantWhoseProxyJsonCantBeWritten_IsReportedSaved_SinceTheGrantsHoldIt()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        var revision = s.ReadProxyConfig()!.Policy.Revision;
        // A directory where proxy.json's temporary file goes: the write fails, after the grants are written.
        Directory.CreateDirectory(Path.Combine(s.ProxyConfigDir, "proxy.json.tmp", "in-the-way"));

        var failed = Assert.IsType<AclUpdateResult.Failed>(Grant(host, s, "granted.example", GrantKind.Allow));

        Assert.True(failed.Written);
        Assert.StartsWith("its proxy.json couldn't be written: ", failed.Reason, StringComparison.Ordinal);
        Assert.Equal("the grant is saved: it applies once pen allow or pen deny next updates the session",
            failed.Hint);
        Assert.Equal(["granted.example"], s.ReadEgressGrants().Allow);
        Assert.Equal(revision, s.ReadProxyConfig()!.Policy.Revision);
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("deny")]
    public void AGrantSurvivesALaterAllowOrDeny(string command)
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var dir = t.Sub("repo");
        var project = Project.Resolve(dir, host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        Assert.IsType<AclUpdateResult.Applied>(Grant(host, s, "granted.example", GrantKind.Allow));
        Assert.IsType<AclUpdateResult.Applied>(Grant(host, s, "refused.example", GrantKind.Deny));

        var start = new StartDir(dir);
        CapturingStderr(() => Assert.Equal(0, command == "deny"
            ? new DenyCommand(host, start, RecipeCatalog.Embedded, TimeProvider.System)
                .Run(["pastebin.com"], global: false)
            : new AllowCommand(host, start, RecipeCatalog.Embedded, TimeProvider.System)
                .Run(["typed.example"], global: false)));

        var policy = s.ReadEgress();
        Assert.Contains("granted.example", policy.NamedAllow);
        Assert.Contains("refused.example", policy.Deny);
        Assert.Equal(command == "deny", policy.Deny.Contains("pastebin.com"));
        Assert.Equal(command == "allow", policy.NamedAllow.Contains("typed.example"));
        Assert.Contains("granted.example", ReceivedPolicies(t)[^1]);
    }

    [Fact]
    public void AConfigDenyBeatsASessionAllow()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var dir = t.Sub("repo");
        var project = Project.Resolve(dir, host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");
        Assert.IsType<AclUpdateResult.Applied>(Grant(host, s, "api.example.com", GrantKind.Allow));

        CapturingStderr(() => Assert.Equal(0,
            new DenyCommand(host, new StartDir(dir), RecipeCatalog.Embedded, TimeProvider.System)
                .Run([".example.com"], global: false)));

        var policy = s.ReadEgress();
        Assert.Contains("api.example.com", policy.NamedAllow);
        Assert.Equal(EgressDecision.Denied, policy.Decide("api.example.com"));
    }

    [Theory]
    [InlineData(".example.com")]
    [InlineData("*")]
    [InlineData("Example.com")]
    [InlineData("example")]
    [InlineData("10.0.0.1")]
    [InlineData("evil.example\n")]
    [InlineData("evil\u001b[31m.example")]
    [InlineData("")]
    public void Grant_RefusesAHostThatIsntOneExactDomain_WritingNothing(string name)
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        var before = File.ReadAllText(s.ProxyConfigPath);
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");

        var failed = Assert.IsType<AclUpdateResult.Failed>(Grant(host, s, name, GrantKind.Allow));
        Assert.Contains("isn't one host's domain name", failed.Reason);
        Assert.DoesNotContain('\u001b', failed.Reason);
        Assert.DoesNotContain('\n', failed.Reason);
        Assert.False(File.Exists(s.EgressGrantsFile));
        Assert.False(File.Exists(s.AclLockFile));
        Assert.Equal(before, File.ReadAllText(s.ProxyConfigPath));
        Assert.Equal(0, CountControlCalls(t));
    }

    [Fact]
    public void Grant_WithABrokenConfig_LeavesTheGrantsAsTheyWere()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "allow = [\n");
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        using var fake = new FakeDocker(t, FakeDocker.ServingProxyControl + "exit 1\n");

        Assert.IsType<AclUpdateResult.Failed>(Grant(host, s, "granted.example", GrantKind.Allow));
        Assert.False(File.Exists(s.EgressGrantsFile));
        Assert.Equal(0, CountControlCalls(t));
    }

    [Fact]
    public void ListingsShowEachRunningSessionsGrants_AfterWhatTheyListNow()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        using var _ = l;
        s.WriteEgressGrants(new(["granted.example"], ["refused.example"]));
        var (quiet, quietLock) = Running(t, host, project, id: "22222222");
        using var __ = quietLock;
        var context = new ProjectContext(host, project, UserConfiguration.Empty,
            ConfigParser.ParseProject("deny = [\"pastebin.com\"]\n", "p", RecipeCatalog.Embedded));

        var allow = new AllowCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System);
        var (allowOut, allowErr) = Capturing(() => allow.ListBlocked(context));
        Assert.Equal(
            "pen: nothing blocked in this project's sessions (last 7 days) that isn't allowed now\n", allowErr);
        Assert.Equal($"ALLOWED IN THE RUNNING SESSION {s.ComposeProject.ToUpperInvariant()} ALONE, UNTIL IT ENDS:\n" +
            "  granted.example\n", allowOut);

        var deny = new DenyCommand(host, new StartDir(null), RecipeCatalog.Embedded, TimeProvider.System);
        var (denyOut, denyErr) = Capturing(() => deny.List(context));
        Assert.Equal("", denyErr);
        var lines = denyOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("DENIED (DENY WINS OVER EVERY ALLOW):", lines[0]);
        Assert.StartsWith("  pastebin.com ", lines[1]);
        Assert.Equal(
            $"DENIED IN THE RUNNING SESSION {s.ComposeProject.ToUpperInvariant()} ALONE, UNTIL IT ENDS:", lines[^2]);
        Assert.Equal("  refused.example", lines[^1]);

        // With no grants, what they print is as before.
        File.Delete(s.EgressGrantsFile);
        var (noneOut, _) = Capturing(() => allow.ListBlocked(context));
        Assert.Equal("", noneOut);
    }

    [Fact]
    public void ASessionsEndLeavesNoGrantsBehind()
    {
        using var t = new TempDir();
        var host = t.Host();
        var project = Project.Resolve(t.Sub("repo"), host);
        var (s, l) = Running(t, host, project);
        l.Dispose();
        s.WriteEgressGrants(new(["granted.example"], []));
        SessionFiles.Delete(s);
        Assert.False(File.Exists(s.EgressGrantsFile));
    }

    private static (string Stdout, string Stderr) Capturing(Func<int> action)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        var (capturedOut, capturedErr) = (new StringWriter(), new StringWriter());
        Console.SetOut(capturedOut);
        Console.SetError(capturedErr);
        try { action(); }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
        return (capturedOut.ToString(), capturedErr.ToString());
    }
}

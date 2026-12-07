namespace Pen.Tests;

public class AllowlistTests
{
    [Fact]
    public void TheDefaultListIsValidAndAlreadyMerged()
    {
        var list = Allowlist.ParseList(Embedded.ReadText("proxy/allowlist.txt")).ToList();
        Assert.NotEmpty(list);
        Assert.All(list, d => Assert.True(EgressDomains.IsValidDomain(d), d));
        Assert.Equal(list, EgressDomains.Merge(list));
    }

    [Fact]
    public void BlockedHostsFromTheProxyLog()
    {
        string[] log =
        [
            "2026-11-06T10:00:00Z 172.20.0.3 TCP_TUNNEL/200 CONNECT github.com:443 140.82.112.3",
            "2026-11-06T10:00:01Z 172.20.0.3 TCP_DENIED/403 CONNECT example.com:443 -",
            "2026-11-06T10:00:02Z 172.20.0.3 TCP_DENIED/403 GET http://foo.io/path?x=1 -",
            "2026-11-06T10:00:03Z 172.20.0.3 TCP_DENIED/403 CONNECT Example.com:443 -",
            "2026-11-06T10:00:04Z 172.20.0.3 TCP_DENIED/403 CONNECT 140.82.112.3:443 -",
            "2026-11-06T10:00:05Z 172.20.0.3 TCP_DENIED/403 CONNECT [2001:db8::1]:443 -",
            "garbage",
            "",
        ];
        Assert.Equal(["example.com", "foo.io", "140.82.112.3", "2001:db8::1"], Allowlist.FindBlockedHosts(log));
    }

    [Fact]
    public void BlockedLine()
    {
        Assert.Null(Allowlist.FormatBlockedLine([]));
        Assert.Equal("blocked: foo.com, bar.io, 1.2.3.4 → pen allow foo.com bar.io (add --global for all projects)",
            Allowlist.FormatBlockedLine(["foo.com", "bar.io", "1.2.3.4"]));
        Assert.Equal("blocked: 1.2.3.4", Allowlist.FormatBlockedLine(["1.2.3.4"]));
    }

    [Fact]
    public void BlockedLine_ShowsTheLatestFew_AndCountsTheRest()
    {
        var hosts = Enumerable.Range(0, 5000).Select(i => $"h{i}.example").ToList();
        var shown = Enumerable.Range(4980, 20).Select(i => $"h{i}.example").ToList();
        Assert.Equal($"blocked: {string.Join(", ", shown)} and 4980 more (pen allow lists the latest) → pen allow {string.Join(' ', shown)} (add --global for all projects)",
            Allowlist.FormatBlockedLine(hosts));
        Assert.DoesNotContain("h4979.example", Allowlist.FormatBlockedLine(hosts));
    }

    [Fact]
    public void BlockedLine_CutsALongHostShort()
    {
        var line = Allowlist.FormatBlockedLine([new string('a', 5000) + ".example"])!;
        Assert.True(line.Length < 200);
        Assert.Contains("…", line);
        Assert.DoesNotContain("pen allow", line);
    }

    [Fact]
    public void MergeDeny_AppendsTheUsersAndTheProjects()
    {
        var user = ConfigParser.ParseUser("deny = [\"gist.github.com\", \".evil.example\"]", "~/.config/pen/config.toml",
            RecipeCatalog.Embedded);
        var project = ConfigParser.ParseProject("deny = [\"a.evil.example\", \"Pastebin.com\", \"gist.github.com\"]",
            ".pen/config.toml", RecipeCatalog.Embedded);
        Assert.Equal(["gist.github.com", ".evil.example", "pastebin.com"], Allowlist.MergeDeny(user, project));
        Assert.Empty(Allowlist.MergeDeny(UserConfiguration.Empty, ProjectConfiguration.Empty));
    }

    [Fact]
    public void RenderFiles_WithoutTheStar()
    {
        var files = Allowlist.RenderFiles(EgressDomains.Merge(["github.com", ".nuget.org"]), open: false, []);
        Assert.Equal("github.com\n.nuget.org\n", files.AllowlistText);
        Assert.Equal("", files.DenylistText);
        Assert.Equal("", files.OpenEgressText);
        // The allowlist is rendered as it always was.
        Assert.Equal(Allowlist.Render(["github.com", ".nuget.org"]), files.AllowlistText);
    }

    [Fact]
    public void RenderFiles_WithDenyEntries()
    {
        var files = Allowlist.RenderFiles(EgressDomains.Merge([".github.com"]), open: false,
            EgressDomains.Merge(["gist.github.com"], ["Pastebin.com", "gist.github.com"]));
        Assert.Equal(".github.com\n", files.AllowlistText);
        Assert.Equal("gist.github.com\npastebin.com\n", files.DenylistText);
        Assert.Equal("", files.OpenEgressText);
    }

    [Fact]
    public void RenderFiles_RejectsTheStarInDeny() =>
        Assert.Throws<ArgumentException>(() => Allowlist.RenderFiles(["github.com"], open: false, ["*"]));

    [Fact]
    public void RenderFiles_RejectsTheStarInTheNamedList()
    {
        // A collapsed merge passed by mistake would otherwise drop every named domain, or write "*" as one.
        Assert.Throws<ArgumentException>(() => Allowlist.RenderFiles(EgressDomains.Merge(["github.com", "*"]), true, []));
        Assert.Throws<ArgumentException>(() => Allowlist.RenderFiles(["github.com", " * "], true, []));
    }

    [Fact]
    public void RenderFiles_WithTheStar_OpensEgressAndKeepsTheNamedDomains()
    {
        // A domain allowed by name reaches a private address that open egress doesn't, so it stays listed.
        IEnumerable<string>[] sources = [["github.com", "127.0.0.1.nip.io"], ["*"]];
        var files = Allowlist.RenderFiles(EgressDomains.MergeNamed(sources), EgressDomains.Merge(sources).Contains("*"),
            EgressDomains.Merge(["gist.github.com"]));
        Assert.Equal("github.com\n127.0.0.1.nip.io\n", files.AllowlistText);
        Assert.Equal("gist.github.com\n", files.DenylistText);
        Assert.Equal(".\n", files.OpenEgressText);
        Assert.DoesNotContain("*", files.AllowlistText + files.DenylistText + files.OpenEgressText);
    }

    [Fact]
    public void RenderFiles_WithOnlyTheStar_HasAnEmptyAllowlist()
    {
        var files = Allowlist.RenderFiles(EgressDomains.MergeNamed(["*"]), open: true, []);
        Assert.Equal("", files.AllowlistText);
        Assert.Equal(".\n", files.OpenEgressText);
    }

    [Fact]
    public void OpenEgress_IsReadBackFromWhatRenderFilesWrites()
    {
        Assert.True(Allowlist.IsOpenEgress(Allowlist.RenderFiles([], open: true, []).OpenEgressText));
        Assert.False(Allowlist.IsOpenEgress(Allowlist.RenderFiles(["github.com"], open: false, []).OpenEgressText));
        Assert.False(Allowlist.IsOpenEgress(""));
        Assert.False(Allowlist.IsOpenEgress("a^\n"));
    }

    private static EgressPolicy Policy(string[] allow, params string[] deny) =>
        EgressPolicyResolver.FromSources([allow], EgressDomains.Merge(deny), []);

    [Fact]
    public void BlockedLines_WithoutDenyOrTheStar_AreTheBlockedLineForWhatsNotAllowedNow()
    {
        string[] hosts = ["foo.com", "github.com", "1.2.3.4", "bar.io"];
        Assert.Equal([Allowlist.FormatBlockedLine(["foo.com", "1.2.3.4", "bar.io"])!],
            Allowlist.FormatBlockedLines(hosts, Policy(["github.com"])));
        Assert.Equal(["blocked: foo.com, 1.2.3.4, bar.io → pen allow foo.com bar.io (add --global for all projects)"],
            Allowlist.FormatBlockedLines(hosts, Policy(["github.com"])));
        Assert.Empty(Allowlist.FormatBlockedLines(["github.com"], Policy(["github.com"])));
        Assert.Empty(Allowlist.FormatBlockedLines([], Policy([])));
    }

    [Fact]
    public void BlockedLines_WithDeny_ListDeniedAndRawIpsApart_AndOfferPenAllowOnlyForTheRest()
    {
        var lines = Allowlist.FormatBlockedLines(
            ["gist.github.com", "foo.com", "1.2.3.4", "api.github.com", "2001:db8::1", "x.pastebin.com"],
            Policy([".github.com"], "gist.github.com", ".pastebin.com"));
        Assert.Equal(
        [
            "denied by config: gist.github.com, x.pastebin.com",
            "blocked (raw IP): 1.2.3.4, 2001:db8::1",
            "blocked: foo.com → pen allow foo.com (add --global for all projects)",
        ], lines);
    }

    [Fact]
    public void BlockedLines_DenyBeatsAnAllowForTheSameHost()
    {
        Assert.Equal(["denied by config: gist.github.com"],
            Allowlist.FormatBlockedLines(["gist.github.com"], Policy(["gist.github.com"], "gist.github.com")));
    }

    [Fact]
    public void BlockedLines_InOpenEgress_ABlockedNameIsGroupedWithRawIps_AndNothingGetsPenAllow()
    {
        var lines = Allowlist.FormatBlockedLines(
            ["host.docker.internal", "gist.github.com", "140.82.112.4", "[::1]", "nx.invalid"],
            Policy([EgressDomains.AnyDomain], "gist.github.com"));
        Assert.Equal(
        [
            "denied by config: gist.github.com",
            "blocked (raw IP, private address, unresolvable name, another port or blocked earlier): host.docker.internal, "
                + "140.82.112.4, [::1], nx.invalid",
        ], lines);
        Assert.DoesNotContain(lines, line => line.Contains("pen allow", StringComparison.Ordinal));
        Assert.Equal(["blocked (raw IP, private address, unresolvable name, another port or blocked earlier): localhost"],
            Allowlist.FormatBlockedLines(["localhost"], Policy([EgressDomains.AnyDomain])));
    }

    [Fact]
    public void BlockedLines_InOpenEgress_LeaveOutWhatsAllowedByNameNow()
    {
        // Allowed by name, it gets through now (a private address too); deny still beats it.
        var lines = Allowlist.FormatBlockedLines(
            ["127.0.0.1.nip.io", "a.internal.example", "localhost", "gist.github.com"],
            Policy([EgressDomains.AnyDomain, "127.0.0.1.nip.io", ".internal.example", "gist.github.com"], "gist.github.com"));
        Assert.Equal(
        [
            "denied by config: gist.github.com",
            "blocked (raw IP, private address, unresolvable name, another port or blocked earlier): localhost",
        ], lines);
        Assert.Empty(Allowlist.FormatBlockedLines(["127.0.0.1.nip.io"],
            Policy([EgressDomains.AnyDomain, "127.0.0.1.nip.io"])));
    }

    [Fact]
    public void BlockedLines_EachGroupShowsTheLatestFew()
    {
        var hosts = Enumerable.Range(0, 30).Select(i => $"h{i}.denied.example").ToList();
        var line = Assert.Single(Allowlist.FormatBlockedLines(hosts, Policy([], ".denied.example")));
        Assert.Equal("denied by config: " + string.Join(", ", Enumerable.Range(10, 20).Select(i => $"h{i}.denied.example"))
            + " and 10 more (pen allow lists the latest)", line);
    }

    [Fact]
    public void BlockedLines_SanitizeHosts()
    {
        var lines = Allowlist.FormatBlockedLines(["evil\u001b[2J.denied.example"], Policy([], ".denied.example"));
        Assert.DoesNotContain('\u001b', Assert.Single(lines));
    }

    // The session-start warnings about egress.

    private static IReadOnlyList<string> EgressWarnings(string user, string project, string[] deny,
        params (string Tool, IReadOnlyList<string> Domains)[] tools) =>
        Pen.Egress.EgressWarnings.Format(ConfigParser.ParseUser(user, "u", RecipeCatalog.Embedded), "~/.config/pen/config.toml",
            ConfigParser.ParseProject(project, "p", RecipeCatalog.Embedded), deny, tools);

    [Fact]
    public void EgressWarnings_OpenEgressNamesTheFilesWithTheStar()
    {
        Assert.Equal(["egress is open: any domain is allowed (allow = [\"*\"] in ~/.config/pen/config.toml)"],
            EgressWarnings("allow = [\"*\"]\n", "", []));
        Assert.Equal(["egress is open: any domain is allowed (allow = [\"*\"] in .pen/config.toml)"],
            EgressWarnings("", "allow = [\"github.com\", \"*\"]\n", []));
        Assert.Equal(["egress is open: any domain is allowed (allow = [\"*\"] in ~/.config/pen/config.toml and .pen/config.toml)"],
            EgressWarnings("allow = [\"*\"]\n", "allow = [\"*\"]\n", []));
        Assert.Empty(EgressWarnings("allow = [\".github.com\"]\n", "", ["gist.github.com"]));
    }

    [Fact]
    public void EgressWarnings_DenyUnderAToolsWildcardNamesTheDeniedEntry()
    {
        Assert.Equal(["deny covers api.anthropic.com, which claude needs"],
            EgressWarnings("", "", ["api.anthropic.com", "gist.github.com"],
                ("claude", [".anthropic.com", ".claude.ai"]), ("rust", ["index.crates.io"])));
    }

    [Fact]
    public void EgressWarnings_DenyOverAToolsDomainNamesTheToolsDomain_AndEveryToolThatNeedsIt()
    {
        Assert.Equal(["deny covers .anthropic.com, which claude and pi need", "deny covers index.crates.io, which rust needs"],
            EgressWarnings("", "", [".anthropic.com", ".crates.io"],
                ("claude", [".anthropic.com"]), ("pi", [".anthropic.com", ".openai.com"]), ("rust", ["index.crates.io"])));
        Assert.Equal(["deny covers .x.example, which a, b and c need"],
            EgressWarnings("", "", [".x.example"], ("a", [".x.example"]), ("b", [".x.example"]), ("c", [".x.example"])));
    }

    [Fact]
    public void EgressWarnings_NothingForADenyBesideAToolsDomain()
    {
        Assert.Empty(EgressWarnings("", "", ["anthropic.com.evil", "xapi.anthropic.com"], ("claude", ["api.anthropic.com"])));
    }
}

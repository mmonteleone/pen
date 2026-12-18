namespace Pen.Tests;

/// <summary>Each entry point takes its tools' domains from its own source; pen-test brings example.org.</summary>
public class EgressPolicyResolverTests
{
    private static readonly ToolSpec PenTest = new("pen-test", "1");

    private static UserConfiguration User(string toml) => ConfigParser.ParseUser(toml, "u", RecipeCatalog.Embedded);

    private static ProjectConfiguration ProjectConfig(string toml) => ConfigParser.ParseProject(toml, "p", RecipeCatalog.Embedded);

    [Fact]
    public void SessionStart_TakesTheToolsSelectedForTheSession_NotTheConfiguredOnes()
    {
        using var t = new TempDir();
        var host = t.Host();
        var project = Project.Resolve(t.Sub("repo"), host);
        var trust = TrustStore.For(host, project);

        var selected = EgressPolicyResolver.ForSessionStart(new ProjectContext(host, project, User(""), ProjectConfig("")),
            trust, [PenTest], RecipeCatalog.Embedded);
        Assert.Equal(["example.org"], selected.ToolDomains);
        Assert.Contains("example.org", selected.Allow);
        Assert.Contains("example.org", selected.NamedAllow);

        var configured = EgressPolicyResolver.ForSessionStart(
            new ProjectContext(host, project, User("tools = [\"pen-test\"]\n"), ProjectConfig("tools = [\"pen-test\"]\n")),
            trust, [], RecipeCatalog.Embedded);
        Assert.Empty(configured.ToolDomains);
        Assert.DoesNotContain("example.org", configured.Allow);
    }

    [Fact]
    public void SessionStart_LeavesOutAProjectAllowDomainThatIsntApproved()
    {
        using var t = new TempDir();
        var host = t.Host();
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var trust = TrustStore.For(host, project).ApproveDomains(["approved.example"]);
        var config = ProjectConfig("allow = [\"approved.example\", \"unapproved.example\"]\n");

        var policy = EgressPolicyResolver.ForSessionStart(new ProjectContext(host, project, User(""), config), trust, [],
            RecipeCatalog.Embedded);
        Assert.Contains("approved.example", policy.Allow);
        Assert.DoesNotContain("unapproved.example", policy.Allow);
        Assert.DoesNotContain("unapproved.example", policy.NamedAllow);
    }

    [Fact]
    public void Listing_TakesTheUsersToolsAndOnlyApprovedProjectOnes()
    {
        using var t = new TempDir();
        var host = t.Host();
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);

        var users = EgressPolicyResolver.ForListing(new ProjectContext(host, project, User("tools = [\"pen-test\"]\n"), ProjectConfig("")),
            RecipeCatalog.Embedded);
        Assert.Equal(["example.org"], users.ToolDomains);
        Assert.Contains("example.org", users.NamedAllow);

        var unapproved = EgressPolicyResolver.ForListing(new ProjectContext(host, project, User(""), ProjectConfig("tools = [\"pen-test\"]\n")),
            RecipeCatalog.Embedded);
        Assert.Empty(unapproved.ToolDomains);
        Assert.DoesNotContain("example.org", unapproved.Allow);

        TrustStore.For(host, project).Approve(new TrustRequest([], false, null, null, null) { Tools = [new(PenTest, true, ["example.org"])] });
        var approved = EgressPolicyResolver.ForListing(new ProjectContext(host, project, User(""), ProjectConfig("tools = [\"pen-test\"]\n")),
            RecipeCatalog.Embedded);
        Assert.Equal(["example.org"], approved.ToolDomains);
        Assert.Contains("example.org", approved.NamedAllow);
    }

    [Fact]
    public void RunningSession_TakesTheToolDomainsItRecorded_NotTheConfiguredTools()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "tools = [\"pen-test\"]\ndeny = [\"pastebin.com\"]\n");
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var s = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", "12345678"));
        s.WriteTools([PenTest], ["recorded.example"]);

        var policy = EgressPolicyResolver.ForRunningSession(host, s, project.Dir, RecipeCatalog.Embedded);
        Assert.Equal(["recorded.example"], policy.ToolDomains);
        Assert.Contains("recorded.example", policy.NamedAllow);
        Assert.DoesNotContain("example.org", policy.Allow);
        Assert.Equal(["pastebin.com"], policy.Deny);
    }

    [Fact]
    public void RunningSession_LeavesOutAToolDomainsLineThatIsntADomain()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var s = new SessionDir(project.Key, t.Sub("home", ".local", "state", "pen", project.Key, "sessions", "12345678"));
        s.WriteTools([PenTest], ["recorded.example", "a$b.example", ""]);

        var policy = EgressPolicyResolver.ForRunningSession(host, s, project.Dir, RecipeCatalog.Embedded);
        Assert.Equal(["recorded.example"], policy.ToolDomains);
    }

    [Fact]
    public void AStarInAllowMakesTheMergedListJustTheStar_AndTheNamedListKeepsTheRest()
    {
        using var t = new TempDir();
        var host = t.Host();
        var project = Project.Resolve(t.Sub("repo"), host);
        var policy = EgressPolicyResolver.ForSessionStart(
            new ProjectContext(host, project, User("allow = [\"*\", \"typed.example\"]\n"), ProjectConfig("")),
            TrustStore.For(host, project), [], RecipeCatalog.Embedded);
        Assert.Equal(["*"], policy.Allow);
        Assert.Contains("typed.example", policy.NamedAllow);
        Assert.Contains("github.com", policy.NamedAllow);
        Assert.DoesNotContain("*", policy.NamedAllow);
    }

    private static SessionDir GrantedSession(TempDir t, HostEnv host, Project project)
    {
        ProjectRuntime.EnsureRuntimeDir(host, project);
        return new SessionDir(project.Key,
            t.Sub("home", ".local", "state", "pen", project.Key, "sessions", "12345678"));
    }

    [Fact]
    public void RunningSession_TakesItsOwnGrants_AndAnyDenyBeatsItsAllow()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "deny = [\".config-denied.example\"]\n");
        var project = Project.Resolve(t.Sub("repo"), host);
        var s = GrantedSession(t, host, project);
        s.WriteEgressGrants(new(
            ["granted.example", "api.config-denied.example", "both.example"],
            ["both.example", "session-denied.example"]));

        var policy = EgressPolicyResolver.ForRunningSession(host, s, project.Dir, RecipeCatalog.Embedded);
        Assert.Contains("granted.example", policy.NamedAllow);
        Assert.Equal(EgressDecision.AllowedByName, policy.Decide("granted.example"));
        // Deny wins: the config's over the session's allow, and the session's own over its allow.
        Assert.Equal(EgressDecision.Denied, policy.Decide("api.config-denied.example"));
        Assert.Equal(EgressDecision.Denied, policy.Decide("both.example"));
        Assert.Equal(EgressDecision.Denied, policy.Decide("session-denied.example"));
        Assert.Equal([".config-denied.example", "both.example", "session-denied.example"], policy.Deny);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"allow\":[\"a.example\"]}")]
    [InlineData("{\"allow\":[\"a.example\"],\"deny\":[1]}")]
    [InlineData("{\"allow\":[\"a.example\"],\"deny\":[],\"more\":[]}")]
    [InlineData("{\"allow\":null,\"deny\":[]}")]
    public void RunningSession_TakesNothingFromADamagedGrantsFile(string json)
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var s = GrantedSession(t, host, project);
        File.WriteAllText(s.EgressGrantsFile, json);

        Assert.Equal(EgressGrants.None, s.ReadEgressGrants());
        var policy = EgressPolicyResolver.ForRunningSession(host, s, project.Dir, RecipeCatalog.Embedded);
        Assert.DoesNotContain("a.example", policy.NamedAllow);
    }

    [Fact]
    public void RunningSession_LeavesOutEachGrantThatIsntOneExactHost()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        var project = Project.Resolve(t.Sub("repo"), host);
        var s = GrantedSession(t, host, project);
        File.WriteAllText(s.EgressGrantsFile,
            "{\"allow\":[\"*\",\".wild.example\",\"Upper.example\",\"10.0.0.1\"," +
            "\"evil\\n.example\",\"\",null,\"ok.example\"]," +
            "\"deny\":[\".github.com\",\"*\",null,\"no-dot\"]}");

        Assert.Equal(new EgressGrants(["ok.example"], []), s.ReadEgressGrants(), GrantsComparer.Instance);
        var policy = EgressPolicyResolver.ForRunningSession(host, s, project.Dir, RecipeCatalog.Embedded);
        Assert.False(policy.IsOpen);
        Assert.Contains("ok.example", policy.NamedAllow);
        Assert.DoesNotContain(".wild.example", policy.NamedAllow);
        Assert.Empty(policy.Deny);
    }

    /// <summary>Compares grants by their lists' contents.</summary>
    private sealed class GrantsComparer : IEqualityComparer<EgressGrants>
    {
        public static GrantsComparer Instance { get; } = new();

        public bool Equals(EgressGrants? x, EgressGrants? y) =>
            x is not null && y is not null && x.Allow.SequenceEqual(y.Allow) && x.Deny.SequenceEqual(y.Deny);

        public int GetHashCode(EgressGrants obj) => obj.Allow.Count;
    }
}

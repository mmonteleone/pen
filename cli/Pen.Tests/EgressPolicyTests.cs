namespace Pen.Tests;

public class EgressPolicyTests
{
    private static EgressPolicy Policy(string[] allow, params string[] deny) =>
        EgressPolicyResolver.FromSources([allow], EgressDomains.Merge(deny), []);

    [Theory]
    [InlineData("x.com", "x.com", true)]
    [InlineData(".x.com", "x.com", true)]
    [InlineData(".x.com", ".x.com", true)]
    [InlineData(".x.com", "a.b.x.com", true)]
    [InlineData(".x.com", ".a.x.com", true)]
    [InlineData(".x.com", "badx.com", false)]
    [InlineData("x.com", ".x.com", false)]
    [InlineData("x.com", "a.x.com", false)]
    [InlineData("a.x.com", "x.com", false)]
    [InlineData(".x.com", "1.2.3.4", false)]
    [InlineData(".x.com", "com", false)]
    [InlineData(".x.com", "", false)]
    public void CoverageByADomainOrWildcard(string entry, string name, bool covered) =>
        Assert.Equal(covered, new DomainSet([entry]).Covers(name));

    [Fact]
    public void ADomainSetHoldsOnlyDomains()
    {
        Assert.Throws<ArgumentException>(() => new DomainSet(["*"]));
        Assert.Throws<ArgumentException>(() => new DomainSet(["GitHub.com"]));
        Assert.Throws<ArgumentException>(() => new DomainSet(["github.com."]));
        Assert.Throws<ArgumentException>(() => new DomainSet(["1.2.3.4"]));
        Assert.Throws<ArgumentException>(() => new EgressPolicy(["localhost"], false, [], []));
        Assert.Throws<ArgumentException>(() => new EgressPolicy([], true, ["*"], []));
    }

    [Theory]
    [InlineData("github.com", nameof(EgressDecision.AllowedByName))]
    [InlineData("api.github.com", nameof(EgressDecision.AllowedByName))]
    [InlineData("GIST.GitHub.COM.", nameof(EgressDecision.Denied))]
    [InlineData("gist.github.com.", nameof(EgressDecision.Denied))]
    [InlineData("a.gist.github.com", nameof(EgressDecision.AllowedByName))]
    [InlineData("pastebin.com", nameof(EgressDecision.Denied))]
    [InlineData("example.com", nameof(EgressDecision.NotAllowed))]
    [InlineData("notgithub.com", nameof(EgressDecision.NotAllowed))]
    [InlineData("140.82.112.4", nameof(EgressDecision.IpLiteral))]
    [InlineData("0x8c.0x52.0x70.0x04", nameof(EgressDecision.IpLiteral))]
    [InlineData("[2606:4700:4700::1111]", nameof(EgressDecision.IpLiteral))]
    [InlineData("github.com..", nameof(EgressDecision.InvalidName))]
    [InlineData("", nameof(EgressDecision.InvalidName))]
    [InlineData("*", nameof(EgressDecision.InvalidName))]
    public void WithoutTheStar_DenyBeatsTheNamedAllowList_AndNothingElseGetsThrough(string host, string decision)
    {
        var policy = Policy([".github.com"], "gist.github.com", "pastebin.com");
        Assert.False(policy.IsOpen);
        Assert.Equal(Enum.Parse<EgressDecision>(decision), policy.Decide(host));
    }

    [Theory]
    [InlineData("example.org", nameof(EgressDecision.AllowedByOpenEgress))]
    [InlineData("EXAMPLE.org.", nameof(EgressDecision.AllowedByOpenEgress))]
    [InlineData("localhost", nameof(EgressDecision.AllowedByOpenEgress))]
    [InlineData("proxy", nameof(EgressDecision.AllowedByOpenEgress))]
    [InlineData("pen-unresolvable.invalid", nameof(EgressDecision.AllowedByOpenEgress))]
    [InlineData("127.0.0.2.nip.io", nameof(EgressDecision.AllowedByOpenEgress))]
    [InlineData("127.0.0.1.nip.io", nameof(EgressDecision.AllowedByName))]
    [InlineData("a.internal.example", nameof(EgressDecision.AllowedByName))]
    [InlineData("gist.github.com", nameof(EgressDecision.Denied))]
    [InlineData("GIST.GitHub.COM", nameof(EgressDecision.Denied))]
    [InlineData("gist.github.com.", nameof(EgressDecision.Denied))]
    [InlineData("a.evil.example", nameof(EgressDecision.Denied))]
    [InlineData("evil.example", nameof(EgressDecision.Denied))]
    [InlineData("education.github.com", nameof(EgressDecision.AllowedByOpenEgress))]
    [InlineData("140.82.112.4", nameof(EgressDecision.IpLiteral))]
    [InlineData("0x8c.0x52.0x70.0x04", nameof(EgressDecision.IpLiteral))]
    [InlineData("2354212868", nameof(EgressDecision.IpLiteral))]
    [InlineData("127.1", nameof(EgressDecision.IpLiteral))]
    [InlineData("017700000001", nameof(EgressDecision.IpLiteral))]
    [InlineData("[2606:4700:4700::1111]", nameof(EgressDecision.IpLiteral))]
    [InlineData("::1", nameof(EgressDecision.IpLiteral))]
    [InlineData("*", nameof(EgressDecision.InvalidName))]
    public void WithTheStar_DenyStillWins_NamedDomainsStayApart_AndAddressesNeverGetThrough(
        string host, string decision)
    {
        var policy = Policy(["*", "127.0.0.1.nip.io", ".internal.example"], "gist.github.com", ".evil.example");
        Assert.True(policy.IsOpen);
        Assert.Equal(["*"], policy.Allow);
        Assert.Equal(["127.0.0.1.nip.io", ".internal.example"], policy.NamedAllow);
        Assert.Equal(Enum.Parse<EgressDecision>(decision), policy.Decide(host));
    }

    [Fact]
    public void DecideName_TakesWhatNormalizeGives()
    {
        var policy = Policy([".github.com"], "gist.github.com");
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        Assert.Equal(HostForm.Name, EgressHost.Normalize("Gist.GitHub.com.", name, out var length));
        Assert.Equal(EgressDecision.Denied, policy.DecideName(name[..length]));
        Assert.Equal(EgressDecision.AllowedByName, policy.DecideName("api.github.com"));
    }

    [Fact]
    public void ThePolicyKeepsItsOwnCopies()
    {
        List<string> named = ["github.com"];
        List<string> deny = ["gist.github.com"];
        var policy = new EgressPolicy(named, open: false, deny, ["github.com"]);
        named.Add("example.com");
        deny.Clear();
        Assert.Equal(["github.com"], policy.NamedAllow);
        Assert.Equal(EgressDecision.NotAllowed, policy.Decide("example.com"));
        Assert.Equal(EgressDecision.Denied, policy.Decide("gist.github.com"));
        Assert.Equal(["github.com"], policy.ToolDomains);
    }

    [Fact]
    public void DecidingOnAKnownHostAllocatesNothing()
    {
        var policy = Policy([.. Enumerable.Range(0, 500).Select(i => $"h{i}.example.com"), ".github.com"],
            [.. Enumerable.Range(0, 500).Select(i => $"d{i}.example.org"), "gist.github.com"]);
        string[] hosts = ["Codeload.GitHub.com.", "a.b.c.d.github.com", "gist.github.com", "h499.example.com",
            "d3.example.org", "unknown.example.net", "140.82.112.4", "[::1]", "bad..name"];

        // Any JIT or tier-up work on this thread can allocate once, so a steady state must show zero in some attempt.
        var least = long.MaxValue;
        for (var attempt = 0; attempt < 10 && least != 0; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
            {
                foreach (var host in hosts)
                    policy.Decide(host);
            }
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, least);
    }
}

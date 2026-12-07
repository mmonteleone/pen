namespace Pen.Tests;

public class EgressDomainsTests
{
    [Fact]
    public void MergeKeepsOrderAndDropsDuplicates() =>
        Assert.Equal(["a.com", "b.com", "c.com"], EgressDomains.Merge(["a.com", "b.com"], ["B.com", "c.com"], ["a.com"]));

    [Fact]
    public void MergeDropsEntriesAWildcardCovers()
    {
        var merged = EgressDomains.Merge(
            ["github.com", "api.github.com", "codeload.github.com", "nuget.org"],
            [".github.com"],
            [".api.github.com", ".nuget.org", "notgithub.com"]);
        Assert.Equal([".github.com", ".nuget.org", "notgithub.com"], merged);
    }

    [Fact]
    public void ADomainEndingLikeAWildcardWithoutADotIsKept() =>
        Assert.Equal([".hub.com", "github.com"], EgressDomains.Merge([".hub.com", "github.com"]));

    [Fact]
    public void MergeCollapsesToTheStar_WhenAnySourceHasIt()
    {
        Assert.Equal(["*"], EgressDomains.Merge(["github.com", ".nuget.org"], ["a.com", "*"], ["b.com"]));
        Assert.Equal(["*"], EgressDomains.Merge(["*"]));
        Assert.Equal(["*"], EgressDomains.Merge([], [" * "]));
        Assert.Equal(["a.com", ".b.com"], EgressDomains.Merge(["a.com", ".b.com", "x.b.com"]));
    }

    [Fact]
    public void MergeNamed_LeavesOutTheStar_AndKeepsWhatItWouldHaveSwallowed()
    {
        IEnumerable<string>[] sources = [["github.com", ".nuget.org"], ["a.com", " * "], ["api.nuget.org", "B.com"]];
        Assert.Equal(["*"], EgressDomains.Merge(sources));
        Assert.Equal(["github.com", ".nuget.org", "a.com", "b.com"], EgressDomains.MergeNamed(sources));
        Assert.Empty(EgressDomains.MergeNamed(["*"]));
        Assert.Equal(EgressDomains.Merge(["x.com", ".y.com", "a.y.com"]),
            EgressDomains.MergeNamed(["x.com", ".y.com", "a.y.com"]));
    }

    [Theory]
    [InlineData("example.com", true)]
    [InlineData(".example.com", true)]
    [InlineData("a-b.c.example.co.uk", true)]
    [InlineData("xn--bcher-kva.example", true)]
    [InlineData("1.example.com", true)]
    [InlineData("0xg.example", true)]
    [InlineData("localhost", false)]
    [InlineData(".com", false)]
    [InlineData("-a.com", false)]
    [InlineData("a..com", false)]
    [InlineData("a.com.", false)]
    [InlineData("1.2.3.4", false)]
    [InlineData(".1.2.3.4", false)]
    [InlineData("1.2.3.4.5", false)]
    [InlineData("0x7f.1", false)]
    [InlineData("0xa.0xb", false)]
    // The proxy refuses these as addresses, so they could never be allowed or denied as names.
    [InlineData("0x.1", false)]
    [InlineData("1.0x", false)]
    [InlineData("0x100000000.1", false)]
    [InlineData("example.com:443", false)]
    [InlineData("*.example.com", false)]
    [InlineData("under_score.example.com", false)]
    [InlineData("Example.com", false)] // callers lowercase first
    public void IsValidDomain(string d, bool valid) => Assert.Equal(valid, EgressDomains.IsValidDomain(d));

    [Fact]
    public void IsValidDomain_TakesNamesAsLongAsDnsDoes_AndTheirWildcards()
    {
        var name = string.Join('.', Enumerable.Repeat(new string('a', 63), 3)) + "." + new string('b', 61);
        Assert.Equal(EgressHost.MaxLength, name.Length);
        Assert.True(EgressDomains.IsValidDomain(name));
        Assert.True(EgressDomains.IsValidDomain("." + name));
        Assert.False(EgressDomains.IsValidDomain(name + "b"));
        Assert.False(EgressDomains.IsValidDomain("." + name + "b"));
    }

    [Theory]
    [InlineData("*", true)]
    [InlineData("example.com", true)]
    [InlineData(".example.com", true)]
    [InlineData(".", false)]
    [InlineData(".com", false)]
    [InlineData("*.example.com", false)]
    [InlineData("**", false)]
    [InlineData(" *", false)]
    [InlineData("1.2.3.4", false)]
    public void IsValidAllowEntry(string entry, bool valid) => Assert.Equal(valid, EgressDomains.IsValidAllowEntry(entry));

    [Fact]
    public void IsValidDomain_StillRejectsTheStar()
    {
        Assert.False(EgressDomains.IsValidDomain("*"));
        Assert.False(EgressDomains.IsValidDomain("."));
        Assert.False(EgressDomains.IsValidDomain("**"));
    }

    [Theory]
    [InlineData("gist.github.com", "gist.github.com", nameof(DenyCoverage.All))]
    [InlineData(".github.com", "gist.github.com", nameof(DenyCoverage.All))]
    [InlineData(".github.com", ".github.com", nameof(DenyCoverage.All))]
    [InlineData(".github.com", ".api.github.com", nameof(DenyCoverage.All))]
    [InlineData(".github.com", "github.com", nameof(DenyCoverage.All))]
    [InlineData("gist.github.com", ".github.com", nameof(DenyCoverage.Part))]
    [InlineData(".a.github.com", ".github.com", nameof(DenyCoverage.Part))]
    [InlineData("github.com", ".github.com", nameof(DenyCoverage.Part))]
    [InlineData("gist.github.com", "*", nameof(DenyCoverage.Part))]
    [InlineData("gist.github.com", "github.com", nameof(DenyCoverage.None))]
    [InlineData("github.com", "gist.github.com", nameof(DenyCoverage.None))]
    [InlineData(".hub.com", "github.com", nameof(DenyCoverage.None))]
    [InlineData("anthropic.com.evil", "api.anthropic.com", nameof(DenyCoverage.None))]
    public void FindDenyCoverage(string denied, string domain, string coverage) =>
        Assert.Equal(Enum.Parse<DenyCoverage>(coverage), EgressDomains.FindDenyCoverage(denied, domain));

    [Theory]
    [InlineData("x.com", "x.com")]
    [InlineData(".x.com", "x.com")]
    [InlineData(".x.com", ".x.com")]
    [InlineData(".x.com", "a.b.x.com")]
    [InlineData(".x.com", ".a.x.com")]
    [InlineData(".x.com", "badx.com")]
    [InlineData("x.com", ".x.com")]
    [InlineData("x.com", "a.x.com")]
    [InlineData("a.x.com", "x.com")]
    public void FindDenyCoverage_AgreesWithADomainSetOfTheEntry(string entry, string name) =>
        Assert.Equal(new DomainSet([entry]).Covers(name),
            EgressDomains.FindDenyCoverage(entry, name) == DenyCoverage.All);
}

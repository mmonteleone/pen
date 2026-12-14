using System.Text;
using Pen.Proxy.Egress;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Tests;

public class EgressRulesTests
{
    private static readonly EgressPolicy Named = new(
        ["github.com", ".example.com", "intranet.corp.example.org"],
        open: false,
        ["gist.github.com", ".bad.example.com"],
        []);

    private static readonly EgressPolicy Open = new(
        ["intranet.corp.example.org"], open: true, ["gist.github.com", ".bad.example.com"], []);

    private static (EgressRuling Ruling, string Name) Rule(
        EgressPolicy policy, string host, int port = 443, int allowedPort = EgressRules.TunnelPort)
    {
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        var ruling = EgressRules.Rule(policy, Encoding.ASCII.GetBytes(host), port, allowedPort, name, out var length);
        return (ruling, new string(name[..length]));
    }

    [Theory]
    [InlineData("github.com", 80)]
    [InlineData("github.com", 8443)]
    [InlineData("127.0.0.1", 80)]
    [InlineData("gist.github.com", 22)]
    public void RefusesEveryPortButHttpsFirst(string host, int port)
    {
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.Port), Rule(Named, host, port).Ruling);
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.Port), Rule(Open, host, port).Ruling);
    }

    [Theory]
    [InlineData("github.com", 443)]
    [InlineData("github.com", 8080)]
    [InlineData("gist.github.com", 22)]
    public void RefusesEveryPortButHttpFirst_ForPlainHttp(string host, int port)
    {
        Assert.Equal(
            new(EgressRoute.Refuse, EgressReason.Port), Rule(Named, host, port, EgressRules.HttpPort).Ruling);
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.Port), Rule(Open, host, port, EgressRules.HttpPort).Ruling);
    }

    [Fact]
    public void RulesOnPlainHttpToPort80AsOnATunnel()
    {
        Assert.Equal(
            new(EgressRoute.AnyAddress, EgressReason.NamedAllow), Rule(Named, "GitHub.com.", 80, 80).Ruling);
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.Denied), Rule(Open, "gist.github.com", 80, 80).Ruling);
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.IpLiteral), Rule(Open, "127.0.0.1", 80, 80).Ruling);
        Assert.Equal(
            new(EgressRoute.PublicAddresses, EgressReason.OpenEgress), Rule(Open, "pypi.org", 80, 80).Ruling);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("2130706433")]
    [InlineData("0x7f.1")]
    [InlineData("017700000001")]
    [InlineData("127.1")]
    [InlineData("0x7F000001")]
    [InlineData("1.2.3.4.")]
    [InlineData("[::1]")]
    [InlineData("::1")]
    [InlineData("[::ffff:127.0.0.1]")]
    public void RefusesIpLiteralsInEveryForm(string host)
    {
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.IpLiteral), Rule(Named, host).Ruling);
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.IpLiteral), Rule(Open, host).Ruling);
    }

    [Fact]
    public void RefusesAnOverlongIpv6LiteralAsAnIpLiteral() =>
        Assert.Equal(EgressReason.IpLiteral, Rule(Open, "[" + new string('1', 300) + "::]").Ruling.Reason);

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("a..b")]
    [InlineData("exa*mple.com")]
    [InlineData("example.com..")]
    [InlineData("%65xample.com")]
    public void RefusesWhatIsntAName(string host) =>
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.InvalidName), Rule(Open, host).Ruling);

    [Fact]
    public void RefusesAnOverlongName() =>
        Assert.Equal(EgressReason.InvalidName, Rule(Open, new string('a', 300) + ".com").Ruling.Reason);

    [Theory]
    [InlineData("gist.github.com")]
    [InlineData("GIST.GitHub.COM.")]
    [InlineData("x.bad.example.com")]
    [InlineData("bad.example.com")]
    public void DenyBeatsEveryAllow(string host)
    {
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.Denied), Rule(Named, host).Ruling);
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.Denied), Rule(Open, host).Ruling);
    }

    [Theory]
    [InlineData("github.com", "github.com")]
    [InlineData("GitHub.COM.", "github.com")]
    [InlineData("example.com", "example.com")]
    [InlineData("a.b.example.com", "a.b.example.com")]
    public void AllowsNamedHostsToAnyAddress(string host, string name)
    {
        var (ruling, normalized) = Rule(Named, host);

        Assert.Equal(new(EgressRoute.AnyAddress, EgressReason.NamedAllow), ruling);
        Assert.Equal(name, normalized);
    }

    [Fact]
    public void AllowsNamedHostsToAnyAddressInOpenEgressToo() =>
        Assert.Equal(
            new(EgressRoute.AnyAddress, EgressReason.NamedAllow), Rule(Open, "intranet.corp.example.org").Ruling);

    [Theory]
    [InlineData("pypi.org")]
    [InlineData("api.github.com")]
    [InlineData("localhost")]
    public void LetsOpenEgressReachOnlyPublicAddresses(string host) =>
        Assert.Equal(new(EgressRoute.PublicAddresses, EgressReason.OpenEgress), Rule(Open, host).Ruling);

    [Theory]
    [InlineData("pypi.org")]
    [InlineData("api.github.com")]
    [InlineData("github.com.evil.net")]
    public void RefusesTheRest(string host) =>
        Assert.Equal(new(EgressRoute.Refuse, EgressReason.NotAllowed), Rule(Named, host).Ruling);

    [Fact]
    public void ReportsTheNormalizedNameWhateverTheRuling()
    {
        Assert.Equal("github.com", Rule(Named, "GitHub.com.", port: 80).Name);
        Assert.Equal("pypi.org", Rule(Named, "PyPI.org").Name);
        Assert.Equal("", Rule(Named, "127.0.0.1").Name);
    }
}

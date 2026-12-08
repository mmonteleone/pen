namespace Pen.Tests;

public class EgressHostTests
{
    private static (HostForm Form, string Name) Normalize(string host)
    {
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        var form = EgressHost.Normalize(host, name, out var length);
        return (form, name[..length].ToString());
    }

    [Theory]
    [InlineData("github.com", "github.com")]
    [InlineData("GIST.GitHub.COM", "gist.github.com")]
    [InlineData("GIST.GitHub.COM.", "gist.github.com")]
    [InlineData("gist.github.com.", "gist.github.com")]
    [InlineData("127.0.0.2.nip.io", "127.0.0.2.nip.io")]
    [InlineData("localhost", "localhost")]
    [InlineData("proxy", "proxy")]
    [InlineData("a1.2.3.4", "a1.2.3.4")]
    [InlineData("1.2.3.4a", "1.2.3.4a")]
    [InlineData("0xg.1", "0xg.1")]
    [InlineData("1.example.com", "1.example.com")]
    [InlineData("xn--bcher-kva.example", "xn--bcher-kva.example")]
    [InlineData("under_score.Example.com", "under_score.example.com")]
    [InlineData("-a.example.com", "-a.example.com")]
    public void ANameIsLowercased_WithOneTrailingDotStripped(string host, string name) =>
        Assert.Equal((HostForm.Name, name), Normalize(host));

    [Theory]
    [InlineData("140.82.112.4")]
    [InlineData("140.82.112.4.")]
    [InlineData("0x8c.0x52.0x70.0x04")]
    [InlineData("0X8C.0X52.0X70.0X04")]
    [InlineData("2354212868")]
    [InlineData("127.1")]
    [InlineData("127.0.1")]
    [InlineData("2130706433")]
    [InlineData("0x7f.1")]
    [InlineData("0x7f000001")]
    [InlineData("017700000001")]
    [InlineData("0177.0.0.1")]
    [InlineData("0")]
    [InlineData("0x")]
    [InlineData("0x.0x")]
    [InlineData("08.1")] // not inet_aton's (8 isn't octal), but no name either
    [InlineData("1.2.3.4.5")]
    [InlineData("99999999999")]
    [InlineData("::1")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:1.2.3.4")]
    [InlineData("fe80::1%eth0")]
    [InlineData("[2606:4700:4700::1111]")]
    [InlineData("[::1]")]
    [InlineData("[2001:db8::1")]
    [InlineData("example.com:443")]
    public void AnAddressInAnyFormIsAnIpLiteral(string host)
    {
        Assert.Equal((HostForm.IpLiteral, ""), Normalize(host));
        Assert.True(EgressHost.IsIpLiteral(host.TrimEnd('.')), host);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".github.com")]
    [InlineData("github..com")]
    [InlineData("github.com..")] // one trailing dot is stripped, not more
    [InlineData("*")]
    [InlineData("*.github.com")]
    [InlineData("exa mple.com")]
    [InlineData(" github.com")]
    [InlineData("github.com/")]
    [InlineData("user@github.com")]
    [InlineData("githüb.com")]
    [InlineData("github。com")]
    [InlineData("evil\u001b.github.com")]
    [InlineData("github.com\0")]
    [InlineData("1.2.3.4%20")]
    public void WhatIsntANameIsInvalid(string host) => Assert.Equal((HostForm.Invalid, ""), Normalize(host));

    [Fact]
    public void ANameOrLabelOverDnssLimitsIsInvalid()
    {
        var longest = string.Join('.', Enumerable.Repeat(new string('a', 63), 3)) + "." + new string('b', 61);
        Assert.Equal((HostForm.Name, longest), Normalize(longest));
        Assert.Equal((HostForm.Name, longest), Normalize(longest + "."));
        Assert.Equal((HostForm.Invalid, ""), Normalize(longest + "b"));
        Assert.Equal((HostForm.Invalid, ""), Normalize(new string('a', 100_000)));
        Assert.Equal((HostForm.Name, new string('a', 63) + ".com"), Normalize(new string('a', 63) + ".com"));
        Assert.Equal((HostForm.Invalid, ""), Normalize(new string('a', 64) + ".com"));
    }

    [Fact]
    public void ADestinationTooShortForTheNameIsRefused() =>
        Assert.Throws<ArgumentException>(() => EgressHost.Normalize("github.com", new char[5], out _));

    [Theory]
    [InlineData("example.com")]
    [InlineData("1.example.com")]
    [InlineData("a1.2.3.4")]
    [InlineData("0xg")]
    [InlineData("00x1.1")]
    [InlineData("*")]
    public void NamesArentIpLiterals(string host) => Assert.False(EgressHost.IsIpLiteral(host));

    [Fact]
    public void TheEmptyStringCountsAsAnAddress_AsSquidsPatternDid() => Assert.True(EgressHost.IsIpLiteral(""));

    [Fact]
    public void NormalizingAKnownHostAllocatesNothing()
    {
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        // Any JIT or tier-up work on this thread can allocate once, so a steady state must show zero in some attempt.
        var least = long.MaxValue;
        for (var attempt = 0; attempt < 10 && least != 0; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                EgressHost.Normalize("API.GitHub.com.", name, out _);
                EgressHost.Normalize("0x7f.0.0.1", name, out _);
            }
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, least);
    }
}

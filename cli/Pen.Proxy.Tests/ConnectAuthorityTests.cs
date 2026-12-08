using System.Text;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class ConnectAuthorityTests
{
    [Theory]
    [InlineData("example.com:443", "example.com", 443)]
    [InlineData("Example.COM.:443", "Example.COM.", 443)]
    [InlineData("example.com:80", "example.com", 80)]
    [InlineData("example.com:0443", "example.com", 443)]
    [InlineData("example.com:65535", "example.com", 65535)]
    [InlineData("[::1]:443", "[::1]", 443)]
    [InlineData("[2001:db8::1]:8443", "[2001:db8::1]", 8443)]
    [InlineData("::1:443", "::1", 443)]
    [InlineData("127.0.0.1:443", "127.0.0.1", 443)]
    [InlineData("0x7f.1:443", "0x7f.1", 443)]
    [InlineData(":443", "", 443)]
    public void SplitsTheHostAndPort(string target, string host, int port)
    {
        var bytes = Encoding.ASCII.GetBytes(target);

        Assert.True(ConnectAuthority.TryParse(bytes, out var hostRange, out var parsedPort));

        Assert.Equal(host, Encoding.ASCII.GetString(bytes.AsSpan()[hostRange]));
        Assert.Equal(port, parsedPort);
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("example.com:")]
    [InlineData("example.com:0")]
    [InlineData("example.com:65536")]
    [InlineData("example.com:100000")]
    [InlineData("example.com:+443")]
    [InlineData("example.com:-443")]
    [InlineData("example.com:44a")]
    [InlineData("example.com: 443")]
    [InlineData("user@example.com:443")]
    [InlineData("user:pass@example.com:443")]
    [InlineData("example.com:443/")]
    [InlineData("example.com:443?x")]
    [InlineData("example.com:443#x")]
    [InlineData("http://example.com:443")]
    [InlineData("[::1]")]
    [InlineData("[::1]443")]
    [InlineData("[::1:443")]
    [InlineData("[::1]:")]
    public void RefusesWhatIsntAHostAndPort(string target)
    {
        Assert.False(ConnectAuthority.TryParse(Encoding.ASCII.GetBytes(target), out _, out var port));
        Assert.Equal(0, port);
    }
}

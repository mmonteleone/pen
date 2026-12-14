using System.Text;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class ResponseRewriterTests
{
    private static (bool Rewritten, string Head, BodyFraming Body) Rewrite(string text, bool forHeadRequest = false)
    {
        var head = Encoding.Latin1.GetBytes(text);
        var destination = new byte[head.Length + ResponseRewriter.MaxGrowth];
        if (!ResponseRewriter.TryRewrite(head, forHeadRequest, destination, out var result))
            return (false, "", default);
        return (true, Encoding.Latin1.GetString(destination, 0, result.Length), result.Body);
    }

    [Fact]
    public void KeepsTheStatusLineAndEndToEndFields_AndClosesTheConnection()
    {
        var (_, head, body) = Rewrite("HTTP/1.1 404 Not Found\r\nContent-Length: 3\r\nX-A: 1\r\n\r\n");

        Assert.Equal("HTTP/1.1 404 Not Found\r\nContent-Length: 3\r\nX-A: 1\r\nConnection: close\r\n\r\n", head);
        Assert.Equal(new BodyFraming(BodyKind.Length, 3), body);
    }

    [Fact]
    public void DropsHopByHopFields_ButKeepsTheBodysFraming()
    {
        var (_, head, body) = Rewrite(
            "HTTP/1.1 200 OK\r\nConnection: Transfer-Encoding, X-A\r\nX-A: 1\r\nKeep-Alive: 1\r\nUpgrade: h2c\r\n" +
            "Proxy-Authenticate: Basic\r\nTrailer: X-T\r\nTE: x\r\nTransfer-Encoding: gzip, chunked\r\n\r\n");

        Assert.Equal("HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip, chunked\r\nConnection: close\r\n\r\n", head);
        Assert.Equal(new BodyFraming(BodyKind.Chunked), body);
    }

    [Fact]
    public void DropsContentLengthWhenTransferEncodingFramesTheBody()
    {
        var (_, head, body) = Rewrite("HTTP/1.1 200 OK\r\nContent-Length: 10\r\nTransfer-Encoding: chunked\r\n\r\n");

        Assert.Equal("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", head);
        Assert.Equal(new BodyFraming(BodyKind.Chunked), body);
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\n\r\n", false, nameof(BodyKind.UntilClose))]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip\r\n\r\n", false, nameof(BodyKind.UntilClose))]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", false, nameof(BodyKind.Chunked))]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\n", true, nameof(BodyKind.None))]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", true, nameof(BodyKind.None))]
    [InlineData("HTTP/1.1 204 No Content\r\n\r\n", false, nameof(BodyKind.None))]
    [InlineData("HTTP/1.1 304 Not Modified\r\nContent-Length: 5\r\n\r\n", false, nameof(BodyKind.None))]
    [InlineData("HTTP/1.1 100 Continue\r\n\r\n", false, nameof(BodyKind.Interim))]
    [InlineData("HTTP/1.1 103 Early Hints\r\nLink: </a>\r\n\r\n", true, nameof(BodyKind.Interim))]
    [InlineData("HTTP/1.0 200\r\n\r\n", false, nameof(BodyKind.UntilClose))]
    public void ChoosesTheFraming(string response, bool forHeadRequest, string kind) =>
        Assert.Equal(Enum.Parse<BodyKind>(kind), Rewrite(response, forHeadRequest).Body.Kind);

    [Fact]
    public void AddsNoConnectionFieldToAnInterimResponse()
    {
        var (_, head, _) = Rewrite("HTTP/1.1 100 Continue\r\nConnection: keep-alive\r\n\r\n");

        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", head);
    }

    [Theory]
    [InlineData("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 1\r\nContent-Length: 1\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 1, 1\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nX: a\r\n b\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nX : a\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nConnection: a/b\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\nX: a\r\n\r\n")]
    [InlineData("HTTP/1.1 200 O\rK\r\n\r\n")]
    [InlineData("HTTP/1.1 099 Low\r\n\r\n")]
    [InlineData("HTTP/1.1 2000 OK\r\n\r\n")]
    [InlineData("HTTP/1.1 20a OK\r\n\r\n")]
    [InlineData("HTTP/1.1  200 OK\r\n\r\n")]
    [InlineData("HTTP/1.2 200 OK\r\n\r\n")]
    [InlineData("http/1.1 200 OK\r\n\r\n")]
    [InlineData("ICY 200 OK\r\n\r\n")]
    public void RefusesWhatItCantForward(string response) => Assert.False(Rewrite(response).Rewritten);
}

using System.Text;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class RequestRewriterTests
{
    private static (bool Rewritten, string Head, BodyFraming Body) Rewrite(string text, string host = "example.com")
    {
        var head = Encoding.Latin1.GetBytes(text);
        Assert.True(RequestHead.TryParse(head, out var parsed));
        Assert.Equal(HttpTargetForm.Http, HttpTarget.Parse(head.AsSpan()[parsed.Target], out var target));
        var destination = new byte[head.Length + RequestRewriter.MaxGrowth];
        if (!RequestRewriter.TryRewrite(head, parsed, target, host, destination, out var result))
            return (false, "", default);
        return (true, Encoding.Latin1.GetString(destination, 0, result.Length), result.Body);
    }

    [Fact]
    public void WritesOriginForm_ReplacesHost_AndClosesTheConnection()
    {
        var (rewritten, head, body) = Rewrite(
            "GET http://Example.com./a?b HTTP/1.1\r\nHOST: other.example\r\nAccept: */*\r\n\r\n");

        Assert.True(rewritten);
        Assert.Equal("GET /a?b HTTP/1.1\r\nAccept: */*\r\nHost: example.com\r\nConnection: close\r\n\r\n", head);
        Assert.Equal(BodyFraming.None, body);
    }

    [Theory]
    [InlineData("Connection")]
    [InlineData("connection")]
    [InlineData("Keep-Alive")]
    [InlineData("TE")]
    [InlineData("Trailer")]
    [InlineData("Upgrade")]
    [InlineData("Proxy-Connection")]
    [InlineData("Proxy-Authorization")]
    [InlineData("PROXY-Anything")]
    [InlineData("Proxy-")]
    public void DropsHopByHopFields(string name)
    {
        var (_, head, _) = Rewrite($"GET http://x/ HTTP/1.1\r\n{name}: v\r\nX-Kept: 1\r\n\r\n");

        Assert.Equal("GET / HTTP/1.1\r\nX-Kept: 1\r\nHost: example.com\r\nConnection: close\r\n\r\n", head);
    }

    [Fact]
    public void KeepsFieldsThatOnlyLookLikeProxyFields()
    {
        var (_, head, _) = Rewrite("GET http://x/ HTTP/1.1\r\nProxy: v\r\nX-Proxy-Id: 1\r\nProxyish: 2\r\n\r\n");

        Assert.Contains("Proxy: v\r\nX-Proxy-Id: 1\r\nProxyish: 2\r\n", head, StringComparison.Ordinal);
    }

    [Fact]
    public void DropsTheFieldsConnectionNames()
    {
        var (_, head, _) = Rewrite(
            "GET http://x/ HTTP/1.1\r\nX-A: 1\r\nConnection: x-a , ,X-B\r\nX-B: 2\r\nX-C: 3\r\n\r\n");

        Assert.Equal("GET / HTTP/1.1\r\nX-C: 3\r\nHost: example.com\r\nConnection: close\r\n\r\n", head);
    }

    [Fact]
    public void RefusesMoreConnectionOptionsThanItHolds()
    {
        var options = string.Join(", ", Enumerable.Range(0, HttpFields.MaxConnectionOptions + 1).Select(i => $"x{i}"));

        Assert.False(Rewrite($"GET http://x/ HTTP/1.1\r\nConnection: {options}\r\n\r\n").Rewritten);
        Assert.True(Rewrite($"GET http://x/ HTTP/1.1\r\nConnection: {options[..options.LastIndexOf(',')]}\r\n\r\n")
            .Rewritten);
    }

    [Fact]
    public void WritesTheContentLengthAfresh()
    {
        var (_, head, body) = Rewrite("POST http://x/ HTTP/1.1\r\nContent-Length:  0042 \r\nX: y\r\n\r\n");

        Assert.Equal(
            "POST / HTTP/1.1\r\nX: y\r\nHost: example.com\r\nContent-Length: 42\r\nConnection: close\r\n\r\n", head);
        Assert.Equal(new BodyFraming(BodyKind.Length, 42), body);
    }

    [Fact]
    public void WritesChunkedFramingAfresh()
    {
        var (_, head, body) = Rewrite("POST http://x/ HTTP/1.1\r\nTransfer-Encoding: CHUNKED\r\n\r\n");

        Assert.Equal(
            "POST / HTTP/1.1\r\nHost: example.com\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", head);
        Assert.Equal(new BodyFraming(BodyKind.Chunked), body);
    }

    [Theory]
    [InlineData("Content-Length: 1\r\nTransfer-Encoding: chunked\r\n")]
    [InlineData("Content-Length: 1\r\nContent-Length: 1\r\n")]
    [InlineData("Content-Length: 1,1\r\n")]
    [InlineData("Content-Length: \r\n")]
    [InlineData("Content-Length: 1 1\r\n")]
    [InlineData("Content-Length: 9999999999999999999\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n")]
    [InlineData("Transfer-Encoding: gzip\r\n")]
    [InlineData("Transfer-Encoding: chunked, gzip\r\n")]
    [InlineData("Transfer-Encoding: \r\n")]
    [InlineData("Connection: a b\r\n")]
    [InlineData("Connection: a;b\r\n")]
    public void RefusesAmbiguousFraming(string fields) =>
        Assert.False(Rewrite($"POST http://x/ HTTP/1.1\r\n{fields}\r\n").Rewritten);

    [Fact]
    public void RefusesTransferEncodingInHttp10() =>
        Assert.False(Rewrite("POST http://x/ HTTP/1.0\r\nTransfer-Encoding: chunked\r\n\r\n").Rewritten);

    [Fact]
    public void FitsTheLongestHost()
    {
        var host = string.Join('.', Enumerable.Repeat(new string('a', 63), 4))[..253];

        var (rewritten, head, _) = Rewrite("GET http://x HTTP/1.1\r\nContent-Length: 999999999999999999\r\n\r\n", host);

        Assert.True(rewritten);
        Assert.Contains($"Host: {host}\r\n", head, StringComparison.Ordinal);
    }

    [Fact]
    public void AllocatesNothing()
    {
        var head = Encoding.ASCII.GetBytes(
            "POST http://example.com/x HTTP/1.1\r\nConnection: keep-alive, X-A\r\nX-A: 1\r\nContent-Length: 5\r\n" +
            "Proxy-Authorization: Basic x\r\nAccept: */*\r\n\r\n");
        RequestHead.TryParse(head, out var parsed);
        HttpTarget.Parse(head.AsSpan()[parsed.Target], out var target);
        var destination = new byte[head.Length + RequestRewriter.MaxGrowth];
        RequestRewriter.TryRewrite(head, parsed, target, "example.com", destination, out _);

        var least = long.MaxValue;
        for (var attempt = 0; attempt < 10 && least > 0; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            RequestHead.TryParse(head, out parsed);
            HttpTarget.Parse(head.AsSpan()[parsed.Target], out target);
            RequestRewriter.TryRewrite(head, parsed, target, "example.com", destination, out _);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, least);
    }
}

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Pen.Shared.Control;

namespace Pen.Proxy.Tests;

/// <summary>The egress proxy forwarding plain HTTP over loopback sockets, with a scripted resolver and upstream.
/// </summary>
public sealed class HttpForwardingTests : EgressProxyHarness
{
    private const string Ok = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok";

    /// <summary>Sends <paramref name="request"/>, accepts the proxy's connection upstream, and reads the head the
    /// upstream gets.</summary>
    private async Task<(Socket Client, Socket Upstream, string Head)> ForwardAsync(string request)
    {
        var client = await ConnectAsync();
        await client.SendAllAsync(request);
        var upstream = await AcceptUpstreamAsync();
        return (client, upstream, await upstream.ReadHeadAsync());
    }

    /// <summary>Sends <paramref name="request"/>, which the proxy answers itself, and reads the answer.</summary>
    private async Task<(Socket Client, TestResponse Response)> AskAsync(string request)
    {
        var client = await ConnectAsync();
        await client.SendAllAsync(request);
        return (client, await client.ReadResponseAsync());
    }

    /// <summary>Receives until what's received ends with <paramref name="end"/>.</summary>
    private static async Task<string> ReceiveUntilAsync(Socket socket, string end)
    {
        var received = new StringBuilder();
        var buffer = new byte[16 * 1024];
        while (!received.ToString().EndsWith(end, StringComparison.Ordinal))
        {
            var read = await socket.ReceiveAsync(buffer, SocketFlags.None, Cancellation).AsTask()
                .WaitAsync(Patience, Cancellation);
            Assert.True(read > 0, $"the peer closed after: {received}");
            received.Append(Encoding.Latin1.GetString(buffer, 0, read));
        }
        return received.ToString();
    }

    /// <summary>Decodes a chunked body the proxy wrote, checking it has no extensions and no trailer.</summary>
    private static string DecodeCanonicalChunks(string body)
    {
        var data = new StringBuilder();
        var position = 0;
        while (true)
        {
            var lineEnd = body.IndexOf("\r\n", position, StringComparison.Ordinal);
            var sizeText = body[position..lineEnd];
            Assert.Matches("^[0-9a-f]+$", sizeText);
            var size = int.Parse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            position = lineEnd + 2;
            if (size == 0)
            {
                Assert.Equal("\r\n", body[position..]);
                return data.ToString();
            }
            data.Append(body, position, size);
            position += size;
            Assert.Equal("\r\n", body.Substring(position, 2));
            position += 2;
        }
    }

    [Fact]
    public async Task ForwardsAGet_InOriginForm_WithTheHostItRuledOn()
    {
        await StartAsync();

        var (client, upstream, head) = await ForwardAsync(
            "GET http://GitHub.com./path/x?q=1&r=%20 HTTP/1.1\r\nHost: github.com\r\nUser-Agent: test\r\n" +
            "Accept: */*\r\n\r\n");

        Assert.Equal(
            "GET /path/x?q=1&r=%20 HTTP/1.1\r\nUser-Agent: test\r\nAccept: */*\r\nHost: github.com\r\n" +
            "Connection: close\r\n\r\n",
            head);
        Assert.Equal([new IPEndPoint(IPAddress.Parse(GithubAddress), 80)], Connector.Attempts);
        await upstream.SendAllAsync(Ok);
        Assert.Equal(
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok",
            await client.ReceiveTextToEndAsync());
        var decided = await NextDecisionAsync();
        Assert.Equal(
            ("GET", "github.com", 80, EgressOutcome.Allowed, EgressReason.NamedAllow),
            (decided.Method, decided.Host, decided.Port, decided.Decision, decided.Reason));
        AssertNoDecision();
    }

    [Theory]
    [InlineData("http://github.com", "GET / HTTP/1.1")]
    [InlineData("http://github.com:80", "GET / HTTP/1.1")]
    [InlineData("HTTP://github.com?x=1", "GET /?x=1 HTTP/1.1")]
    [InlineData("http://github.com:80/a/b/", "GET /a/b/ HTTP/1.1")]
    public async Task WritesTheOriginForm(string url, string requestLine)
    {
        await StartAsync();

        var (_, _, head) = await ForwardAsync($"GET {url} HTTP/1.1\r\n\r\n");

        Assert.StartsWith(requestLine + "\r\n", head, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForwardsAnHttp10Request_AsHttp10()
    {
        await StartAsync();

        var (_, _, head) = await ForwardAsync("GET http://github.com/ HTTP/1.0\r\n\r\n");

        Assert.Equal("GET / HTTP/1.0\r\nHost: github.com\r\nConnection: close\r\n\r\n", head);
    }

    [Theory]
    [InlineData("pypi.org")]
    [InlineData("github.com:8080")]
    public async Task ReplacesAConflictingHost_SoOnlyTheTargetDecides(string otherHost)
    {
        await StartAsync();

        var (_, _, head) = await ForwardAsync(
            $"GET http://github.com/ HTTP/1.1\r\nHost: {otherHost}\r\nHost: {otherHost}\r\n\r\n");

        Assert.Equal("GET / HTTP/1.1\r\nHost: github.com\r\nConnection: close\r\n\r\n", head);
        Assert.Equal(["github.com"], Resolver.Asked);
    }

    [Fact]
    public async Task DecidesOnTheTarget_NotTheHostHeader()
    {
        await StartAsync();

        var (_, response) = await AskAsync("GET http://pypi.org/ HTTP/1.1\r\nHost: github.com\r\n\r\n");

        Assert.Equal(403, response.Status);
        Assert.Empty(Connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal(("pypi.org", EgressReason.NotAllowed), (decided.Host, decided.Reason));
    }

    [Fact]
    public async Task StripsHopByHopAndProxyFields_AndAddsNothingAboutTheClient()
    {
        await StartAsync();

        var (_, _, head) = await ForwardAsync(
            "GET http://github.com/ HTTP/1.1\r\n" +
            "Connection: keep-alive, X-Secret,, x-other\r\n" +
            "Connection: Upgrade\r\n" +
            "X-Secret: s\r\n" +
            "X-OTHER: o\r\n" +
            "Keep-Alive: timeout=5\r\n" +
            "Proxy-Connection: keep-alive\r\n" +
            "Proxy-Authorization: Basic c2VjcmV0\r\n" +
            "proxy-whatever: x\r\n" +
            "TE: trailers\r\n" +
            "Trailer: X-Checksum\r\n" +
            "Upgrade: websocket\r\n" +
            "Accept: text/html\r\n" +
            "X-Kept: yes\r\n\r\n");

        Assert.Equal(
            "GET / HTTP/1.1\r\nAccept: text/html\r\nX-Kept: yes\r\nHost: github.com\r\nConnection: close\r\n\r\n",
            head);
    }

    public static TheoryData<string, string, string, string> Refusals => new()
    {
        { NamedPolicy, "http://github.com:8080/", "github.com", nameof(EgressReason.Port) },
        { NamedPolicy, "http://github.com:443/", "github.com", nameof(EgressReason.Port) },
        { OpenPolicy, "http://127.0.0.1/", "127.0.0.1", nameof(EgressReason.IpLiteral) },
        { OpenPolicy, "http://[::1]/", "[::1]", nameof(EgressReason.IpLiteral) },
        { OpenPolicy, "http:///", "", nameof(EgressReason.InvalidName) },
        { NamedPolicy, "http://GIST.github.com./", "gist.github.com", nameof(EgressReason.Denied) },
        { OpenPolicy, "http://gist.github.com/", "gist.github.com", nameof(EgressReason.Denied) },
        { NamedPolicy, "http://pypi.org/simple/", "pypi.org", nameof(EgressReason.NotAllowed) },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task RefusesByTheSameRulesAsATunnel_WithA403(
        string policy, string url, string host, string reason)
    {
        await StartAsync(policy);

        var (client, response) = await AskAsync($"GET {url} HTTP/1.1\r\n\r\n");

        Assert.Equal(403, response.Status);
        Assert.Contains("Connection: close\r\n", response.Head, StringComparison.Ordinal);
        Assert.Contains($"Pen's proxy refused {host}:", response.Body, StringComparison.Ordinal);
        await client.AssertEndedAsync();
        Assert.Empty(Resolver.Asked);
        Assert.Empty(Connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal(
            ("GET", host, EgressOutcome.Refused, Enum.Parse<EgressReason>(reason)),
            (decided.Method, decided.Host, decided.Decision, decided.Reason));
    }

    [Fact]
    public async Task RefusesOtherPorts_NamingPort80()
    {
        await StartAsync();

        var (_, response) = await AskAsync("GET http://github.com:8080/ HTTP/1.1\r\n\r\n");

        Assert.Contains("Pen allows only port 80 for plain HTTP", response.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenEgress_ConnectsToTheAddressItVetted()
    {
        await StartAsync(OpenPolicy);

        var (_, _, head) = await ForwardAsync("GET http://pypi.org/simple/ HTTP/1.1\r\n\r\n");

        Assert.StartsWith("GET /simple/ HTTP/1.1\r\n", head, StringComparison.Ordinal);
        Assert.Equal(["pypi.org"], Resolver.Asked);
        Assert.Equal([new IPEndPoint(IPAddress.Parse(PypiAddress), 80)], Connector.Attempts);
        Assert.Equal(EgressReason.OpenEgress, (await NextDecisionAsync()).Reason);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::10.0.0.1")]
    public async Task OpenEgress_RefusesAHostWithAPrivateAddress_WithoutSuggestingPenAllow(string address)
    {
        Resolver.Answer("local.example.net", address);
        await StartAsync(OpenPolicy);

        var (_, response) = await AskAsync("GET http://local.example.net/ HTTP/1.1\r\n\r\n");

        Assert.Equal(403, response.Status);
        Assert.Contains("private address", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("pen allow", response.Body, StringComparison.Ordinal);
        Assert.Empty(Connector.Attempts);
        Assert.Equal(EgressReason.PrivateAddress, (await NextDecisionAsync()).Reason);
    }

    [Fact]
    public async Task AnswersA503WhenTheDestinationCantBeReached()
    {
        Resolver.Answer("github.com", "140.82.112.4");
        await StartAsync();

        var (_, response) = await AskAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        Assert.Equal(503, response.Status);
        Assert.Equal("Pen's proxy couldn't reach github.com:80: the connection failed.\n", response.Body);
        Assert.Equal(EgressOutcome.Unreachable, (await NextDecisionAsync()).Decision);
    }

    [Theory]
    [InlineData("GET http://user@github.com/ HTTP/1.1\r\n\r\n", "http://user@github.com/")]
    [InlineData("GET http://github.com:/ HTTP/1.1\r\n\r\n", "http://github.com:/")]
    [InlineData("GET http://github.com:99999/ HTTP/1.1\r\n\r\n", "http://github.com:99999/")]
    [InlineData("GET http://github.com/#top HTTP/1.1\r\n\r\n", "http://github.com/#top")]
    [InlineData("GET http://[::1/ HTTP/1.1\r\n\r\n", "http://[::1/")]
    public async Task AnswersA400ToAMalformedUrl(string request, string target)
    {
        await StartAsync();

        var (_, response) = await AskAsync(request);

        Assert.Equal(400, response.Status);
        Assert.Empty(Resolver.Asked);
        var decided = await NextDecisionAsync();
        Assert.Equal(
            ("GET", target, EgressReason.Malformed), (decided.Method, decided.Host, decided.Reason));
    }

    [Theory]
    [InlineData("Content-Length: 5\r\nTransfer-Encoding: chunked\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\nContent-Length: 5\r\n")]
    [InlineData("Content-Length: 5\r\nContent-Length: 5\r\n")]
    [InlineData("Content-Length: 5, 5\r\n")]
    [InlineData("Content-Length: +5\r\n")]
    [InlineData("Content-Length: -1\r\n")]
    [InlineData("Content-Length: 0x5\r\n")]
    [InlineData("Content-Length: 1234567890123456789\r\n")]
    [InlineData("Transfer-Encoding: gzip, chunked\r\n")]
    [InlineData("Transfer-Encoding: chunked, chunked\r\n")]
    [InlineData("Transfer-Encoding: identity\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n")]
    [InlineData("Connection: close, x/y\r\n")]
    [InlineData("X-Folded: a\r\n b\r\n")]
    [InlineData("X-Bare-LF: a\nContent-Length: 5\r\n")]
    [InlineData("Content-Length : 5\r\n")]
    public async Task RefusesAmbiguousFraming_WithA400_BeforeConnecting(string fields)
    {
        await StartAsync();

        var (client, response) = await AskAsync($"POST http://github.com/ HTTP/1.1\r\n{fields}\r\nhello");

        Assert.Equal(400, response.Status);
        client.Shutdown(SocketShutdown.Send);
        await client.AssertEndedAsync();
        Assert.Empty(Connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Refused, EgressReason.Malformed), (decided.Decision, decided.Reason));
    }

    [Fact]
    public async Task RefusesTransferEncodingInHttp10()
    {
        await StartAsync();

        var (_, response) = await AskAsync(
            "POST http://github.com/ HTTP/1.0\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");

        Assert.Equal(400, response.Status);
        Assert.Empty(Connector.Attempts);
    }

    [Fact]
    public async Task StreamsABodyByItsContentLength_AndNothingAfterIt()
    {
        await StartAsync();

        var (client, upstream, head) = await ForwardAsync(
            "POST http://github.com/upload HTTP/1.1\r\nContent-Length: 011\r\n\r\nhello world" +
            "GET http://github.com/ HTTP/1.1\r\n\r\n");

        Assert.Equal(
            "POST /upload HTTP/1.1\r\nHost: github.com\r\nContent-Length: 11\r\nConnection: close\r\n\r\n", head);
        Assert.Equal("hello world", await upstream.ReceiveTextAsync(11));
        await upstream.SendAllAsync(Ok);
        Assert.EndsWith("\r\n\r\nok", await client.ReceiveTextToEndAsync(), StringComparison.Ordinal);
        // The pipelined request was dropped, not forwarded.
        await upstream.AssertClosedAsync();
    }

    [Fact]
    public async Task StreamsALargeBodyByItsContentLength()
    {
        await StartAsync();
        var body = new byte[3 * 1024 * 1024];
        new Random(3).NextBytes(body);
        var client = await ConnectAsync();

        var sending = client.SendAllAsync(
            [.. Encoding.ASCII.GetBytes($"PUT http://github.com/ HTTP/1.1\r\nContent-Length: {body.Length}\r\n\r\n"),
                .. body]);
        var upstream = await AcceptUpstreamAsync();
        await upstream.ReadHeadAsync();

        Assert.Equal(body, await upstream.ReceiveExactlyAsync(body.Length));
        await sending.WaitAsync(Patience, Cancellation);
    }

    [Fact]
    public async Task ForwardsAnEmptyContentLength()
    {
        await StartAsync();

        var (_, upstream, head) = await ForwardAsync("POST http://github.com/ HTTP/1.1\r\nContent-Length: 0\r\n\r\n");

        Assert.Contains("Content-Length: 0\r\n", head, StringComparison.Ordinal);
        await upstream.SendAllAsync(Ok);
    }

    [Fact]
    public async Task RewritesAChunkedBody_WithoutExtensionsOrTrailer()
    {
        await StartAsync();

        var (_, upstream, head) = await ForwardAsync(
            "POST http://github.com/ HTTP/1.1\r\nTransfer-Encoding: Chunked\r\n\r\n" +
            "5;name=value\r\nhello\r\n00006 ; x\r\n world\r\nA\r\n0123456789\r\n0\r\nX-Checksum: abc\r\n\r\n");

        Assert.Equal(
            "POST / HTTP/1.1\r\nHost: github.com\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", head);
        var body = await ReceiveUntilAsync(upstream, "\r\n0\r\n\r\n");
        Assert.Equal("hello world0123456789", DecodeCanonicalChunks(body));
    }

    [Fact]
    public async Task RewritesAChunkedBodySentByteByByte()
    {
        await StartAsync();
        var client = await ConnectAsync();
        await client.SendAllAsync("POST http://github.com/ HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n");
        var upstream = await AcceptUpstreamAsync();
        await upstream.ReadHeadAsync();

        foreach (var c in "3\r\nabc\r\n10\r\n0123456789abcdef\r\n0\r\nT: 1\r\n\r\n")
        {
            await client.SendAllAsync(c.ToString());
            await Task.Delay(1, Cancellation);
        }

        var body = await ReceiveUntilAsync(upstream, "\r\n0\r\n\r\n");
        Assert.Equal("abc0123456789abcdef", DecodeCanonicalChunks(body));
    }

    [Fact]
    public async Task RewritesALargeChunkedBody()
    {
        await StartAsync();
        var data = new string('x', 200_000);
        var client = await ConnectAsync();

        var sending = client.SendAllAsync(
            "POST http://github.com/ HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n" +
            $"{data.Length:x}\r\n{data}\r\n0\r\n\r\n");
        var upstream = await AcceptUpstreamAsync();
        await upstream.ReadHeadAsync();

        Assert.Equal(data, DecodeCanonicalChunks(await ReceiveUntilAsync(upstream, "\r\n0\r\n\r\n")));
        await sending.WaitAsync(Patience, Cancellation);
    }

    [Theory]
    [InlineData("zz\r\nhello\r\n0\r\n\r\n")]
    [InlineData("-5\r\nhello\r\n0\r\n\r\n")]
    [InlineData("+5\r\nhello\r\n0\r\n\r\n")]
    [InlineData("0x5\r\nhello\r\n0\r\n\r\n")]
    [InlineData(" 5\r\nhello\r\n0\r\n\r\n")]
    [InlineData("5 \r\nhello\r\n0\r\n\r\n")]
    [InlineData("5\nhello\r\n0\r\n\r\n")]
    [InlineData("5\r\nhelloX\r\n0\r\n\r\n")]
    [InlineData("5\r\nhello\n0\r\n\r\n")]
    [InlineData("10000000000000000\r\nhello\r\n0\r\n\r\n")]
    [InlineData("8000000000000000\r\nhello\r\n0\r\n\r\n")]
    [InlineData("5;a=\"b\rc\"\r\nhello\r\n0\r\n\r\n")]
    [InlineData("0\r\nX-Folded: a\r\n b\r\n\r\n")]
    [InlineData("0\r\nNo-Colon\r\n\r\n")]
    [InlineData("0\r\n\n")]
    public async Task EndsBothConnections_OnAMalformedChunkedBody_WithA400(string body)
    {
        await StartAsync();
        var client = await ConnectAsync();
        await client.SendAllAsync($"POST http://github.com/ HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n{body}");
        var upstream = await AcceptUpstreamAsync();
        await upstream.ReadHeadAsync();

        Assert.Equal(400, (await client.ReadResponseAsync()).Status);
        var forwarded = await upstream.ReceiveTextToEndAsync();
        Assert.DoesNotContain("0\r\n\r\n", forwarded ?? "", StringComparison.Ordinal);
        Assert.Equal(EgressOutcome.Allowed, (await NextDecisionAsync()).Decision);
        AssertNoDecision();
    }

    [Fact]
    public async Task EndsBothConnections_OnAChunkSizeLineThatNeverEnds()
    {
        await StartAsync();
        var client = await ConnectAsync();
        await client.SendAllAsync("POST http://github.com/ HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n");
        var upstream = await AcceptUpstreamAsync();
        await upstream.ReadHeadAsync();

        await client.SendAllAsync("5;" + new string('a', 8192));

        Assert.Equal(400, (await client.ReadResponseAsync()).Status);
        await upstream.AssertClosedAsync();
    }

    [Fact]
    public async Task EndsBothConnections_WhenTheClientStopsSendingBeforeTheBodyIsWhole()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync(
            "POST http://github.com/ HTTP/1.1\r\nContent-Length: 10\r\n\r\nabc");
        Assert.Equal("abc", await upstream.ReceiveTextAsync(3));

        client.Shutdown(SocketShutdown.Send);

        await upstream.AssertClosedAsync();
        await client.AssertClosedAsync();
    }

    [Fact]
    public async Task RelaysTheResponse_AfterTheClientHalfCloses()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        client.Shutdown(SocketShutdown.Send);
        await Task.Delay(50, Cancellation);
        await upstream.SendAllAsync(Ok);

        Assert.EndsWith("\r\n\r\nok", await client.ReceiveTextToEndAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RelaysAChunkedResponse_AsItCame_WithoutItsContentLength()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync(
            "HTTP/1.1 200 OK\r\nContent-Length: 999\r\nTransfer-Encoding: chunked\r\nX-A: 1\r\n\r\n" +
            "5;e=1\r\nhello\r\n0\r\nX-Trailer: t\r\n\r\n");

        // The upstream stays open: the chunked framing ends the response.
        Assert.Equal(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nX-A: 1\r\nConnection: close\r\n\r\n" +
            "5;e=1\r\nhello\r\n0\r\nX-Trailer: t\r\n\r\n",
            await client.ReceiveTextToEndAsync());
    }

    [Fact]
    public async Task RelaysAResponseUntilTheDestinationCloses_WhenItHasNoFraming()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync("HTTP/1.0 200 OK\r\nServer: old\r\n\r\nall of ");
        await upstream.SendAllAsync("it");
        upstream.Shutdown(SocketShutdown.Send);

        Assert.Equal(
            "HTTP/1.0 200 OK\r\nServer: old\r\nConnection: close\r\n\r\nall of it",
            await client.ReceiveTextToEndAsync());
    }

    [Fact]
    public async Task RelaysALargeResponseByItsContentLength()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/big HTTP/1.1\r\n\r\n");
        var body = new byte[2 * 1024 * 1024];
        new Random(4).NextBytes(body);
        var head = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n";

        var sending = upstream.SendAllAsync([.. Encoding.ASCII.GetBytes(head), .. body]);

        var received = await client.ReceiveToEndAsync();
        Assert.NotNull(received);
        var expectedHead = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        Assert.Equal([.. expectedHead, .. body], received);
        await sending.WaitAsync(Patience, Cancellation);
    }

    [Theory]
    [InlineData("HEAD", "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n")]
    [InlineData("GET", "HTTP/1.1 204 No Content\r\n\r\n")]
    [InlineData("GET", "HTTP/1.1 304 Not Modified\r\nContent-Length: 100\r\n\r\n")]
    public async Task EndsAResponseThatHasNoBody_AtItsHead(string method, string response)
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync($"{method} http://github.com/ HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync(response);

        var relayed = await client.ReceiveTextToEndAsync();
        Assert.Equal(response[..^2] + "Connection: close\r\n\r\n", relayed);
    }

    [Fact]
    public async Task RelaysAnInterimResponse_SoExpectContinueWorks()
    {
        await StartAsync();
        var (client, upstream, head) = await ForwardAsync(
            "POST http://github.com/ HTTP/1.1\r\nExpect: 100-continue\r\nContent-Length: 4\r\n\r\n");
        Assert.Contains("Expect: 100-continue\r\n", head, StringComparison.Ordinal);

        await upstream.SendAllAsync("HTTP/1.1 100 Continue\r\nConnection: keep-alive\r\n\r\n");
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", await client.ReadHeadAsync());
        await client.SendAllAsync("data");
        Assert.Equal("data", await upstream.ReceiveTextAsync(4));
        await upstream.SendAllAsync(Ok);

        Assert.Equal(
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok",
            await client.ReceiveTextToEndAsync());
    }

    [Fact]
    public async Task StripsHopByHopFieldsFromTheResponse()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync(
            "HTTP/1.1 200 OK\r\nConnection: keep-alive, X-Internal\r\nX-Internal: 1\r\nKeep-Alive: timeout=5\r\n" +
            "Proxy-Authenticate: Basic\r\nUpgrade: h2c\r\nTrailer: X-Sum\r\nSet-Cookie: a=b\r\n" +
            "Content-Length: 2\r\n\r\nok");

        Assert.Equal(
            "HTTP/1.1 200 OK\r\nSet-Cookie: a=b\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok",
            await client.ReceiveTextToEndAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Le")]
    [InlineData("HELLO\r\n\r\n")]
    [InlineData("HTTP/2 200\r\n\r\n")]
    [InlineData("HTTP/1.1 20 OK\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nContent-Length: 3\r\n\r\nok")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: x\r\n\r\nok")]
    [InlineData("HTTP/1.1 200 OK\r\nX-Folded: a\r\n b\r\n\r\n")]
    [InlineData("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n\r\n")]
    public async Task AnswersA502_WhenTheDestinationSendsNoUsableResponse(string response)
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync(response);
        upstream.Shutdown(SocketShutdown.Send);

        var answer = await client.ReadResponseAsync();
        Assert.Equal(502, answer.Status);
        Assert.Contains("no usable response", answer.Body, StringComparison.Ordinal);
        await client.AssertEndedAsync();
    }

    [Fact]
    public async Task AnswersA502_ToAResponseHeadOverTheLimit()
    {
        await StartAsync(egress: """ "MaxResponseHeaderBytes": 1024, """);
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync("HTTP/1.1 200 OK\r\nX-Big: " + new string('a', 2048));

        Assert.Equal(502, (await client.ReadResponseAsync()).Status);
    }

    [Fact]
    public async Task ClosesWithoutA502_WhenTheDestinationClosesPartWayThroughTheBody()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nabc");
        upstream.Shutdown(SocketShutdown.Send);

        Assert.Equal(
            "HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\nabc",
            await client.ReceiveTextToEndAsync());
    }

    [Fact]
    public async Task StopsAtAMalformedChunkInTheResponse()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\nzz\r\nHTTP/1.1 200 OK\r\n\r\n");

        Assert.Equal(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n3\r\nabc\r\n",
            await client.ReceiveTextToEndAsync());
    }

    [Fact]
    public async Task RelaysAnEarlyResponse_AndLetsTheClientStopSending()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync(
            "POST http://github.com/ HTTP/1.1\r\nContent-Length: 1000000\r\n\r\nstart");

        Assert.Equal("start", await upstream.ReceiveTextAsync(5));
        await upstream.SendAllAsync("HTTP/1.1 413 Content Too Large\r\nContent-Length: 0\r\n\r\n");
        upstream.Shutdown(SocketShutdown.Send);

        Assert.Equal(413, (await client.ReadResponseAsync()).Status);
        await client.SendAllAsync(new string('x', 1000));
        client.Shutdown(SocketShutdown.Send);
        await client.AssertEndedAsync();
    }

    [Fact]
    public async Task ClosesARequestIdleForTheIdleTimeout()
    {
        await StartAsync(egress: """ "IdleTimeout": "00:00:00.300", """);
        var (client, upstream, _) = await ForwardAsync("GET http://github.com/ HTTP/1.1\r\n\r\n");

        await client.AssertClosedAsync();
        await upstream.AssertClosedAsync();
    }

    [Fact]
    public async Task HoldsTheRequestHeadToTheLimit()
    {
        await StartAsync(egress: """ "MaxRequestHeaderBytes": 1024, """);

        var (_, response) = await AskAsync(
            "GET http://github.com/ HTTP/1.1\r\nX-Big: " + new string('a', 1100) + "\r\n\r\n");

        Assert.Equal(431, response.Status);
        Assert.Empty(Connector.Attempts);
    }

    [Fact]
    public async Task ServesOneRequestPerConnection()
    {
        await StartAsync();
        var (client, upstream, _) = await ForwardAsync(
            "GET http://github.com/one HTTP/1.1\r\n\r\nGET http://github.com/two HTTP/1.1\r\n\r\n");

        await upstream.SendAllAsync(Ok);

        Assert.EndsWith("ok", await client.ReceiveTextToEndAsync(), StringComparison.Ordinal);
        await upstream.AssertClosedAsync();
        Assert.Single(Connector.Attempts);
        await NextDecisionAsync();
        AssertNoDecision();
    }
}

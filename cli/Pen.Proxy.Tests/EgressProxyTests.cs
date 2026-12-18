using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Egress;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Tests;

/// <summary>The egress proxy's tunnels and decisions over loopback sockets, with a scripted resolver and upstream.
/// </summary>
public sealed class EgressProxyTests : EgressProxyHarness
{
    /// <summary>Sends a CONNECT for <paramref name="authority"/> and reads the answer.</summary>
    private async Task<(Socket Client, TestResponse Response)> RequestAsync(string authority)
    {
        var client = await ConnectAsync();
        await client.SendAllAsync($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
        return (client, await client.ReadResponseAsync());
    }

    /// <summary>Opens a tunnel to <paramref name="authority"/>, and accepts its upstream side.</summary>
    private async Task<(Socket Client, Socket Upstream)> OpenTunnelAsync(string authority = "github.com:443")
    {
        var (client, response) = await RequestAsync(authority);
        Assert.Equal(200, response.Status);
        return (client, await AcceptUpstreamAsync());
    }

    [Fact]
    public async Task Connect_RelaysBothWays_AndPassesTheClientsHalfCloseOn()
    {
        await StartAsync();
        var (client, upstream) = await OpenTunnelAsync();

        await client.SendAllAsync("hello");
        Assert.Equal("hello", await upstream.ReceiveTextAsync(5));
        await upstream.SendAllAsync("world");
        Assert.Equal("world", await client.ReceiveTextAsync(5));

        client.Shutdown(SocketShutdown.Send);
        await upstream.AssertEndedAsync();
        await upstream.SendAllAsync("after");
        Assert.Equal("after", await client.ReceiveTextAsync(5));
        upstream.Shutdown(SocketShutdown.Send);
        await client.AssertEndedAsync();
    }

    [Fact]
    public async Task Connect_PassesTheDestinationsHalfCloseOn()
    {
        await StartAsync();
        var (client, upstream) = await OpenTunnelAsync();

        upstream.Shutdown(SocketShutdown.Send);
        await client.AssertEndedAsync();
        await client.SendAllAsync("still here");
        Assert.Equal("still here", await upstream.ReceiveTextAsync(10));
        client.Shutdown(SocketShutdown.Send);
        await upstream.AssertEndedAsync();
    }

    [Fact]
    public async Task Connect_RelaysMuchMoreThanABufferBothWaysAtOnce()
    {
        await StartAsync();
        var (client, upstream) = await OpenTunnelAsync();
        var up = new byte[1024 * 1024];
        var down = new byte[1024 * 1024];
        new Random(1).NextBytes(up);
        new Random(2).NextBytes(down);

        var sending = Task.WhenAll(client.SendAllAsync(up), upstream.SendAllAsync(down));
        var receivedUp = upstream.ReceiveExactlyAsync(up.Length);
        var receivedDown = client.ReceiveExactlyAsync(down.Length);
        await sending.WaitAsync(Patience, Cancellation);

        Assert.Equal(up, await receivedUp);
        Assert.Equal(down, await receivedDown);
    }

    [Fact]
    public async Task Connect_ForwardsBytesSentAheadOfThe200()
    {
        await StartAsync();
        var client = await ConnectAsync();

        await client.SendAllAsync("CONNECT github.com:443 HTTP/1.1\r\n\r\nearly bytes");

        Assert.Equal(200, (await client.ReadResponseAsync()).Status);
        var upstream = await AcceptUpstreamAsync();
        Assert.Equal("early bytes", await upstream.ReceiveTextAsync(11));
    }

    [Fact]
    public async Task Connect_AnswersWithOnlyAStatusLine()
    {
        await StartAsync();

        var (_, response) = await RequestAsync("github.com:443");

        Assert.Equal("HTTP/1.1 200 Connection established\r\n\r\n", response.Head);
    }

    [Theory]
    [InlineData("github.com:443", "github.com")]
    [InlineData("GitHub.COM.:443", "github.com")]
    [InlineData("internal.example.org:443", "internal.example.org")]
    public async Task NamedAllow_ReachesAnyAddress_APrivateOneToo(string authority, string name)
    {
        await StartAsync();

        var (_, response) = await RequestAsync(authority);

        Assert.Equal(200, response.Status);
        Assert.Equal([name], Resolver.Asked);
        var decided = await NextDecisionAsync();
        Assert.Equal(
            (EgressOutcome.Allowed, EgressReason.NamedAllow, name), (decided.Decision, decided.Reason, decided.Host));
    }

    [Fact]
    public async Task NamedAllow_ReachesAPrivateAddressInOpenEgressToo()
    {
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync("internal.example.org:443");

        Assert.Equal(200, response.Status);
        Assert.Equal([new IPEndPoint(IPAddress.Parse(InternalAddress), 443)], Connector.Attempts);
    }

    [Fact]
    public async Task OpenEgress_ConnectsToTheAddressItVetted_ResolvingOnce()
    {
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync("PyPI.org:443");

        Assert.Equal(200, response.Status);
        Assert.Equal(["pypi.org"], Resolver.Asked);
        Assert.Equal([new IPEndPoint(IPAddress.Parse(PypiAddress), 443)], Connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Allowed, EgressReason.OpenEgress), (decided.Decision, decided.Reason));
    }

    [Fact]
    public async Task OpenEgress_ConnectsToAMappedAddressAsTheIPv4AddressItVetted()
    {
        Resolver.Answer("mapped.example.net", "::ffff:" + PypiAddress);
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync("mapped.example.net:443");

        Assert.Equal(200, response.Status);
        Assert.Equal([new IPEndPoint(IPAddress.Parse(PypiAddress), 443)], Connector.Attempts);
    }

    [Fact]
    public async Task TriesEachAddressInTurn()
    {
        Resolver.Answer("many.example.net", "2606:4700::1", "203.0.113.9", PypiAddress);
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync("many.example.net:443");

        Assert.Equal(200, response.Status);
        Assert.Equal(
            ["[2606:4700::1]:443", "203.0.113.9:443", PypiAddress + ":443"],
            Connector.Attempts.Select(endpoint => endpoint.ToString()));
    }

    public static TheoryData<string, string, string, string, string> Refusals => new()
    {
        { NamedPolicy, "github.com:80", "github.com", nameof(EgressReason.Port), "Pen allows only port 443" },
        { OpenPolicy, "pypi.org:8443", "pypi.org", nameof(EgressReason.Port), "Pen allows only port 443" },
        { OpenPolicy, "127.0.0.1:443", "127.0.0.1", nameof(EgressReason.IpLiteral), "never allows an IP address" },
        { OpenPolicy, "0x7f.1:443", "0x7f.1", nameof(EgressReason.IpLiteral), "never allows an IP address" },
        { OpenPolicy, "2130706433:443", "2130706433", nameof(EgressReason.IpLiteral), "never allows an IP address" },
        { OpenPolicy, "[::1]:443", "[::1]", nameof(EgressReason.IpLiteral), "never allows an IP address" },
        { OpenPolicy, ":443", "", nameof(EgressReason.InvalidName), "isn't a host name" },
        { OpenPolicy, "exa_mple..com:443", "exa_mple..com", nameof(EgressReason.InvalidName), "isn't a host name" },
        { NamedPolicy, "GIST.GitHub.COM.:443", "gist.github.com", nameof(EgressReason.Denied), "deny beats allow" },
        { OpenPolicy, "gist.github.com:443", "gist.github.com", nameof(EgressReason.Denied), "deny beats allow" },
        { NamedPolicy, "pypi.org:443", "pypi.org", nameof(EgressReason.NotAllowed), "pen allow pypi.org" },
        { NamedPolicy, "github.com.evil.net:443", "github.com.evil.net", nameof(EgressReason.NotAllowed), "pen allow" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task RefusesWhatThePolicyDoesntAllow_WithA403NamingTheHost(
        string policy, string authority, string host, string reason, string explanation)
    {
        await StartAsync(policy);

        var (client, response) = await RequestAsync(authority);

        Assert.Equal(403, response.Status);
        Assert.Contains("Connection: close\r\n", response.Head, StringComparison.Ordinal);
        Assert.Contains($"Pen's proxy refused {host}:", response.Body, StringComparison.Ordinal);
        Assert.Contains(explanation, response.Body, StringComparison.Ordinal);
        await client.AssertEndedAsync();
        Assert.Empty(Connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal(
            (EgressOutcome.Refused, Enum.Parse<EgressReason>(reason), host),
            (decided.Decision, decided.Reason, decided.Host));
    }

    [Theory]
    [InlineData("127.0.0.1:443")]
    [InlineData("github.com:80")]
    [InlineData("gist.github.com:443")]
    [InlineData("pypi.org:443")]
    public async Task NeverLooksUpWhatThePolicyRefuses(string authority)
    {
        await StartAsync();

        await RequestAsync(authority);

        Assert.Empty(Resolver.Asked);
    }

    [Theory]
    [InlineData("metadata.example.net", "169.254.169.254")]
    [InlineData("v6.example.net", "fd00::1")]
    [InlineData("mapped.example.net", "::ffff:10.0.0.1")]
    [InlineData("mixed.example.net", PypiAddress, "192.168.1.1")]
    public async Task OpenEgress_RefusesAHostWithAnyPrivateAddress_WithoutSuggestingPenAllow(
        string host, params string[] addresses)
    {
        Resolver.Answer(host, addresses);
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync(host + ":443");

        Assert.Equal(403, response.Status);
        Assert.Contains("private address", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("pen allow", response.Body, StringComparison.Ordinal);
        Assert.Empty(Connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Refused, EgressReason.PrivateAddress), (decided.Decision, decided.Reason));
    }

    [Theory]
    [InlineData(NamedPolicy, "localhost", nameof(EgressReason.NotAllowed))]
    [InlineData(NamedPolicy, "_x.example.com", nameof(EgressReason.NotAllowed))]
    [InlineData(NamedPolicy, "-x.example.com", nameof(EgressReason.NotAllowed))]
    [InlineData(OpenPolicy, "localhost", nameof(EgressReason.PrivateAddress))]
    [InlineData(OpenPolicy, "proxy", nameof(EgressReason.PrivateAddress))]
    public async Task Refuses_WithoutSuggestingPenAllow_ForAHostPenAllowRejectsOrAPrivateAddress(
        string policy, string host, string reason)
    {
        Resolver.Answer(host, "127.0.0.1");
        await StartAsync(policy);

        var (_, response) = await RequestAsync(host + ":443");

        Assert.Equal(403, response.Status);
        Assert.Contains($"Pen's proxy refused {host}:443.", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("pen allow", response.Body, StringComparison.Ordinal);
        var decided = await NextDecisionAsync();
        Assert.Equal(
            (EgressOutcome.Refused, Enum.Parse<EgressReason>(reason)),
            (decided.Decision, decided.Reason));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenEgress_RefusesAHostThatDoesntResolve(bool emptyAnswer)
    {
        if (emptyAnswer)
            Resolver.Answer("nowhere.example.net");
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync("nowhere.example.net:443");

        Assert.Equal(403, response.Status);
        Assert.Contains("doesn't resolve", response.Body, StringComparison.Ordinal);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Refused, EgressReason.Unresolved), (decided.Decision, decided.Reason));
    }

    [Fact]
    public async Task OpenEgress_RefusesAHostWhoseLookupTimesOut()
    {
        Resolver.Hang("slow.example.net");
        await StartAsync(OpenPolicy, """ "ConnectTimeout": "00:00:00.300", """);

        var (_, response) = await RequestAsync("slow.example.net:443");

        Assert.Equal(403, response.Status);
        Assert.Equal(EgressReason.Unresolved, (await NextDecisionAsync()).Reason);
    }

    [Fact]
    public async Task NamedAllow_AnswersA503WhenTheHostDoesntResolve()
    {
        Resolver.Answer("github.com");
        await StartAsync();

        var (client, response) = await RequestAsync("github.com:443");

        Assert.Equal(503, response.Status);
        Assert.Equal("Pen's proxy couldn't reach github.com:443: it doesn't resolve.\n", response.Body);
        await client.AssertEndedAsync();
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Unreachable, EgressReason.Unresolved), (decided.Decision, decided.Reason));
    }

    [Fact]
    public async Task AnswersA503WhenEveryConnectionFails()
    {
        Resolver.Answer("github.com", "140.82.112.4", "140.82.112.5");
        await StartAsync();

        var (_, response) = await RequestAsync("github.com:443");

        Assert.Equal(503, response.Status);
        Assert.Contains("the connection failed", response.Body, StringComparison.Ordinal);
        Assert.Equal(2, Connector.Attempts.Count);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Unreachable, EgressReason.ConnectFailed), (decided.Decision, decided.Reason));
        Assert.Equal(1, Service<ProxyMetrics>().ReadTotals()["pen_proxy.egress.unreachable"]);
    }

    [Fact]
    public async Task AnswersA503AtTheConnectTimeout()
    {
        Connector.Hang(GithubAddress);
        await StartAsync(egress: """ "ConnectTimeout": "00:00:00.300", """);

        var (_, response) = await RequestAsync("github.com:443");

        Assert.Equal(503, response.Status);
        Assert.Contains("it took too long", response.Body, StringComparison.Ordinal);
        Assert.Equal(EgressReason.Timeout, (await NextDecisionAsync()).Reason);
    }

    [Fact]
    public async Task NamedAllow_AnswersA503WhenTheLookupTimesOut()
    {
        Resolver.Hang("github.com");
        await StartAsync(egress: """ "ConnectTimeout": "00:00:00.300", """);

        var (_, response) = await RequestAsync("github.com:443");

        Assert.Equal(503, response.Status);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Unreachable, EgressReason.Timeout), (decided.Decision, decided.Reason));
    }

    [Theory]
    [InlineData("CONNECT github.com HTTP/1.1\r\n\r\n", "CONNECT", "github.com")]
    [InlineData("CONNECT github.com: HTTP/1.1\r\n\r\n", "CONNECT", "github.com:")]
    [InlineData("CONNECT user@github.com:443 HTTP/1.1\r\n\r\n", "CONNECT", "user@github.com:443")]
    [InlineData("CONNECT github.com:443/ HTTP/1.1\r\n\r\n", "CONNECT", "github.com:443/")]
    [InlineData("CONNECT github.com:443 HTTP/1.1\r\nHost: x\r\n folded\r\n\r\n", "CONNECT", "github.com:443")]
    [InlineData("CONNECT github.com:443 HTTP/2\r\n\r\n", "CONNECT", "github.com:443")]
    [InlineData("CONNECT  github.com:443 HTTP/1.1\r\n\r\n", "CONNECT", "")]
    [InlineData("CONNECT gitéhub.com:443 HTTP/1.1\r\n\r\n", "CONNECT", "git?hub.com:443")]
    [InlineData("hello\r\n\r\n", "hello", "")]
    public async Task AnswersA400ToAMalformedRequest_AndPublishesTheRefusal(
        string request, string method, string target)
    {
        await StartAsync();
        var client = await ConnectAsync();

        await client.SendAllAsync(request);

        Assert.Equal(400, (await client.ReadResponseAsync()).Status);
        await client.AssertEndedAsync();
        Assert.Empty(Resolver.Asked);
        var decided = await NextDecisionAsync();
        Assert.Equal(
            (method, target, 0, EgressOutcome.Refused, EgressReason.Malformed),
            (decided.Method, decided.Host, decided.Port, decided.Decision, decided.Reason));
        Assert.Equal(1, ReadCounter("pen_proxy.egress.refused"));
    }

    [Theory]
    [InlineData("connect github.com:443 HTTP/1.1\r\n\r\n", "connect", "github.com:443")]
    [InlineData("POST / HTTP/1.1\r\nContent-Length: 0\r\n\r\n", "POST", "/")]
    [InlineData("GET https://github.com/ HTTP/1.1\r\nHost: github.com\r\n\r\n", "GET", "https://github.com/")]
    [InlineData("GET ftp://github.com/ HTTP/1.1\r\n\r\n", "GET", "ftp://github.com/")]
    [InlineData("OPTIONS * HTTP/1.1\r\n\r\n", "OPTIONS", "*")]
    [InlineData("GET github.com:80 HTTP/1.1\r\n\r\n", "GET", "github.com:80")]
    public async Task AnswersA400ToARequestItDoesntServe(string request, string method, string target)
    {
        await StartAsync();
        var client = await ConnectAsync();

        await client.SendAllAsync(request);

        var response = await client.ReadResponseAsync();
        Assert.Equal(400, response.Status);
        Assert.Contains("absolute http:// URLs", response.Body, StringComparison.Ordinal);
        await client.AssertEndedAsync();
        Assert.Empty(Resolver.Asked);
        Assert.Empty(Connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal(
            (method, target, EgressOutcome.Refused, EgressReason.Unsupported),
            (decided.Method, decided.Host, decided.Decision, decided.Reason));
    }

    [Fact]
    public async Task ReportsAtMost256CharactersOfAHost_InTheEventAndThe403()
    {
        await StartAsync();
        var host = new string('a', 300) + ".example.com";

        var (_, response) = await RequestAsync(host + ":443");

        Assert.Equal(403, response.Status);
        var decided = await NextDecisionAsync();
        Assert.Equal(EgressReason.InvalidName, decided.Reason);
        Assert.Equal(host[..256], decided.Host);
        Assert.Contains($"refused {host[..256]}:443.", response.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsAtMost256CharactersOfAMalformedTarget()
    {
        await StartAsync();
        var client = await ConnectAsync();
        var target = new string('x', 1000);

        await client.SendAllAsync($"CONNECT {target} HTTP/1.1\r\n\r\n");

        Assert.Equal(400, (await client.ReadResponseAsync()).Status);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressReason.Malformed, target[..256]), (decided.Reason, decided.Host));
    }

    [Fact]
    public async Task AnswersA431ToAHeadOverTheLimit_ThatHasntEnded()
    {
        await StartAsync(egress: """ "MaxRequestHeaderBytes": 1024, """);
        var client = await ConnectAsync();

        await client.SendAllAsync("CONNECT github.com:443 HTTP/1.1\r\nX-Big: " + new string('a', 4096));

        Assert.Equal(431, (await client.ReadResponseAsync()).Status);
        client.Shutdown(SocketShutdown.Send);
        await client.AssertEndedAsync();
        var decided = await NextDecisionAsync();
        Assert.Equal(
            ("CONNECT", "github.com:443", EgressReason.Malformed), (decided.Method, decided.Host, decided.Reason));
    }

    [Fact]
    public async Task AnswersA431ToAWholeHeadOverTheLimit()
    {
        await StartAsync(egress: """ "MaxRequestHeaderBytes": 1024, """);
        var client = await ConnectAsync();

        await client.SendAllAsync("CONNECT github.com:443 HTTP/1.1\r\nX-Big: " + new string('a', 1100) + "\r\n\r\n");

        Assert.Equal(431, (await client.ReadResponseAsync()).Status);
        Assert.Empty(Resolver.Asked);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Refused, EgressReason.Malformed), (decided.Decision, decided.Reason));
    }

    [Fact]
    public async Task ServesAHeadJustUnderTheLimit()
    {
        await StartAsync(egress: """ "MaxRequestHeaderBytes": 1024, """);
        var client = await ConnectAsync();
        const string start = "CONNECT github.com:443 HTTP/1.1\r\nX-Big: ";
        var head = start + new string('a', 1024 - start.Length - 4) + "\r\n\r\n";

        await client.SendAllAsync(head);

        Assert.Equal(1024, head.Length);
        Assert.Equal(200, (await client.ReadResponseAsync()).Status);
    }

    [Fact]
    public async Task ReadsAHeadSentByteByByte()
    {
        await StartAsync();
        var client = await ConnectAsync();

        foreach (var c in "CONNECT github.com:443 HTTP/1.1\r\nHost: github.com:443\r\n\r\n")
        {
            await client.SendAllAsync(c.ToString());
            await Task.Delay(1, Cancellation);
        }

        Assert.Equal(200, (await client.ReadResponseAsync()).Status);
    }

    [Fact]
    public async Task AnswersA408WhenTheHeadIsntInByTheRequestTimeout()
    {
        await StartAsync(egress: """ "RequestTimeout": "00:00:00.300", """);
        var client = await ConnectAsync();

        await client.SendAllAsync("CONNECT github.com:443 HTTP/1.1\r\n");

        Assert.Equal(408, (await client.ReadResponseAsync()).Status);
        await client.AssertEndedAsync();
        var decided = await NextDecisionAsync();
        Assert.Equal(
            ("CONNECT", "github.com:443", EgressReason.Malformed), (decided.Method, decided.Host, decided.Reason));
    }

    [Fact]
    public async Task AnswersA408ToAClientThatSendsNothing_AndPublishesTheRefusal()
    {
        await StartAsync(egress: """ "RequestTimeout": "00:00:00.300", """);
        var client = await ConnectAsync();

        Assert.Equal(408, (await client.ReadResponseAsync()).Status);

        var decided = await NextDecisionAsync();
        Assert.Equal(("", "", EgressReason.Malformed), (decided.Method, decided.Host, decided.Reason));
    }

    [Fact]
    public async Task ClosesATunnelAtTheIdleTimeout_WhenTheDestinationNeverReadsWhatWasSentAheadOfThe200()
    {
        // The upstream's connection takes no more, so the bytes that arrive with the head wait to be sent.
        Connector.FillSendBuffer = true;
        await StartAsync(egress: """ "IdleTimeout": "00:00:00.300", """);
        var client = await ConnectAsync();

        await client.SendAllAsync([.. "CONNECT github.com:443 HTTP/1.1\r\n\r\n"u8, .. new byte[64 << 10]]);

        Assert.Equal(200, (await client.ReadResponseAsync()).Status);
        await AcceptUpstreamAsync();
        // Well before anything else would end the connection.
        await client.AssertClosedAsync().WaitAsync(TimeSpan.FromSeconds(2), Cancellation);
    }

    [Fact]
    public async Task ClosesATunnelIdleForTheIdleTimeout()
    {
        await StartAsync(egress: """ "IdleTimeout": "00:00:00.300", """);
        var (client, upstream) = await OpenTunnelAsync();

        await client.SendAllAsync("one");
        Assert.Equal("one", await upstream.ReceiveTextAsync(3));

        await client.AssertClosedAsync();
        await upstream.AssertClosedAsync();
    }

    [Fact]
    public async Task RefusesConnectionsOverTheLimitAtOnce_AndServesAgainOnceOneCloses()
    {
        await StartAsync(egress: """ "MaxConnections": 2, "Ask": { "MaxHeldConnections": 1 }, """);
        var first = await ConnectAsync();
        await ConnectAsync();
        await WaitForAcceptsAsync(2);

        var third = await ConnectAsync();
        var refusal = await third.ReadResponseAsync();

        Assert.Equal(503, refusal.Status);
        Assert.Contains("limit of 2 connections", refusal.Body, StringComparison.Ordinal);
        await third.AssertClosedAsync();
        Assert.Equal(1, ReadCounter("pen_proxy.egress.busy"));

        first.Dispose();
        var deadline = DateTime.UtcNow + Patience;
        for (var accepted = 3; ; accepted++)
        {
            var busy = ReadCounter("pen_proxy.egress.busy");
            var next = await ConnectAsync();
            await WaitForAcceptsAsync(accepted + 1);
            if (ReadCounter("pen_proxy.egress.busy") == busy)
            {
                await next.SendAllAsync("CONNECT github.com:443 HTTP/1.1\r\n\r\n");
                Assert.Equal(200, (await next.ReadResponseAsync()).Status);
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, "the proxy didn't serve again once a connection closed");
            await Task.Delay(20, Cancellation);
        }
    }

    private long ReadCounter(string name) => Service<ProxyMetrics>().ReadTotals()[name];

    /// <summary>Waits until the listener has served or refused <paramref name="count"/> connections.</summary>
    private async Task WaitForAcceptsAsync(long count)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (ReadCounter("pen_proxy.egress.connections") + ReadCounter("pen_proxy.egress.busy") < count)
        {
            Assert.True(DateTime.UtcNow < deadline, "the proxy didn't accept the connection");
            await Task.Delay(5, Cancellation);
        }
    }

    [Fact]
    public async Task DecidesUnderThePolicyInForce()
    {
        await StartAsync();
        Assert.Equal(403, (await RequestAsync("pypi.org:443")).Response.Status);

        Service<PolicyHolder>().TryReplace(new EgressPolicy(["pypi.org"], false, [], []), 1);

        Assert.Equal(200, (await RequestAsync("pypi.org:443")).Response.Status);
    }

    [Fact]
    public async Task PublishesOneEventPerDecision()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
        await StartAsync(time: time);

        await RequestAsync("GitHub.com:443");
        await RequestAsync("pypi.org:443");

        Assert.Equal(
            new EgressDecided(
                time.GetUtcNow(), "127.0.0.1", "CONNECT", "github.com", 443, EgressOutcome.Allowed,
                EgressReason.NamedAllow),
            await NextDecisionAsync());
        Assert.Equal(
            new EgressDecided(
                time.GetUtcNow(), "127.0.0.1", "CONNECT", "pypi.org", 443, EgressOutcome.Refused,
                EgressReason.NotAllowed),
            await NextDecisionAsync());
        AssertNoDecision();
        var totals = Service<ProxyMetrics>().ReadTotals();
        Assert.Equal(1, totals["pen_proxy.egress.allowed"]);
        Assert.Equal(1, totals["pen_proxy.egress.refused"]);
        Assert.Equal(2, totals["pen_proxy.egress.connections"]);
    }

    [Fact]
    public async Task ReportsReadyOnceListening()
    {
        await StartAsync();

        var component = Assert.Single(
            Service<Readiness>().Snapshot().Components, component => component.Component == EgressProxy.ComponentName);
        Assert.Equal(HealthState.Ready, component.State);
        Assert.NotEqual(0, Proxy.Port);
    }

    [Fact]
    public async Task Stopping_ClosesEveryConnection_AndStopsListening()
    {
        await StartAsync();
        var (client, upstream) = await OpenTunnelAsync();
        var waiting = await ConnectAsync();
        await Host.StopAsync(Cancellation).WaitAsync(Patience, Cancellation);

        await client.AssertClosedAsync();
        await waiting.AssertClosedAsync();
        await upstream.AssertClosedAsync();
        using var late = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await Assert.ThrowsAsync<SocketException>(async () => await late.ConnectAsync(Proxy, Cancellation));
    }

    [Fact]
    public void IsOneOfTheFeatures()
    {
        var feature = Assert.Single(ProxyFeatures.All, feature => feature.Name == "egress");

        Assert.Equal([EgressProxy.ComponentName], feature.Components);
    }

    [Fact]
    public void RunsWithTheControlChannel_SharingThePolicy()
    {
        var json = $$"""
            {
              "Features": ["control", "egress"],
              "Control": { "SocketPath": "{{Path.Combine(Dir.Path, "control.sock")}}" },
              "Egress": { "ListenAddress": "127.0.0.1", "Port": 0 }
            }
            """;
        using var host = TestProxyHost.CreateBuilder(Dir, json, [.. ProxyFeatures.All]).Build();

        Assert.Single(host.Services.GetServices<PolicyHolder>());
        Assert.NotNull(host.Services.GetService<EgressListener>());
    }

}

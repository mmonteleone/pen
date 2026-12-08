using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Egress;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Shared.Control;
using Pen.Shared.Egress;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The egress proxy over loopback sockets, with a scripted resolver and upstream.</summary>
public sealed class EgressProxyTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>Allows GitHub and an internal host by name, and denies gists.</summary>
    private const string NamedPolicy =
        """{ "NamedAllow": ["github.com", "internal.example.org"], "Deny": ["gist.github.com"] }""";

    /// <summary>Open egress, with an internal host allowed by name, and gists denied.</summary>
    private const string OpenPolicy =
        """{ "NamedAllow": ["internal.example.org"], "Open": true, "Deny": ["gist.github.com"] }""";

    private const string GithubAddress = "140.82.112.3";
    private const string InternalAddress = "10.1.2.3";
    private const string PypiAddress = "151.101.0.223";

    private readonly TempDir _dir = new("pen-proxy.");
    private readonly ScriptedResolver _resolver = new();
    private readonly ScriptedConnector _connector = new();
    private readonly TestUpstream _upstream = new();
    private readonly List<Socket> _sockets = [];
    private IHost? _host;
    private EventSubscription? _events;
    private IPEndPoint? _proxy;

    public EgressProxyTests()
    {
        _resolver.Answer("github.com", GithubAddress);
        _resolver.Answer("internal.example.org", InternalAddress);
        _resolver.Answer("pypi.org", PypiAddress);
        _connector.Reach(GithubAddress, _upstream.EndPoint);
        _connector.Reach(InternalAddress, _upstream.EndPoint);
        _connector.Reach(PypiAddress, _upstream.EndPoint);
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private IPEndPoint Proxy => _proxy ?? throw new InvalidOperationException("the proxy isn't started");

    public async ValueTask DisposeAsync()
    {
        foreach (var socket in _sockets)
            socket.Dispose();
        _events?.Dispose();
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }
        _upstream.Dispose();
        _dir.Dispose();
    }

    /// <summary>Starts pen-proxy with the egress proxy on loopback, subscribes to its events, and waits until it's
    /// ready.</summary>
    /// <param name="policy">proxy.json's Policy.</param>
    /// <param name="egress">More of its Egress members, each followed by a comma.</param>
    /// <param name="time">The clock, the system's when null.</param>
    private async Task StartAsync(string policy = NamedPolicy, string egress = "", TimeProvider? time = null)
    {
        var json = $$"""
            {
              "Features": ["egress"],
              "Egress": { {{egress}} "ListenAddress": "127.0.0.1", "Port": 0 },
              "Policy": {{policy}}
            }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json, time ?? TimeProvider.System, EgressProxy.Feature);
        builder.Services.Replace(ServiceDescriptor.Singleton<IHostResolver>(_resolver));
        builder.Services.Replace(ServiceDescriptor.Singleton<IUpstreamConnector>(_connector));
        _host = builder.Build();
        _events = _host.Services.GetRequiredService<EventPublisher>().Subscribe();
        await _host.StartAsync(Cancellation);
        var readiness = _host.Services.GetRequiredService<Readiness>();
        var deadline = DateTime.UtcNow + Patience;
        while (!readiness.Snapshot().IsReady)
        {
            Assert.True(DateTime.UtcNow < deadline, "the egress proxy didn't get ready");
            await Task.Delay(10, Cancellation);
        }
        _proxy = _host.Services.GetRequiredService<EgressListener>().LocalEndPoint;
    }

    private async Task<Socket> ConnectAsync()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _sockets.Add(socket);
        await socket.ConnectAsync(Proxy, Cancellation);
        return socket;
    }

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
        var upstream = await _upstream.AcceptAsync();
        _sockets.Add(upstream);
        return (client, upstream);
    }

    /// <summary>Takes the next event, waiting for it.</summary>
    private async Task<EgressDecided> NextDecisionAsync()
    {
        Assert.NotNull(_events);
        var next = await _events.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);
        return Assert.IsType<EgressDecided>(next);
    }

    private void AssertNoDecision()
    {
        Assert.NotNull(_events);
        Assert.False(_events.Reader.TryRead(out var unexpected), $"an event was published: {unexpected}");
    }

    private T Service<T>()
        where T : notnull =>
        (_host ?? throw new InvalidOperationException("the proxy isn't started")).Services.GetRequiredService<T>();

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
        var upstream = await _upstream.AcceptAsync();
        _sockets.Add(upstream);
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
        Assert.Equal([name], _resolver.Asked);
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
        Assert.Equal([new IPEndPoint(IPAddress.Parse(InternalAddress), 443)], _connector.Attempts);
    }

    [Fact]
    public async Task OpenEgress_ConnectsToTheAddressItVetted_ResolvingOnce()
    {
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync("PyPI.org:443");

        Assert.Equal(200, response.Status);
        Assert.Equal(["pypi.org"], _resolver.Asked);
        Assert.Equal([new IPEndPoint(IPAddress.Parse(PypiAddress), 443)], _connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Allowed, EgressReason.OpenEgress), (decided.Decision, decided.Reason));
    }

    [Fact]
    public async Task OpenEgress_ConnectsToAMappedAddressAsTheIPv4AddressItVetted()
    {
        _resolver.Answer("mapped.example.net", "::ffff:" + PypiAddress);
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync("mapped.example.net:443");

        Assert.Equal(200, response.Status);
        Assert.Equal([new IPEndPoint(IPAddress.Parse(PypiAddress), 443)], _connector.Attempts);
    }

    [Fact]
    public async Task TriesEachAddressInTurn()
    {
        _resolver.Answer("many.example.net", "2606:4700::1", "203.0.113.9", PypiAddress);
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync("many.example.net:443");

        Assert.Equal(200, response.Status);
        Assert.Equal(
            ["[2606:4700::1]:443", "203.0.113.9:443", PypiAddress + ":443"],
            _connector.Attempts.Select(endpoint => endpoint.ToString()));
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
        Assert.Empty(_connector.Attempts);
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

        Assert.Empty(_resolver.Asked);
    }

    [Theory]
    [InlineData("localhost", "127.0.0.1")]
    [InlineData("metadata.example.net", "169.254.169.254")]
    [InlineData("v6.example.net", "fd00::1")]
    [InlineData("mapped.example.net", "::ffff:10.0.0.1")]
    [InlineData("mixed.example.net", PypiAddress, "192.168.1.1")]
    public async Task OpenEgress_RefusesAHostWithAnyPrivateAddress(string host, params string[] addresses)
    {
        _resolver.Answer(host, addresses);
        await StartAsync(OpenPolicy);

        var (_, response) = await RequestAsync(host + ":443");

        Assert.Equal(403, response.Status);
        Assert.Contains("private address", response.Body, StringComparison.Ordinal);
        Assert.Contains($"pen allow {host}", response.Body, StringComparison.Ordinal);
        Assert.Empty(_connector.Attempts);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Refused, EgressReason.PrivateAddress), (decided.Decision, decided.Reason));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenEgress_RefusesAHostThatDoesntResolve(bool emptyAnswer)
    {
        if (emptyAnswer)
            _resolver.Answer("nowhere.example.net");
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
        _resolver.Hang("slow.example.net");
        await StartAsync(OpenPolicy, """ "ConnectTimeout": "00:00:00.300", """);

        var (_, response) = await RequestAsync("slow.example.net:443");

        Assert.Equal(403, response.Status);
        Assert.Equal(EgressReason.Unresolved, (await NextDecisionAsync()).Reason);
    }

    [Fact]
    public async Task NamedAllow_AnswersA503WhenTheHostDoesntResolve()
    {
        _resolver.Answer("github.com");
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
        _resolver.Answer("github.com", "140.82.112.4", "140.82.112.5");
        await StartAsync();

        var (_, response) = await RequestAsync("github.com:443");

        Assert.Equal(503, response.Status);
        Assert.Contains("the connection failed", response.Body, StringComparison.Ordinal);
        Assert.Equal(2, _connector.Attempts.Count);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Unreachable, EgressReason.ConnectFailed), (decided.Decision, decided.Reason));
        Assert.Equal(1, Service<ProxyMetrics>().ReadTotals()["pen_proxy.egress.unreachable"]);
    }

    [Fact]
    public async Task AnswersA503AtTheConnectTimeout()
    {
        _connector.Hang(GithubAddress);
        await StartAsync(egress: """ "ConnectTimeout": "00:00:00.300", """);

        var (_, response) = await RequestAsync("github.com:443");

        Assert.Equal(503, response.Status);
        Assert.Contains("it took too long", response.Body, StringComparison.Ordinal);
        Assert.Equal(EgressReason.Timeout, (await NextDecisionAsync()).Reason);
    }

    [Fact]
    public async Task NamedAllow_AnswersA503WhenTheLookupTimesOut()
    {
        _resolver.Hang("github.com");
        await StartAsync(egress: """ "ConnectTimeout": "00:00:00.300", """);

        var (_, response) = await RequestAsync("github.com:443");

        Assert.Equal(503, response.Status);
        var decided = await NextDecisionAsync();
        Assert.Equal((EgressOutcome.Unreachable, EgressReason.Timeout), (decided.Decision, decided.Reason));
    }

    [Theory]
    [InlineData("CONNECT github.com HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT github.com: HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT user@github.com:443 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT github.com:443/ HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT github.com:443 HTTP/1.1\r\nHost: x\r\n folded\r\n\r\n")]
    [InlineData("CONNECT github.com:443 HTTP/2\r\n\r\n")]
    [InlineData("CONNECT  github.com:443 HTTP/1.1\r\n\r\n")]
    [InlineData("hello\r\n\r\n")]
    public async Task AnswersA400ToAMalformedRequest(string request)
    {
        await StartAsync();
        var client = await ConnectAsync();

        await client.SendAllAsync(request);

        Assert.Equal(400, (await client.ReadResponseAsync()).Status);
        await client.AssertEndedAsync();
        AssertNoDecision();
        Assert.Empty(_resolver.Asked);
    }

    [Theory]
    [InlineData("GET http://github.com/ HTTP/1.1\r\nHost: github.com\r\n\r\n")]
    [InlineData("connect github.com:443 HTTP/1.1\r\n\r\n")]
    [InlineData("POST / HTTP/1.1\r\nContent-Length: 0\r\n\r\n")]
    public async Task AnswersA405ToAnythingButConnect(string request)
    {
        await StartAsync();
        var client = await ConnectAsync();

        await client.SendAllAsync(request);

        var response = await client.ReadResponseAsync();
        Assert.Equal(405, response.Status);
        Assert.Contains("Allow: CONNECT\r\n", response.Head, StringComparison.Ordinal);
        Assert.Empty(_resolver.Asked);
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
    }

    [Fact]
    public async Task AnswersA431ToAWholeHeadOverTheLimit()
    {
        await StartAsync(egress: """ "MaxRequestHeaderBytes": 1024, """);
        var client = await ConnectAsync();

        await client.SendAllAsync("CONNECT github.com:443 HTTP/1.1\r\nX-Big: " + new string('a', 1100) + "\r\n\r\n");

        Assert.Equal(431, (await client.ReadResponseAsync()).Status);
        Assert.Empty(_resolver.Asked);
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
        await StartAsync(egress: """ "MaxConnections": 2, """);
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
        Assert.NotNull(_host);

        await _host.StopAsync(Cancellation).WaitAsync(Patience, Cancellation);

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
              "Control": { "SocketPath": "{{Path.Combine(_dir.Path, "control.sock")}}" },
              "Egress": { "ListenAddress": "127.0.0.1", "Port": 0 }
            }
            """;
        using var host = TestProxyHost.CreateBuilder(_dir, json, [.. ProxyFeatures.All]).Build();

        Assert.Single(host.Services.GetServices<PolicyHolder>());
        Assert.NotNull(host.Services.GetService<EgressListener>());
    }

}

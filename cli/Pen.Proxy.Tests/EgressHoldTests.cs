using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Egress;
using Pen.Proxy.Events;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Tests;

/// <summary>The egress proxy holding requests no rule allows while someone can answer, over loopback sockets.
/// </summary>
public sealed class EgressHoldTests : EgressProxyHarness
{
    private static readonly TimeSpan HoldTimeout = TimeSpan.FromSeconds(45);

    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));

    private EgressAsks Asks => Service<EgressAsks>();

    private PolicyHolder Policy => Service<PolicyHolder>();

    /// <summary>Starts the proxy on the manual clock with someone asking.</summary>
    private async Task StartAskingAsync(string policy = NamedPolicy, string egress = "")
    {
        await StartAsync(policy, egress, _time);
        Asks.AddAsker();
    }

    /// <summary>Sends a CONNECT for <paramref name="authority"/>, without reading the answer.</summary>
    private async Task<Socket> SendConnectAsync(string authority)
    {
        var client = await ConnectAsync();
        await client.SendAllAsync($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
        return client;
    }

    /// <summary>Sends a CONNECT for <paramref name="authority"/> and waits for its ask to open.</summary>
    private async Task<(Socket Client, EgressAsked Asked)> HoldAsync(string authority)
    {
        var client = await SendConnectAsync(authority);
        return (client, await NextEventAsync<EgressAsked>());
    }

    /// <summary>Waits until <paramref name="count"/> requests are held.</summary>
    private async Task WaitForHeldAsync(int count)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (Asks.Held != count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"{Asks.Held} requests are held, not {count}");
            await Task.Delay(5, Cancellation);
        }
    }

    private long ReadCounter(string name) => Service<ProxyMetrics>().ReadTotals()[name];

    [Fact]
    public async Task WithNobodyAsking_RefusesAtOnce_AsBefore()
    {
        await StartAsync(time: _time);

        var client = await SendConnectAsync("pypi.org:443");

        Assert.Equal(403, (await client.ReadResponseAsync()).Status);
        var decided = await NextEventAsync<EgressDecided>();
        Assert.Equal((EgressReason.NotAllowed, 0L), (decided.Reason, decided.HeldMilliseconds));
        Assert.Equal(0, ReadCounter("pen_proxy.egress.held"));
    }

    [Fact]
    public async Task OpensAnAsk_WithItsDeadline()
    {
        await StartAskingAsync();

        var (_, asked) = await HoldAsync("PyPI.org.:443");

        var now = _time.GetUtcNow();
        Assert.Equal(new EgressAsked(1, now, "127.0.0.1", "CONNECT", "pypi.org", 443, now + HoldTimeout), asked);
        await WaitForHeldAsync(1);
        Assert.Equal(1, ReadCounter("pen_proxy.egress.held"));
    }

    [Fact]
    public async Task HeldThenAllowedByAPolicy_GoesOnUnderTheNewRuling()
    {
        Resolver.Answer("example.net", PypiAddress);
        await StartAskingAsync();
        var (client, asked) = await HoldAsync("example.net:443");
        _time.Advance(TimeSpan.FromSeconds(2));

        Policy.TryReplace(new EgressPolicy([], open: true, deny: [], toolDomains: []), 1);

        Assert.Equal(200, (await client.ReadResponseAsync()).Status);
        Assert.Equal(new PolicyApplied(1), await NextEventAsync());
        Assert.Equal(new EgressAskEnded(asked.Id, _time.GetUtcNow(), AskOutcome.Allowed), await NextEventAsync());
        var decided = await NextEventAsync<EgressDecided>();
        Assert.Equal(
            (EgressOutcome.Allowed, EgressReason.OpenEgress, 2000L),
            (decided.Decision, decided.Reason, decided.HeldMilliseconds));
        Assert.Equal(0, Asks.Held);
    }

    [Fact]
    public async Task HeldThenAllowedByAPolicy_StillGetsTheNewRulingsChecks()
    {
        // Open egress alone allows it now, and it resolves to a private address.
        Resolver.Answer("intranet.example.net", InternalAddress);
        await StartAskingAsync();
        var (client, _) = await HoldAsync("intranet.example.net:443");

        Policy.TryReplace(new EgressPolicy([], open: true, deny: [], toolDomains: []), 1);

        Assert.Equal(403, (await client.ReadResponseAsync()).Status);
        await NextEventAsync<PolicyApplied>();
        await NextEventAsync<EgressAskEnded>();
        var decided = await NextEventAsync<EgressDecided>();
        Assert.Equal(EgressReason.PrivateAddress, decided.Reason);
    }

    [Fact]
    public async Task HeldThenDeniedByAPolicy_IsRefusedAsDenied()
    {
        await StartAskingAsync();
        var (client, _) = await HoldAsync("pypi.org:443");

        Policy.TryReplace(new EgressPolicy(["github.com"], open: false, deny: ["pypi.org"], toolDomains: []), 1);

        var response = await client.ReadResponseAsync();
        Assert.Equal(403, response.Status);
        Assert.Contains("deny", response.Body, StringComparison.OrdinalIgnoreCase);
        await NextEventAsync<PolicyApplied>();
        Assert.Equal(AskOutcome.Denied, (await NextEventAsync<EgressAskEnded>()).Outcome);
        var decided = await NextEventAsync<EgressDecided>();
        Assert.Equal((EgressOutcome.Refused, EgressReason.Denied), (decided.Decision, decided.Reason));
        Assert.Empty(Resolver.Asked);
    }

    [Fact]
    public async Task APolicyThatStillDoesntAllowIt_LeavesItWaiting()
    {
        await StartAskingAsync();
        await HoldAsync("pypi.org:443");

        Policy.TryReplace(new EgressPolicy(["github.com", "example.net"], false, [], []), 1);

        await NextEventAsync<PolicyApplied>();
        AssertNoDecision();
        Assert.Equal(1, Asks.Held);
    }

    [Fact]
    public async Task APolicyAllowingOneHeldHost_LeavesAnotherWaiting()
    {
        await StartAskingAsync();
        var (pypi, pypiAsked) = await HoldAsync("pypi.org:443");
        var (other, otherAsked) = await HoldAsync("example.net:443");

        Policy.TryReplace(new EgressPolicy(["pypi.org"], false, [], []), 1);

        Assert.Equal(200, (await pypi.ReadResponseAsync()).Status);
        await NextEventAsync<PolicyApplied>();
        Assert.Equal(pypiAsked.Id, (await NextEventAsync<EgressAskEnded>()).Id);
        Assert.Equal("pypi.org", (await NextEventAsync<EgressDecided>()).Host);
        Assert.Equal(1, Asks.Held);
        Assert.Equal([otherAsked], Asks.ListOpen(out _));

        Assert.True(Asks.Answer(otherAsked.Id, AskVerdict.Refuse));
        Assert.Equal(403, (await other.ReadResponseAsync()).Status);
    }

    [Fact]
    public async Task Once_LetsTheRequestThroughToAnyAddress_WithItsOwnReason()
    {
        Resolver.Answer("build.corp.example", InternalAddress);
        await StartAskingAsync();
        var (client, asked) = await HoldAsync("build.corp.example:443");
        _time.Advance(TimeSpan.FromMilliseconds(1500));

        Assert.True(Asks.Answer(asked.Id, AskVerdict.Once));

        Assert.Equal(200, (await client.ReadResponseAsync()).Status);
        Assert.Equal([new IPEndPoint(IPAddress.Parse(InternalAddress), 443)], Connector.Attempts);
        Assert.Equal(AskOutcome.Once, (await NextEventAsync<EgressAskEnded>()).Outcome);
        var decided = await NextEventAsync<EgressDecided>();
        Assert.Equal(
            (EgressOutcome.Allowed, EgressReason.AllowedOnce, 1500L),
            (decided.Decision, decided.Reason, decided.HeldMilliseconds));
        // The policy didn't change: the next request asks again.
        await HoldAsync("build.corp.example:443");
    }

    [Fact]
    public async Task Once_ForwardsAHeldPlainHttpRequest()
    {
        await StartAskingAsync();
        var client = await ConnectAsync();
        await client.SendAllAsync("GET http://pypi.org/simple/ HTTP/1.1\r\nHost: pypi.org\r\n\r\n");
        var asked = await NextEventAsync<EgressAsked>();
        Assert.Equal(("GET", 80), (asked.Method, asked.Port));

        Asks.Answer(asked.Id, AskVerdict.Once);

        var upstream = await AcceptUpstreamAsync();
        Assert.StartsWith("GET /simple/ HTTP/1.1\r\n", await upstream.ReadHeadAsync(), StringComparison.Ordinal);
        await upstream.SendAllAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        Assert.Equal("ok", (await client.ReadResponseAsync()).Body);
    }

    [Fact]
    public async Task Refuse_RefusesAsNotAllowed()
    {
        await StartAskingAsync();
        var (client, asked) = await HoldAsync("pypi.org:443");

        Assert.True(Asks.Answer(asked.Id, AskVerdict.Refuse));

        var response = await client.ReadResponseAsync();
        Assert.Equal(403, response.Status);
        Assert.Contains("pen allow pypi.org", response.Body, StringComparison.Ordinal);
        Assert.Equal(AskOutcome.Refused, (await NextEventAsync<EgressAskEnded>()).Outcome);
        var decided = await NextEventAsync<EgressDecided>();
        Assert.Equal((EgressReason.NotAllowed, 1L), (decided.Reason, decided.HeldMilliseconds));
        Assert.False(Asks.Answer(asked.Id, AskVerdict.Once));
    }

    [Fact]
    public async Task Timeout_RefusesAtTheDeadline()
    {
        await StartAskingAsync();
        var (client, asked) = await HoldAsync("pypi.org:443");

        _time.Advance(HoldTimeout - TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, Asks.Held);
        _time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(403, (await client.ReadResponseAsync()).Status);
        Assert.Equal(
            new EgressAskEnded(asked.Id, asked.Deadline, AskOutcome.Timeout), await NextEventAsync<EgressAskEnded>());
        Assert.Equal(45_000, (await NextEventAsync<EgressDecided>()).HeldMilliseconds);
    }

    [Fact]
    public async Task AJoiningRequest_SharesTheAsksDeadline()
    {
        await StartAskingAsync();
        var (first, _) = await HoldAsync("pypi.org:443");
        _time.Advance(TimeSpan.FromSeconds(40));
        var second = await SendConnectAsync("pypi.org:443");
        await WaitForHeldAsync(2);

        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(403, (await first.ReadResponseAsync()).Status);
        Assert.Equal(403, (await second.ReadResponseAsync()).Status);
        Assert.Equal(AskOutcome.Timeout, (await NextEventAsync<EgressAskEnded>()).Outcome);
        long[] held =
        [
            (await NextEventAsync<EgressDecided>()).HeldMilliseconds,
            (await NextEventAsync<EgressDecided>()).HeldMilliseconds,
        ];
        Assert.Equal([5_000L, 45_000L], held.Order());
    }

    [Fact]
    public async Task TheLastAskerLeaving_RefusesEveryHoldAtOnce()
    {
        await StartAskingAsync();
        Asks.AddAsker();
        var (pypi, _) = await HoldAsync("pypi.org:443");
        var (other, _) = await HoldAsync("example.net:443");

        Asks.RemoveAsker();
        Assert.Equal(2, Asks.Held);
        Asks.RemoveAsker();

        Assert.Equal(403, (await pypi.ReadResponseAsync()).Status);
        Assert.Equal(403, (await other.ReadResponseAsync()).Status);
        Assert.Equal(AskOutcome.NoAskers, (await NextEventAsync<EgressAskEnded>()).Outcome);
        Assert.Equal(AskOutcome.NoAskers, (await NextEventAsync<EgressAskEnded>()).Outcome);
        Assert.Equal(0, Asks.Held);
        Assert.Empty(Asks.ListOpen(out _));
    }

    [Fact]
    public async Task CoalescesRequestsForTheSameHostAndPort_IntoOneAsk()
    {
        await StartAskingAsync();
        var (first, asked) = await HoldAsync("pypi.org:443");
        var second = await SendConnectAsync("PYPI.org:443");
        await WaitForHeldAsync(2);
        // Another port is another ask.
        var http = await ConnectAsync();
        await http.SendAllAsync("GET http://pypi.org/ HTTP/1.1\r\nHost: pypi.org\r\n\r\n");
        var otherPort = await NextEventAsync<EgressAsked>();
        Assert.Equal((80, asked.Id + 1), (otherPort.Port, otherPort.Id));

        Asks.Answer(asked.Id, AskVerdict.Once);

        Assert.Equal(200, (await first.ReadResponseAsync()).Status);
        Assert.Equal(200, (await second.ReadResponseAsync()).Status);
        Assert.Equal(AskOutcome.Once, (await NextEventAsync<EgressAskEnded>()).Outcome);
        Assert.Equal(EgressReason.AllowedOnce, (await NextEventAsync<EgressDecided>()).Reason);
        Assert.Equal(EgressReason.AllowedOnce, (await NextEventAsync<EgressDecided>()).Reason);
        Assert.Equal(1, Asks.Held);
    }

    [Fact]
    public async Task PastMaxHeldConnections_RefusesAtOnce()
    {
        await StartAskingAsync(egress: """ "Ask": { "MaxHeldConnections": 1 }, """);
        await HoldAsync("pypi.org:443");

        var joining = await SendConnectAsync("pypi.org:443");
        var another = await SendConnectAsync("example.net:443");

        Assert.Equal(403, (await joining.ReadResponseAsync()).Status);
        Assert.Equal(403, (await another.ReadResponseAsync()).Status);
        Assert.Equal(0, (await NextEventAsync<EgressDecided>()).HeldMilliseconds);
        Assert.Equal(0, (await NextEventAsync<EgressDecided>()).HeldMilliseconds);
        Assert.Equal(2, ReadCounter("pen_proxy.egress.hold_limited"));
        Assert.Equal(1, Asks.Held);
    }

    [Fact]
    public async Task PastMaxAsks_RefusesAnotherHostAtOnce_ButJoinsAnOpenAsk()
    {
        await StartAskingAsync(egress: """ "Ask": { "MaxAsks": 1 }, """);
        await HoldAsync("pypi.org:443");

        var another = await SendConnectAsync("example.net:443");
        Assert.Equal(403, (await another.ReadResponseAsync()).Status);
        Assert.Equal(1, ReadCounter("pen_proxy.egress.hold_limited"));

        await SendConnectAsync("pypi.org:443");
        await WaitForHeldAsync(2);
        Assert.Single(Asks.ListOpen(out _));
    }

    [Fact]
    public async Task OnlyNotAllowedIsHeld()
    {
        await StartAskingAsync();

        foreach (var authority in new[] { "gist.github.com:443", "pypi.org:8443", "127.0.0.1:443", "a_b..c:443" })
            Assert.Equal(403, (await (await SendConnectAsync(authority)).ReadResponseAsync()).Status);

        Assert.Equal(0, ReadCounter("pen_proxy.egress.held"));
        Assert.Empty(Asks.ListOpen(out _));
    }

    [Fact]
    public async Task ARequestRuledOnBeforeAPolicy_GoesOnUnderIt_WithoutAHold()
    {
        await StartAskingAsync();
        Policy.TryReplace(new EgressPolicy(["pypi.org"], false, [], []), 1);

        var hold = Asks.TryHold("127.0.0.1", "CONNECT", "pypi.org", 443, out var ruling);

        Assert.Null(hold);
        Assert.Equal(new EgressRuling(EgressRoute.AnyAddress, EgressReason.NamedAllow), ruling);
    }

    [Fact]
    public async Task AClientThatClosesWhileHeld_StopsWaiting_AndARetryJoinsTheAsk()
    {
        await StartAskingAsync();
        var (client, asked) = await HoldAsync("pypi.org:443");
        _time.Advance(TimeSpan.FromSeconds(1));

        client.Shutdown(SocketShutdown.Send);

        var decided = await NextEventAsync<EgressDecided>();
        Assert.Equal((EgressOutcome.Refused, EgressReason.NotAllowed, 1000L),
            (decided.Decision, decided.Reason, decided.HeldMilliseconds));
        Assert.Equal(403, (await client.ReadResponseAsync()).Status);
        Assert.Equal(0, Asks.Held);
        Assert.Equal([asked], Asks.ListOpen(out _));

        var retry = await SendConnectAsync("pypi.org:443");
        await WaitForHeldAsync(1);
        Asks.Answer(asked.Id, AskVerdict.Once);
        Assert.Equal(200, (await retry.ReadResponseAsync()).Status);
    }

    [Fact]
    public async Task AfterAHoldLongerThanTheRequestTimeout_StillLingersAfterTheRefusal()
    {
        await StartAskingAsync(egress: """ "RequestTimeout": "00:00:10", """);
        var (client, _) = await HoldAsync("pypi.org:443");

        _time.Advance(HoldTimeout);

        Assert.Equal(403, (await client.ReadResponseAsync()).Status);
        Assert.Equal(AskOutcome.Timeout, (await NextEventAsync<EgressAskEnded>()).Outcome);
        Assert.Equal(EgressReason.NotAllowed, (await NextEventAsync<EgressDecided>()).Reason);
        // A proxy that closed at once would reset what's sent now; one that lingers reads it and drops it.
        await client.SendAllAsync("more");
        await Task.Delay(100, Cancellation);
        client.Shutdown(SocketShutdown.Send);
        await client.AssertEndedAsync();
    }

    [Fact]
    public async Task Stopping_RefusesEveryHold_AndDrains()
    {
        await StartAskingAsync();
        var (client, asked) = await HoldAsync("pypi.org:443");

        await Host.StopAsync(Cancellation).WaitAsync(Patience, Cancellation);

        await client.AssertClosedAsync();
        Assert.Equal(new EgressAskEnded(asked.Id, _time.GetUtcNow(), AskOutcome.Stopping), await NextEventAsync());
        var decided = await NextEventAsync<EgressDecided>();
        Assert.Equal((EgressOutcome.Refused, EgressReason.NotAllowed), (decided.Decision, decided.Reason));
        Assert.Equal(0, Asks.Held);
    }

    [Fact]
    public async Task Once_AgainstADenyInForceThatHasntRuledOnTheAsks_IsRefusedAsDenied()
    {
        await StartAsync(time: _time);
        EgressAsks? asks = null;
        EgressHold? hold = null;
        bool? answered = null;
        // Subscribed ahead of the asks' own rule, so it answers once the deny is in force but before that rule runs.
        Policy.Replaced += _ => answered = asks!.Answer(hold!.Ask.Asked.Id, AskVerdict.Once);
        asks = new EgressAsks(
            Service<IOptions<ProxyOptions>>(), Policy, Service<EventPublisher>(), Service<ProxyMetrics>(), _time);
        asks.AddAsker();
        hold = asks.TryHold("127.0.0.1", "CONNECT", "pypi.org", 443, out _);
        Assert.NotNull(hold);
        var asked = await NextEventAsync<EgressAsked>();

        Policy.TryReplace(new EgressPolicy(["github.com"], open: false, deny: ["pypi.org"], toolDomains: []), 1);

        Assert.False(answered);
        Assert.Equal(
            new EgressRuling(EgressRoute.Refuse, EgressReason.Denied),
            await hold.WaitAsync(CancellationToken.None, CancellationToken.None).WaitAsync(Patience, Cancellation));
        Assert.Equal(new PolicyApplied(1), await NextEventAsync());
        Assert.Equal(new EgressAskEnded(asked.Id, _time.GetUtcNow(), AskOutcome.Denied), await NextEventAsync());
        Assert.Equal(0, asks.Held);
    }

    [Fact]
    public async Task StopAll_RefusesEveryHold()
    {
        await StartAskingAsync();
        var pypi = Asks.TryHold("127.0.0.1", "CONNECT", "pypi.org", 443, out _);
        var other = Asks.TryHold("127.0.0.1", "CONNECT", "example.net", 443, out _);
        Assert.NotNull(pypi);
        Assert.NotNull(other);
        await NextEventAsync<EgressAsked>();
        await NextEventAsync<EgressAsked>();

        Asks.StopAll();

        var refused = new EgressRuling(EgressRoute.Refuse, EgressReason.NotAllowed);
        Assert.Equal(
            refused,
            await pypi.WaitAsync(CancellationToken.None, CancellationToken.None).WaitAsync(Patience, Cancellation));
        Assert.Equal(
            refused,
            await other.WaitAsync(CancellationToken.None, CancellationToken.None).WaitAsync(Patience, Cancellation));
        Assert.Equal(AskOutcome.Stopping, (await NextEventAsync<EgressAskEnded>()).Outcome);
        Assert.Equal(AskOutcome.Stopping, (await NextEventAsync<EgressAskEnded>()).Outcome);
        Assert.Equal(0, Asks.Held);
        Assert.Empty(Asks.ListOpen(out _));
    }
}

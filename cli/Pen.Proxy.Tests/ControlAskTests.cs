using System.Net.Sockets;
using Pen.Proxy.Egress;
using Pen.Proxy.Events;
using Pen.Shared.Control;

namespace Pen.Proxy.Tests;

/// <summary>Asking and answering over the control channel, with the egress proxy holding requests.</summary>
[Collection(nameof(DumpableFlagCollection))]
public sealed class ControlAskTests : EgressProxyHarness
{
    private readonly List<TestControlClient> _clients = [];

    private EgressAsks Asks => Service<EgressAsks>();

    private async Task StartAsync() => await StartAsync(control: true);

    /// <summary>Connects, says hello and subscribes.</summary>
    private async Task<TestControlClient> SubscribeAsync()
    {
        var client = await TestControlClient.GreetAsync(ControlSocketPath);
        _clients.Add(client);
        Assert.IsType<ControlReply.Subscribed>(await client.AskAsync(new ControlRequest.Subscribe()));
        return client;
    }

    /// <summary>Connects, subscribes and asks, checking the reply.</summary>
    private async Task<TestControlClient> AskingAsync()
    {
        var client = await SubscribeAsync();
        Assert.IsType<ControlReply.Asking>(await client.AskAsync(new ControlRequest.Ask()));
        return client;
    }

    /// <summary>Reads replies until an event of kind <typeparamref name="T"/>, skipping other events.</summary>
    private static async Task<T> ReadEventAsync<T>(TestControlClient client)
        where T : ProxyEvent
    {
        while (true)
        {
            var reply = await client.ReadReplyAsync();
            if (reply is ControlReply.Event { Body: T body })
                return body;
            Assert.IsType<ControlReply.Event>(reply);
        }
    }

    /// <summary>Sends a CONNECT for <paramref name="authority"/>, without reading the answer.</summary>
    private async Task<Socket> SendConnectAsync(string authority)
    {
        var client = await ConnectAsync();
        await client.SendAllAsync($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
        return client;
    }

    /// <summary>Waits until <paramref name="condition"/> holds.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(5, Cancellation);
        }
    }

    private async Task DisposeClientsAsync()
    {
        foreach (var client in _clients)
            await client.DisposeAsync();
        _clients.Clear();
    }

    [Fact]
    public async Task Ask_BeforeSubscribing_IsRefused()
    {
        await StartAsync();
        await using var client = await TestControlClient.GreetAsync(ControlSocketPath);

        var error = Assert.IsType<ControlReply.Error>(await client.AskAsync(new ControlRequest.Ask()));

        Assert.Equal(ControlErrors.NotSubscribed, error.Code);
        Assert.Equal(0, Asks.Askers);
        await DisposeClientsAsync();
    }

    [Fact]
    public async Task Ask_RaisesTheCount_AndHoldsRequests()
    {
        await StartAsync();
        var asker = await AskingAsync();

        await SendConnectAsync("pypi.org:443");

        var asked = await ReadEventAsync<EgressAsked>(asker);
        Assert.Equal(("pypi.org", 443), (asked.Host, asked.Port));
        await WaitUntilAsync(() => Asks.Held == 1, "the request wasn't held");
        var status = Assert.IsType<ControlReply.Status>(await asker.AskAsync(new ControlRequest.Status()));
        Assert.Equal((1, 1), (status.Askers, status.Held));
        Assert.Equal(1, status.Counters["pen_proxy.egress.held"]);
        await DisposeClientsAsync();
    }

    [Fact]
    public async Task Ask_SendsTheOpenAsksAfterAsking_ThenOnlyLaterOnes()
    {
        await StartAsync();
        Asks.AddAsker();
        await SendConnectAsync("pypi.org:443");
        await SendConnectAsync("example.net:443");
        await WaitUntilAsync(() => Asks.Held == 2, "the requests weren't held");
        var open = Asks.ListOpen(out _);
        var client = await SubscribeAsync();

        Assert.Equal(new ControlReply.Asking(Listed: 2), await client.AskAsync(new ControlRequest.Ask()));

        Assert.Equal(new ControlReply.Event(open[0]), await client.ReadReplyAsync());
        Assert.Equal(new ControlReply.Event(open[1]), await client.ReadReplyAsync());
        await SendConnectAsync("third.example.net:443");
        var third = await ReadEventAsync<EgressAsked>(client);
        Assert.Equal(("third.example.net", open[1].Id + 1), (third.Host, third.Id));
        await DisposeClientsAsync();
    }

    [Fact]
    public async Task Ask_DoesntSendAnOpenAskTwiceAfterAsking_WhenTheSubscriptionAlsoCarriesIt()
    {
        await StartAsync();
        Asks.AddAsker();
        var client = await SubscribeAsync();
        await SendConnectAsync("pypi.org:443");
        await WaitUntilAsync(() => Asks.Held == 1, "the request wasn't held");

        await client.SendAsync(new ControlRequest.Ask());
        await client.SendAsync(new ControlRequest.Status());

        // The subscription carried it first, or the asking reply brought it: either way once after the reply.
        List<ControlReply> replies = [];
        while (replies.LastOrDefault() is not ControlReply.Status)
            replies.Add(await client.ReadReplyAsync());
        var asking = replies.FindIndex(reply => reply is ControlReply.Asking);
        Assert.True(asking >= 0);
        var after = replies.Skip(asking + 1).Count(reply => reply is ControlReply.Event { Body: EgressAsked });
        Assert.Equal(1, after);
        await DisposeClientsAsync();
    }

    [Fact]
    public async Task Answer_FromAConnectionThatDidntAsk_IsRefused()
    {
        await StartAsync();
        var asker = await AskingAsync();
        await SendConnectAsync("pypi.org:443");
        var asked = await ReadEventAsync<EgressAsked>(asker);
        var other = await SubscribeAsync();

        var error = Assert.IsType<ControlReply.Error>(
            await other.AskAsync(new ControlRequest.Answer(asked.Id, AskVerdict.Once)));

        Assert.Equal(ControlErrors.NotAsking, error.Code);
        Assert.Single(Asks.ListOpen(out _));
        await DisposeClientsAsync();
    }

    [Fact]
    public async Task Answer_Once_LetsTheRequestThrough()
    {
        await StartAsync();
        var asker = await AskingAsync();
        var request = await SendConnectAsync("pypi.org:443");
        var asked = await ReadEventAsync<EgressAsked>(asker);
        await WaitUntilAsync(() => Asks.Held == 1, "the request wasn't held");

        await asker.SendAsync(new ControlRequest.Answer(asked.Id, AskVerdict.Once));

        Assert.Equal(200, (await request.ReadResponseAsync()).Status);
        List<ControlReply> replies = [];
        while (replies.Count < 3)
            replies.Add(await asker.ReadReplyAsync());
        Assert.Contains(new ControlReply.Answered(asked.Id), replies);
        Assert.Contains(
            replies,
            reply => reply is ControlReply.Event { Body: EgressAskEnded { Outcome: AskOutcome.Once } ended }
                && ended.Id == asked.Id);
        Assert.Contains(
            replies, reply => reply is ControlReply.Event { Body: EgressDecided { Reason: EgressReason.AllowedOnce } });
        await DisposeClientsAsync();
    }

    [Fact]
    public async Task Answer_ForAnAskThatEnded_IsRefused()
    {
        await StartAsync();
        var asker = await AskingAsync();

        var error = Assert.IsType<ControlReply.Error>(
            await asker.AskAsync(new ControlRequest.Answer(7, AskVerdict.Refuse)));

        Assert.Equal(ControlErrors.AskEnded, error.Code);
        await DisposeClientsAsync();
    }

    [Fact]
    public async Task TwoAskers_TheFirstAnswerWins()
    {
        await StartAsync();
        var first = await AskingAsync();
        var second = await AskingAsync();
        var request = await SendConnectAsync("pypi.org:443");
        var asked = await ReadEventAsync<EgressAsked>(first);
        Assert.Equal(asked, await ReadEventAsync<EgressAsked>(second));
        await WaitUntilAsync(() => Asks.Held == 1, "the request wasn't held");

        await first.SendAsync(new ControlRequest.Answer(asked.Id, AskVerdict.Refuse));
        Assert.Equal(AskOutcome.Refused, (await ReadEventAsync<EgressAskEnded>(second)).Outcome);
        await second.SendAsync(new ControlRequest.Answer(asked.Id, AskVerdict.Once));

        Assert.Equal(403, (await request.ReadResponseAsync()).Status);
        var error = Assert.IsType<ControlReply.Error>(await ReadNonEventAsync(second));
        Assert.Equal(ControlErrors.AskEnded, error.Code);
        Assert.Equal(new ControlReply.Answered(asked.Id), await ReadNonEventAsync(first));
        await DisposeClientsAsync();
    }

    /// <summary>Reads replies until one that isn't an event.</summary>
    private static async Task<ControlReply> ReadNonEventAsync(TestControlClient client)
    {
        while (true)
        {
            var reply = await client.ReadReplyAsync();
            if (reply is not ControlReply.Event)
                return reply;
        }
    }

    [Fact]
    public async Task AConnectionThatClosesWhileAsking_LowersTheCount_AndTheLastRefusesEveryHold()
    {
        await StartAsync();
        var first = await AskingAsync();
        var second = await AskingAsync();
        // Asking again on the same connection doesn't count it twice.
        Assert.IsType<ControlReply.Asking>(await second.AskAsync(new ControlRequest.Ask()));
        Assert.Equal(2, Asks.Askers);
        var request = await SendConnectAsync("pypi.org:443");
        await WaitUntilAsync(() => Asks.Held == 1, "the request wasn't held");

        await first.DisposeAsync();
        _clients.Remove(first);
        await WaitUntilAsync(() => Asks.Askers == 1, "the closed connection still counts");
        Assert.Equal(1, Asks.Held);

        await second.DisposeAsync();
        _clients.Remove(second);

        Assert.Equal(403, (await request.ReadResponseAsync()).Status);
        Assert.Equal(0, Asks.Askers);
        await NextEventAsync<EgressAsked>();
        Assert.Equal(AskOutcome.NoAskers, (await NextEventAsync<EgressAskEnded>()).Outcome);
    }

    [Fact]
    public async Task AskedEventsGoToEverySubscriber_ButOnlyAskersHoldRequests()
    {
        await StartAsync();
        var watcher = await SubscribeAsync();

        var request = await SendConnectAsync("pypi.org:443");

        Assert.Equal(403, (await request.ReadResponseAsync()).Status);
        var decided = await ReadEventAsync<EgressDecided>(watcher);
        Assert.Equal(0, decided.HeldMilliseconds);
        await DisposeClientsAsync();
    }

    [Fact]
    public async Task Ask_SendsAnAsksEndOnlyAfterItsOpening_WhenItEndedBeforeAsking()
    {
        await StartAsync();
        var client = await SubscribeAsync();
        var events = Service<EventPublisher>();
        // Enough the client doesn't read yet that the pump blocks writing them, so what follows waits behind them.
        var filler = new string('x', 2048);
        for (var i = 0; i < 1000; i++)
            events.Publish(new GitNotMovedAside(DateTimeOffset.UnixEpoch, "/tree", filler, "filler"));
        Asks.AddAsker();
        var ended = Asks.TryHold("127.0.0.1", "CONNECT", "ended.example.net", 443, out _);
        Assert.NotNull(ended);
        Assert.True(Asks.Answer(ended.Ask.Asked.Id, AskVerdict.Refuse));
        var open = Asks.TryHold("127.0.0.1", "CONNECT", "pypi.org", 443, out _);
        Assert.NotNull(open);
        await client.SendAsync(new ControlRequest.Ask());
        // Time for the ask to wait its turn behind the pump.
        await Task.Delay(200, Cancellation);
        events.Publish(new PolicyApplied(999));

        List<ControlReply> replies = [];
        while (replies.LastOrDefault() is not ControlReply.Event { Body: PolicyApplied })
            replies.Add(await client.ReadReplyAsync());

        var asking = replies.FindIndex(reply => reply is ControlReply.Asking);
        Assert.True(asking >= 0);
        HashSet<long> seen = [];
        foreach (var reply in replies.Skip(asking + 1))
        {
            if (reply is ControlReply.Event { Body: EgressAsked asked })
                Assert.True(seen.Add(asked.Id), $"ask {asked.Id} was sent twice after asking");
            else if (reply is ControlReply.Event { Body: EgressAskEnded askEnded })
                Assert.True(seen.Contains(askEnded.Id), $"ask {askEnded.Id} ended without opening after asking");
        }
        Assert.Contains(open.Ask.Asked.Id, seen);
        await DisposeClientsAsync();
    }
}

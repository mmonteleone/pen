using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Control;
using Pen.Proxy.Egress;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Proxy.Platform;
using Pen.Shared.Control;
using Pen.Shared.Egress;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

[Collection(nameof(DumpableFlagCollection))]
public sealed class ControlServerTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly PolicyData Github = new([".github.com"], Open: false, Deny: [], ToolDomains: []);

    private readonly TempDir _dir = new("pen-proxy.");
    private IHost? _host;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private string RunDir => Path.Combine(_dir.Path, "run");

    private string SocketPath => Path.Combine(RunDir, "control.sock");

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }
        _dir.Dispose();
    }

    /// <summary>Starts pen-proxy with the control channel, and waits until it's ready.</summary>
    /// <param name="settings">More of proxy.json's top-level members, each followed by a comma.</param>
    /// <param name="control">More of its Control members, each followed by a comma.</param>
    private async Task<IHost> StartAsync(string settings = "", string control = "")
    {
        var json = $$"""
            {
              {{settings}}
              "Features": ["control"],
              "Control": { {{control}} "SocketPath": "{{SocketPath}}" }
            }
            """;
        _host = TestProxyHost.CreateBuilder(_dir, json, ControlChannel.Feature).Build();
        await _host.StartAsync(Cancellation);
        var readiness = _host.Services.GetRequiredService<Readiness>();
        var deadline = DateTime.UtcNow + Patience;
        while (!readiness.Snapshot().IsReady)
        {
            Assert.True(DateTime.UtcNow < deadline, "the control channel didn't get ready");
            await Task.Delay(10, Cancellation);
        }
        return _host;
    }

    private Task<TestControlClient> GreetAsync() => TestControlClient.GreetAsync(SocketPath);

    private static ControlRequest.SetPolicy SetPolicy(long revision, PolicyData? policy = null) =>
        new(revision, policy ?? Github);

    [Fact]
    public async Task AnswersHelloWithItsVersion()
    {
        await StartAsync();
        await using var client = await TestControlClient.ConnectAsync(SocketPath);

        await client.SendAsync("""{"type":"hello","version":1}""");

        Assert.Equal("""{"type":"hello","version":1}""", await client.ReadLineAsync());
    }

    [Fact]
    public async Task RefusesAnotherVersion_AndCloses()
    {
        await StartAsync();
        await using var client = await TestControlClient.ConnectAsync(SocketPath);

        await client.SendAsync(new ControlRequest.Hello(ControlProtocol.Version + 1));

        Assert.Equal(new ControlReply.Hello(ControlProtocol.Version), await client.ReadReplyAsync());
        var error = Assert.IsType<ControlReply.Error>(await client.ReadReplyAsync());
        Assert.Equal(ControlErrors.UnsupportedVersion, error.Code);
        Assert.Empty(await client.ReadToEndAsync());
    }

    [Theory]
    [InlineData("""{"type":"status"}""")]
    [InlineData("""not json""")]
    [InlineData("""{"type":"hello"}""")]
    public async Task RefusesAnythingButAHelloFirst_AndCloses(string first)
    {
        await StartAsync();
        await using var client = await TestControlClient.ConnectAsync(SocketPath);

        await client.SendAsync(first);

        var error = Assert.IsType<ControlReply.Error>(await client.ReadReplyAsync());
        Assert.Equal(ControlErrors.HandshakeRequired, error.Code);
        Assert.Empty(await client.ReadToEndAsync());
    }

    [Fact]
    public async Task ClosesAConnectionThatSaysNothing()
    {
        await StartAsync(control: """ "HandshakeTimeout": "00:00:00.200", """);
        await using var client = await TestControlClient.ConnectAsync(SocketPath);

        Assert.Empty(await client.ReadToEndAsync());
    }

    [Fact]
    public async Task SetPolicy_PutsItInForce_AndAnswersWithItsRevision()
    {
        var host = await StartAsync();
        await using var client = await GreetAsync();

        var reply = await client.AskAsync(SetPolicy(3));

        Assert.Equal(new ControlReply.Applied(3), reply);
        var current = host.Services.GetRequiredService<PolicyHolder>().Current;
        Assert.Equal(3, current.Revision);
        Assert.Equal(EgressDecision.AllowedByName, current.Policy.Decide("api.github.com"));
        Assert.Equal(EgressDecision.NotAllowed, current.Policy.Decide("example.com"));
    }

    [Fact]
    public async Task StartsWithTheConfiguredPolicy()
    {
        var host = await StartAsync("""
            "Policy": { "Revision": 7, "NamedAllow": ["example.com"], "Open": true, "Deny": [".bad.com"] },
            """);
        await using var client = await GreetAsync();

        var status = Assert.IsType<ControlReply.Status>(await client.AskAsync(new ControlRequest.Status()));

        Assert.Equal(7, status.PolicyRevision);
        var policy = host.Services.GetRequiredService<PolicyHolder>().Current.Policy;
        Assert.Equal(EgressDecision.AllowedByName, policy.Decide("example.com"));
        Assert.Equal(EgressDecision.Denied, policy.Decide("x.bad.com"));
        Assert.Equal(EgressDecision.AllowedByOpenEgress, policy.Decide("other.org"));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(-1)]
    public async Task RefusesAnOlderRevision_NamingTheOneInForce(long revision)
    {
        var host = await StartAsync();
        await using var client = await GreetAsync();
        Assert.Equal(new ControlReply.Applied(5), await client.AskAsync(SetPolicy(5)));
        var inForce = host.Services.GetRequiredService<PolicyHolder>().Current;

        var reply = await client.AskAsync(SetPolicy(revision, new(["example.com"], true, [], [])));

        var error = Assert.IsType<ControlReply.Error>(reply);
        Assert.Equal(ControlErrors.StaleRevision, error.Code);
        Assert.Equal(5, error.Revision);
        Assert.Same(inForce, host.Services.GetRequiredService<PolicyHolder>().Current);
    }

    [Fact]
    public async Task RefusesADifferentPolicyWithTheRevisionInForce_AsAConflict()
    {
        var host = await StartAsync();
        await using var first = await GreetAsync();
        await using var second = await GreetAsync();
        Assert.Equal(new ControlReply.Applied(5), await first.AskAsync(SetPolicy(5)));
        var inForce = host.Services.GetRequiredService<PolicyHolder>().Current;

        var reply = await second.AskAsync(SetPolicy(5, new([".github.com"], Open: true, Deny: [], ToolDomains: [])));

        var error = Assert.IsType<ControlReply.Error>(reply);
        Assert.Equal(ControlErrors.RevisionConflict, error.Code);
        Assert.Equal(5, error.Revision);
        Assert.Same(inForce, host.Services.GetRequiredService<PolicyHolder>().Current);
    }

    [Fact]
    public async Task AnswersTheSamePolicyWithTheRevisionInForce_AsApplied_WithoutReplacingIt()
    {
        var host = await StartAsync();
        await using var client = await GreetAsync();
        Assert.Equal(new ControlReply.Applied(5), await client.AskAsync(SetPolicy(5)));
        var inForce = host.Services.GetRequiredService<PolicyHolder>().Current;

        var reply = await client.AskAsync(SetPolicy(5, Github with { NamedAllow = [".github.com"] }));

        Assert.Equal(new ControlReply.Applied(5), reply);
        Assert.Same(inForce, host.Services.GetRequiredService<PolicyHolder>().Current);
        var status = Assert.IsType<ControlReply.Status>(await client.AskAsync(new ControlRequest.Status()));
        Assert.Equal(1, status.Counters["pen_proxy.policy.updates"]);
    }

    [Theory]
    [InlineData("""{"namedAllow":["Example.com"],"open":false,"deny":[],"toolDomains":[]}""")]
    [InlineData("""{"namedAllow":["ok.com"],"open":false,"deny":["*"],"toolDomains":[]}""")]
    [InlineData("""{"namedAllow":["*"],"open":true,"deny":[],"toolDomains":[]}""")]
    [InlineData("""{"namedAllow":["10.0.0.1"],"open":false,"deny":[],"toolDomains":[]}""")]
    [InlineData("""{"namedAllow":["a.com",null],"open":false,"deny":[],"toolDomains":[]}""")]
    [InlineData("""{"namedAllow":[],"open":false,"deny":[null],"toolDomains":[]}""")]
    [InlineData("""{"namedAllow":[],"open":false,"deny":[],"toolDomains":[null]}""")]
    public async Task RefusesAPolicyWithAnEntryItCantMatch_ApplyingNoneOfIt(string policy)
    {
        var host = await StartAsync();
        await using var client = await GreetAsync();

        await client.SendAsync($$"""{"type":"set-policy","revision":1,"policy":{{policy}}}""");

        var error = Assert.IsType<ControlReply.Error>(await client.ReadReplyAsync());
        Assert.Equal(ControlErrors.InvalidPolicy, error.Code);
        Assert.Equal(0, host.Services.GetRequiredService<PolicyHolder>().Current.Revision);
    }

    private const string Lists = """
        "namedAllow":[],"open":false,"deny":[],"toolDomains":[]
        """;

    public static TheoryData<string> NotRequests => new()
    {
        """{"type":"set-policy","revision":1}""",
        """{"type":"set-policy","revision":"1","policy":{""" + Lists + "}}",
        """{"type":"set-policy","revision":1.5,"policy":{""" + Lists + "}}",
        """{"type":"set-policy","revision":1,"policy":{"namedAllow":null,"open":false,"deny":[],"toolDomains":[]}}""",
        """{"type":"set-policy","revision":1,"policy":{"namedAllow":[],"open":false,"deny":[]}}""",
        """{"type":"set-policy","revision":1,"policy":{""" + Lists + ""","extra":1}}""",
        """{"type":"launch"}""",
        """{"revision":1}""",
        """{"type":"status"} {"type":"status"}""",
        """{"type":"status"}x""",
        """[{"type":"status"}]""",
        """null""",
        """{"type":"status",}""",
        """{"type":"status"}/* */""",
        new string('[', 64) + new string(']', 64),
        "",
    };

    [Theory]
    [MemberData(nameof(NotRequests))]
    public async Task AnswersALineThatIsntARequestWithAnError_AndGoesOn(string line)
    {
        var host = await StartAsync();
        await using var client = await GreetAsync();

        await client.SendAsync(line);

        var error = Assert.IsType<ControlReply.Error>(await client.ReadReplyAsync());
        Assert.Equal(ControlErrors.Malformed, error.Code);
        Assert.Equal(0, host.Services.GetRequiredService<PolicyHolder>().Current.Revision);
        Assert.IsType<ControlReply.Status>(await client.AskAsync(new ControlRequest.Status()));
    }

    [Fact]
    public async Task AcceptsTheTypeAfterOtherMembers()
    {
        await StartAsync();
        await using var client = await GreetAsync();

        await client.SendAsync("""
            {"policy":{"namedAllow":[],"open":false,"deny":[],"toolDomains":[]},"revision":2,"type":"set-policy"}
            """);

        Assert.Equal(new ControlReply.Applied(2), await client.ReadReplyAsync());
    }

    [Fact]
    public async Task AnswersASecondHelloWithAnError_AndGoesOn()
    {
        await StartAsync();
        await using var client = await GreetAsync();

        var error = Assert.IsType<ControlReply.Error>(
            await client.AskAsync(new ControlRequest.Hello(ControlProtocol.Version)));

        Assert.Equal(ControlErrors.HandshakeRequired, error.Code);
        Assert.IsType<ControlReply.Status>(await client.AskAsync(new ControlRequest.Status()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusesALineOverTheLimit_AndCloses(bool withNewline)
    {
        await StartAsync();
        await using var client = await GreetAsync();
        var line = new byte[ControlProtocol.MaxLineBytes + 1 + (withNewline ? 1 : 0)];
        Array.Fill(line, (byte)' ');
        if (withNewline)
            line[^1] = (byte)'\n';

        // The server may close before reading it all.
        try
        {
            await client.SendBytesAsync(line);
        }
        catch (IOException)
        {
        }

        var error = Assert.IsType<ControlReply.Error>(await client.ReadReplyAsync());
        Assert.Equal(ControlErrors.TooLong, error.Code);
        Assert.Empty(await client.ReadToEndAsync());
    }

    [Fact]
    public async Task AcceptsALineAtTheLimit()
    {
        await StartAsync();
        await using var client = await GreetAsync();
        var request = Encoding.UTF8.GetBytes("""{"type":"status"}""");
        var line = new byte[ControlProtocol.MaxLineBytes + 1];
        Array.Fill(line, (byte)' ');
        request.CopyTo(line, 0);
        line[^1] = (byte)'\n';

        await client.SendBytesAsync(line);

        Assert.IsType<ControlReply.Status>(await client.ReadReplyAsync());
    }

    [Fact]
    public async Task AnswersEverythingAHalfClosedClientSent_ThenCloses()
    {
        await StartAsync();
        await using var client = await TestControlClient.ConnectAsync(SocketPath);
        await client.SendAsync(new ControlRequest.Hello(ControlProtocol.Version));
        await client.SendAsync(SetPolicy(1));
        // The last line needn't end with a newline.
        await client.SendBytesAsync("""{"type":"status"}"""u8.ToArray());

        client.HalfClose();

        var lines = await client.ReadToEndAsync();
        Assert.Equal(3, lines.Count);
        Assert.Equal("""{"type":"applied","revision":1}""", lines[1]);
        Assert.StartsWith("""{"type":"status","ready":true,""", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ask_IsRefused_WithoutTheEgressProxy()
    {
        await StartAsync();
        await using var client = await GreetAsync();
        Assert.IsType<ControlReply.Subscribed>(await client.AskAsync(new ControlRequest.Subscribe()));

        var error = Assert.IsType<ControlReply.Error>(await client.AskAsync(new ControlRequest.Ask()));
        var answer = Assert.IsType<ControlReply.Error>(
            await client.AskAsync(new ControlRequest.Answer(1, AskVerdict.Once)));

        Assert.Equal(ControlErrors.NoEgress, error.Code);
        Assert.Equal(ControlErrors.NotAsking, answer.Code);
        var status = Assert.IsType<ControlReply.Status>(await client.AskAsync(new ControlRequest.Status()));
        Assert.Equal((0, 0), (status.Askers, status.Held));
    }

    [Fact]
    public async Task Status_LeavesOutAskersAndHeld_WhileThereAreNone()
    {
        await StartAsync();
        await using var client = await GreetAsync();

        await client.SendAsync(new ControlRequest.Status());
        var line = await client.ReadLineAsync();

        Assert.NotNull(line);
        Assert.DoesNotContain("\"askers\":", line, StringComparison.Ordinal);
        Assert.DoesNotContain("\"held\":", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_ReportsReadinessThePolicyAndCounters()
    {
        await StartAsync();
        await using var client = await GreetAsync();
        await client.AskAsync(SetPolicy(4));

        var status = Assert.IsType<ControlReply.Status>(await client.AskAsync(new ControlRequest.Status()));

        Assert.True(status.Ready);
        Assert.Equal(
            [new("control", "ready"), new("host", "ready")],
            status.Components);
        Assert.Equal(4, status.PolicyRevision);
        Assert.Equal(1, status.Counters["pen_proxy.policy.updates"]);
        Assert.Equal(1, status.Counters["pen_proxy.control.connections"]);
        Assert.Equal(0, status.Counters["pen_proxy.events.dropped"]);
        Assert.Equal(0, status.Counters["pen_proxy.events.subscribers"]);
        Assert.Equal(OperatingSystem.IsLinux() ? Native.IsDumpable() : null, status.Dumpable);
        Assert.Equal(0, status.Stalls);
    }

    [Fact]
    public async Task Subscribe_StreamsEachEventAsData()
    {
        await StartAsync();
        await using var subscriber = await GreetAsync();
        await using var other = await GreetAsync();

        Assert.IsType<ControlReply.Subscribed>(await subscriber.AskAsync(new ControlRequest.Subscribe()));
        await other.AskAsync(SetPolicy(1));
        await other.AskAsync(SetPolicy(2));

        Assert.Equal("""{"type":"event","event":{"kind":"policy-applied","revision":1}}""",
            await subscriber.ReadLineAsync());
        Assert.Equal(new ControlReply.Event(new PolicyApplied(2)), await subscriber.ReadReplyAsync());
    }

    [Fact]
    public async Task Subscribe_RepliesBetweenEvents_AndRefusesASecondSubscription()
    {
        await StartAsync();
        await using var client = await GreetAsync();
        Assert.IsType<ControlReply.Subscribed>(await client.AskAsync(new ControlRequest.Subscribe()));

        await client.SendAsync(SetPolicy(1));
        await client.SendAsync(new ControlRequest.Subscribe());

        List<ControlReply> replies = [];
        for (var i = 0; i < 3; i++)
            replies.Add(await client.ReadReplyAsync());
        Assert.Contains(new ControlReply.Applied(1), replies);
        Assert.Contains(new ControlReply.Event(new PolicyApplied(1)), replies);
        var error = Assert.Single(replies.OfType<ControlReply.Error>());
        Assert.Equal(ControlErrors.AlreadySubscribed, error.Code);
    }

    [Fact]
    public async Task ASlowSubscriberLosesTheOldestEvents_AndIsToldHowMany()
    {
        var host = await StartAsync(""" "Events": { "SubscriberCapacity": 4 }, """);
        await using var client = await GreetAsync();
        Assert.IsType<ControlReply.Subscribed>(await client.AskAsync(new ControlRequest.Subscribe()));
        var publisher = host.Services.GetRequiredService<EventPublisher>();

        // Far more than the socket buffers, unread: the server's writes stall, so its buffer of 4 overflows.
        const int published = 200_000;
        for (var revision = 1; revision <= published; revision++)
            publisher.Publish(new PolicyApplied(revision));

        long dropped = 0, received = 0, last = 0;
        while (last < published)
        {
            switch (await client.ReadReplyAsync())
            {
                case ControlReply.Dropped lost:
                    Assert.True(lost.Count > 0);
                    dropped += lost.Count;
                    break;
                case ControlReply.Event { Body: PolicyApplied applied }:
                    Assert.True(applied.Revision > last, "events arrive in order");
                    last = applied.Revision;
                    received++;
                    break;
                case var other:
                    Assert.Fail($"unexpected {other}");
                    break;
            }
        }
        Assert.True(dropped > 0);
        Assert.Equal(published, dropped + received);
    }

    [Fact]
    public async Task ASubscriberThatGoesAway_IsUnsubscribed()
    {
        await StartAsync();
        await using var watcher = await GreetAsync();
        var subscriber = await GreetAsync();
        Assert.IsType<ControlReply.Subscribed>(await subscriber.AskAsync(new ControlRequest.Subscribe()));
        Assert.Equal(1, await ReadSubscribersAsync(watcher));

        await subscriber.DisposeAsync();

        var deadline = DateTime.UtcNow + Patience;
        while (await ReadSubscribersAsync(watcher) != 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the subscription outlived its connection");
            await Task.Delay(10, Cancellation);
        }
        Assert.IsType<ControlReply.Applied>(await watcher.AskAsync(SetPolicy(1)));
    }

    private static async Task<long> ReadSubscribersAsync(TestControlClient client)
    {
        var status = Assert.IsType<ControlReply.Status>(await client.AskAsync(new ControlRequest.Status()));
        return status.Counters["pen_proxy.events.subscribers"];
    }

    [Fact]
    public async Task ServesClientsAtOnce_EachOnItsOwn()
    {
        var host = await StartAsync();
        await using var broken = await TestControlClient.ConnectAsync(SocketPath);
        await broken.SendAsync("garbage");

        var clients = Enumerable.Range(1, 8).Select(async revision =>
        {
            await using var client = await GreetAsync();
            var reply = await client.AskAsync(SetPolicy(revision));
            var status = Assert.IsType<ControlReply.Status>(await client.AskAsync(new ControlRequest.Status()));
            Assert.True(status.PolicyRevision >= revision);
            return reply;
        });
        var replies = await Task.WhenAll(clients);

        Assert.Contains(new ControlReply.Applied(8), replies);
        Assert.All(replies, reply => Assert.True(
            reply is ControlReply.Applied or ControlReply.Error { Code: ControlErrors.StaleRevision }));
        Assert.Equal(8, host.Services.GetRequiredService<PolicyHolder>().Current.Revision);
        var refusal = Assert.Single(await broken.ReadToEndAsync());
        Assert.Contains(ControlErrors.HandshakeRequired, refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesConnectionsOverTheLimit()
    {
        await StartAsync(control: """ "MaxConnections": 2, """);
        await using var first = await GreetAsync();
        await using var second = await GreetAsync();

        await using var third = await TestControlClient.ConnectAsync(SocketPath);

        var error = Assert.IsType<ControlReply.Error>(await third.ReadReplyAsync());
        Assert.Equal(ControlErrors.Busy, error.Code);
        Assert.Empty(await third.ReadToEndAsync());
        Assert.IsType<ControlReply.Status>(await first.AskAsync(new ControlRequest.Status()));
    }

    [Fact]
    public async Task TheSocketIsTheOwnersAlone_InADirectoryOnlyTheOwnerCanEnter()
    {
        Directory.CreateDirectory(RunDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.WriteAllText(SocketPath, "left by an earlier run");

        await StartAsync();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(SocketPath));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(RunDir));
        await using var client = await GreetAsync();
    }

    [Fact]
    public async Task MakesTheSocketsDirectory()
    {
        await StartAsync();

        Assert.True(Directory.Exists(RunDir));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(RunDir));
    }

    [Fact]
    public async Task RefusesASymlinkedDirectory()
    {
        var elsewhere = _dir.Sub("elsewhere");
        File.CreateSymbolicLink(RunDir, elsewhere);
        var json = $$"""{ "Features": ["control"], "Control": { "SocketPath": "{{SocketPath}}" } }""";
        _host = TestProxyHost.CreateBuilder(_dir, json, ControlChannel.Feature).Build();

        var run = Program.RunHostAsync(_host);

        Assert.Equal(1, await run.WaitAsync(Patience, Cancellation));
        Assert.False(File.Exists(Path.Combine(elsewhere, "control.sock")));
        _host.Dispose();
        _host = null;
    }

    [Fact]
    public async Task RemovesTheSocketWhenItStops()
    {
        var host = await StartAsync();
        await using var client = await GreetAsync();

        await host.StopAsync(Cancellation);

        Assert.False(File.Exists(SocketPath));
        Assert.Empty(await client.ReadToEndAsync());
    }

    [Fact]
    public void OnLinux_ASocketsModeSetBeforeBindingIsTheModeItsFileIsMadeWith()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy runs on Linux, which takes a socket's mode this way");
        Directory.CreateDirectory(RunDir);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        Native.SetMode(socket.SafeHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        socket.Bind(new UnixDomainSocketEndPoint(SocketPath));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(SocketPath));
    }

    [Fact]
    public void OnLinux_TheProcessCanMakeItselfNonDumpable()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux has a dumpable flag");
        Assert.True(Native.IsDumpable());
        try
        {
            Native.SetDumpable(false);

            Assert.False(Native.IsDumpable());
        }
        finally
        {
            Native.SetDumpable(true);
        }
    }
}

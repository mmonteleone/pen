using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Control;
using Pen.Proxy.Egress;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>Runs pen-proxy's egress proxy on loopback for a test, with a scripted resolver and a loopback upstream,
/// and collects its decisions.</summary>
public abstract class EgressProxyHarness : IAsyncDisposable
{
    private protected static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>Allows GitHub and an internal host by name, and denies gists.</summary>
    private protected const string NamedPolicy =
        """{ "NamedAllow": ["github.com", "internal.example.org"], "Deny": ["gist.github.com"] }""";

    /// <summary>Open egress, with an internal host allowed by name, and gists denied.</summary>
    private protected const string OpenPolicy =
        """{ "NamedAllow": ["internal.example.org"], "Open": true, "Deny": ["gist.github.com"] }""";

    private protected const string GithubAddress = "140.82.112.3";
    private protected const string InternalAddress = "10.1.2.3";
    private protected const string PypiAddress = "151.101.0.223";

    private readonly List<Socket> _sockets = [];
    private IHost? _host;
    private EventSubscription? _events;
    private IPEndPoint? _proxy;

    protected EgressProxyHarness()
    {
        Resolver.Answer("github.com", GithubAddress);
        Resolver.Answer("internal.example.org", InternalAddress);
        Resolver.Answer("pypi.org", PypiAddress);
        Connector.Reach(GithubAddress, Upstream.EndPoint);
        Connector.Reach(InternalAddress, Upstream.EndPoint);
        Connector.Reach(PypiAddress, Upstream.EndPoint);
    }

    private protected static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private protected TempDir Dir { get; } = new("pen-proxy.");

    private protected ScriptedResolver Resolver { get; } = new();

    private protected ScriptedConnector Connector { get; } = new();

    private protected TestUpstream Upstream { get; } = new();

    private protected IPEndPoint Proxy => _proxy ?? throw new InvalidOperationException("the proxy isn't started");

    private protected IHost Host => _host ?? throw new InvalidOperationException("the proxy isn't started");

    /// <summary>Gets where the control channel listens, when it runs.</summary>
    private protected string ControlSocketPath => Path.Combine(Dir.Path, "run", "control.sock");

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
        Upstream.Dispose();
        Dir.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Starts pen-proxy with the egress proxy on loopback, subscribes to its events, and waits until it's
    /// ready.</summary>
    /// <param name="policy">proxy.json's Policy.</param>
    /// <param name="egress">More of its Egress members, each followed by a comma.</param>
    /// <param name="time">The clock, the system's when null.</param>
    /// <param name="control">Whether the control channel runs too, at <see cref="ControlSocketPath"/>.</param>
    private protected async Task StartAsync(
        string policy = NamedPolicy, string egress = "", TimeProvider? time = null, bool control = false)
    {
        var features = control ? """ "egress", "control" """ : """ "egress" """;
        var json = $$"""
            {
              "Features": [{{features}}],
              "Control": { "SocketPath": "{{ControlSocketPath}}" },
              "Egress": { {{egress}} "ListenAddress": "127.0.0.1", "Port": 0 },
              "Policy": {{policy}}
            }
            """;
        var builder = TestProxyHost.CreateBuilder(
            Dir, json, time ?? TimeProvider.System, EgressProxy.Feature, ControlChannel.Feature);
        builder.Services.Replace(ServiceDescriptor.Singleton<IHostResolver>(Resolver));
        builder.Services.Replace(ServiceDescriptor.Singleton<IUpstreamConnector>(Connector));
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

    /// <summary>Connects a client to the proxy.</summary>
    private protected async Task<Socket> ConnectAsync()
    {
        var socket = Track(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
        await socket.ConnectAsync(Proxy, Cancellation);
        return socket;
    }

    /// <summary>Accepts the proxy's next connection to the upstream.</summary>
    private protected async Task<Socket> AcceptUpstreamAsync() => Track(await Upstream.AcceptAsync());

    /// <summary>Disposes <paramref name="socket"/> with the test.</summary>
    private protected Socket Track(Socket socket)
    {
        _sockets.Add(socket);
        return socket;
    }

    /// <summary>Takes the next event, waiting for it.</summary>
    private protected async Task<EgressDecided> NextDecisionAsync()
    {
        Assert.NotNull(_events);
        var next = await _events.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);
        return Assert.IsType<EgressDecided>(next);
    }

    /// <summary>Takes the next event of any kind, waiting for it.</summary>
    private protected async Task<ProxyEvent> NextEventAsync()
    {
        Assert.NotNull(_events);
        return await _events.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);
    }

    /// <summary>Takes the next event, waiting for it, and checks its kind.</summary>
    private protected async Task<T> NextEventAsync<T>()
        where T : ProxyEvent =>
        Assert.IsType<T>(await NextEventAsync());

    private protected void AssertNoDecision()
    {
        Assert.NotNull(_events);
        Assert.False(_events.Reader.TryRead(out var unexpected), $"an event was published: {unexpected}");
    }

    private protected T Service<T>()
        where T : notnull =>
        Host.Services.GetRequiredService<T>();
}

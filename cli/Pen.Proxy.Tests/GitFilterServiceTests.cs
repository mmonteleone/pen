using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.GitFilter;
using Pen.Proxy.GitFilter.Fuse;
using Pen.Proxy.Health;
using Pen.Proxy.Platform;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The git filter feature in pen-proxy's real host: it serves the mount it's handed, reports ready once the
/// connection is negotiated, stops pen-proxy cleanly when the connection ends, and fails it when the connection
/// fails.</summary>
public sealed class GitFilterServiceTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TempDir _dir = new();
    private readonly InMemoryFuseChannel _channel = new();
    private readonly string _gitDir;
    private long _unique;

    public GitFilterServiceTests()
    {
        _gitDir = _dir.Sub("repo", ".git");
        File.WriteAllText(Path.Combine(_gitDir, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(_dir.Sub("repo", ".git", "refs", "heads"), "main"), "1111\n");
        _dir.Sub("repo", ".git", "objects");
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void IsOneOfTheFeatures()
    {
        var feature = Assert.Single(Hosting.ProxyFeatures.All, feature => feature.Name == "git-filter");

        Assert.Equal([GitFilterFeature.ComponentName], feature.Components);
    }

    [Fact]
    public async Task ServesTheMountAndIsReadyOnceInitIsAnswered()
    {
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await Task.Delay(200, Cancellation);
        Assert.Equal(HealthState.Starting, StateOf(readiness));

        Assert.Equal(0, (await InitAsync()).Error);
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);
        var head = await SendAsync(FuseOpcode.Lookup, NodeIds.RootId, FuseTestSession.Names("HEAD"));
        Assert.Equal(0, head.Error);
        var refused = await SendAsync(
            FuseOpcode.Mkdir,
            NodeIds.RootId,
            FuseTestSession.Bytes(new FuseLayout.MkdirIn { Mode = 0x1ED }, "hooks"));
        Assert.Equal(-LinuxErrno.EACCES, refused.Error);
        if (OperatingSystem.IsLinux())
            Assert.False(Native.IsDumpable());

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Equal(0, await running.WaitAsync(Patience, Cancellation));
        Assert.False(Directory.Exists(Path.Combine(_gitDir, "hooks")));
    }

    [Fact]
    public async Task AConnectionThatEndsStopsPenProxyCleanly()
    {
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        Assert.Equal(0, (await InitAsync()).Error);
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        _channel.Unmount();

        Assert.Equal(0, await running.WaitAsync(Patience, Cancellation));
        var health = readiness.Snapshot().Components.Single(c => c.Component == GitFilterFeature.ComponentName);
        Assert.Equal((HealthState.Unhealthy, "unmounted"), (health.State, health.Detail));
    }

    [Fact]
    public async Task AConnectionThatFailsFailsPenProxy()
    {
        using var host = Build();
        var running = Program.RunHostAsync(host);
        Assert.Equal(0, (await InitAsync()).Error);

        _channel.Break();
        _ = _channel.Post(
            Request(FuseOpcode.GetAttr, NodeIds.RootId, FuseTestSession.Bytes(new FuseLayout.GetAttrIn())));

        Assert.Equal(1, await running.WaitAsync(Patience, Cancellation));
    }

    [Fact]
    public async Task AnExportItCantOpenFailsPenProxy()
    {
        Directory.Delete(_gitDir, recursive: true);
        using var host = Build();

        Assert.Equal(1, await Program.RunHostAsync(host).WaitAsync(Patience, Cancellation));
    }

    [Fact]
    public async Task ServesAWorkingTreeExportWithItsRules()
    {
        var tree = _dir.Sub("repo", "lib");
        using var host = Build(tree, "WorkingTree");
        var running = Program.RunHostAsync(host);
        Assert.Equal(0, (await InitAsync()).Error);

        var made = await SendAsync(
            FuseOpcode.Mkdir, NodeIds.RootId, FuseTestSession.Bytes(new FuseLayout.MkdirIn { Mode = 0x1ED }, "src"));
        var refused = await SendAsync(
            FuseOpcode.Mkdir, NodeIds.RootId, FuseTestSession.Bytes(new FuseLayout.MkdirIn { Mode = 0x1ED }, ".git"));

        Assert.Equal(0, made.Error);
        Assert.NotEqual(0, refused.Error);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Equal(0, await running.WaitAsync(Patience, Cancellation));
    }

    private IHost Build(string? root = null, string kind = "GitDir")
    {
        root ??= _gitDir;
        var json = $$"""
            {
              "Features": ["git-filter"],
              "GitFilter": { "Exports": [{ "Root": "{{root}}", "Kind": "{{kind}}" }] }
            }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json, GitFilterFeature.Feature);
        builder.Services.AddSingleton(new FuseMounts([new FuseMount(root, _channel)]));
        return builder.Build();
    }

    private static HealthState StateOf(Readiness readiness) =>
        readiness.Snapshot().Components.Single(c => c.Component == GitFilterFeature.ComponentName).State;

    private Task<FuseReply> InitAsync() =>
        SendAsync(FuseOpcode.Init, 0, FuseTestSession.Bytes(new FuseLayout.InitIn
        {
            Major = 7,
            Minor = 31,
            MaxReadahead = 128 * 1024,
            Flags = FuseTestSession.AllFlags,
        }));

    private async Task<FuseReply> SendAsync(FuseOpcode opcode, ulong node, byte[] body)
    {
        var reply = await _channel.Post(Request(opcode, node, body)).WaitAsync(Patience, Cancellation);
        var header = MemoryMarshal.Read<FuseLayout.OutHeader>(reply);
        return new FuseReply(header.Error, reply[Unsafe.SizeOf<FuseLayout.OutHeader>()..]);
    }

    private byte[] Request(FuseOpcode opcode, ulong node, byte[] body) =>
        FuseTestSession.Request(
            opcode, node, body, (ulong)Interlocked.Increment(ref _unique), FuseTestSession.Uid, FuseTestSession.Gid);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10, Cancellation);
        }
    }
}

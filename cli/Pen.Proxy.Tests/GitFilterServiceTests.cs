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
/// connection is negotiated, stops pen-proxy cleanly when the connection ends with its target, fails it when the
/// connection ends while the target lives or fails, and fails it once an export start.sh didn't mount is a directory
/// again.</summary>
public sealed class GitFilterServiceTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TempDir _dir = new();
    private readonly InMemoryFuseChannel _channel = new();
    private readonly FakeTarget _target = new();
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
    public async Task AConnectionThatEndsWithItsTargetStopsPenProxyCleanly()
    {
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        Assert.Equal(0, (await InitAsync()).Error);
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        _target.Gone = true;
        _channel.Unmount();

        Assert.Equal(0, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal((HealthState.Unhealthy, "unmounted"), HealthOf(readiness));
    }

    [Fact]
    public async Task AConnectionThatEndsWhileItsTargetLivesIsAnExportLost_WhichFailsPenProxy()
    {
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        Assert.Equal(0, (await InitAsync()).Error);
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        _channel.Unmount();

        Assert.Equal(1, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal((HealthState.Unhealthy, $"lost {_gitDir}"), HealthOf(readiness));
        Assert.Equal(1, _target.Asked);
    }

    [Fact]
    public async Task AnExportStartShDidntMountLeavesTheOthersServed_UntilItsADirectoryAgain()
    {
        var lib = Path.Combine(_dir.Path, "repo", "lib");
        using var host = Build(unmounted: [lib]);
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        Assert.Equal(0, (await InitAsync()).Error);
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);
        Assert.Equal((HealthState.Ready, $"not mounted: {lib}"), HealthOf(readiness));

        // A file there isn't a directory to mount over, nor is a symlink to one.
        File.WriteAllText(lib, "");
        await Task.Delay(500, Cancellation);
        File.Delete(lib);
        File.CreateSymbolicLink(lib, _gitDir);
        await Task.Delay(500, Cancellation);
        Assert.False(running.IsCompleted);
        Assert.Equal(0, (await SendAsync(FuseOpcode.Lookup, NodeIds.RootId, FuseTestSession.Names("HEAD"))).Error);

        File.Delete(lib);
        Directory.CreateDirectory(lib);

        Assert.Equal(1, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal((HealthState.Unhealthy, $"to mount {lib}"), HealthOf(readiness));
        Assert.Equal(0, _target.Asked);
    }

    [Fact]
    public async Task WithEveryExportUnmountedItsReadyAtOnce()
    {
        var lib = Path.Combine(_dir.Path, "repo", "lib");
        using var host = Build(mounted: false, unmounted: [lib]);
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();

        await WaitUntilAsync(() => readiness.Snapshot().IsReady);
        Directory.CreateDirectory(lib);

        Assert.Equal(1, await running.WaitAsync(Patience, Cancellation));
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

    /// <summary>Builds the host with the git filter serving <paramref name="root"/> over the in-memory channel, or
    /// not when <paramref name="mounted"/> is false, and <paramref name="unmounted"/> as exports start.sh didn't
    /// mount.</summary>
    private IHost Build(
        string? root = null, string kind = "GitDir", bool mounted = true, IReadOnlyList<string>? unmounted = null)
    {
        root ??= _gitDir;
        unmounted ??= [];
        var exports = string.Join(", ", (mounted ? [$$"""{ "Root": "{{root}}", "Kind": "{{kind}}" }"""] : (string[])[])
            .Concat(unmounted.Select(path => $$"""{ "Root": "{{path}}", "Kind": "WorkingTree" }""")));
        var json = $$"""
            {
              "Features": ["git-filter"],
              "GitFilter": { "Exports": [{{exports}}], "UnmountedPollInterval": "00:00:00.1" }
            }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json, GitFilterFeature.Feature);
        builder.Services.AddSingleton(new FuseMounts(mounted ? [new FuseMount(root, _channel)] : [], unmounted));
        builder.Services.AddSingleton<IMountTarget>(_target);
        return builder.Build();
    }

    private static HealthState StateOf(Readiness readiness) => HealthOf(readiness).State;

    private static (HealthState State, string? Detail) HealthOf(Readiness readiness)
    {
        var health = readiness.Snapshot().Components.Single(c => c.Component == GitFilterFeature.ComponentName);
        return (health.State, health.Detail);
    }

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

    /// <summary>A target the test says is gone or not, counting the times it's asked.</summary>
    private sealed class FakeTarget : IMountTarget
    {
        public bool Gone { get; set; }

        public int Asked { get; private set; }

        public bool IsGone()
        {
            Asked++;
            return Gone;
        }
    }
}

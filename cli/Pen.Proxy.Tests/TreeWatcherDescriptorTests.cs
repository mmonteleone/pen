using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Proxy.Watching;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>Runs alone: lowering the process's descriptor limit would fail any test running beside it.</summary>
[CollectionDefinition(nameof(DescriptorLimitCollection), DisableParallelization = true)]
public sealed class DescriptorLimitCollection;

/// <summary>The working-tree watcher when the process runs out of descriptors.</summary>
[Collection(nameof(DescriptorLimitCollection))]
public sealed class TreeWatcherDescriptorTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TempDir _dir = new("pen-watch-fds.");
    private readonly string _tree;
    private IHost? _host;

    public TreeWatcherDescriptorTests()
    {
        _tree = Path.Combine(_dir.Path, "tree");
        Git.Repo(_tree);
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static int RlimitNofile => OperatingSystem.IsMacOS() ? 8 : 7;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }
        _dir.Dispose();
    }

    [Fact]
    public async Task KeepsWatchingWhenOutOfDescriptors_AndScansOnceItHasSomeAgain()
    {
        var notifier = new ScriptedTreeNotifier();
        var builder = TestProxyHost.CreateBuilder(
            _dir,
            $$"""
            { "Features": ["watcher"],
              "Watcher": { "Tree": "{{_tree}}", "GitDir": "{{Path.Combine(_tree, ".git")}}" } }
            """,
            TreeWatcher.Feature);
        builder.Services.AddSingleton<ITreeNotifier>(notifier);
        _host = builder.Build();
        using var events = _host.Services.GetRequiredService<EventPublisher>().Subscribe();
        var readiness = _host.Services.GetRequiredService<Readiness>();
        await _host.StartAsync(Cancellation);
        await WaitUntilAsync(() => readiness.Snapshot().IsReady, "ready");
        Git.Run(_tree, "init", "-q", "src/a");

        Assert.Equal(0, GetRlimit(RlimitNofile, out var limit));
        // The lowest descriptor free now: with the limit there, no open finds one.
        int lowestFree;
        using (var probe = File.OpenHandle(Path.Combine(_dir.Path, "probe"), FileMode.Create, FileAccess.Write))
            lowestFree = (int)probe.DangerousGetHandle();
        var lowered = limit with { Current = (ulong)lowestFree };
        Assert.Equal(0, SetRlimit(RlimitNofile, in lowered));
        try
        {
            notifier.Notices.Appeared(Path.Combine(_tree, "src/a/.git"));
            await Task.Delay(TimeSpan.FromMilliseconds(500), Cancellation);
            Assert.True(Directory.Exists(Path.Combine(_tree, "src/a/.git")));
        }
        finally
        {
            Assert.Equal(0, SetRlimit(RlimitNofile, in limit));
        }

        ProxyEvent? moved = null;
        await WaitUntilAsync(() => events.Reader.TryRead(out moved), "moved it");
        Assert.Equal("src/a/.git", Assert.IsType<GitMovedAside>(moved).Path);
        Assert.False(Directory.Exists(Path.Combine(_tree, "src/a/.git")));
        Assert.True(readiness.Snapshot().IsReady);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"never {what}");
            await Task.Delay(10, Cancellation);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct ResourceLimit(ulong Current, ulong Maximum);

    [DllImport("libc", EntryPoint = "getrlimit")]
    private static extern int GetRlimit(int resource, out ResourceLimit limit);

    [DllImport("libc", EntryPoint = "setrlimit")]
    private static extern int SetRlimit(int resource, in ResourceLimit limit);
}

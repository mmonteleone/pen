using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pen.Proxy.Health;
using Pen.Proxy.Watching;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The watcher with Linux's notifications while the agent floods it with events that ask nothing, writing to
/// files deep in the tree as fast as it can: a repository planted meanwhile never lives longer than
/// <see cref="MaxLag"/> while the watcher reports itself ready, which is when Pen lets the agent run, and memory stays
/// bounded however long the flood lasts.</summary>
public sealed class TreeWatcherFloodTests : IAsyncDisposable
{
    private static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(1);

    // What the heartbeat's beats, the thread pool and this test's polling may add.
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(500);

    private readonly TempDir _dir = new("pen-watch-flood.");
    private readonly string _tree;
    private readonly RecordingLoggerProvider _watcherLog = new(typeof(WorkingTreeWatcher).FullName!);
    private readonly RecordingLoggerProvider _readinessLog = new(typeof(Readiness).FullName!);
    private IHost? _host;
    private volatile bool _stop;

    public TreeWatcherFloodTests() => _tree = Path.Combine(_dir.Path, "tree");

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _stop = true;
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }
        Shell($"rm -rf '{_dir.Path}'", _dir.Path, out _);
        _dir.Dispose();
    }

    [Theory]
    [InlineData(40, 1)]
    [InlineData(170, 2)]
    public async Task NeverReadyWhileARepositoryPlantedDuringAWriteFloodLives(int depth, int writers)
    {
        var files = MakeDeepFiles(depth, writers * 2);
        await StartAsync();

        var flood = StartWriters(files, writers);
        await Task.Delay(TimeSpan.FromSeconds(2), Cancellation);
        var allocated = GC.GetTotalAllocatedBytes();
        var before = Process.GetCurrentProcess().WorkingSet64;

        var planted = Stopwatch.StartNew();
        // Git may fail when the watcher moves the .git it's making.
        Shell("git init -q evil", _tree, out _);
        var readyAlive = await LatestReadyWhileAliveAsync(planted, () => Directory.Exists(At("evil/.git")));
        var moved = planted.Elapsed;
        // Then the flood goes on a while, to show memory doesn't grow with it.
        await Task.Delay(TimeSpan.FromSeconds(2), Cancellation);
        var writes = StopWriters(flood);

        var after = Process.GetCurrentProcess().WorkingSet64;
        TestContext.Current.SendDiagnosticMessage(
            $"depth {depth}, {writers} writer(s): {writes} writes; evil/.git moved after {moved}, ready while it "
            + $"lived until {readyAlive}; working set {before / (1024 * 1024)} MB -> {after / (1024 * 1024)} MB; "
            + $"{(GC.GetTotalAllocatedBytes() - allocated) / 1024} KB allocated in the process meanwhile; readiness: "
            + string.Join(" | ", _readinessLog.Messages));
        Assert.True(readyAlive < MaxLag + Slack, $"ready with evil/.git alive {readyAlive} after it was planted");
        Assert.True(after - before < 256L * 1024 * 1024, $"working set grew {(after - before) / 1024} KB");
    }

    [Fact]
    public async Task ScansTheWholeTreeWhenTheFloodOverflowsItsQueue_BehindMeanwhile()
    {
        var files = MakeDeepFiles(4, 2);
        // A directory with many under it, whose scan holds the loop up while the flood fills the queue.
        var big = _dir.Sub("outside", "big");
        var exit = Shell("seq 1 20000 | xargs mkdir", big, out var output);
        Assert.True(exit == 0, output);
        await StartAsync(""" "MaxPendingNotices": 1024, """);
        var flood = StartWriters(files, 1);

        Directory.Move(big, At("big"));
        var planted = Stopwatch.StartNew();
        Shell("git init -q evil", _tree, out _);
        var readyAlive = await LatestReadyWhileAliveAsync(planted, () => Directory.Exists(At("evil/.git")));
        StopWriters(flood);

        Assert.Contains(
            _watcherLog.Messages, message => message.StartsWith("changes were lost", StringComparison.Ordinal));
        Assert.Contains(
            _readinessLog.Messages, message => message.StartsWith("watcher is Unhealthy", StringComparison.Ordinal));
        Assert.True(readyAlive < MaxLag + Slack, $"ready with evil/.git alive {readyAlive} after it was planted");
    }

    private string At(string relative) => Path.Combine(_tree, relative);

    /// <summary>Makes the tree with <paramref name="count"/> files <paramref name="depth"/> directories deep.</summary>
    private List<string> MakeDeepFiles(int depth, int count)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the flood is of inotify's events");
        Git.Repo(_tree);
        var deep = At("deep");
        for (var i = 0; i < depth; i++)
            deep = Path.Combine(deep, "d1234567890123456789");
        Directory.CreateDirectory(deep);
        List<string> files = [];
        for (var i = 0; i < count; i++)
        {
            var file = Path.Combine(deep, $"f{i}");
            File.WriteAllText(file, "x");
            files.Add(file);
        }
        return files;
    }

    private async Task StartAsync(string watcher = "")
    {
        var json = $$"""
            { "Features": ["watcher"],
              "Watcher": { {{watcher}} "MaxLag": "{{MaxLag}}", "Tree": "{{_tree}}", "GitDir": "{{At(".git")}}",
                "CanaryDirectory": "{{Path.Combine(_dir.Path, "canary")}}" } }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json, TreeWatcher.Feature);
        builder.Logging.AddProvider(_watcherLog);
        builder.Logging.AddProvider(_readinessLog);
        _host = builder.Build();
        await _host.StartAsync(Cancellation);
        var started = Stopwatch.StartNew();
        while (!Ready())
        {
            Assert.True(started.Elapsed < TimeSpan.FromMinutes(1), "never ready");
            await Task.Delay(10, Cancellation);
        }
    }

    /// <summary>Writes a byte, again and again, to two of <paramref name="files"/> on each of
    /// <paramref name="writers"/> threads.</summary>
    private List<(Thread Thread, long[] Writes)> StartWriters(List<string> files, int writers)
    {
        List<(Thread, long[])> started = [];
        for (var i = 0; i < writers; i++)
        {
            var (first, second) = (files[i * 2], files[(i * 2) + 1]);
            var writes = new long[1];
            var thread = new Thread(() =>
            {
                using var a = File.OpenHandle(first, FileMode.Open, FileAccess.Write);
                using var b = File.OpenHandle(second, FileMode.Open, FileAccess.Write);
                while (!_stop)
                {
                    RandomAccess.Write(a, "y"u8, 0);
                    RandomAccess.Write(b, "y"u8, 0);
                    writes[0] += 2;
                }
            })
            { IsBackground = true };
            thread.Start();
            started.Add((thread, writes));
        }
        return started;
    }

    private long StopWriters(List<(Thread Thread, long[] Writes)> writers)
    {
        _stop = true;
        foreach (var (thread, _) in writers)
            thread.Join();
        return writers.Sum(writer => writer.Writes[0]);
    }

    /// <summary>Polls until <paramref name="alive"/> no longer holds, finding the latest time, since
    /// <paramref name="planted"/> started, at which it held while the watcher reported itself ready.</summary>
    /// <returns>That time, or zero when it never held while ready.</returns>
    private async Task<TimeSpan> LatestReadyWhileAliveAsync(Stopwatch planted, Func<bool> alive)
    {
        var latest = TimeSpan.Zero;
        while (true)
        {
            Assert.True(planted.Elapsed < TimeSpan.FromMinutes(2), "never moved");
            var ready = Ready();
            var now = planted.Elapsed;
            var stillAlive = alive();
            if (ready && stillAlive)
                latest = now;
            if (!stillAlive)
                return latest;
            await Task.Delay(5, Cancellation);
        }
    }

    private bool Ready() =>
        _host!.Services.GetRequiredService<Readiness>().Snapshot().Components
            .Single(component => component.Component == TreeWatcher.ComponentName).State == HealthState.Ready;

    private static int Shell(string script, string cwd, out string output)
    {
        var start = new ProcessStartInfo("sh", ["-c", script])
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var shell = Process.Start(start)!;
        var error = shell.StandardError.ReadToEndAsync(CancellationToken.None);
        output = shell.StandardOutput.ReadToEnd();
        shell.WaitForExit();
        output += error.Result;
        return shell.ExitCode;
    }
}

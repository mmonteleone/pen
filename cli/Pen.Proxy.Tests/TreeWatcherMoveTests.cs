using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Proxy.Watching;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The watcher with Linux's notifications when the agent moves a large directory within the tree: the watcher
/// scans all of it, watching each directory under it again, while what comes after the move waits in the queue. A
/// <c>.git</c> planted then can live longer than <see cref="MaxLag"/>, but not while the watcher reports itself ready,
/// which is when Pen lets the agent run.</summary>
public sealed class TreeWatcherMoveTests : IAsyncDisposable
{
    private static readonly TimeSpan MaxLag = TimeSpan.FromMilliseconds(100);

    // What the heartbeat's beats, the thread pool and this test's polling may add.
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(200);

    // 200,000 directories: long enough to add watches to and scan to show, short enough to make in seconds.
    private const int Top = 200;
    private const int Each = 1000;

    private readonly TempDir _dir = new("pen-watch-move.");
    private readonly string _tree;
    private readonly string _outside;
    private IHost? _host;
    private EventSubscription? _events;

    public TreeWatcherMoveTests()
    {
        _tree = Path.Combine(_dir.Path, "tree");
        _outside = Path.Combine(_dir.Path, "outside");
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _events?.Dispose();
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }
        Shell($"rm -rf '{_dir.Path}'", _dir.Path);
        _dir.Dispose();
    }

    [Fact]
    public async Task NeverLeavesAGitFilePlantedInADirectoryMovedInTheTreeWhileReady()
    {
        await StartOnALargeDirectoryAsync();

        // A .git file in each directory at the top of A, then A moved, back to back: the changes for the files are read
        // before A's move, by when they name paths that are gone, and A's move asks for a scan of all of B.
        var planted = Stopwatch.StartNew();
        for (var i = 1; i <= Top; i++)
            File.WriteAllText(At($"A/d{i}/.git"), $"gitdir: {_outside}/.git\n");
        Directory.Move(At("A"), At("B"));

        var readyAt = await LatestReadyWhileAliveAsync(
            planted, () => Enumerable.Range(1, Top).Any(i => File.Exists(At($"B/d{i}/.git"))));

        Assert.True(readyAt < MaxLag + Slack, $"ready with a planted .git alive {readyAt} after it was planted");
    }

    [Fact]
    public async Task NeverLeavesARepositoryMadeJustAfterADirectoryMovedInTheTreeWhileReady()
    {
        await StartOnALargeDirectoryAsync();

        // Its change waits in the queue behind the scan of B.
        Directory.Move(At("A"), At("B"));
        var planted = Stopwatch.StartNew();
        Git.Run(_tree, "init", "-q", "evil");

        var readyAt = await LatestReadyWhileAliveAsync(planted, () => Directory.Exists(At("evil/.git")));

        Assert.True(readyAt < MaxLag + Slack, $"ready with evil/.git alive {readyAt} after it was planted");
    }

    private string At(string relative) => Path.Combine(_tree, relative);

    /// <summary>Makes the tree with <see cref="Top"/> times <see cref="Each"/> directories in A, and starts the
    /// watcher on it.</summary>
    private async Task StartOnALargeDirectoryAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux's notifier is told of each directory");
        var watches = File.ReadAllText("/proc/sys/fs/inotify/max_user_watches").Trim();
        Assert.SkipWhen(long.Parse(watches, System.Globalization.CultureInfo.InvariantCulture) < 4L * Top * Each,
            $"too few inotify watches allowed ({watches})");
        Git.Repo(_tree);
        Git.Repo(_outside);
        var exit = Shell(
            $"set -e; mkdir A; cd A; for i in $(seq 1 {Top}); do mkdir d$i; (cd d$i && seq 1 {Each} | xargs mkdir); "
            + "done",
            _tree,
            out var output);
        Assert.True(exit == 0, output);

        var json = $$"""
            { "Features": ["watcher"],
              "Watcher": { "MaxLag": "{{MaxLag}}", "Tree": "{{_tree}}", "GitDir": "{{At(".git")}}",
                "CanaryDirectory": "{{Path.Combine(_dir.Path, "canary")}}" } }
            """;
        _host = TestProxyHost.CreateBuilder(_dir, json, TreeWatcher.Feature).Build();
        _events = _host.Services.GetRequiredService<EventPublisher>().Subscribe();
        await _host.StartAsync(Cancellation);
        var started = Stopwatch.StartNew();
        while (!Ready())
        {
            Assert.True(started.Elapsed < TimeSpan.FromMinutes(2), "never ready");
            await Task.Delay(20, Cancellation);
        }
        // Settled: ready for a while.
        var settled = Stopwatch.StartNew();
        while (settled.Elapsed < TimeSpan.FromMilliseconds(500))
        {
            if (!Ready())
                settled.Restart();
            await Task.Delay(10, Cancellation);
        }
    }

    /// <summary>Polls until <paramref name="alive"/> no longer holds, finding the latest time, since
    /// <paramref name="planted"/> started, at which it held while the watcher reported itself ready.</summary>
    /// <returns>That time, or zero when it never held while ready.</returns>
    private async Task<TimeSpan> LatestReadyWhileAliveAsync(Stopwatch planted, Func<bool> alive)
    {
        var latest = TimeSpan.Zero;
        var longest = TimeSpan.Zero;
        TimeSpan? runStart = null;
        var everBehind = false;
        while (true)
        {
            Assert.True(planted.Elapsed < TimeSpan.FromMinutes(2), "never moved");
            var ready = Ready();
            var now = planted.Elapsed;
            var stillAlive = alive();
            everBehind |= !ready;
            if (ready && stillAlive)
            {
                latest = now;
                runStart ??= now;
                if (now - runStart > longest)
                    longest = now - runStart.Value;
            }
            else
            {
                runStart = null;
            }
            if (!stillAlive)
                break;
            await Task.Delay(5, Cancellation);
        }
        TestContext.Current.SendDiagnosticMessage(
            $"moved after {planted.Elapsed}; ready while alive until {latest}, longest such run {longest}; "
            + $"ever behind: {everBehind}; moves {Moves()}");
        return latest;
    }

    private bool Ready() =>
        _host!.Services.GetRequiredService<Readiness>().Snapshot().Components
            .Single(component => component.Component == TreeWatcher.ComponentName).State == HealthState.Ready;

    private int Moves()
    {
        var moves = 0;
        while (_events is not null && _events.Reader.TryRead(out var published))
            moves += published is GitMovedAside ? 1 : 0;
        return moves;
    }

    private static int Shell(string script, string cwd) => Shell(script, cwd, out _);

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

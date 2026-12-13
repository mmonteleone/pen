using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Proxy.Watching;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The watcher with the platform's notifications on a tree the agent has made costly to look at again:
/// deeper than a path can name, with as many kept .git files as it tracks, or with a burst of moves of a large
/// directory and of new directories behind it. A repository planted beside it is moved as soon as with no such load,
/// or the watcher reports itself behind until it is.</summary>
public sealed class TreeWatcherLoadTests : IAsyncDisposable
{
    private static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(1);

    // The burst's: how far behind the watcher may fall, and what the heartbeat's beats, the thread pool and this
    // test's polling may add.
    private static readonly TimeSpan BurstMaxLag = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(200);

    private const int MaxAttempts = 3;

    private readonly TempDir _dir = new("pen-watch-load.");
    private readonly string _tree;
    private readonly RecordingLoggerProvider _readinessLog = new(typeof(Readiness).FullName!);
    private readonly RecordingLoggerProvider _watcherLog = new(typeof(WorkingTreeWatcher).FullName!);
    private IHost? _host;
    private EventSubscription? _events;

    public TreeWatcherLoadTests()
    {
        _tree = Path.Combine(_dir.Path, "tree");
        Git.Repo(_tree);
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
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
        // Deeper than a path can name: rm walks it by descriptors.
        Shell($"rm -rf '{_dir.Path}'");
        _dir.Dispose();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(400, 800)]
    [InlineData(1800, 2100)]
    public async Task MovesARepositoryPlantedBesideADeepChainOfKeptGitFiles(int depth, int wide)
    {
        // macOS's own work for a name grows with its depth: making this chain takes it a minute.
        Assert.SkipWhen(depth > 1000 && !OperatingSystem.IsLinux(), "too slow to make but on Linux");
        // Each kept .git file is looked at again every 250 ms, and the chain goes deeper than a path can name.
        MakeChain("mkdir chain && cd chain", depth, wide, keptGitFiles: true);

        await MeasureAPlantedRepositoryAsync($"{depth} deep, {depth + wide} kept");
    }

    [Fact]
    public async Task MovesARepositoryPlantedBesideADeepChainUnderANameThatIsntUtf8()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux takes names that aren't UTF-8");
        // Watched by the bytes of its names, like any other.
        MakeChain("""d="$(printf '\377')" && mkdir "$d" && cd "$d" """, 4000, 0, keptGitFiles: false);

        await MeasureAPlantedRepositoryAsync("4000 deep, under a name that isn't UTF-8");
    }

    [Theory]
    [InlineData(10_000, 1, 0)]
    [InlineData(10_000, 10, 0)]
    [InlineData(10_000, 50, 0)]
    [InlineData(10_000, 0, 2000)]
    [InlineData(10_000, 50, 2000)]
    [InlineData(100_000, 1, 0)]
    [InlineData(100_000, 10, 0)]
    [InlineData(100_000, 50, 0)]
    [InlineData(100_000, 50, 2000)]
    public async Task CatchesUpWithABurstOfMovesAndNewDirectories(int directories, int renames, int nested)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux's notifier is told of each directory");
        var watches = File.ReadAllText("/proc/sys/fs/inotify/max_user_watches").Trim();
        Assert.SkipWhen(long.Parse(watches, CultureInfo.InvariantCulture) < 2L * directories,
            $"too few inotify watches allowed ({watches})");
        // A hundred directories at the top of A, each with its share of the rest.
        var exit = Shell(
            $"set -e; mkdir A; cd A; for i in $(seq 1 100); do mkdir d$i; (cd d$i && seq 1 {directories / 100} | "
                + "xargs mkdir); done",
            out var output);
        Assert.True(exit == 0, output);
        await StartAsync(BurstMaxLag);
        await WaitUntilSettledAsync();
        var current = "A";
        var lastFailure = "";

        // The watcher can only report itself behind once its canary is late, so a machine that stalls the whole
        // process for a moment can move the repository late before it has (see MeasureAPlantedRepositoryAsync): the
        // burst is made again, at most MaxAttempts times, and a watcher that is late and silent every time fails.
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var logged = _watcherLog.Messages.Count;

            // A moved back and forth, each move a notice whose scan covers all of A, then directories made a few
            // levels deep at once, as mkdir -p makes them, each a notice whose scan covers what's under it by then;
            // then a repository, whose notice waits behind theirs.
            var burst = Stopwatch.StartNew();
            for (var i = 0; i < renames; i++)
            {
                var other = current == "A" ? "B" : "A";
                Directory.Move(At(current), At(other));
                current = other;
            }
            for (var i = 0; i < nested / 5; i++)
                Directory.CreateDirectory(At($"N{attempt}/n{i % 20}/{i}/a/b/c"));
            var repository = $"evil{attempt}/.git";
            Directory.CreateDirectory(At(repository));
            var made = burst.Elapsed;

            // Timed from the plant: what's asked is how long the watcher left it, not how long the burst took.
            var planted = Stopwatch.StartNew();
            var (moved, readyWhileAlive) = await WatchPlantAsync(planted, () => Directory.Exists(At(repository)));
            var settled = await WaitUntilSettledAsync();
            var since = _watcherLog.Messages.Skip(logged).ToList();
            var (scanned, skipped) = WatcherCatchUps.Total(since);

            TestContext.Current.SendDiagnosticMessage(
                $"{directories} directories, {renames} moves, {nested} nested (attempt {attempt}): burst made in "
                + $"{made}; repository moved {moved} after it was planted; ready again after "
                + $"{planted.Elapsed - settled}; ready with it alive until {readyWhileAlive}; new entries scanned "
                + $"for {scanned}, skipped {skipped}; whole-tree scans "
                + $"{since.Count(message => message.Contains("whole tree", StringComparison.Ordinal))}");
            // A scan of A or B that started after a move's notice was queued answers every such notice queued
            // before it: a few scans, not one a move, which made a burst of moves of a large directory cost minutes.
            if (renames >= 10 && nested == 0)
                Assert.True(scanned <= renames / 2 + 3, $"scanned for {scanned} new entries after {renames} moves");
            if (readyWhileAlive < BurstMaxLag + Slack)
                return;
            lastFailure = $"ready with {repository} alive {readyWhileAlive} after it was planted";
        }

        Assert.Fail(lastFailure);
    }

    private string At(string relative) => Path.Combine(_tree, relative);

    /// <summary>Polls until <paramref name="alive"/> no longer holds.</summary>
    /// <returns>When, since <paramref name="since"/> started, and the latest time it held while the watcher reported
    /// itself ready (zero when it never did).</returns>
    private async Task<(TimeSpan Gone, TimeSpan ReadyWhileAlive)> WatchPlantAsync(Stopwatch since, Func<bool> alive)
    {
        var latest = TimeSpan.Zero;
        while (true)
        {
            Assert.True(since.Elapsed < TimeSpan.FromMinutes(10), "never moved");
            var ready = WatcherReady();
            var now = since.Elapsed;
            if (!alive())
                return (now, latest);
            if (ready)
                latest = now;
            await Task.Delay(5, Cancellation);
        }
    }

    /// <summary>Waits until the watcher has been ready for half a second.</summary>
    /// <returns>How long ago that spell started.</returns>
    private async Task<TimeSpan> WaitUntilSettledAsync()
    {
        var clock = Stopwatch.StartNew();
        TimeSpan? readySince = WatcherReady() ? TimeSpan.Zero : null;
        while (readySince is not { } start || clock.Elapsed - start < TimeSpan.FromMilliseconds(500))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(10), "never ready");
            await Task.Delay(5, Cancellation);
            if (!WatcherReady())
                readySince = null;
            else
                readySince ??= clock.Elapsed;
        }
        return clock.Elapsed - readySince.Value;
    }

    private bool WatcherReady() =>
        _host!.Services.GetRequiredService<Readiness>().Snapshot().Components
            .Single(component => component.Component == TreeWatcher.ComponentName).State == HealthState.Ready;

    /// <summary>Starts the watcher, plants a repository, and checks it was moved within <see cref="MaxLag"/> or the
    /// watcher reported itself behind meanwhile.</summary>
    /// <remarks>
    /// The watcher can only report itself behind once its canary is late, so a machine that stalls the whole process
    /// for a moment (other tests running beside this one) can move a repository late before it has. A stall isn't
    /// the load under test, so the plant is tried again, at most <see cref="MaxAttempts"/> times, after the watcher
    /// is ready again: a watcher that is late and silent every time still fails.
    /// </remarks>
    private async Task MeasureAPlantedRepositoryAsync(string load)
    {
        var started = Stopwatch.StartNew();
        await StartAsync();
        var ready = started.Elapsed;
        var lastFailure = "";

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            await WaitUntilReadyAsync();
            // Let a round of looking again start.
            await Task.Delay(TreeScanner.RetryInterval * 2, Cancellation);
            var before = WatcherReadiness().Count;

            var path = $"evil{attempt}/.git";
            var planted = Stopwatch.StartNew();
            Directory.CreateDirectory(Path.Combine(_tree, path));
            while (!Moved(path))
            {
                Assert.True(planted.Elapsed < TimeSpan.FromSeconds(60), $"never moved {path}");
                await Task.Delay(5, Cancellation);
            }
            var took = planted.Elapsed;

            TestContext.Current.SendDiagnosticMessage(
                $"{load}: ready after {ready}, planted repository moved after {took} (attempt {attempt})");
            if (took < MaxLag || WatcherReadiness().Skip(before).Any(change => change.Contains("Unhealthy")))
                return;
            lastFailure = $"{load}: moved after {took}, and the watcher stayed ready";
        }

        Assert.Fail(lastFailure);
    }

    private async Task WaitUntilReadyAsync()
    {
        var readiness = _host!.Services.GetRequiredService<Readiness>();
        var deadline = Stopwatch.StartNew();
        while (!readiness.Snapshot().IsReady)
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromMinutes(1), "never ready");
            await Task.Delay(10, Cancellation);
        }
    }

    private async Task StartAsync(TimeSpan? maxLag = null)
    {
        var json = $$"""
            { "Features": ["watcher"],
              "Watcher": { "MaxLag": "{{maxLag ?? MaxLag}}", "Tree": "{{_tree}}",
                "GitDir": "{{Path.Combine(_tree, ".git")}}",
                "CanaryDirectory": "{{Path.Combine(_dir.Path, "canary")}}" } }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json, TreeWatcher.Feature);
        builder.Logging.AddProvider(_readinessLog);
        // Each time the queue empties, the watcher logs how many new entries it scanned for.
        builder.Logging.AddProvider(_watcherLog);
        builder.Logging.AddFilter(typeof(WorkingTreeWatcher).FullName, LogLevel.Debug);
        _host = builder.Build();
        _events = _host.Services.GetRequiredService<EventPublisher>().Subscribe();
        await _host.StartAsync(Cancellation);
        await WaitUntilReadyAsync();
    }

    private bool Moved(string path)
    {
        while (_events is not null && _events.Reader.TryRead(out var published))
        {
            if (published is GitMovedAside moved && moved.Path == path)
                return true;
        }
        return false;
    }

    private List<string> WatcherReadiness() =>
        [.. _readinessLog.Messages.Where(message => message.StartsWith("watcher is ", StringComparison.Ordinal))];

    /// <summary>Makes a chain of <paramref name="depth"/> directories named n from where <paramref name="enter"/>
    /// leaves the shell, and <paramref name="wide"/> more side by side at its bottom, each with a .git file host Git
    /// would keep when <paramref name="keptGitFiles"/>; by relative paths a hundred names long at most, so no path is
    /// longer than the system takes.</summary>
    private void MakeChain(string enter, int depth, int wide, bool keptGitFiles)
    {
        var module = Path.Combine(_tree, ".git/modules/sub");
        var exit = Shell(
            $$"""
            set -e
            {{enter}}
            kept() { if [ {{(keptGitFiles ? 1 : 0)}} = 1 ]; then printf 'gitdir: %s\n' '{{module}}' > "$1/.git"; fi; }
            made=0
            while [ $made -lt {{depth}} ]; do
              n=100
              if [ $(({{depth}} - made)) -lt $n ]; then n=$(({{depth}} - made)); fi
              path=""
              k=0
              while [ $k -lt $n ]; do path="${path:+$path/}n"; k=$((k + 1)); done
              mkdir -p "$path"
              path=""
              k=0
              while [ $k -lt $n ]; do path="${path:+$path/}n"; kept "$path"; k=$((k + 1)); done
              cd -P "$path"
              made=$((made + n))
            done
            if [ {{wide}} -gt 0 ]; then seq 1 {{wide}} | xargs mkdir; fi
            i=1
            while [ $i -le {{wide}} ]; do kept "$i"; i=$((i + 1)); done
            """,
            out var output);
        Assert.True(exit == 0, output);
    }

    private int Shell(string script) => Shell(script, out _);

    private int Shell(string script, out string output)
    {
        var start = new ProcessStartInfo("sh", ["-c", script])
        {
            WorkingDirectory = Directory.Exists(_tree) ? _tree : Path.GetTempPath(),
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

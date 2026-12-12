using System.Diagnostics;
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
/// deeper than a path can name, with as many kept .git files as it tracks. A repository planted beside it is moved
/// as soon as with no such load, or the watcher reports itself behind until it is.</summary>
public sealed class TreeWatcherLoadTests : IAsyncDisposable
{
    private static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(1);

    private const int MaxAttempts = 3;

    private readonly TempDir _dir = new("pen-watch-load.");
    private readonly string _tree;
    private readonly RecordingLoggerProvider _readinessLog = new(typeof(Readiness).FullName!);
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

    private async Task StartAsync()
    {
        var json = $$"""
            { "Features": ["watcher"],
              "Watcher": { "Tree": "{{_tree}}", "GitDir": "{{Path.Combine(_tree, ".git")}}",
                "CanaryDirectory": "{{Path.Combine(_dir.Path, "canary")}}" } }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json, TreeWatcher.Feature);
        builder.Logging.AddProvider(_readinessLog);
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

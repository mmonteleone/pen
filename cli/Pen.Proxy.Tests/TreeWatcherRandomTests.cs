using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pen.Proxy.Health;
using Pen.Proxy.Platform;
using Pen.Proxy.Watching;
using Pen.Shared.Git;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The watcher with Linux's notifications while the agent moves, swaps and makes directories at random,
/// planting repositories among them, with a large directory that moves too, so notices wait behind its scans and some
/// name paths their directories have left. Every planted <c>.git</c> is moved aside, and none is left while the
/// watcher reports itself ready for longer than <see cref="MaxLag"/> after it was planted.</summary>
/// <remarks>
/// <para>Rounds and seed come from <c>PEN_WATCH_RANDOM_ROUNDS</c> and <c>PEN_WATCH_RANDOM_SEED</c> when set; a failure
/// names the seed and round.</para>
/// <para>The watcher can only report itself behind once its canary is late, so a machine that stalls the whole
/// process for a moment (other tests running beside this one) can move a repository late before it has. A stall isn't
/// what's under test, so a late round is followed by another, and the test fails only once <see cref="MaxAttempts"/>
/// rounds in a row were late: a watcher that is late and silent every time still fails.</para>
/// </remarks>
public sealed class TreeWatcherRandomTests : IAsyncDisposable
{
    private static readonly TimeSpan MaxLag = TimeSpan.FromMilliseconds(100);

    // What the heartbeat's beats, the thread pool and this test's polling may add.
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(200);

    private static readonly EnumerationOptions Everything = new()
    {
        AttributesToSkip = 0,
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
    };

    // Few names, so paths are made again where others were.
    private static readonly string[] Names = ["a", "b", "c", "d", "e"];

    private const string Big = "big";

    private const int MaxAttempts = 3;

    private readonly TempDir _dir = new("pen-watch-random.");
    private readonly string _tree;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // When each planted .git was made, by the directory it is, which moving it or its directories keeps.
    private readonly Dictionary<FileId, TimeSpan> _plants = [];
    private readonly RecordingLoggerProvider _watcherLog = new(typeof(WorkingTreeWatcher).FullName!);
    private IHost? _host;
    private TimeSpan _roundStarted;

    public TreeWatcherRandomTests() => _tree = Path.Combine(_dir.Path, "tree");

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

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
    public async Task MovesEveryRepositoryPlantedAmongRandomMovesSwapsAndNewDirectories_NeverReadyLongWithOneLeft()
    {
        await StartAsync(bigDirectories: 3000);
        var rounds = FromEnvironment("PEN_WATCH_RANDOM_ROUNDS") ?? 20;
        var seed = FromEnvironment("PEN_WATCH_RANDOM_SEED") ?? Random.Shared.Next();
        var random = new Random(seed);
        var operations = 0;
        var lateInARow = 0;

        for (var round = 1; round <= rounds; round++)
        {
            var what = $"seed {seed}, round {round}";
            var directories = ReadDirectories();
            _roundStarted = _clock.Elapsed;
            // Half the rounds first move the large directory, whose scan what comes next waits behind, so a scan
            // that starts later can answer it.
            if (random.Next(2) == 0)
                MoveBig(random, directories);
            var count = random.Next(1, 41);
            for (var i = 0; i < count; i++)
                Operate(random, directories);
            operations += count;

            var readyWhileAlive = await LatestReadyWhileAliveAsync(what);
            lateInARow = readyWhileAlive < MaxLag + Slack ? 0 : lateInARow + 1;
            Assert.True(lateInARow < MaxAttempts,
                $"{what}: ready with a planted .git alive {readyWhileAlive} after it was planted, in {lateInARow} "
                + "rounds in a row");
            // Now and then the next round goes on while this one's scans may still run.
            if (random.Next(2) == 0)
                await WaitUntilAsync(Ready, $"{what}: ready again");
        }

        TestContext.Current.SendDiagnosticMessage(
            $"seed {seed}: {rounds} rounds, {operations} operations; {Logged()}");
    }

    [Fact]
    public async Task MovesARepositoryMadeInADirectoryWhoseNoticeNamesWhereItWas_WhenThatPathWasScannedSince()
    {
        // D's watch names it A/D. While the watcher scans big2, A is scanned after D has left it, D is moved twice
        // with a directory made in it between: that directory's notice names it A/D/x, under the scan of A, and only
        // D's second move leads to it.
        Directory.CreateDirectory(At("A/D/sub"));
        await StartAsync(bigDirectories: 20_000);
        var lastFailure = "";

        // What's asserted needs the test's thread to finish its operations before the scan of the large directory
        // ends (or a notice that waits behind it can't be skipped) and the whole process not to stall, so the case is
        // made again, at most MaxAttempts times, when either didn't hold.
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var before = WatcherCatchUps.Total(_watcherLog.Messages);
            _roundStarted = _clock.Elapsed;
            Directory.Move(At(Big), At("big2"));
            Directory.Move(At("A"), At("A1"));
            Directory.Move(At("A1"), At("A"));
            Directory.Move(At("A/D"), At("X"));
            Plant("X/x/.git");
            Directory.Move(At("X"), At("Y"));
            var operated = _clock.Elapsed - _roundStarted;

            var readyWhileAlive = await LatestReadyWhileAliveAsync($"attempt {attempt}: Y/x/.git");
            // The watcher logs what it skipped when its queue empties, which is after it has scanned the large
            // directory.
            await WaitForCatchUpAsync(before, $"attempt {attempt}: caught up");
            var skipped = WatcherCatchUps.Total(_watcherLog.Messages).Skipped - before.Skipped;

            TestContext.Current.SendDiagnosticMessage(
                $"attempt {attempt}: operations took {operated}; ready with Y/x/.git alive until {readyWhileAlive} "
                + $"after it was planted; skipped {skipped}; {Logged()}");
            var onTime = readyWhileAlive < MaxLag + Slack;
            if (onTime && skipped > 0)
                return;
            lastFailure = onTime
                ? "no notice was skipped: the case wasn't made"
                : $"ready with Y/x/.git alive {readyWhileAlive} after it was planted";

            await ResetAsync();
        }

        Assert.Fail(lastFailure);
    }

    /// <summary>Puts the tree as it was before the case was made, for another try.</summary>
    private async Task ResetAsync()
    {
        var before = WatcherCatchUps.Total(_watcherLog.Messages);
        Directory.Move(At("big2"), At(Big));
        Directory.Move(At("Y"), At("A/D"));
        Directory.Delete(At("A/D/x"), recursive: true);
        await WaitForCatchUpAsync(before, "caught up after resetting the tree");
        await SettleAsync();
    }

    /// <summary>Waits until the watcher has logged that its queue emptied, for new entries, since
    /// <paramref name="before"/>.</summary>
    private async Task WaitForCatchUpAsync((int Scanned, int Skipped) before, string what) =>
        await WaitUntilAsync(
            () =>
            {
                var (scanned, skipped) = WatcherCatchUps.Total(_watcherLog.Messages);
                return scanned + skipped > before.Scanned + before.Skipped;
            },
            what);

    /// <summary>Waits until the watcher has been ready and logged nothing for half a second.</summary>
    private async Task SettleAsync()
    {
        var waited = Stopwatch.StartNew();
        var quiet = Stopwatch.StartNew();
        var logged = _watcherLog.Messages.Count;
        while (quiet.Elapsed < TimeSpan.FromMilliseconds(500))
        {
            Assert.True(waited.Elapsed < TimeSpan.FromMinutes(1), "never settled");
            await Task.Delay(10, Cancellation);
            if (!Ready() || _watcherLog.Messages.Count != logged)
            {
                logged = _watcherLog.Messages.Count;
                quiet.Restart();
            }
        }
    }

    private string At(string relative) => Path.Combine(_tree, relative);

    /// <summary>Makes the tree, with <paramref name="bigDirectories"/> under <see cref="Big"/>, and starts the
    /// watcher on it.</summary>
    private async Task StartAsync(int bigDirectories)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux's notifier is told of each directory");
        Git.Repo(_tree);
        for (var i = 0; i < bigDirectories / 100; i++)
        {
            for (var j = 0; j < 100; j++)
                Directory.CreateDirectory(At($"{Big}/{i}/{j}"));
        }
        foreach (var name in Names)
            Directory.CreateDirectory(At($"{name}/{name}"));

        var json = $$"""
            { "Features": ["watcher"],
              "Watcher": { "MaxLag": "{{MaxLag}}", "Tree": "{{_tree}}", "GitDir": "{{At(".git")}}",
                "CanaryDirectory": "{{Path.Combine(_dir.Path, "canary")}}" } }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json, TreeWatcher.Feature);
        builder.Logging.AddProvider(_watcherLog);
        builder.Logging.AddFilter(typeof(WorkingTreeWatcher).FullName, LogLevel.Debug);
        _host = builder.Build();
        await _host.StartAsync(Cancellation);
        await WaitUntilAsync(Ready, "ready");
    }

    /// <summary>Does one thing at random, as the agent might: moves a directory, swaps two, makes some nested, or
    /// plants a repository; keeping <paramref name="directories"/> up to date, and doing nothing when what it picked
    /// can't be done.</summary>
    private void Operate(Random random, List<string> directories)
    {
        var picked = directories[random.Next(directories.Count)];
        var other = directories[random.Next(directories.Count)];
        switch (random.Next(8))
        {
            case 0 or 1 or 2 when picked.Length > 0 && !IsBig(picked) && !IsAtOrUnder(other, picked):
                var moved = Join(other, Names[random.Next(Names.Length)]);
                if (Path.Exists(At(moved)))
                    return;
                Directory.Move(At(picked), At(moved));
                Rename(directories, picked, moved);
                break;
            case 3 when picked.Length > 0 && other.Length > 0 && !IsBig(picked) && !IsBig(other)
                && !IsAtOrUnder(other, picked) && !IsAtOrUnder(picked, other):
                if (Renameat2(AtCurrentDirectory, At(picked), AtCurrentDirectory, At(other), RenameExchange) != 0)
                    throw new IOException($"couldn't swap {picked} and {other}: {Marshal.GetLastPInvokeError()}");
                Swap(directories, picked, other);
                break;
            case 4 or 5:
                var made = picked;
                for (var depth = random.Next(1, 5); depth > 0; depth--)
                {
                    made = Join(made, Names[random.Next(Names.Length)]);
                    if (!directories.Contains(made))
                        directories.Add(made);
                }
                Directory.CreateDirectory(At(made));
                break;
            case 6 or 7:
                Plant(Join(picked, ".git"));
                break;
        }
    }

    /// <summary>Moves the large directory, by its name, into a directory picked at random, when that can be done.
    /// </summary>
    private void MoveBig(Random random, List<string> directories)
    {
        var big = directories.Single(IsBig);
        var into = directories[random.Next(directories.Count)];
        var moved = Join(into, Big);
        if (IsAtOrUnder(into, big) || Path.Exists(At(moved)))
            return;
        Directory.Move(At(big), At(moved));
        Rename(directories, big, moved);
    }

    private static bool IsBig(string path) => path == Big || path.EndsWith("/" + Big, StringComparison.Ordinal);

    /// <summary>Lists the directories in the tree, relative to it, the tree itself first: not the tree's git dir,
    /// what's moved aside or under <see cref="Big"/>, which a move takes along whole.</summary>
    private List<string> ReadDirectories()
    {
        List<string> directories = [""];
        directories.AddRange(new FileSystemEnumerable<string>(
            _tree,
            static (ref entry) => entry.ToFullPath(),
            Everything)
        {
            ShouldIncludePredicate = static (ref entry) => entry.IsDirectory && Ordinary(entry.FileName),
            ShouldRecursePredicate = static (ref entry) =>
                Ordinary(entry.FileName) && !entry.FileName.SequenceEqual(Big),
        }.Select(path => Path.GetRelativePath(_tree, path)));
        return directories;

        static bool Ordinary(ReadOnlySpan<char> name) =>
            !DotGit.IsDotGit(name) && !name.Contains(TreeRules.QuarantineInfix, StringComparison.Ordinal);
    }

    /// <summary>Lists every .git spelling in the tree but the tree's own, relative to it.</summary>
    private List<string> PlantedDotGits() =>
    [
        .. new FileSystemEnumerable<string>(
            _tree,
            static (ref entry) => entry.ToFullPath(),
            Everything)
        {
            ShouldIncludePredicate = static (ref entry) => DotGit.IsDotGit(entry.FileName),
            ShouldRecursePredicate = static (ref entry) =>
                !DotGit.IsDotGit(entry.FileName) && (entry.Attributes & FileAttributes.ReparsePoint) == 0,
        }.Select(path => Path.GetRelativePath(_tree, path)).Where(path => path != ".git"),
    ];

    /// <summary>Makes the directory <paramref name="relative"/>, a .git, noting when, as how soon the watcher moves it
    /// aside is what's timed.</summary>
    private void Plant(string relative)
    {
        Directory.CreateDirectory(At(relative));
        var at = _clock.Elapsed;
        // Moved aside already when it can't be found, so nothing is left to time.
        if (Native.TryStat(At(relative), out var stat))
            _plants.TryAdd(stat.File, at);
    }

    /// <summary>Gets when the .git at <paramref name="path"/> was planted: when the round started if it wasn't noted,
    /// and nothing if it can't be found, as it has been moved aside.</summary>
    private TimeSpan? PlantedAt(string path) =>
        !Native.TryStat(At(path), out var stat) ? null
        : _plants.TryGetValue(stat.File, out var at) ? at
        : _roundStarted;

    /// <summary>Polls until no planted .git is left, finding the longest, after its planting, that one was alive while
    /// the watcher reported itself ready.</summary>
    /// <returns>That time, or zero when none was.</returns>
    private async Task<TimeSpan> LatestReadyWhileAliveAsync(string what)
    {
        var worst = TimeSpan.Zero;
        var polling = Stopwatch.StartNew();
        while (true)
        {
            Assert.True(polling.Elapsed < TimeSpan.FromMinutes(1),
                $"{what}: never moved {string.Join(", ", PlantedDotGits())}");
            // Ready first: one left after the look was left when it was ready too, as nothing is planted meanwhile.
            var ready = Ready();
            var now = _clock.Elapsed;
            var alive = PlantedDotGits();
            if (alive.Count == 0)
                return worst;
            var planted = alive.Select(PlantedAt).OfType<TimeSpan>().ToList();
            if (ready && planted.Count > 0)
                worst = now - planted.Min() is var age && age > worst ? age : worst;
            await Task.Delay(5, Cancellation);
        }
    }

    private bool Ready() =>
        _host!.Services.GetRequiredService<Readiness>().Snapshot().Components
            .Single(component => component.Component == TreeWatcher.ComponentName).State == HealthState.Ready;

    private string Logged()
    {
        var (scanned, skipped) = WatcherCatchUps.Total(_watcherLog.Messages);
        return $"new entries scanned for {scanned}, skipped {skipped}";
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromMinutes(1), $"never {what}");
            await Task.Delay(10, Cancellation);
        }
    }

    private static int? FromEnvironment(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? int.Parse(value, CultureInfo.InvariantCulture)
            : null;

    private static string Join(string directory, string name) => directory.Length == 0 ? name : $"{directory}/{name}";

    /// <summary>Tells whether <paramref name="path"/> is <paramref name="directory"/> or under it.</summary>
    private static bool IsAtOrUnder(string path, string directory) =>
        directory.Length == 0
        || path == directory
        || path.StartsWith(directory + "/", StringComparison.Ordinal);

    /// <summary>Renames <paramref name="from"/>, and each directory under it, to be under <paramref name="to"/>.
    /// </summary>
    private static void Rename(List<string> directories, string from, string to)
    {
        for (var i = 0; i < directories.Count; i++)
        {
            if (IsAtOrUnder(directories[i], from))
                directories[i] = to + directories[i][from.Length..];
        }
    }

    /// <summary>Swaps <paramref name="first"/> and <paramref name="second"/>, and what's under each.</summary>
    private static void Swap(List<string> directories, string first, string second)
    {
        for (var i = 0; i < directories.Count; i++)
        {
            if (IsAtOrUnder(directories[i], first))
                directories[i] = second + directories[i][first.Length..];
            else if (IsAtOrUnder(directories[i], second))
                directories[i] = first + directories[i][second.Length..];
        }
    }

    private const int AtCurrentDirectory = -100;
    private const uint RenameExchange = 2;

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int Renameat2(int fromDirectory, string from, int toDirectory, string to, uint flags);
}

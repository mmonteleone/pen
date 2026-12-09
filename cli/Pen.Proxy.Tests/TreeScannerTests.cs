using Microsoft.Extensions.Logging.Abstractions;
using Pen.Proxy.Events;
using Pen.Proxy.Watching;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The scanner on its own, on a clock the test moves: how it looks again at what's due, a step at a time,
/// and what that costs.</summary>
public sealed class TreeScannerTests : IDisposable
{
    private readonly TempDir _dir = new("pen-scan.");
    private readonly string _tree;
    private readonly ManualTimeProvider _time = new(DateTimeOffset.UnixEpoch);
    private readonly EventPublisher _events = GitFilterTesting.NewEvents();
    private readonly EventSubscription _published;
    private readonly List<string> _moved = [];
    private int _checkpoints;
    private bool _noticeWaiting;

    public TreeScannerTests()
    {
        _tree = Path.Combine(_dir.Path, "tree");
        Git.Repo(_tree);
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
        _published = _events.Subscribe();
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _published.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public void EndsAStepOfARoundOnceANoticeWaits_AndGoesOnWhereItEnded()
    {
        for (var i = 0; i < 200; i++)
            PlantKept($"k{i:D3}");
        using var scanner = NewScanner();
        scanner.ScanAll(Cancellation);
        Assert.Empty(Moved());
        _time.Advance(TreeScanner.RetryInterval);
        _noticeWaiting = true;

        scanner.RecheckDue(Cancellation);
        Assert.Equal(TimeSpan.Zero, scanner.UntilRecheck());
        // Rewritten with no notification naming it once the round is under way, and the round runs late.
        File.WriteAllText(At("k199/.git"), "gitdir: /elsewhere\n");
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(scanner.Overdue() >= TimeSpan.FromSeconds(2));
        var steps = 1;
        while (scanner.UntilRecheck() == TimeSpan.Zero)
        {
            scanner.RecheckDue(Cancellation);
            steps++;
            Assert.True(steps < 1000, "the round never ended");
        }

        Assert.True(steps > 5, $"the round took {steps} steps");
        Assert.Equal(["k199/.git"], Moved());
        Assert.Equal(TimeSpan.Zero, scanner.Overdue());
    }

    [Fact]
    public void RunsARoundInOneStepWhenNoNoticeWaits()
    {
        for (var i = 0; i < 200; i++)
            PlantKept($"k{i:D3}");
        using var scanner = NewScanner();
        scanner.ScanAll(Cancellation);
        _time.Advance(TreeScanner.RetryInterval);
        File.WriteAllText(At("k199/.git"), "gitdir: /elsewhere\n");

        scanner.RecheckDue(Cancellation);

        Assert.Equal(TreeScanner.RetryInterval, scanner.UntilRecheck());
        Assert.Equal(["k199/.git"], Moved());
    }

    [Fact]
    public void StopsARoundWhenCancelled_AndStartsItAgainNextTime()
    {
        PlantKept("k");
        using var scanner = NewScanner();
        scanner.ScanAll(Cancellation);
        _time.Advance(TreeScanner.RetryInterval);
        File.WriteAllText(At("k/.git"), "gitdir: /elsewhere\n");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => scanner.RecheckDue(cancelled.Token));
        Assert.Empty(Moved());

        scanner.RecheckDue(Cancellation);
        Assert.Equal(["k/.git"], Moved());
    }

    [Fact]
    public void ScansAndLooksAgainDownADeepChain_InOpensThatGrowWithItsDepthNotItsSquare()
    {
        // Short enough for macOS's PATH_MAX, so the test can make it by path.
        const int depth = 300;
        for (var level = 1; level <= depth; level++)
            PlantKept(string.Join('/', Enumerable.Repeat("n", level)));
        using var scanner = NewScanner();

        scanner.ScanAll(Cancellation);
        var scanning = _checkpoints;
        _checkpoints = 0;
        _time.Advance(TreeScanner.RetryInterval);
        scanner.RecheckDue(Cancellation);
        var lookingAgain = _checkpoints;

        Assert.Empty(Moved());
        Assert.Equal(TreeScanner.RetryInterval, scanner.UntilRecheck());
        // A checkpoint each 32 opens or entries: a few of each a level. Reaching each directory from the root would
        // take depth²/2 opens, some 1400 checkpoints.
        Assert.InRange(scanning, 1, depth * 8 / 32);
        Assert.InRange(lookingAgain, 1, depth * 8 / 32);
    }

    private string At(string relative) => Path.Combine(_tree, relative);

    private TreeScanner NewScanner() => new(
        new TreeRules(_tree, At(".git"), []),
        TimeSpan.FromSeconds(1),
        QuarantineNames.Random(),
        _events,
        _time,
        NullLogger.Instance,
        Checkpoint);

    private bool Checkpoint(TimeSpan overdue)
    {
        _checkpoints++;
        return _noticeWaiting;
    }

    /// <summary>Makes <paramref name="directory"/> with a .git file in it host Git would keep.</summary>
    private void PlantKept(string directory)
    {
        Directory.CreateDirectory(At(directory));
        File.WriteAllText(At(directory + "/.git"), $"gitdir: {At(".git/modules/sub")}\n");
    }

    private List<string> Moved()
    {
        while (_published.Reader.TryRead(out var published))
        {
            if (published is GitMovedAside moved)
                _moved.Add(moved.Path);
        }
        return _moved;
    }
}

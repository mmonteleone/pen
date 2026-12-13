using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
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
    private Action? _onCheckpoint;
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
    public void WhatAGitFileHeldIsKeptByLengthAndHash_SoAChangeOfTheSameLengthIsCaught()
    {
        var read = TreeScanner.GitFileRead.Of(default, "gitdir: ../.git/modules/a\n"u8);

        Assert.Equal(26, read.Length);
        Assert.True(read.Holds("gitdir: ../.git/modules/a\n"u8));
        Assert.False(read.Holds("gitdir: ../.git/modules/b\n"u8));
        Assert.False(read.Holds("gitdir: ../.git/modules/a\n\n"u8));
        Assert.False(read.Holds("gitdir: ../.git/modules/a"u8));
        Assert.True(TreeScanner.GitFileRead.Of(default, ""u8).Holds(""u8));
    }

    [Fact]
    public void AKeptDirectoryStaysOnlyWhileItsTheOneItWas_ByWhicheverSpellingANoticeNamesIt()
    {
        Git.Run(_tree, "init", "-q", "vendor/lib");
        Git.Run(_tree, "init", "-q", "vendor/other");
        Assert.True(Native.TryStat(At("vendor/lib/.git"), out var libStat));
        Assert.True(Native.TryStat(At("vendor/other/.git"), out var otherStat));
        var lib = libStat.File;
        using var scanner = NewScanner(new Dictionary<string, RootPin>
        {
            ["vendor/lib/.git"] = new(lib, libStat.BirthTime),
            ["vendor/other/.git"] = new(otherStat.File, otherStat.BirthTime),
        });

        scanner.ScanAll(Cancellation);
        scanner.Handle(new TreeNotice(TreeNoticeKind.DotGit, "vendor/lib/.git"u8.ToArray(), 0), Cancellation);
        // Where the file system ignores case, .GIT is the kept directory itself.
        if (Native.TryGetFileId(At("vendor/lib/.GIT"), out var alias) && alias == lib)
            scanner.Handle(new TreeNotice(TreeNoticeKind.DotGit, "vendor/lib/.GIT"u8.ToArray(), 0), Cancellation);
        Assert.Empty(Moved());

        // The host clones vendor/other again: the new .git isn't the kept one.
        Git.Run(_dir.Path, "init", "-q", "reclone");
        Directory.Delete(At("vendor/other"), recursive: true);
        Directory.Move(Path.Combine(_dir.Path, "reclone"), At("vendor/other"));
        scanner.Handle(new TreeNotice(TreeNoticeKind.Entry, "vendor/other"u8.ToArray(), 0), Cancellation);

        Assert.Equal(["vendor/other/.git"], Moved());
        Assert.True(Directory.Exists(At("vendor/lib/.git")));
    }

    [Fact]
    public void AKeptDirectoryWithItsDeviceAndInode_ButAnotherBirthTime_IsMoved()
    {
        Git.Run(_tree, "init", "-q", "vendor/lib");
        Assert.True(Native.TryStat(At("vendor/lib/.git"), out var lib));
        // What ext4 gives a .git made where the kept one was removed: its inode, but not its birth time.
        var born = lib.BirthTime ?? DateTime.UnixEpoch;
        using var scanner = NewScanner(new Dictionary<string, RootPin>
        {
            ["vendor/lib/.git"] = new(lib.File, born.AddTicks(1)),
        });

        scanner.ScanAll(Cancellation);

        Assert.Equal(["vendor/lib/.git"], Moved());
    }

    [Fact]
    public void AKeptGitFileStaysOnlyWhileItHoldsWhatItHeld_WhereverItPoints()
    {
        // As a workspace tool makes them: through a symlink outside the tree, which the area rule wouldn't keep.
        const string Pinned = "gitdir: /links/issue/a\n";
        Directory.CreateDirectory(At("a"));
        File.WriteAllText(At("a/.git"), Pinned);
        Directory.CreateDirectory(At("b"));
        File.WriteAllText(At("b/.git"), Pinned);
        PlantKept("c");
        using var scanner = NewScanner(keptFiles: new Dictionary<string, byte[]>
        {
            ["a/.git"] = System.Text.Encoding.UTF8.GetBytes(Pinned),
            ["b/.git"] = System.Text.Encoding.UTF8.GetBytes(Pinned),
            ["c/.git"] = System.Text.Encoding.UTF8.GetBytes(Pinned),
        });

        scanner.ScanAll(Cancellation);
        // c's points into the git dir's modules/, but isn't what it held at the start.
        Assert.Equal(["c/.git"], Moved());

        // Rewritten with no notification naming it, to point where the area rule would keep it.
        File.WriteAllText(At("a/.git"), $"gitdir: {At(".git/modules/sub")}\n");
        _time.Advance(TreeScanner.RetryInterval);
        scanner.RecheckDue(Cancellation);
        Assert.Equal(["c/.git", "a/.git"], Moved());

        // Another spelling of its name with other content, as a write through .GIT on a host that ignores case makes
        // on one that doesn't.
        File.WriteAllText(At("b/.GIT"), "gitdir: /elsewhere\n");
        var folds = File.ReadAllText(At("b/.git")) != Pinned;
        scanner.Handle(new TreeNotice(TreeNoticeKind.DotGit, "b/.GIT"u8.ToArray(), 0), Cancellation);
        Assert.Contains("b/.GIT", Moved());
        // Where the names fold, that was the kept file itself, rewritten, and it's gone; elsewhere it stays.
        if (folds)
            Assert.False(File.Exists(At("b/.git")));
        else
            Assert.Equal(Pinned, File.ReadAllText(At("b/.git")));
    }

    /// <summary>
    /// In a folder of linked worktrees, one host Git adds of a served common dir stays, named directly or through a
    /// symlink in a directory of symlinks the session has, while its entry leads back to it. One through a symlink
    /// elsewhere, one naming another worktree's entry, one of a common dir that isn't the one pinned, and one whose
    /// entry never comes are moved aside, the last once its patience runs out.
    /// </summary>
    [Fact]
    public void ALinkedWorktreeHostGitAdds_OfAServedCommonDir_StaysWhileItsEntryLeadsBackToIt()
    {
        var ws = Directory.CreateDirectory(Path.Combine(_dir.Path, "ws")).FullName;
        var common = Path.Combine(Git.Repo(Path.Combine(_dir.Path, "c")), ".git");
        var other = Path.Combine(Git.Repo(Path.Combine(_dir.Path, "o")), ".git");
        var links = Directory.CreateDirectory(Path.Combine(_dir.Path, "links")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(_dir.Path, "elsewhere")).FullName;
        void Add(string repo, string name, string? linkDir)
        {
            Git.Run(Path.GetDirectoryName(repo)!, "worktree", "add", "-q", "-b", name, Path.Combine(ws, name));
            if (linkDir is null)
                return;
            File.CreateSymbolicLink(Path.Combine(linkDir, name), Path.Combine(repo, "worktrees", name));
            File.WriteAllText(Path.Combine(ws, name, ".git"), $"gitdir: {Path.Combine(linkDir, name)}\n");
        }
        Add(common, "direct", linkDir: null);
        Add(common, "linked", links);
        Add(common, "elsewhere", elsewhere);
        Add(other, "other", linkDir: null);
        Directory.CreateDirectory(Path.Combine(ws, "forged"));
        File.WriteAllText(
            Path.Combine(ws, "forged", ".git"), $"gitdir: {Path.Combine(common, "worktrees", "direct")}\n");
        Directory.CreateDirectory(Path.Combine(ws, "waiting"));
        File.WriteAllText(
            Path.Combine(ws, "waiting", ".git"), $"gitdir: {Path.Combine(common, "worktrees", "waiting")}\n");
        Assert.True(Native.TryStat(common, out var commonStat));
        Assert.True(Native.TryStat(other, out var otherStat));
        using var scanner = new TreeScanner(
            new TreeRules(ws, null, [], null, [common, other], [links]),
            TimeSpan.FromSeconds(1),
            QuarantineNames.Random(),
            _events,
            _time,
            NullLogger.Instance,
            Checkpoint,
            commonDirs: new Dictionary<string, RootPin>
            {
                [common] = new(commonStat.File, commonStat.BirthTime),
                // Not the directory the filter was mounted over.
                [other] = new(new FileId(otherStat.File.Device, otherStat.File.Inode + 1), null),
            });

        scanner.ScanAll(Cancellation);
        Assert.Equal(["elsewhere/.git", "forged/.git", "other/.git"], Moved().Order());
        _time.Advance(TimeSpan.FromSeconds(1));
        scanner.RecheckDue(Cancellation);

        Assert.Equal(["elsewhere/.git", "forged/.git", "other/.git", "waiting/.git"], Moved().Order());
        Assert.True(File.Exists(Path.Combine(ws, "direct", ".git")));
        Assert.True(File.Exists(Path.Combine(ws, "linked", ".git")));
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

    [Fact]
    public void AScanThatLeftADirectoryToLookAtAgain_AnswersNoNoticeQueuedBeforeIt()
    {
        Directory.CreateDirectory(At("d/e"));
        using var scanner = NewScanner();
        var refused = true;
        scanner.Watch = new HookedWatch(
            name => refused && name == "e" ? DirectoryWatch.Denied : DirectoryWatch.Watched);
        var before = QueueEntry("d/e/x");

        _time.Advance(OneTick);
        scanner.Handle(QueueEntry("d"), Cancellation);
        Assert.False(scanner.AlreadyScanned(before));

        refused = false;
        _time.Advance(OneTick);
        scanner.Handle(QueueEntry("d"), Cancellation);
        Assert.True(scanner.AlreadyScanned(before));
    }

    [Fact]
    public void ARoundsScanAnswersNoNotice()
    {
        Directory.CreateDirectory(At("d/e"));
        using var scanner = NewScanner();
        var refused = true;
        scanner.Watch = new HookedWatch(
            name => refused && name == "e" ? DirectoryWatch.Denied : DirectoryWatch.Watched);
        scanner.ScanAll(Cancellation);
        refused = false;
        _time.Advance(TreeScanner.RetryInterval);
        var before = QueueEntry("d/e/x");

        _time.Advance(OneTick);
        scanner.RecheckDue(Cancellation);

        Assert.Null(scanner.UntilRecheck());
        Assert.False(scanner.AlreadyScanned(before));
    }

    [Fact]
    public void AScanAnswersANoticeQueuedBeforeItStarted_ButNotOneQueuedAsItOpenedItsWay()
    {
        Directory.CreateDirectory(At("d"));
        using var scanner = NewScanner();
        TreeNotice? during = null;
        scanner.Watch = new HookedWatch(_ =>
        {
            if (during is null)
            {
                _time.Advance(OneTick);
                during = QueueEntry("d/x");
                _time.Advance(OneTick);
            }
            return DirectoryWatch.Watched;
        });
        var before = QueueEntry("d/y");

        _time.Advance(OneTick);
        scanner.Handle(QueueEntry("d"), Cancellation);

        Assert.True(scanner.AlreadyScanned(before));
        Assert.False(scanner.AlreadyScanned(during!.Value));
    }

    [Fact]
    public void AScanAnswersNoNoticeQueuedWhileItOpenedItsWayDownALongPath()
    {
        // The walk's checkpoint comes every 32 opens, so on its way to a directory 33 names down, before it enters
        // that directory (so before its watch's Enter), and so before the scan's start stamp could be taken if it were
        // taken once the walk had opened its way.
        var chain = string.Join('/', Enumerable.Repeat("n", 34));
        Directory.CreateDirectory(At(chain));
        using var scanner = NewScanner();
        var enters = 0;
        scanner.Watch = new HookedWatch(_ =>
        {
            enters++;
            return DirectoryWatch.Watched;
        });
        TreeNotice? during = null;
        _onCheckpoint = () =>
        {
            Assert.Equal(0, enters);
            _onCheckpoint = null;
            _time.Advance(OneTick);
            during = QueueEntry($"{chain}/x");
            _time.Advance(OneTick);
        };
        var before = QueueEntry($"{chain}/y");

        _time.Advance(OneTick);
        scanner.Handle(QueueEntry(chain), Cancellation);

        Assert.NotNull(during);
        Assert.True(scanner.AlreadyScanned(before));
        Assert.False(scanner.AlreadyScanned(during.Value));
    }

    [Fact]
    public void AScanThatDroppedWhatItCouldNoLongerReach_AnswersNoNotice()
    {
        // Deeper than the walk holds descriptors, so it climbs back by "..", which the move of the directory it's in
        // takes elsewhere; and the way to it by path is gone too.
        var chain = string.Join('/', Enumerable.Repeat("n", 34));
        for (var i = 0; i < 5; i++)
            Directory.CreateDirectory(At($"{chain}/c{i}"));
        using var scanner = NewScanner();
        var moved = false;
        scanner.Watch = new HookedWatch(name =>
        {
            if (!moved && name.StartsWith('c'))
            {
                moved = true;
                Directory.Move(At($"{chain}/{name}"), At("moved"));
                Directory.Move(At("n"), At("m"));
            }
            return DirectoryWatch.Watched;
        });
        var before = QueueEntry("x");

        _time.Advance(OneTick);
        scanner.ScanAll(Cancellation);

        Assert.True(moved);
        Assert.False(scanner.AlreadyScanned(before));
    }

    [Fact]
    public void AScanThatCouldntReopenItsWayBack_ScansWhatItDroppedAgainLater()
    {
        // An access control entry denies the owner whatever its mode, which only macOS lets the owner set.
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "only macOS denies a directory's owner by an access control list");
        var chain = string.Join('/', Enumerable.Repeat("n", 34));
        for (var i = 0; i < 5; i++)
            Git.Run(Directory.CreateDirectory(At($"{chain}/c{i}")).FullName, "init", "-q", "inner");
        using var scanner = NewScanner();
        var moved = false;
        scanner.Watch = new HookedWatch(name =>
        {
            if (!moved && name.StartsWith('c'))
            {
                moved = true;
                Directory.Move(At($"{chain}/{name}"), At("moved"));
                SetAccess(At("n/n"), "+a", "everyone deny list");
            }
            return DirectoryWatch.Watched;
        });
        try
        {
            scanner.ScanAll(Cancellation);
        }
        finally
        {
            SetAccess(At("n/n"), "-N");
        }

        Assert.True(moved);
        Assert.NotNull(scanner.UntilRecheck());
        Assert.Equal(4, Directory.GetDirectories(At(chain), ".git", SearchOption.AllDirectories).Length);

        _time.Advance(TreeScanner.RetryInterval);
        scanner.RecheckDue(Cancellation);

        Assert.Empty(Directory.GetDirectories(At(chain), ".git", SearchOption.AllDirectories));
        Assert.Null(scanner.UntilRecheck());
    }

    [Fact]
    public void ARepoWhoseDirectoryIsRenamedInTheTreeDuringTheScan_IsNamedWhereItIsNow()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux names a held directory through /proc/self/fd");
        Git.Run(_tree, "init", "-q", "big2/sub/inner");
        using var scanner = NewScanner();
        scanner.Watch = new HookedWatch(name =>
        {
            if (name == "inner")
                Directory.Move(At("big2"), At("big"));
            return DirectoryWatch.Watched;
        });

        scanner.ScanAll(Cancellation);

        var moved = Assert.Single(MovedEvents());
        Assert.Equal("big/sub/inner/.git", moved.Path);
        Assert.False(moved.DirectoryMoved);
        Assert.True(Directory.Exists(At(moved.MovedTo)));
        Assert.False(Directory.Exists(At("big/sub/inner/.git")));
    }

    [Fact]
    public void ARepoWhoseDirectoryStaysPutDuringTheScan_IsNamedWhereItWasFound_Unmarked()
    {
        Git.Run(_tree, "init", "-q", "big/sub/inner");
        using var scanner = NewScanner();

        scanner.ScanAll(Cancellation);

        var moved = Assert.Single(MovedEvents());
        Assert.Equal("big/sub/inner/.git", moved.Path);
        Assert.False(moved.DirectoryMoved);
    }

    [Fact]
    public void ARepoWhoseDirectoryLeavesTheTreeDuringTheScan_IsMovedAsideThere_AndMarkedAsWhereItWasFound()
    {
        Git.Run(_tree, "init", "-q", "big2/sub/inner");
        var outside = Path.Combine(_dir.Path, "outside");
        using var scanner = NewScanner();
        scanner.Watch = new HookedWatch(name =>
        {
            if (name == "inner")
                Directory.Move(At("big2"), outside);
            return DirectoryWatch.Watched;
        });

        scanner.ScanAll(Cancellation);

        var moved = Assert.Single(MovedEvents());
        Assert.Equal("big2/sub/inner/.git", moved.Path);
        Assert.True(moved.DirectoryMoved);
        Assert.False(Directory.Exists(Path.Combine(outside, "sub/inner/.git")));
        Assert.True(Directory.Exists(Path.Combine(outside, moved.MovedTo["big2/".Length..])));
    }

    private static TimeSpan OneTick => TimeSpan.FromTicks(1);

    private List<GitMovedAside> MovedEvents()
    {
        List<GitMovedAside> events = [];
        while (_published.Reader.TryRead(out var published))
        {
            if (published is GitMovedAside moved)
                events.Add(moved);
        }
        return events;
    }

    /// <summary>Changes <paramref name="path"/>'s access control list with macOS's chmod.</summary>
    private static void SetAccess(string path, params string[] arguments)
    {
        using var chmod = Process.Start("chmod", arguments.Append(path));
        chmod.WaitForExit();
        Assert.Equal(0, chmod.ExitCode);
    }

    /// <summary>A new entry's notice for <paramref name="path"/>, queued now.</summary>
    private TreeNotice QueueEntry(string path) =>
        new(TreeNoticeKind.Entry, Encoding.UTF8.GetBytes(path), _time.GetTimestamp());

    private string At(string relative) => Path.Combine(_tree, relative);

    private TreeScanner NewScanner(
        IReadOnlyDictionary<string, RootPin>? kept = null,
        IReadOnlyDictionary<string, byte[]>? keptFiles = null) => new(
        new TreeRules(_tree, At(".git"), kept?.Keys ?? [], keptFiles),
        TimeSpan.FromSeconds(1),
        QuarantineNames.Random(),
        _events,
        _time,
        NullLogger.Instance,
        Checkpoint,
        kept);

    private bool Checkpoint(TimeSpan overdue)
    {
        _checkpoints++;
        _onCheckpoint?.Invoke();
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

    /// <summary>A watch that answers each directory the scanner enters by its name, which the test can act on.
    /// </summary>
    private sealed class HookedWatch(Func<string, DirectoryWatch> entered) : ITreeWatch
    {
        public void Ping(long sequence)
        {
        }

        public DirectoryWatch WatchDirectory(
            SafeFileHandle directory, int parent, ReadOnlySpan<byte> name, out int watch)
        {
            watch = 0;
            return entered(Encoding.UTF8.GetString(name));
        }

        public void Dispose()
        {
        }
    }
}

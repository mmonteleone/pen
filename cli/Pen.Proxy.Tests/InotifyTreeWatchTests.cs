using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;
using Pen.Proxy.Watching;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The inotify watch on its own (Linux): its reader queues what it reads, unsorted, behind which the canary
/// comes back; it watches the directory the scanner opened; and it names entries by their directories' names, as they
/// are when last entered.</summary>
public sealed class InotifyTreeWatchTests : IDisposable
{
    private const UnixFileMode OwnerAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TempDir _dir = new("pen-inotify.");
    private readonly string _tree;
    private readonly TreeRules _rules;
    private readonly TreeNotices _notices;
    private InotifyTreeWatch? _watch;

    public InotifyTreeWatchTests()
    {
        _tree = _dir.Sub("tree");
        _rules = new TreeRules(_tree, Path.Combine(_tree, ".git"), []);
        _notices = new TreeNotices(_rules, capacity: 1024, TimeProvider.System);
    }

    private InotifyTreeWatch Watch => _watch ?? throw new InvalidOperationException("not watching");

    public void Dispose()
    {
        _watch?.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public void QueuesWhatItReadsInOrder_AndTheCanaryComesBackOnlyOnceTheLoopReadsIt()
    {
        Start();
        var root = WatchRoot();
        var a = WatchChild(root, "a");

        File.WriteAllText(At("a/x"), "x");
        var canary = _notices.NextCanary();
        Watch.Ping(canary);
        WaitForPending();

        // Read by the reader, but out until the loop reads it, behind what came before it.
        List<string> read = [];
        while (_notices.TryRead(out var change))
        {
            Assert.NotNull(_notices.CanaryOutSince());
            read.Add(change.Watch == a ? Name(change) : "the canary");
            // Neither asks anything of the scanner.
            Assert.Null(Watch.Resolve(change));
        }
        // Made, then written (once or more), then the canary.
        Assert.Equal("the canary", read[^1]);
        Assert.True(read.Count >= 3);
        Assert.All(read[..^1], name => Assert.Equal("x", name));
        Assert.Null(_notices.CanaryOutSince());
    }

    [Fact]
    public void AsksForANewDirectoryToBeScanned_AndForADotGitToBeChecked_WrittenOrNew()
    {
        Start();
        var root = WatchRoot();
        WatchChild(root, "a");

        Directory.CreateDirectory(At("a/new"));
        File.WriteAllText(At("a/.git"), "gitdir: /elsewhere\n");
        File.WriteAllText(At("a/plain"), "x");

        var asked = ResolveAll(WaitForQuiet());
        // Made, then written (once or more); nothing for the plain file.
        Assert.Equal(
            ["Entry a/new", "DotGit a/.git"],
            asked.Select(notice => $"{notice.Kind} {TreePaths.Display(notice.Path)}").Distinct());
        Assert.True(asked.Count >= 3);
    }

    [Fact]
    public void WatchesTheDirectoryTheScannerOpened_NotOneSwappedInUnderItsName()
    {
        Start();
        var root = WatchRoot();
        Directory.CreateDirectory(At("a"));
        using var opened = Open("a");
        Directory.Move(At("a"), At("b"));
        Directory.CreateDirectory(At("a"));

        Assert.Equal(DirectoryWatch.Watched, Watch.WatchDirectory(opened, root, "a"u8, out var a));
        File.WriteAllText(At("a/swapped-in"), "x");
        File.WriteAllText(At("b/opened"), "x");

        var changes = WaitForQuiet();
        Assert.Contains((a, "opened"), changes.Select(change => (change.Watch, change.Name)));
        Assert.DoesNotContain(changes, change => change.Name == "swapped-in");
    }

    [Fact]
    public void NamesWhatsUnderADirectoryMovedWithinTheTree_ByItsNewName_OnceItsEnteredAgain()
    {
        Start();
        var root = WatchRoot();
        var a = WatchChild(root, "a");
        WatchChild(a, "a/b");

        Directory.Move(At("a"), At("z"));
        // As the scan of z that its move calls for does: through z's own descriptor, with no parent known.
        int z;
        using (var opened = Open("z"))
            Assert.Equal(DirectoryWatch.Watched, Watch.WatchDirectory(opened, 0, "z"u8, out z));
        Assert.Equal(a, z);
        Directory.CreateDirectory(At("z/b/.git"));

        var asked = ResolveAll(WaitForQuiet());
        Assert.Contains("DotGit z/b/.git", asked.Select(notice => $"{notice.Kind} {TreePaths.Display(notice.Path)}"));
    }

    [Fact]
    public void ReportsTheTreesRootGone_AndForgetsADirectoryDeleted()
    {
        Start();
        var root = WatchRoot();
        WatchChild(root, "a");

        Directory.Delete(At("a"));
        ResolveAll(WaitForQuiet());
        Assert.False(_notices.HasFailed);

        Directory.Delete(_tree);
        ResolveAll(WaitForQuiet());
        Assert.Equal("the tree's root is no longer watched", _notices.TakeFailure()?.Message);
    }

    [Fact]
    public void StopsWatchingWhatAFullScanDidntEnter_AndIsCompleteOnceAScanHas()
    {
        Start();
        Assert.False(Watch.Complete);
        Watch.FullScanStarting();
        var root = WatchRoot();
        var a = WatchChild(root, "a");
        Watch.FullScanFinished();
        Assert.True(Watch.Complete);

        Watch.FullScanStarting();
        WatchRoot();
        Watch.FullScanFinished();

        var changes = WaitForQuiet();
        Assert.Contains((a, ""), changes.Select(change => (change.Watch, change.Name)));
        Assert.Contains(changes, change => change.Watch == a && (change.Mask & InotifyMask.Ignored) != 0);
        Assert.True(Watch.Complete);
    }

    [Fact]
    public void IsntCompleteFromAWatchRefusedForWantOfPermission_UntilThatDirectoryIsWatched()
    {
        Start();
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "root watches a directory its owner can't read");
        Watch.FullScanStarting();
        var root = WatchRoot();
        Directory.CreateDirectory(At("a"));
        Directory.CreateDirectory(At("b"));
        using var a = Open("a");
        using var b = Open("b");
        File.SetUnixFileMode(At("b"), UnixFileMode.None);
        Assert.Equal(DirectoryWatch.Watched, Watch.WatchDirectory(a, root, "a"u8, out _));
        // Its mode changed after the scanner opened it.
        Assert.Equal(DirectoryWatch.Denied, Watch.WatchDirectory(b, root, "b"u8, out _));
        Watch.FullScanFinished();
        Assert.False(Watch.Complete);
        Assert.True(Watch.Refused);

        File.SetUnixFileMode(At("b"), OwnerAll);
        Assert.Equal(DirectoryWatch.Watched, Watch.WatchDirectory(b, root, "b"u8, out _));
        Assert.True(Watch.Complete);
        Assert.False(Watch.Refused);

        // Refused again outside a full scan, as when the scanner enters it once more: not complete from then on.
        File.SetUnixFileMode(At("a"), UnixFileMode.None);
        Assert.Equal(DirectoryWatch.Denied, Watch.WatchDirectory(a, root, "a"u8, out _));
        Assert.False(Watch.Complete);
        File.SetUnixFileMode(At("a"), OwnerAll);
        Assert.Equal(DirectoryWatch.Watched, Watch.WatchDirectory(a, root, "a"u8, out _));
        Assert.True(Watch.Complete);
    }

    [Fact]
    public void QueuesNothingOnceDisposed()
    {
        Start();
        var root = WatchRoot();
        WatchChild(root, "a");

        Watch.Dispose();
        File.WriteAllText(At("a/late"), "x");
        Thread.Sleep(200);

        Assert.DoesNotContain(Drain(), change => change.Name == "late");
        Assert.False(_notices.HasFailed);
    }

    private string At(string relative) => Path.Combine(_tree, relative);

    private void Start()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "inotify is Linux's");
        _watch = InotifyTreeWatch.Start(_rules, _dir.Sub("canary"), _notices, TimeProvider.System);
    }

    private SafeFileHandle Open(string relative) =>
        Native.OpenDirectoryNoFollow(relative == "" ? _tree : At(relative))
            ?? throw new InvalidOperationException($"{relative} isn't a directory");

    private int WatchRoot()
    {
        using var handle = Open("");
        Assert.Equal(DirectoryWatch.Watched, Watch.WatchDirectory(handle, 0, [], out var root));
        return root;
    }

    /// <summary>Makes <paramref name="relative"/> and watches it, as the scanner would on entering it, then lets
    /// the change its making came to settle, unread.</summary>
    private int WatchChild(int parent, string relative)
    {
        Directory.CreateDirectory(At(relative));
        var name = System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(relative));
        using var handle = Open(relative);
        Assert.Equal(DirectoryWatch.Watched, Watch.WatchDirectory(handle, parent, name, out var watch));
        Thread.Sleep(100);
        Drain();
        return watch;
    }

    /// <summary>Waits until changes have come and the reader has gone quiet, leaving them queued.</summary>
    private void WaitForPending()
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!_notices.Pending)
        {
            Assert.True(DateTime.UtcNow < deadline, "nothing came");
            Thread.Sleep(10);
        }
        Thread.Sleep(200);
    }

    /// <summary>Waits until changes have come and the reader has gone quiet, then takes them all.</summary>
    private List<Change> WaitForQuiet()
    {
        WaitForPending();
        return Drain();
    }
    private List<Change> Drain()
    {
        List<Change> changes = [];
        while (_notices.TryRead(out var change))
            changes.Add(new Change(change.Source, change.Watch, change.Mask, Name(change), change.Queued));
        return changes;
    }

    private List<TreeNotice> ResolveAll(List<Change> changes)
    {
        // Back through the queue, as the loop reads them.
        List<TreeNotice> asked = [];
        foreach (var change in changes)
        {
            var bytes = TreePaths.FromText(change.Name);
            var resolved = Watch.Resolve(new TreeEvent(change.Source, change.Watch, change.Mask, bytes, change.Queued));
            if (resolved is { } notice)
                asked.Add(notice);
        }
        return asked;
    }

    private static string Name(TreeEvent change) => TreePaths.Display(change.Name);

    private readonly record struct Change(int Source, int Watch, InotifyMask Mask, string Name, long Queued);
}

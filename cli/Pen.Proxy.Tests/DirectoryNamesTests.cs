using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class DirectoryNamesTests
{
    private static readonly DateTime Listed = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    private static DirectoryNames NewNames(TimeProvider? time = null, int capacity = 4096) =>
        new(time ?? new ManualTimeProvider(Listed), capacity, Window);

    [Fact]
    public void ADirectoryIsListedOncePerModificationTime()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        File.WriteAllText(Path.Combine(directory, "b"), "");
        File.WriteAllText(Path.Combine(directory, ".a"), "");
        var names = NewNames();
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var first));
        File.WriteAllText(Path.Combine(directory, "c"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var cached));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time.AddTicks(1), out var newer));

        Assert.Equal([".a", "b"], first.Sorted);
        Assert.Same(first, cached);
        Assert.Equal([".a", "b", "c"], newer.Sorted);
        Assert.True(newer.Contains("c"));
        Assert.False(newer.Contains("C"));
    }

    [Fact]
    public void InvalidatingADirectoryListsItAgain()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var names = NewNames();
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var empty));

        File.WriteAllText(Path.Combine(directory, "new"), "");
        names.Invalidate(7);

        Assert.Empty(empty.Sorted);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var again));
        Assert.Equal(["new"], again.Sorted);
    }

    [Fact]
    public void AMissingDirectoryIsAStatus()
    {
        using var t = new TempDir();
        var names = NewNames();

        Assert.Equal(FsStatus.NotFound, names.Get(7, Path.Combine(t.Path, "missing"), default, out var snapshot));
        Assert.Empty(snapshot.Sorted);
    }

    [Fact]
    public void AListingIsntKept_WhileTheDirectorysTimeIsWithinTheRacyWindowOfIt()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var time = new ManualTimeProvider(Listed);
        var names = NewNames(time);
        var mtime = Listed - TimeSpan.FromSeconds(1);

        Assert.Equal(FsStatus.Ok, names.Get(7, directory, mtime, out var racy));
        File.WriteAllText(Path.Combine(directory, "a"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, mtime, out var again));

        // Exactly the window apart is still racy.
        time.Advance(TimeSpan.FromSeconds(1));
        File.WriteAllText(Path.Combine(directory, "b"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, mtime, out var atTheEdge));

        time.Advance(TimeSpan.FromTicks(1));
        File.WriteAllText(Path.Combine(directory, "c"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, mtime, out var settled));
        File.WriteAllText(Path.Combine(directory, "d"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, mtime, out var kept));

        Assert.Empty(racy.Sorted);
        Assert.Equal(["a"], again.Sorted);
        Assert.Equal(["a", "b"], atTheEdge.Sorted);
        Assert.Equal(["a", "b", "c"], settled.Sorted);
        Assert.Same(settled, kept);
    }

    [Fact]
    public void ARacyListingReplacesAnOlderOne()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var names = NewNames();
        var old = Listed - TimeSpan.FromHours(1);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var first));

        File.WriteAllText(Path.Combine(directory, "a"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, Listed, out var racy));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var relisted));

        Assert.Empty(first.Sorted);
        Assert.Equal(["a"], racy.Sorted);
        Assert.NotSame(first, relisted);
        Assert.Equal(["a"], relisted.Sorted);
    }

    [Fact]
    public void PastItsCapacityTheCacheStartsOver()
    {
        using var t = new TempDir();
        var names = NewNames(capacity: 2);
        var old = Listed - TimeSpan.FromHours(1);
        Assert.Equal(FsStatus.Ok, names.Get(1, t.Sub("one"), old, out var one));
        Assert.Equal(FsStatus.Ok, names.Get(2, t.Sub("two"), old, out _));
        Assert.Equal(FsStatus.Ok, names.Get(1, t.Sub("one"), old, out var oneAgain));
        Assert.Equal(FsStatus.Ok, names.Get(3, t.Sub("three"), old, out _));
        Assert.Equal(FsStatus.Ok, names.Get(1, t.Sub("one"), old, out var oneListedAgain));

        Assert.Same(one, oneAgain);
        Assert.NotSame(one, oneListedAgain);
    }
}

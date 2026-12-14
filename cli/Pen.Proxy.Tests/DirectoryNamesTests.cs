using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class DirectoryNamesTests
{
    private static readonly DateTime Listed = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(1);

    private static DirectoryNames NewNames(TimeProvider? time = null, int capacity = 4096, bool trustsTimes = true) =>
        new(time ?? new ManualTimeProvider(Listed), capacity, Window, trustsTimes, Lifetime);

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListingThatAnInvalidationOverlaps_IsServedButNotKept(bool listsAfresh)
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        File.WriteAllText(Path.Combine(directory, "n"), "");
        var names = NewNames();
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // A change through the server lands after the names were read and invalidates the directory, its time set
        // back as it was.
        names.Listed = (path, read) =>
        {
            names.Listed = null;
            File.Move(Path.Combine(path, "n"), Path.Combine(path, "N"));
            names.Invalidate(7);
            return read;
        };

        var status = listsAfresh
            ? names.List(7, directory, time, out var overlapped)
            : names.Get(7, directory, time, out overlapped);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var after));

        Assert.Equal(FsStatus.Ok, status);
        Assert.Equal(["n"], overlapped.Sorted);
        Assert.Equal(["N"], after.Sorted);
    }

    /// <summary>An invalidation while the names are read is seen before the listing is kept: it's never kept, even
    /// for a moment.</summary>
    [Fact]
    public void AListingThatAnInvalidationOverlaps_IsNeverKept()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var names = NewNames();
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        names.Listed = (_, read) =>
        {
            names.Invalidate(7);
            return read;
        };
        var kept = false;
        names.Keeping = _ => kept = true;

        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out _));

        Assert.False(kept);
    }

    /// <summary>An invalidation that lands between the check for one and the store, whose own removal finds nothing
    /// kept yet, is seen once the listing is kept, and drops it.</summary>
    [Fact]
    public void AListingInvalidatedJustBeforeItsKept_IsDropped()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        File.WriteAllText(Path.Combine(directory, "n"), "");
        var names = NewNames();
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        names.Keeping = id =>
        {
            names.Keeping = null;
            File.Move(Path.Combine(directory, "n"), Path.Combine(directory, "N"));
            names.Invalidate(id);
        };

        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var dropped));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var after));

        Assert.Equal(["n"], dropped.Sorted);
        Assert.Equal(["N"], after.Sorted);
    }

    [Fact]
    public void AListingIsKept_WhenAnotherDirectoryIsInvalidatedWhileItsRead()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var names = NewNames();
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        names.Listed = (_, read) =>
        {
            names.Invalidate(8);
            return read;
        };

        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var first));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, time, out var kept));

        Assert.Same(first, kept);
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
    public void ListingAgainShowsWhatAKeptListingLacks_AndIsKeptInItsPlace()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var names = NewNames();
        var old = Listed - TimeSpan.FromHours(1);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var first));

        // The host adds a name and the directory keeps its time.
        File.WriteAllText(Path.Combine(directory, "new"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var kept));
        Assert.Equal(FsStatus.Ok, names.List(7, directory, old, out var listed));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var keptAgain));

        Assert.Empty(first.Sorted);
        Assert.Same(first, kept);
        Assert.Equal(["new"], listed.Sorted);
        Assert.Same(listed, keptAgain);
    }

    [Fact]
    public void WhereTimesArentTrusted_AListingIsKeptForItsLifetimeWhateverTheTime()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var clock = new ManualTimeProvider(Listed);
        var names = NewNames(clock, trustsTimes: false);
        // Recent enough to be racy where the times are trusted.
        var recent = Listed - TimeSpan.FromSeconds(1);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, recent, out var first));

        // The host adds a name and the directory keeps its time, as Docker Desktop's file sharing shows it.
        File.WriteAllText(Path.Combine(directory, "new"), "");
        clock.Advance(Lifetime - TimeSpan.FromTicks(1));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, recent, out var kept));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, recent, out var expired));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, recent, out var keptAgain));

        Assert.Empty(first.Sorted);
        Assert.Same(first, kept);
        Assert.Equal(["new"], expired.Sorted);
        Assert.Same(expired, keptAgain);
    }

    [Fact]
    public void WhereTimesArentTrusted_ANewTimeListsAgainWithinTheLifetime()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var names = NewNames(trustsTimes: false);
        var old = Listed - TimeSpan.FromHours(1);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var first));

        File.WriteAllText(Path.Combine(directory, "new"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old.AddTicks(1), out var newer));

        Assert.Empty(first.Sorted);
        Assert.Equal(["new"], newer.Sorted);
    }

    [Fact]
    public void WhereTimesArentTrusted_NoLifetimeKeepsNoListing()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var names = new DirectoryNames(new ManualTimeProvider(Listed), 4096, Window, false, TimeSpan.Zero);
        var old = Listed - TimeSpan.FromHours(1);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var first));

        File.WriteAllText(Path.Combine(directory, "new"), "");
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var again));

        Assert.Empty(first.Sorted);
        Assert.Equal(["new"], again.Sorted);
    }

    [Fact]
    public void WhereTimesAreTrusted_AKeptListingOutlivesTheUntrustedLifetime()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        var clock = new ManualTimeProvider(Listed);
        var names = NewNames(clock);
        var old = Listed - TimeSpan.FromHours(1);
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var first));

        File.WriteAllText(Path.Combine(directory, "new"), "");
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(FsStatus.Ok, names.Get(7, directory, old, out var kept));

        Assert.Same(first, kept);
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

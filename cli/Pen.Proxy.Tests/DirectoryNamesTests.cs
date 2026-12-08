using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class DirectoryNamesTests
{
    [Fact]
    public void ADirectoryIsListedOncePerModificationTime()
    {
        using var t = new TempDir();
        var directory = t.Sub("dir");
        File.WriteAllText(Path.Combine(directory, "b"), "");
        File.WriteAllText(Path.Combine(directory, ".a"), "");
        var names = new DirectoryNames();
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
        var names = new DirectoryNames();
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
        var names = new DirectoryNames();

        Assert.Equal(FsStatus.NotFound, names.Get(7, Path.Combine(t.Path, "missing"), default, out var snapshot));
        Assert.Empty(snapshot.Sorted);
    }
}

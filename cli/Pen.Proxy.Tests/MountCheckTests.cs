using System.Text;
using Pen.Proxy.GitFilter;

namespace Pen.Proxy.Tests;

/// <summary><see cref="MountCheck"/>: a table whose bytes are the last one that passed isn't parsed again, and any
/// other is parsed and checked in full.</summary>
public class MountCheckTests
{
    private const string Root = "/p/r1/.git";
    private const string OtherRoot = "/p/r2/.git";

    private static byte[] Table(params string[] lines) =>
        Encoding.UTF8.GetBytes("29 1 0:30 / / rw,relatime - overlay overlay rw\n" +
            "40 29 0:41 / /p rw,relatime - ext4 /dev/sda1 rw\n" + string.Concat(lines.Select(line => line + "\n")));

    private static string Filter(int id, string root, string device = "0:50", int parent = 40) =>
        $"{id} {parent} {device} / {root} rw,nosuid,nodev,relatime - fuse.pen-git-filter pen rw";

    [Fact]
    public void ATableWithTheSameBytesAsTheLastThatPassedIsntParsedAgain_NorMakesGarbage()
    {
        var check = new MountCheck([Root, OtherRoot]);
        var table = Table(Filter(51, Root), Filter(52, OtherRoot, "0:51"));
        Assert.Null(check.FindMoved(table));
        Assert.Null(check.FindMoved(table)); // the first check's own allocations are behind it

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            Assert.Null(check.FindMoved(table.AsSpan()));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1, check.Parsed);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void ATableThatChangedIsParsedAndChecked_AndAMountReplacedAtARootIsFound()
    {
        var check = new MountCheck([Root, OtherRoot]);
        Assert.Null(check.FindMoved(Table(Filter(51, Root), Filter(52, OtherRoot, "0:51"))));

        // The host replaced r2's directory, and pen-mount's fresh read-only mount is there now: a byte apart in length
        // from the table that passed, and in its mount's ID and device.
        var replaced = check.FindMoved(Table(Filter(51, Root),
            $"53 40 0:52 / {OtherRoot} ro,relatime - tmpfs tmpfs ro"));

        Assert.Equal(OtherRoot, replaced);
        Assert.Equal(2, check.Parsed);
    }

    [Fact]
    public void ATableOfTheSameLengthThatDiffersInOneByteIsParsed_AndAnotherFilterMountsDeviceIsFound()
    {
        var check = new MountCheck([Root]);
        var passed = Table(Filter(51, Root, "0:50"));
        var remounted = Table(Filter(51, Root, "0:59"));
        Assert.Equal(passed.Length, remounted.Length);
        Assert.Null(check.FindMoved(passed));

        Assert.Equal(Root, check.FindMoved(remounted));
        Assert.Equal(2, check.Parsed);
    }

    [Fact]
    public void ATableThatFailedIsParsedAgainAtTheNextCheck_EvenWithTheSameBytes()
    {
        var check = new MountCheck([Root]);
        var missing = Table();

        Assert.Equal(Root, check.FindMoved(missing));
        Assert.Equal(Root, check.FindMoved(missing));
        Assert.Equal(2, check.Parsed);
    }

    [Fact]
    public void AfterATableThatFailed_TheLastThatPassedIsParsedAgain()
    {
        var check = new MountCheck([Root]);
        var passed = Table(Filter(51, Root));
        Assert.Null(check.FindMoved(passed));
        Assert.Equal(Root, check.FindMoved(Table()));

        Assert.Null(check.FindMoved(passed));
        Assert.Equal(3, check.Parsed);
    }

    [Fact]
    public void ALongerTableThatPassesIsKeptWhole_SoOneThatOnlyStartsTheSameIsParsed()
    {
        var check = new MountCheck([Root]);
        var shorter = Table(Filter(51, Root));
        var longer = Table(Filter(51, Root), "60 40 0:60 / /p/other rw,relatime - tmpfs tmpfs rw");
        Assert.Null(check.FindMoved(shorter));
        Assert.Null(check.FindMoved(longer));

        Assert.Null(check.FindMoved(shorter));
        Assert.Null(check.FindMoved(longer));
        Assert.Equal(4, check.Parsed);
    }
}

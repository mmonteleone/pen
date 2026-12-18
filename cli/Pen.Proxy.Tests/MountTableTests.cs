using Pen.Proxy.GitFilter;

namespace Pen.Proxy.Tests;

/// <summary>Reading a mount namespace's mountinfo, and finding the mount on top at a path.</summary>
public sealed class MountTableTests
{
    private const string Root = "29 1 0:30 / / rw,relatime master:1 - overlay overlay rw,lowerdir=/a\n";

    [Fact]
    public void ReadsEachMountsIdsDeviceMountPointAndType()
    {
        var table = MountTable.Parse(
            Root + "41 29 0:52 / /work/.git ro,nosuid shared:7 master:3 - fuse.pen-git-filter pen-git-filter rw\n");

        Assert.Equal(
            [
                new MountTable.Entry(29, 1, "0:30", "/", "overlay"),
                new MountTable.Entry(41, 29, "0:52", "/work/.git", MountTable.FilterType, ReadOnly: true),
            ],
            table.Entries);
    }

    [Theory]
    [InlineData("ro", true)]
    [InlineData("ro,relatime", true)]
    [InlineData("rw,nosuid,nodev", false)]
    [InlineData("rw", false)]
    [InlineData("rootcontext=x", false)]
    public void ReadsWhetherTheMountItselfIsReadOnly_NotItsFileSystem(string options, bool readOnly)
    {
        var table = MountTable.Parse(Root + $"41 29 0:52 / /w {options} - ext4 /dev/sda1 ro\n");

        Assert.Equal(readOnly, table.Entries[1].ReadOnly);
    }

    [Fact]
    public void UndoesTheKernelsEscapingOfAMountPoint()
    {
        var table = MountTable.Parse(Root + @"41 29 0:52 / /my\040work/tab\011dir/back\134slash/.git rw - tmpfs t rw");

        Assert.Equal("/my work/tab\tdir/back\\slash/.git", table.Entries[1].MountPoint);
    }

    [Theory]
    [InlineData(@"a\04b", @"a\04b")]
    [InlineData(@"a\400", @"a\400")]
    [InlineData(@"end\", @"end\")]
    [InlineData(@"\303\251", "é")]
    public void LeavesWhatIsntAnEscapeAsItIs(string field, string expected) =>
        Assert.Equal(expected, MountTable.Unescape(field));

    [Fact]
    public void SkipsLinesThatArentAMount()
    {
        var table = MountTable.Parse(Root + "not a mount\n41 29 0:52 / /x rw no separator here\n");

        Assert.Single(table.Entries);
    }

    [Fact]
    public void TheMountOnTopIsTheOneNoOtherAtThatPathCovers()
    {
        var table = MountTable.Parse(Root +
            "50 40 0:51 / /w/.git rw - tmpfs t rw\n" +
            "40 29 0:40 / /w rw - ext4 d rw\n" +
            "52 50 0:52 / /w/.git rw - fuse.pen-git-filter pen-git-filter rw\n" +
            "53 52 0:53 / /w/.git/x rw - tmpfs t rw\n");

        Assert.Equal(52, table.TopAt("/w/.git")?.Id);
        Assert.Equal(40, table.TopAt("/w")?.Id);
    }

    [Fact]
    public void ADirectoryBoundOverItselfOnTheWayHidesWhatWasMountedBelowItBefore()
    {
        var table = MountTable.Parse(Root +
            "40 29 0:40 / /w rw - ext4 d rw\n" +
            "50 40 0:50 / /w/libs/foo ro - tmpfs t ro\n" +
            "60 40 0:40 /libs /w/libs rw - ext4 d rw\n" +
            "61 60 0:50 / /w/libs/foo ro - tmpfs t ro\n" +
            "62 61 0:62 / /w/libs/foo rw - fuse.pen-git-filter pen-git-filter rw\n");

        Assert.Equal(62, table.TopAt("/w/libs/foo")?.Id);
        Assert.Equal(60, table.TopAt("/w/libs")?.Id);
    }

    [Fact]
    public void AMountWhoseParentIsHiddenIsntReached()
    {
        var table = MountTable.Parse(Root +
            "40 29 0:40 / /w rw - ext4 d rw\n" +
            "41 40 0:41 / /w rw - ext4 e rw\n" +
            "50 40 0:50 / /w/x rw - fuse.pen-git-filter pen-git-filter rw\n");

        Assert.Null(table.TopAt("/w/x"));
    }

    [Fact]
    public void NothingIsOnTopWhereNothingIsMounted()
    {
        var table = MountTable.Parse(Root + "52 29 0:52 / /w/.git-old rw - fuse.pen-git-filter pen-git-filter rw\n");

        Assert.Null(table.TopAt("/w/.git"));
    }

    [Fact]
    public void TwoUncoveredMountsAtOnePathTellNothing()
    {
        var table = MountTable.Parse(Root +
            "50 29 0:51 / /w/.git rw - fuse.pen-git-filter pen-git-filter rw\n" +
            "51 29 0:52 / /w/.git rw - fuse.pen-git-filter pen-git-filter rw\n");

        Assert.Null(table.TopAt("/w/.git"));
    }
}

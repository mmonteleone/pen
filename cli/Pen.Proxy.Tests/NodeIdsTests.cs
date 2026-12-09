using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;

namespace Pen.Proxy.Tests;

public class NodeIdsTests
{
    private const string Root = "/export";
    private const string Graph = "/export/objects/info/commit-graph";
    private static readonly DateTime Then = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Gets a regular file's stat on device 1, its times <see cref="Then"/> plus some seconds.</summary>
    private static FileStat StatOf(ulong inode, long size = 10, int mtime = 0, int ctime = 0) =>
        new(new FileId(1, inode), 0x1A4, size, Then, Then.AddSeconds(mtime), Then.AddSeconds(ctime));

    private static ulong FileIdOf(NodeIds ids, string path, FileStat stat, bool isChange = false)
    {
        Assert.True(ids.TryIdOfFile(path, stat, isChange, out var id));
        return id;
    }

    private static bool IsSuperseded(NodeIds ids, ulong id) =>
        ids.TryGetPath(id, out _, out _, out var isSuperseded) && isSuperseded;

    private static ulong IdOf(NodeIds ids, string path, FsNodeType type)
    {
        Assert.True(ids.TryIdOf(path, type, out var id));
        return id;
    }

    [Fact]
    public void TheRootIsOne_WhateverTypeIsFoundThere()
    {
        var ids = new NodeIds(Root);

        Assert.Equal(1UL, IdOf(ids, Root, FsNodeType.Directory));
        Assert.Equal(1UL, IdOf(ids, Root, FsNodeType.Symlink));
        Assert.True(ids.TryGetPath(NodeIds.RootId, out var path, out var type));
        Assert.Equal((Root, FsNodeType.Directory), (path, type));
        Assert.Throws<ArgumentException>(() => ids.Forget(Root));
        Assert.Throws<ArgumentException>(() => ids.Moved(NodeIds.RootId, Root, "/elsewhere"));
    }

    [Fact]
    public void EachRunGivesOtherIds()
    {
        var first = IdOf(new NodeIds(Root), "/export/HEAD", FsNodeType.File);
        var second = IdOf(new NodeIds(Root), "/export/HEAD", FsNodeType.File);

        Assert.NotEqual(first, second);
        Assert.False(new NodeIds(Root).TryGetPath(first, out _, out _));
    }

    [Fact]
    public void MovingADirectoryMovesEverythingUnderIt()
    {
        var ids = new NodeIds(Root);
        var dir = IdOf(ids, "/export/a", FsNodeType.Directory);
        var file = IdOf(ids, "/export/a/b/c", FsNodeType.File);
        var sibling = IdOf(ids, "/export/ab", FsNodeType.File);

        ids.Moved(dir, "/export/a", "/export/z");

        Assert.Equal(dir, IdOf(ids, "/export/z", FsNodeType.Directory));
        Assert.Equal(file, IdOf(ids, "/export/z/b/c", FsNodeType.File));
        Assert.Equal(sibling, IdOf(ids, "/export/ab", FsNodeType.File));
        Assert.True(ids.TryGetPath(file, out var path, out _));
        Assert.Equal("/export/z/b/c", path);
        Assert.NotEqual(file, IdOf(ids, "/export/a/b/c", FsNodeType.File));
    }

    [Fact]
    public void MovingOntoAPathForgetsWhatWasThere_AndUnderIt()
    {
        var ids = new NodeIds(Root);
        var moving = IdOf(ids, "/export/new", FsNodeType.Directory);
        var replaced = IdOf(ids, "/export/old", FsNodeType.Directory);
        var underReplaced = IdOf(ids, "/export/old/gone", FsNodeType.File);

        ids.Moved(moving, "/export/new", "/export/old");

        Assert.False(ids.TryGetPath(replaced, out _, out _));
        Assert.False(ids.TryGetPath(underReplaced, out _, out _));
        Assert.Equal(moving, IdOf(ids, "/export/old", FsNodeType.Directory));
        Assert.Throws<ArgumentException>(() => ids.Moved(moving, "/export/old", "/export/old/inside"));
    }

    [Fact]
    public void ForgettingADirectoryForgetsEverythingUnderIt()
    {
        var ids = new NodeIds(Root);
        var dir = IdOf(ids, "/export/d", FsNodeType.Directory);
        var file = IdOf(ids, "/export/d/f", FsNodeType.File);
        var neighbour = IdOf(ids, "/export/d2", FsNodeType.File);

        ids.Forget("/export/d");

        Assert.False(ids.TryGetPath(dir, out _, out _));
        Assert.False(ids.TryGetPath(file, out _, out _));
        Assert.True(ids.TryGetPath(neighbour, out _, out _));
        Assert.Equal(2, ids.Count);
    }

    [Fact]
    public void APathFoundWithAnotherTypeGetsANewId_AndItsOldSubtreeIsForgotten()
    {
        var ids = new NodeIds(Root);
        var dir = IdOf(ids, "/export/x", FsNodeType.Directory);
        var under = IdOf(ids, "/export/x/y", FsNodeType.File);

        var link = IdOf(ids, "/export/x", FsNodeType.Symlink);

        Assert.NotEqual(dir, link);
        Assert.False(ids.TryGetPath(dir, out _, out _));
        Assert.False(ids.TryGetPath(under, out _, out _));
    }

    [Fact]
    public void OnceEveryIdIsGiven_NewPathsGetNone_AndKnownOnesKeepTheirs()
    {
        var ids = new NodeIds(Root, uint.MaxValue - 1);
        var last = IdOf(ids, "/export/last", FsNodeType.File);

        Assert.False(ids.TryIdOf("/export/one-more", FsNodeType.File, out _));
        Assert.Equal(last, IdOf(ids, "/export/last", FsNodeType.File));
        Assert.Equal(NodeIds.RootId, IdOf(ids, Root, FsNodeType.Directory));
        Assert.False(ids.TryIdOf("/export/last", FsNodeType.Directory, out _));
    }

    [Fact]
    public void ANewVersionGetsANewId_AndTheOldOneStaysKnownAsSuperseded()
    {
        var ids = new NodeIds(Root);
        var first = IdOf(ids, "/export/index", FsNodeType.File);

        Assert.True(ids.TryNewVersion("/export/index", out var second));

        Assert.NotEqual(first, second);
        Assert.Equal(second, IdOf(ids, "/export/index", FsNodeType.File));
        Assert.True(ids.TryGetPath(first, out var path, out var type, out var isSuperseded));
        Assert.Equal(("/export/index", FsNodeType.File, true), (path, type, isSuperseded));
        Assert.True(ids.TryGetPath(second, out _, out _, out isSuperseded));
        Assert.False(isSuperseded);
        Assert.Equal(3, ids.Count);
    }

    [Fact]
    public void OnlyASupersededIdIsForgottenAsAVersion()
    {
        var ids = new NodeIds(Root);
        var first = IdOf(ids, "/export/HEAD", FsNodeType.File);
        Assert.True(ids.TryNewVersion("/export/HEAD", out var second));

        Assert.False(ids.ForgetVersion(second));
        Assert.False(ids.ForgetVersion(NodeIds.RootId));
        Assert.True(ids.ForgetVersion(first));
        Assert.False(ids.ForgetVersion(first));

        Assert.False(ids.TryGetPath(first, out _, out _));
        Assert.Equal(second, IdOf(ids, "/export/HEAD", FsNodeType.File));
    }

    [Fact]
    public void ASupersededIdNeitherMovesNorGoesWithItsPath()
    {
        var ids = new NodeIds(Root);
        var first = IdOf(ids, "/export/d/packed-refs", FsNodeType.File);
        Assert.True(ids.TryNewVersion("/export/d/packed-refs", out var second));
        var dir = IdOf(ids, "/export/d", FsNodeType.Directory);

        ids.Moved(dir, "/export/d", "/export/e");
        Assert.True(ids.TryGetPath(first, out var path, out _, out var isSuperseded));
        Assert.Equal(("/export/d/packed-refs", true), (path, isSuperseded));
        Assert.Equal(second, IdOf(ids, "/export/e/packed-refs", FsNodeType.File));

        ids.Forget("/export/e");
        Assert.True(ids.TryGetPath(first, out _, out _));
        Assert.False(ids.TryGetPath(second, out _, out _));
    }

    [Fact]
    public void ANewVersionOfAPathWithoutAFilesIdJustGivesOne()
    {
        var ids = new NodeIds(Root);
        var dir = IdOf(ids, "/export/x", FsNodeType.Directory);
        var under = IdOf(ids, "/export/x/y", FsNodeType.File);

        Assert.True(ids.TryNewVersion("/export/fresh", out var fresh));
        Assert.True(ids.TryNewVersion("/export/x", out var replacing));

        Assert.Equal(fresh, IdOf(ids, "/export/fresh", FsNodeType.File));
        Assert.Equal(replacing, IdOf(ids, "/export/x", FsNodeType.File));
        Assert.False(ids.TryGetPath(dir, out _, out _));
        Assert.False(ids.TryGetPath(under, out _, out _));
        Assert.Throws<ArgumentException>(() => ids.TryNewVersion(Root, out _));
    }

    [Fact]
    public void OnceEveryIdIsGiven_APathKeepsItsIdForANewVersion()
    {
        var ids = new NodeIds(Root, uint.MaxValue - 1);
        var last = IdOf(ids, "/export/index", FsNodeType.File);

        Assert.False(ids.TryNewVersion("/export/index", out _));

        Assert.Equal(last, IdOf(ids, "/export/index", FsNodeType.File));
        Assert.True(ids.TryGetPath(last, out _, out _, out var isSuperseded));
        Assert.False(isSuperseded);
    }

    [Fact]
    public void AnIdSupersededAsItsLookedUpWithoutTheLock_IsntGiven()
    {
        var ids = new NodeIds(Root);
        var first = IdOf(ids, "/export/index", FsNodeType.File);
        ulong? second = null;
        ids.BetweenFastLookups = path =>
        {
            if (second is null && ids.TryNewVersion(path, out var newer))
                second = newer;
        };

        var found = IdOf(ids, "/export/index", FsNodeType.File);

        Assert.NotNull(second);
        Assert.NotEqual(first, found);
        Assert.Equal(second, found);
    }

    [Fact]
    public void AFileFoundAgainKeepsItsId_EvenWithAnotherAccessTime()
    {
        var ids = new NodeIds(Root);
        var id = FileIdOf(ids, Graph, StatOf(7));

        Assert.Equal(id, FileIdOf(ids, Graph, StatOf(7) with { ATime = Then.AddDays(1) }));
        Assert.Equal(id, IdOf(ids, Graph, FsNodeType.File));
        Assert.Equal(2, ids.Count);
    }

    [Theory]
    [InlineData(7UL, 10L, 0, 1)]
    [InlineData(8UL, 10L, 0, 0)]
    [InlineData(7UL, 11L, 0, 0)]
    [InlineData(7UL, 10L, 1, 0)]
    public void AnotherFileAtAPath_OrTheSameOneChangedBySomeoneElse_GetsANewId_TheOldOneSupersededWhileHeld(
        ulong inode, long size, int mtime, int ctime)
    {
        var ids = new NodeIds(Root);
        var old = FileIdOf(ids, Graph, StatOf(7));
        ids.CountReference(old);

        // The first case is a VM's file sharing giving the new file the replaced one's inode number: only its change
        // time tells them apart.
        var now = FileIdOf(ids, Graph, StatOf(inode, size, mtime, ctime));

        Assert.NotEqual(old, now);
        Assert.True(IsSuperseded(ids, old));
        Assert.True(ids.TryGetPath(old, out var path, out _));
        Assert.Equal(Graph, path);
        Assert.Equal(now, FileIdOf(ids, Graph, StatOf(inode, size, mtime, ctime)));
        Assert.Equal(now, IdOf(ids, Graph, FsNodeType.File));
    }

    [Fact]
    public void ASupersededFileIdGoesWithTheKernelsLastReference_OrAtOnceIfItHeldNone()
    {
        var ids = new NodeIds(Root);
        var held = FileIdOf(ids, "/export/a", StatOf(1));
        ids.CountReference(held);
        ids.CountReference(held);
        var unheld = FileIdOf(ids, "/export/b", StatOf(2));

        FileIdOf(ids, "/export/a", StatOf(3));
        FileIdOf(ids, "/export/b", StatOf(4));

        Assert.False(ids.TryGetPath(unheld, out _, out _));
        ids.GiveBack(held, 1);
        Assert.True(IsSuperseded(ids, held));
        ids.GiveBack(held, 5);
        Assert.False(ids.TryGetPath(held, out _, out _));
        Assert.Equal(3, ids.Count);
    }

    [Fact]
    public void ACurrentFileIdOutlivesItsReferences_AndTheyDontOutliveIt()
    {
        var ids = new NodeIds(Root);
        var id = FileIdOf(ids, "/export/a", StatOf(1));
        ids.CountReference(id);
        ids.GiveBack(id, 1);
        ids.GiveBack(id, 1);

        Assert.Equal(id, FileIdOf(ids, "/export/a", StatOf(1)));

        // With no reference left, a replacement forgets it at once.
        FileIdOf(ids, "/export/a", StatOf(2));
        Assert.False(ids.TryGetPath(id, out _, out _));
    }

    [Fact]
    public void TheServersOwnChangeIsRecordedAsTheFiles_AndAMoveKeepsTheFileAndItsReferences()
    {
        var ids = new NodeIds(Root);
        var id = FileIdOf(ids, "/export/tmp", StatOf(5));
        ids.CountReference(id);

        Assert.Equal(id, FileIdOf(ids, "/export/tmp", StatOf(5, size: 20, mtime: 1, ctime: 1), isChange: true));
        Assert.Equal(id, FileIdOf(ids, "/export/tmp", StatOf(5, size: 20, mtime: 1, ctime: 1)));
        ids.Moved(id, "/export/tmp", "/export/pack");
        Assert.Equal(id, FileIdOf(ids, "/export/pack", StatOf(5, size: 20, mtime: 1, ctime: 2), isChange: true));

        Assert.NotEqual(id, FileIdOf(ids, "/export/pack", StatOf(6)));
        Assert.True(IsSuperseded(ids, id));
    }

    [Fact]
    public void AnIdGivenWithoutAFileTakesTheFirstFound_AndCountsNoReferenceUntilThen()
    {
        var ids = new NodeIds(Root);
        var id = IdOf(ids, "/export/x", FsNodeType.File);
        ids.CountReference(id);

        Assert.Equal(id, FileIdOf(ids, "/export/x", StatOf(1)));
        Assert.NotEqual(id, FileIdOf(ids, "/export/x", StatOf(2)));
        Assert.False(ids.TryGetPath(id, out _, out _));
    }

    [Fact]
    public void AFileFoundWhereAnotherTypesIdWasGetsANewOne()
    {
        var ids = new NodeIds(Root);
        var dir = IdOf(ids, "/export/x", FsNodeType.Directory);
        var under = IdOf(ids, "/export/x/y", FsNodeType.File);

        var file = FileIdOf(ids, "/export/x", StatOf(1));

        Assert.NotEqual(dir, file);
        Assert.False(ids.TryGetPath(dir, out _, out _));
        Assert.False(ids.TryGetPath(under, out _, out _));
        Assert.Throws<ArgumentException>(() => ids.TryIdOfFile(Root, StatOf(1), false, out _));
    }

    [Fact]
    public void OnceEveryIdIsGiven_AReplacedFileGetsNone_AndItsPathKeepsItsId()
    {
        var ids = new NodeIds(Root, uint.MaxValue - 1);
        var last = FileIdOf(ids, Graph, StatOf(1));

        Assert.False(ids.TryIdOfFile(Graph, StatOf(2), false, out _));

        Assert.False(IsSuperseded(ids, last));
        Assert.Equal(last, FileIdOf(ids, Graph, StatOf(1)));
    }

    [Fact]
    public void AFileIdSupersededAsItsLookedUpWithoutTheLock_IsntGiven()
    {
        var ids = new NodeIds(Root);
        var first = FileIdOf(ids, Graph, StatOf(1));
        ids.CountReference(first);
        ulong? second = null;
        var isRaced = false;
        ids.BetweenFastLookups = path =>
        {
            if (isRaced)
                return;
            isRaced = true;
            second = FileIdOf(ids, path, StatOf(2));
        };

        var found = FileIdOf(ids, Graph, StatOf(2));

        Assert.Equal(second, found);
        Assert.True(IsSuperseded(ids, first));
    }

    [Theory]
    [InlineData(nameof(FileSystemKind.Local), true)]
    [InlineData(nameof(FileSystemKind.VmShared), false)]
    [InlineData(nameof(FileSystemKind.Unknown), false)]
    public void AFileTheHostChangesInPlaceKeepsItsId_OnlyWhereItsBirthTimeNamesIt(string fileSystem, bool isKept)
    {
        var ids = new NodeIds(Root, kind: Enum.Parse<FileSystemKind>(fileSystem));
        var born = StatOf(inode: 7) with { BirthTime = Then };
        var id = FileIdOf(ids, Graph, born);

        // An append, then a new mode: the inode and birth time stay, the size and times move.
        var appended = born with { Size = 20, MTime = Then.AddSeconds(1), CTime = Then.AddSeconds(1) };
        var chmodded = appended with { Mode = 0x180, CTime = Then.AddSeconds(2) };

        Assert.Equal(isKept, FileIdOf(ids, Graph, appended) == id);
        var now = FileIdOf(ids, Graph, appended);
        Assert.Equal(now, FileIdOf(ids, Graph, appended));
        Assert.Equal(isKept, FileIdOf(ids, Graph, chmodded) == now);
    }

    [Fact]
    public void OnALocalFileSystem_AReusedInodeOrAFileWithoutABirthTimeIsToldApartAsElsewhere()
    {
        var ids = new NodeIds(Root, kind: FileSystemKind.Local);
        var born = StatOf(inode: 7) with { BirthTime = Then };
        var id = FileIdOf(ids, Graph, born);

        // The inode freed and given to a new file, which has a birth time of its own.
        var reused = FileIdOf(ids, Graph, born with { BirthTime = Then.AddSeconds(5) });
        Assert.NotEqual(id, reused);
        var moved = born with { File = new FileId(1, 8), BirthTime = Then.AddSeconds(5) };
        Assert.NotEqual(reused, FileIdOf(ids, Graph, moved));

        // Where the file system reports no birth time, any change makes another file.
        var unborn = StatOf(inode: 9);
        var plain = FileIdOf(ids, Graph, unborn);
        Assert.Equal(plain, FileIdOf(ids, Graph, unborn with { ATime = Then.AddSeconds(3) }));
        Assert.NotEqual(plain, FileIdOf(ids, Graph, unborn with { Size = 20, MTime = Then.AddSeconds(1) }));
    }
}

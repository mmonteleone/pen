using Pen.Proxy.GitFilter;

namespace Pen.Proxy.Tests;

public class NodeIdsTests
{
    private const string Root = "/export";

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
}

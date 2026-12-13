using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class ExportFileSystemChangesTests
{
    private static readonly FsCaller Caller = new(1234, 5678);

    private const string ObjectName = "0123456789abcdef0123456789abcdef012345";

    private static readonly DateTime Then = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private static uint Octal(string mode) => Convert.ToUInt32(mode, 8);

    private static UnixFileMode ModeOf(string path) => File.GetUnixFileMode(path);

    /// <summary>Lays out a git dir with an existing object, a ref, state files and a submodule's git dir.</summary>
    private static string MakeGitDir(TempDir t)
    {
        var root = t.Sub("repo.git");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(root, "config"), "[core]\n");
        File.WriteAllText(Path.Combine(root, "index"), "DIRC");
        var objects = t.Sub("repo.git", "objects", "01");
        var existing = Path.Combine(objects, "23456789abcdef0123456789abcdef012345");
        File.WriteAllText(existing, "trusted");
        File.SetUnixFileMode(existing, (UnixFileMode)Octal("444"));
        t.Sub("repo.git", "objects", "pack");
        File.WriteAllText(Path.Combine(t.Sub("repo.git", "refs", "heads"), "main"), "1111\n");
        t.Sub("repo.git", "refs", "tags");
        File.WriteAllText(Path.Combine(t.Sub("repo.git", "rebase-merge"), "git-rebase-todo"), "pick 1 first\n");
        var sub = t.Sub("repo.git", "modules", "sub");
        File.WriteAllText(Path.Combine(sub, "HEAD"), "ref: refs/heads/main\n");
        t.Sub("repo.git", "modules", "sub", "objects");
        t.Sub("repo.git", "modules", "sub", "refs");
        return root;
    }

    private static ExportFileSystem OpenGitDir(string root, TimeProvider? time = null) =>
        GitFilterTesting.Open(root, GitFilterTesting.ForGitDir(root), time: time);

    private static ExportFileSystem OpenTree(string root) => GitFilterTesting.Open(root, Policy.ForWorkingTree());

    /// <summary>Looks a path up from the root, one name at a time.</summary>
    private static async Task<ulong> IdOfAsync(ExportFileSystem fs, string relative)
    {
        var id = NodeIds.RootId;
        foreach (var name in relative.Split('/'))
        {
            var found = await fs.LookupAsync(id, name, Caller);
            Assert.Equal(FsStatus.Ok, found.Status);
            id = found.Value.Id;
        }
        return id;
    }

    private static Task<WriteResult> WriteAsync(ExportFileSystem fs, ulong id, long offset, string text) =>
        fs.WriteAsync(id, offset, Encoding.UTF8.GetBytes(text)).AsTask();

    private static void AssertRefused(FsChange change, string path)
    {
        Assert.Equal(FsStatus.Refused, change.Status);
        Assert.Equal(path, change.Refusal?.Path);
        Assert.False(string.IsNullOrEmpty(change.Refusal?.Reason));
    }

    private static void AssertRefused(WriteResult result, string path)
    {
        Assert.Equal(new WriteResult(FsStatus.Refused, 0, result.Refusal), result);
        Assert.Equal(path, result.Refusal?.Path);
        Assert.False(string.IsNullOrEmpty(result.Refusal?.Reason));
    }

    [Fact]
    public async Task SetAttrChangesAFilesModeSizeAndTimes()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var file = Path.Combine(root, "notes.txt");
        File.WriteAllText(file, "hello");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "notes.txt");

        var change = await fs.SetAttrAsync(id, new(Octal("600"), 2, Then, Then), Caller);

        Assert.Equal(FsStatus.Ok, change.Status);
        Assert.Equal((id, Octal("600"), 2L, Then), (change.Attributes.Id, change.Attributes.Mode,
            change.Attributes.Size, change.Attributes.MTime));
        Assert.Equal(Then, change.Attributes.ATime);
        Assert.Equal(Caller, change.Attributes.Owner);

        // Reading the file can move its access time on (relatime), so that's read first.
        Assert.Equal(Then, File.GetLastAccessTimeUtc(file));
        Assert.Equal(Then, File.GetLastWriteTimeUtc(file));
        Assert.Equal((UnixFileMode)Octal("600"), ModeOf(file));
        Assert.Equal("he", File.ReadAllText(file));
    }

    [Fact]
    public async Task SetAttrChangesADirectorysModeAndTimes_AndADirectoryHasNoSize()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var directory = t.Sub("tree", "dir");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "dir");

        var change = await fs.SetAttrAsync(id, new(Octal("750"), MTime: Then), Caller);

        Assert.Equal(FsStatus.Ok, change.Status);
        Assert.Equal((UnixFileMode)Octal("750"), ModeOf(directory));
        Assert.Equal(Then, Directory.GetLastWriteTimeUtc(directory));
        Assert.Equal(FsStatus.IsDirectory, (await fs.SetAttrAsync(id, new(Size: 0), Caller)).Status);
    }

    [Fact]
    public async Task SetAttrWithNothingToChangeReportsTheAttributes()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "config");

        var change = await fs.SetAttrAsync(id, new(), Caller);

        Assert.Equal(FsStatus.Ok, change.Status);
        Assert.Equal(id, change.Attributes.Id);
    }

    [Fact]
    public async Task SetAttrRefusesWhatTheRulesRefuse_AndInvalidRequests()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var config = await IdOfAsync(fs, "config");
        var head = await IdOfAsync(fs, "HEAD");

        AssertRefused(await fs.SetAttrAsync(config, new(Octal("600")), Caller), "config");
        AssertRefused(await fs.SetAttrAsync(config, new(MTime: Then), Caller), "config");
        AssertRefused(await fs.SetAttrAsync(NodeIds.RootId, new(Octal("700")), Caller), "");
        Assert.Equal(FsStatus.Invalid, (await fs.SetAttrAsync(head, new(Octal("10644")), Caller)).Status);
        Assert.Equal(FsStatus.Invalid, (await fs.SetAttrAsync(head, new(Size: -1), Caller)).Status);
        Assert.NotEqual(Then, File.GetLastWriteTimeUtc(Path.Combine(root, "config")));
    }

    [Theory]
    [InlineData("HEAD", "000")]
    [InlineData("HEAD", "444")]
    [InlineData("HEAD", "200")]
    [InlineData("objects", "000")]
    [InlineData("objects", "644")]
    [InlineData("objects", "600")]
    [InlineData("refs", "500")]
    [InlineData("refs", "300")]
    [InlineData("modules/sub/HEAD", "000")]
    [InlineData("modules/sub/objects", "000")]
    [InlineData("modules/sub/refs", "077")]
    public async Task ModesThatLeaveAGitDirsHeadObjectsOrRefsUnusableToTheirOwnerAreRefused(string path, string mode)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, path);
        var before = ModeOf(Path.Combine(root, path));

        AssertRefused(await fs.SetAttrAsync(id, new(Octal(mode)), Caller), path);

        Assert.Equal(before, ModeOf(Path.Combine(root, path)));
    }

    [Theory]
    [InlineData("HEAD", "600")]
    [InlineData("HEAD", "664")]
    [InlineData("objects", "700")]
    [InlineData("objects", "775")]
    [InlineData("refs", "755")]
    [InlineData("modules/sub/objects", "700")]
    [InlineData("refs/tags", "000")]
    [InlineData("objects/pack", "500")]
    public async Task ModesThatKeepThemUsableAreAllowed_AsAreAnyModesBelowThem(string path, string mode)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, path);

        var change = await fs.SetAttrAsync(id, new(Octal(mode)), Caller);

        Assert.Equal(FsStatus.Ok, change.Status);
        Assert.Equal(Octal(mode), change.Attributes.Mode);
        File.SetUnixFileMode(Path.Combine(root, path), (UnixFileMode)Octal("755"));
    }

    [Fact]
    public async Task TheIndexIsNeverTruncatedOrWrittenInPlace_EvenOneTheServerCreated()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var index = Path.Combine(root, "index");
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "index");

        AssertRefused(await fs.SetAttrAsync(id, new(Size: 0), Caller), "index");
        AssertRefused(await WriteAsync(fs, id, 0, "DIRX"), "index");
        Assert.Equal(FsStatus.Ok, (await fs.SetAttrAsync(id, new(Octal("600"), MTime: Then), Caller)).Status);
        Assert.Equal("DIRC", File.ReadAllText(index));

        Assert.Equal(FsStatus.Ok, (await fs.RemoveAsync(NodeIds.RootId, "index", Caller)).Status);
        var created = await fs.CreateAsync(NodeIds.RootId, "index", Octal("644"), Caller);
        Assert.Equal(FsStatus.Ok, created.Status);
        AssertRefused(await WriteAsync(fs, created.Attributes.Id, 0, "DIRC"), "index");
        Assert.Equal(0, new FileInfo(index).Length);
    }

    [Fact]
    public async Task AnExistingObjectCanBeFreshened_ButNeverTruncatedOrWritten()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var path = "objects/01/23456789abcdef0123456789abcdef012345";
        var file = Path.Combine(root, path);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, path);

        Assert.Equal(FsStatus.Ok, (await fs.SetAttrAsync(id, new(ATime: Then, MTime: Then), Caller)).Status);
        AssertRefused(await fs.SetAttrAsync(id, new(Size: 0), Caller), path);
        AssertRefused(await WriteAsync(fs, id, 0, "forged!"), path);
        AssertRefused(await WriteAsync(fs, id, 7, "+"), path);

        Assert.Equal("trusted", File.ReadAllText(file));
        Assert.Equal(Then, File.GetLastWriteTimeUtc(file));
    }

    [Fact]
    public async Task AFileTheServerCreatesInObjectsStaysWritable_WhateverItsMode_AndKeepsItsMode()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var fs = OpenGitDir(root, time);
        var objects = await IdOfAsync(fs, "objects/01");
        var file = Path.Combine(root, "objects", "01", "tmp_obj_abc123");

        var created = await fs.CreateAsync(objects, "tmp_obj_abc123", Octal("444"), Caller);
        Assert.Equal(FsStatus.Ok, created.Status);
        Assert.Equal(1, fs.Descriptors.Count);
        Assert.Equal(new WriteResult(FsStatus.Ok, 3), await WriteAsync(fs, created.Attributes.Id, 0, "new"));

        // Once the kept descriptor is closed, the owner still writes it, and its mode is put back.
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, fs.Descriptors.Count);
        Assert.Equal(new WriteResult(FsStatus.Ok, 7), await WriteAsync(fs, created.Attributes.Id, 3, " object"));
        Assert.Equal(FsStatus.Ok, (await fs.SetAttrAsync(created.Attributes.Id, new(Size: 6), Caller)).Status);

        Assert.Equal("new ob", File.ReadAllText(file));
        Assert.Equal((UnixFileMode)Octal("444"), ModeOf(file));
    }

    [Fact]
    public async Task TheOwnerMayWriteAFileItsModeKeepsFromWriting_AndTheModeIsPutBack()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var main = Path.Combine(root, "refs", "heads", "main");
        File.SetUnixFileMode(main, (UnixFileMode)Octal("444"));
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "refs/heads/main");

        Assert.Equal(new WriteResult(FsStatus.Ok, 5), await WriteAsync(fs, id, 0, "2222\n"));

        Assert.Equal("2222\n", File.ReadAllText(main));
        Assert.Equal((UnixFileMode)Octal("444"), ModeOf(main));
    }

    [Fact]
    public async Task RemovingAnObjectAndCreatingItAgainIsRefused_InAnySpelling()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var name = "23456789abcdef0123456789abcdef012345";
        using var fs = OpenGitDir(root);
        var objects = await IdOfAsync(fs, "objects");
        var directory = await IdOfAsync(fs, "objects/01");

        Assert.Equal(FsStatus.Ok, (await fs.RemoveAsync(directory, name, Caller)).Status);
        AssertRefused(await fs.CreateAsync(directory, name, Octal("444"), Caller), "objects/01/" + name);
        AssertRefused(
            await fs.CreateAsync(directory, name.ToUpperInvariant(), Octal("444"), Caller),
            "objects/01/" + name.ToUpperInvariant());

        // Nor in a directory made again under the same name.
        Assert.Equal(FsStatus.Ok, (await fs.RemoveDirectoryAsync(objects, "01", Caller)).Status);
        var again = await fs.MakeDirectoryAsync(objects, "01", Octal("755"), Caller);
        Assert.Equal(FsStatus.Ok, again.Status);
        AssertRefused(await fs.CreateAsync(again.Attributes.Id, name, Octal("444"), Caller), "objects/01/" + name);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "objects", "01")));
    }

    [Fact]
    public async Task AnObjectTheServerCreatedAndRemovedCanBeCreatedAgain()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var directory = await IdOfAsync(fs, "objects/01");

        Assert.Equal(FsStatus.Ok, (await fs.CreateAsync(directory, ObjectName, Octal("444"), Caller)).Status);
        Assert.Equal(FsStatus.Ok, (await fs.RemoveAsync(directory, ObjectName, Caller)).Status);

        Assert.Equal(FsStatus.Ok, (await fs.CreateAsync(directory, ObjectName, Octal("444"), Caller)).Status);
    }

    [Fact]
    public async Task ContentRulesApplyToWhatAWriteLeavesInTheFile()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var todo = Path.Combine(root, "rebase-merge", "git-rebase-todo");
        var head = Path.Combine(root, "HEAD");
        using var fs = OpenGitDir(root);
        var todoId = await IdOfAsync(fs, "rebase-merge/git-rebase-todo");
        var headId = await IdOfAsync(fs, "HEAD");

        AssertRefused(await WriteAsync(fs, todoId, 13, "exec make\n"), "rebase-merge/git-rebase-todo");
        Assert.Equal(new WriteResult(FsStatus.Ok, 13), await WriteAsync(fs, todoId, 13, "pick 2 second"));

        // "x" makes "xick", which isn't a command; a space after it would make it exec "ck 1 first".
        Assert.Equal(new WriteResult(FsStatus.Ok, 1), await WriteAsync(fs, todoId, 0, "x"));
        AssertRefused(await WriteAsync(fs, todoId, 1, " "), "rebase-merge/git-rebase-todo");
        AssertRefused(await WriteAsync(fs, headId, 5, "../../etc"), "HEAD");
        Assert.Equal(new WriteResult(FsStatus.Ok, 24), await WriteAsync(fs, headId, 0, "ref: refs/heads/feature\n"));

        Assert.Equal("xick 1 first\npick 2 second", File.ReadAllText(todo));
        Assert.Equal("ref: refs/heads/feature\n", File.ReadAllText(head));
    }

    [Fact]
    public async Task ContentRulesApplyToAFileTheServerCreated()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var rebase = await IdOfAsync(fs, "rebase-merge");

        var created = await fs.CreateAsync(rebase, "done", Octal("644"), Caller);
        Assert.Equal(FsStatus.Ok, created.Status);

        AssertRefused(await WriteAsync(fs, created.Attributes.Id, 0, "exec make\n"), "rebase-merge/done");
        Assert.Equal(0, new FileInfo(Path.Combine(root, "rebase-merge", "done")).Length);
    }

    [Fact]
    public async Task ContentRulesApplyToWhatATruncationLeaves()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var todo = await IdOfAsync(fs, "rebase-merge/git-rebase-todo");
        var head = await IdOfAsync(fs, "HEAD");

        AssertRefused(await fs.SetAttrAsync(head, new(Size: 0), Caller), "HEAD");
        AssertRefused(await fs.SetAttrAsync(head, new(Size: 40), Caller), "HEAD");
        Assert.Equal(FsStatus.Ok, (await fs.SetAttrAsync(todo, new(Size: 0), Caller)).Status);

        Assert.Equal("ref: refs/heads/main\n", File.ReadAllText(Path.Combine(root, "HEAD")));
        Assert.Equal("", File.ReadAllText(Path.Combine(root, "rebase-merge", "git-rebase-todo")));
    }

    [Fact]
    public async Task AStateFileWithAContentRuleCantGrowPastWhatsRead()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var todo = await IdOfAsync(fs, "rebase-merge/git-rebase-todo");

        AssertRefused(await WriteAsync(fs, todo, GitDirFiles.MaxLength, "p"), "rebase-merge/git-rebase-todo");
        AssertRefused(
            await fs.SetAttrAsync(todo, new(Size: GitDirFiles.MaxLength + 1), Caller),
            "rebase-merge/git-rebase-todo");
        Assert.Equal(13, new FileInfo(Path.Combine(root, "rebase-merge", "git-rebase-todo")).Length);
    }

    [Fact]
    public async Task WritesLandAtTheirOffset_PastTheEndAfterZeros()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var file = Path.Combine(root, "data");
        File.WriteAllText(file, "abc");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "data");

        Assert.Equal(new WriteResult(FsStatus.Ok, 2), await WriteAsync(fs, id, 1, "XY"));
        Assert.Equal(new WriteResult(FsStatus.Ok, 1), await WriteAsync(fs, id, 5, "Z"));

        Assert.Equal("aXY\0\0Z"u8.ToArray(), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task WritesRefuseWhatTheRulesRefuse_AndWhatIsntAFile()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var config = await IdOfAsync(fs, "config");
        var head = await IdOfAsync(fs, "HEAD");

        AssertRefused(await WriteAsync(fs, config, 0, "[core]\nfsmonitor = evil\n"), "config");
        Assert.Equal(FsStatus.IsDirectory, (await WriteAsync(fs, NodeIds.RootId, 0, "x")).Status);
        Assert.Equal(FsStatus.Invalid, (await WriteAsync(fs, head, -1, "x")).Status);
        Assert.Equal(FsStatus.Invalid, (await WriteAsync(fs, head, long.MaxValue, "x")).Status);
        Assert.Equal(
            FsStatus.Invalid,
            (await fs.WriteAsync(head, 0, new byte[ExportFileSystem.MaxWriteCount + 1])).Status);
        Assert.Equal(FsStatus.Stale, (await WriteAsync(fs, 2, 0, "x")).Status);
        Assert.Equal("[core]\n", File.ReadAllText(Path.Combine(root, "config")));
    }

    [Fact]
    public async Task ASymlinksOwnAttributesAndContentsArentChanged()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var target = Path.Combine(t.Sub("outside"), "target");
        File.WriteAllText(target, "host");
        File.CreateSymbolicLink(Path.Combine(root, "link"), target);
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "link");

        Assert.Equal(FsStatus.Invalid, (await fs.SetAttrAsync(id, new(Octal("600")), Caller)).Status);
        Assert.Equal(FsStatus.Invalid, (await fs.SetAttrAsync(id, new(MTime: Then), Caller)).Status);
        Assert.Equal(FsStatus.Invalid, (await WriteAsync(fs, id, 0, "ours")).Status);

        Assert.Equal("host", File.ReadAllText(target));
        Assert.NotEqual(Then, File.GetLastWriteTimeUtc(target));
    }

    [Fact]
    public async Task CreateMakesAnEmptyFileWithExactlyItsMode_AndKeepsItsDescriptor()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);

        var created = await fs.CreateAsync(NodeIds.RootId, "HEAD.lock", Octal("666"), Caller);

        Assert.Equal(FsStatus.Ok, created.Status);
        Assert.Equal((FsNodeType.File, Octal("666"), 0L), (created.Attributes.Type, created.Attributes.Mode,
            created.Attributes.Size));
        Assert.Equal((UnixFileMode)Octal("666"), ModeOf(Path.Combine(root, "HEAD.lock")));
        Assert.Equal(created.Attributes.Id, await IdOfAsync(fs, "HEAD.lock"));
        Assert.Equal(1, fs.Descriptors.Count);
        Assert.Contains("HEAD.lock", (await fs.ReadDirAsync(NodeIds.RootId, 0, 100, Caller)).Value.Entries
            .Select(entry => entry.Name));
    }

    [Theory]
    [InlineData("config.worktree")]
    [InlineData("description")]
    [InlineData("objects/info/alternates")]
    [InlineData("refs/heads/.git")]
    [InlineData("objects/01/objects")]
    [InlineData("rebase-merge/.hidden")]
    public async Task CreateRefusesWhatTheRulesRefuseInAGitDir(string path)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        t.Sub("repo.git", "objects", "info");
        using var fs = OpenGitDir(root);
        var parent = Path.GetDirectoryName(path) is { Length: > 0 } directory
            ? await IdOfAsync(fs, directory)
            : NodeIds.RootId;

        AssertRefused(await fs.CreateAsync(parent, Path.GetFileName(path), Octal("644"), Caller), path);

        Assert.False(File.Exists(Path.Combine(root, path)));
    }

    [Theory]
    [InlineData(".git")]
    [InlineData(".GIT")]
    [InlineData("git~1")]
    [InlineData(".git\u200c")]
    public async Task NothingInAWorkingTreeMayBeNamedDotGit(string name)
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        using var fs = OpenTree(root);

        AssertRefused(await fs.CreateAsync(NodeIds.RootId, name, Octal("644"), Caller), name);
        AssertRefused(await fs.MakeDirectoryAsync(NodeIds.RootId, name, Octal("755"), Caller), name);
        AssertRefused(await fs.MakeSymlinkAsync(NodeIds.RootId, name, "elsewhere", Caller), name);

        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public async Task ANameTakenByAnythingIsntCreatedOver()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "file"), "ours");
        t.Sub("tree", "dir");
        File.CreateSymbolicLink(Path.Combine(root, "dangling"), Path.Combine(t.Path, "missing"));
        using var fs = OpenTree(root);

        foreach (var name in new[] { "file", "dir", "dangling" })
        {
            Assert.Equal(FsStatus.Exists, (await fs.CreateAsync(NodeIds.RootId, name, Octal("644"), Caller)).Status);
            Assert.Equal(
                FsStatus.Exists, (await fs.MakeDirectoryAsync(NodeIds.RootId, name, Octal("755"), Caller)).Status);
            Assert.Equal(FsStatus.Exists, (await fs.MakeSymlinkAsync(NodeIds.RootId, name, "x", Caller)).Status);
        }

        Assert.Equal("ours", File.ReadAllText(Path.Combine(root, "file")));
        Assert.False(File.Exists(Path.Combine(t.Path, "missing")));
    }

    [Fact]
    public async Task OnAFileSystemThatFoldsNames_ANameSpelledLikeAnEntryAnotherWayIsTaken()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "readme"), "ours");
        var folding = new NameFolding();
        folding.Alias(Path.Combine(root, "readme"), "README");
        using var fs = GitFilterTesting.OpenFolding(root, Policy.ForWorkingTree(), folding);

        Assert.Equal(FsStatus.Exists, (await fs.CreateAsync(NodeIds.RootId, "README", Octal("644"), Caller)).Status);
        Assert.Equal(FsStatus.NotFound, (await fs.RemoveAsync(NodeIds.RootId, "README", Caller)).Status);

        Assert.Equal("ours", File.ReadAllText(Path.Combine(root, "readme")));
    }

    [Fact]
    public async Task NamesAndTargetsThatArentWellFormedAreInvalid()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        using var fs = OpenTree(root);

        Assert.Equal(FsStatus.Invalid, (await fs.CreateAsync(NodeIds.RootId, "a\ud800", Octal("644"), Caller)).Status);
        Assert.Equal(
            FsStatus.Invalid, (await fs.MakeDirectoryAsync(NodeIds.RootId, "\udc00", Octal("755"), Caller)).Status);
        Assert.Equal(FsStatus.Invalid, (await fs.MakeSymlinkAsync(NodeIds.RootId, "l", "a\ud800", Caller)).Status);
        Assert.Equal(FsStatus.Invalid, (await fs.MakeSymlinkAsync(NodeIds.RootId, "l", "", Caller)).Status);
        Assert.Equal(FsStatus.Invalid, (await fs.CreateAsync(NodeIds.RootId, "a/b", Octal("644"), Caller)).Status);
        Assert.Equal(FsStatus.Invalid, (await fs.CreateAsync(NodeIds.RootId, "f", Octal("100644"), Caller)).Status);
        Assert.Equal(
            FsStatus.NameTooLong,
            (await fs.MakeSymlinkAsync(NodeIds.RootId, "l", new string('a', 4096), Caller)).Status);

        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public async Task MakeDirectoryMakesDirectoriesGitKeepsDataIn_AndRefusesTheRest()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var objects = await IdOfAsync(fs, "objects");
        var heads = await IdOfAsync(fs, "refs/heads");

        var made = await fs.MakeDirectoryAsync(objects, "ab", Octal("755"), Caller);
        Assert.Equal(FsStatus.Ok, made.Status);
        Assert.Equal(FsNodeType.Directory, made.Attributes.Type);
        Assert.Equal(made.Attributes.Id, await IdOfAsync(fs, "objects/ab"));
        Assert.Equal(FsStatus.Ok, (await fs.MakeDirectoryAsync(heads, "feature", Octal("755"), Caller)).Status);

        AssertRefused(await fs.MakeDirectoryAsync(NodeIds.RootId, "hooks", Octal("755"), Caller), "hooks");
        AssertRefused(await fs.MakeDirectoryAsync(NodeIds.RootId, "info", Octal("755"), Caller), "info");
        AssertRefused(await fs.MakeDirectoryAsync(heads, "objects", Octal("755"), Caller), "refs/heads/objects");
        Assert.False(Directory.Exists(Path.Combine(root, "hooks")));
    }

    [Fact]
    public async Task SymlinksAreRefusedInAGitDir_AndMadeAsGivenInAWorkingTree()
    {
        using var t = new TempDir();
        var gitDir = MakeGitDir(t);
        var tree = t.Sub("tree");
        using var git = OpenGitDir(gitDir);
        using var fs = OpenTree(tree);
        var heads = await IdOfAsync(git, "refs/heads");

        AssertRefused(await git.MakeSymlinkAsync(heads, "evil", "/etc", Caller), "refs/heads/evil");
        var made = await fs.MakeSymlinkAsync(NodeIds.RootId, "link", "../../outside", Caller);

        Assert.False(File.Exists(Path.Combine(gitDir, "refs", "heads", "evil")));
        Assert.Equal(FsStatus.Ok, made.Status);
        Assert.Equal(FsNodeType.Symlink, made.Attributes.Type);
        Assert.Equal("../../outside", (await fs.ReadLinkAsync(made.Attributes.Id)).Value);
    }

    [Fact]
    public async Task RemoveTakesAFileAway_ForgettingItsIdAndClosingItsDescriptor()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var created = await fs.CreateAsync(NodeIds.RootId, "ORIG_HEAD", Octal("644"), Caller);
        Assert.Equal(1, fs.Descriptors.Count);

        var removed = await fs.RemoveAsync(NodeIds.RootId, "ORIG_HEAD", Caller);

        Assert.Equal(FsStatus.Ok, removed.Status);
        Assert.Equal(created.Attributes.Id, removed.Attributes.Id);
        Assert.Equal(0, fs.Descriptors.Count);
        Assert.False(File.Exists(Path.Combine(root, "ORIG_HEAD")));
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(created.Attributes.Id, Caller)).Status);
        Assert.Equal(FsStatus.NotFound, (await fs.RemoveAsync(NodeIds.RootId, "ORIG_HEAD", Caller)).Status);
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("config")]
    [InlineData("modules/sub/HEAD")]
    public async Task RemoveRefusesWhatTheRulesRefuse(string path)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var parent = Path.GetDirectoryName(path) is { Length: > 0 } directory
            ? await IdOfAsync(fs, directory)
            : NodeIds.RootId;

        AssertRefused(await fs.RemoveAsync(parent, Path.GetFileName(path), Caller), path);

        Assert.True(File.Exists(Path.Combine(root, path)));
    }

    [Theory]
    [InlineData("objects")]
    [InlineData("refs")]
    [InlineData("modules/sub/objects")]
    [InlineData("modules/sub/refs")]
    public async Task RemoveDirectoryRefusesAGitDirsObjectsAndRefs(string path)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        foreach (var entry in Directory.EnumerateFileSystemEntries(Path.Combine(root, path)))
            Directory.Delete(entry, recursive: true);
        using var fs = OpenGitDir(root);
        var parent = Path.GetDirectoryName(path) is { Length: > 0 } directory
            ? await IdOfAsync(fs, directory)
            : NodeIds.RootId;

        AssertRefused(await fs.RemoveDirectoryAsync(parent, Path.GetFileName(path), Caller), path);

        Assert.True(Directory.Exists(Path.Combine(root, path)));
    }

    [Fact]
    public async Task RemoveAndRemoveDirectoryEachTakeOnlyTheirKind()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var refs = await IdOfAsync(fs, "refs");
        var tags = await IdOfAsync(fs, "refs/tags");

        Assert.Equal(FsStatus.IsDirectory, (await fs.RemoveAsync(refs, "tags", Caller)).Status);
        Assert.Equal(FsStatus.NotDirectory, (await fs.RemoveDirectoryAsync(NodeIds.RootId, "HEAD", Caller)).Status);
        Assert.Equal(FsStatus.NotEmpty, (await fs.RemoveDirectoryAsync(refs, "heads", Caller)).Status);
        var removed = await fs.RemoveDirectoryAsync(refs, "tags", Caller);

        Assert.Equal(FsStatus.Ok, removed.Status);
        Assert.Equal(tags, removed.Attributes.Id);
        Assert.False(Directory.Exists(Path.Combine(root, "refs", "tags")));
        Assert.True(File.Exists(Path.Combine(root, "refs", "heads", "main")));
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(tags, Caller)).Status);
    }

    [Fact]
    public async Task RemovingASymlinkLeavesWhatItPointsAt()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "file"), "host");
        File.CreateSymbolicLink(Path.Combine(root, "file-link"), Path.Combine(outside, "file"));
        File.CreateSymbolicLink(Path.Combine(root, "dir-link"), outside);
        using var fs = OpenTree(root);

        Assert.Equal(FsStatus.Ok, (await fs.RemoveAsync(NodeIds.RootId, "file-link", Caller)).Status);
        Assert.Equal(FsStatus.Ok, (await fs.RemoveAsync(NodeIds.RootId, "dir-link", Caller)).Status);

        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        Assert.Equal("host", File.ReadAllText(Path.Combine(outside, "file")));
    }

    [Fact]
    public async Task HardLinksAreRefused_QuietlyForGitMovingAnObjectIntoPlace()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var directory = await IdOfAsync(fs, "objects/01");
        var temporary = await fs.CreateAsync(directory, "tmp_obj_abc123", Octal("444"), Caller);
        var main = await IdOfAsync(fs, "refs/heads/main");

        var routine = fs.Link(temporary.Attributes.Id, directory, ObjectName);
        var other = fs.Link(main, NodeIds.RootId, "ORIG_HEAD");

        Assert.Equal(new FsChange(FsStatus.Refused, default), routine);
        AssertRefused(other, "ORIG_HEAD");
        Assert.Equal(FsStatus.Stale, fs.Link(2, directory, ObjectName).Status);
        Assert.Equal(FsStatus.NotDirectory, fs.Link(main, main, "x").Status);
        Assert.False(File.Exists(Path.Combine(root, "objects", "01", ObjectName)));
        Assert.False(File.Exists(Path.Combine(root, "ORIG_HEAD")));
    }

    [Fact]
    public async Task AWriteNeverFollowsASymlinkTheHostSwapsIn()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        var moved = Path.Combine(t.Sub("outside"), "file");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");

        // The file itself moves outside and a symlink to it takes its place, after its device and inode were read:
        // only not following the link keeps the write out of it.
        fs.BeforeChange = path =>
        {
            File.Move(path, moved);
            File.CreateSymbolicLink(path, moved);
            return ValueTask.CompletedTask;
        };

        Assert.Equal(FsStatus.Io, (await WriteAsync(fs, id, 0, "host")).Status);
        fs.BeforeChange = null;
        Assert.Equal(FsStatus.Stale, (await fs.SetAttrAsync(id, new(Size: 0), Caller)).Status);

        Assert.Equal("ours", File.ReadAllText(moved));
    }

    [Fact]
    public async Task AnOwnerOverrideNeverFollowsASymlinkTheHostSwapsIn()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        File.SetUnixFileMode(leaf, (UnixFileMode)Octal("444"));
        var moved = Path.Combine(t.Sub("outside"), "file");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");
        fs.BeforeChange = path =>
        {
            File.Move(path, moved);
            File.CreateSymbolicLink(path, moved);
            return ValueTask.CompletedTask;
        };

        Assert.Equal(FsStatus.Io, (await WriteAsync(fs, id, 0, "host")).Status);

        Assert.Equal("ours", File.ReadAllText(moved));
        Assert.Equal((UnixFileMode)Octal("444"), ModeOf(moved));
    }

    [Fact]
    public async Task AnOwnerOverrideNeverWritesAFileTheHostSwapsInDuringIt()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        File.SetUnixFileMode(leaf, (UnixFileMode)Octal("444"));
        var other = Path.Combine(t.Sub("outside"), "other");
        File.WriteAllText(other, "same");
        File.SetUnixFileMode(other, (UnixFileMode)Octal("644"));
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");

        // A writable file of the same size takes the path once the override has made the original writable, so only
        // checking the descriptor the override opens keeps the write out of it.
        fs.BeforeOpenToWrite = path => File.Move(other, path, overwrite: true);

        Assert.Equal(FsStatus.Io, (await WriteAsync(fs, id, 0, "host")).Status);

        Assert.Equal("same", File.ReadAllText(leaf));
        Assert.Equal((UnixFileMode)Octal("644"), ModeOf(leaf));
    }

    [Fact]
    public async Task AnOwnerOverrideThatCantPutTheModeBack_ClosesWhatItOpenedToWrite()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        File.SetUnixFileMode(leaf, (UnixFileMode)Octal("444"));
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");
        SafeFileHandle? opened = null;
        fs.BeforeModeRestored = writer =>
        {
            opened = writer;
            throw new IOException("fchmod failed: errno 5");
        };

        var written = await WriteAsync(fs, id, 0, "OURS");

        Assert.Equal(FsStatus.Io, written.Status);
        Assert.NotNull(opened);
        Assert.True(opened.IsClosed);
        Assert.Equal("ours", File.ReadAllText(leaf));
    }

    /// <summary>
    /// Has the host put a lookalike (same mode, size and time, as rsync -a or cp -p would make it) in a file's place
    /// once, as soon as a change has stat'ed the path to resolve the file's ID.
    /// </summary>
    /// <returns>A count of the swaps made.</returns>
    private static StrongBox<int> SwapInLookalikeOnResolution(ExportFileSystem fs, string leaf, string spare)
    {
        var swaps = new StrongBox<int>();
        var mode = ModeOf(leaf);
        var mtime = File.GetLastWriteTimeUtc(leaf);
        fs.Ids.BetweenFastLookups = path =>
        {
            if (path != leaf || swaps.Value > 0)
                return;
            File.WriteAllText(spare, "host");
            File.SetUnixFileMode(spare, mode);
            File.SetLastWriteTimeUtc(spare, mtime);
            File.Move(spare, leaf, overwrite: true);
            swaps.Value++;
        };
        return swaps;
    }

    [Fact]
    public async Task AWriteNeverReachesALookalikeTheHostSwapsInAfterItsResolution()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");
        var swaps = SwapInLookalikeOnResolution(fs, leaf, Path.Combine(t.Sub("outside"), "spare"));

        var written = await WriteAsync(fs, id, 0, "OURS");

        Assert.Equal((1, FsStatus.Io), (swaps.Value, written.Status));
        Assert.Equal("host", File.ReadAllText(leaf));
        Assert.NotEqual(id, await IdOfAsync(fs, "file"));
    }

    [Fact]
    public async Task AnOwnerOverrideNeverReachesALookalikeTheHostSwapsInAfterItsResolution()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        File.SetUnixFileMode(leaf, (UnixFileMode)Octal("444"));
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");
        var swaps = SwapInLookalikeOnResolution(fs, leaf, Path.Combine(t.Sub("outside"), "spare"));

        var written = await WriteAsync(fs, id, 0, "OURS");

        Assert.Equal((1, FsStatus.Io), (swaps.Value, written.Status));
        Assert.Equal("host", File.ReadAllText(leaf));
        Assert.Equal((UnixFileMode)Octal("444"), ModeOf(leaf));
    }

    [Fact]
    public async Task AWriteThroughAKeptDescriptorNeverRecordsALookalikeTheHostSwapsInAsTheIdsFile()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        using var fs = OpenTree(root);
        var created = await fs.CreateAsync(NodeIds.RootId, "file", Octal("644"), Caller);
        Assert.Equal(FsStatus.Ok, created.Status);
        var id = created.Attributes.Id;
        Assert.Equal(FsStatus.Ok, (await WriteAsync(fs, id, 0, "ours")).Status);
        var trustsBirthTimes = GitFilterTesting.Files.KindOf(root) == FileSystemKind.Local
            && Native.TryStat(leaf, out var stat) && stat.BirthTime is not null;
        var swaps = SwapInLookalikeOnResolution(fs, leaf, Path.Combine(t.Sub("outside"), "spare"));

        // The kept descriptor is the ID's file still where inode and birth time tell files apart, so the write goes
        // there; elsewhere the unlink that replaced it moved its change time, which makes it another file.
        var written = await WriteAsync(fs, id, 0, "OURS");

        Assert.Equal((1, trustsBirthTimes ? FsStatus.Ok : FsStatus.Io), (swaps.Value, written.Status));
        Assert.Equal("host", File.ReadAllText(leaf));
        var (status, opened) = await fs.OpenToReadAsync(id);
        opened?.Dispose();
        Assert.NotEqual(FsStatus.Ok, status);
        Assert.NotEqual(id, await IdOfAsync(fs, "file"));
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("size")]
    [InlineData("times")]
    public async Task SetAttrNeverChangesALookalikeTheHostSwapsInAfterItsResolution(string change)
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        File.SetUnixFileMode(leaf, (UnixFileMode)Octal("644"));
        File.SetLastWriteTimeUtc(leaf, Then);
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");
        var swaps = SwapInLookalikeOnResolution(fs, leaf, Path.Combine(t.Sub("outside"), "spare"));
        FsSetAttributes set = change switch
        {
            "mode" => new(Mode: Octal("600")),
            "size" => new(Size: 1),
            _ => new(MTime: Then.AddDays(1)),
        };

        var changed = await fs.SetAttrAsync(id, set, Caller);

        Assert.Equal((1, FsStatus.Io), (swaps.Value, changed.Status));
        Assert.Equal("host", File.ReadAllText(leaf));
        Assert.Equal((UnixFileMode)Octal("644"), ModeOf(leaf));
        Assert.Equal(Then, File.GetLastWriteTimeUtc(leaf));
        Assert.NotEqual(id, await IdOfAsync(fs, "file"));
    }

    [Fact]
    public async Task SyncNeverFlushesALookalikeTheHostSwapsInAfterItsResolution()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");
        var synced = 0;
        fs.AfterSync = _ => synced++;
        var swaps = SwapInLookalikeOnResolution(fs, leaf, Path.Combine(t.Sub("outside"), "spare"));

        var status = await fs.SyncAsync(id);

        Assert.Equal((1, FsStatus.Stale, 0), (swaps.Value, status, synced));
        Assert.Equal("host", File.ReadAllText(leaf));
    }

    [Fact]
    public async Task SetAttrNeverFollowsASymlinkTheHostSwapsIn()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "file"), "ours");
        t.Sub("tree", "dir");
        var outside = t.Sub("outside");
        using var fs = OpenTree(root);
        var file = await IdOfAsync(fs, "file");
        var dir = await IdOfAsync(fs, "dir");
        fs.BeforeChange = path =>
        {
            var moved = Path.Combine(outside, Path.GetFileName(path));
            if (Directory.Exists(path))
                Directory.Move(path, moved);
            else
                File.Move(path, moved);
            File.CreateSymbolicLink(path, moved);
            return ValueTask.CompletedTask;
        };

        Assert.Equal(FsStatus.Io, (await fs.SetAttrAsync(file, new(Octal("777"), MTime: Then), Caller)).Status);
        Assert.Equal(FsStatus.Io, (await fs.SetAttrAsync(dir, new(Octal("777"), MTime: Then), Caller)).Status);

        foreach (var moved in new[] { Path.Combine(outside, "file"), Path.Combine(outside, "dir") })
        {
            Assert.NotEqual((UnixFileMode)Octal("777"), ModeOf(moved));
            Assert.NotEqual(Then, File.GetLastWriteTimeUtc(moved));
        }
    }

    [Fact]
    public async Task AChangeToAFileTheHostReplacesIsRefused()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        var spare = Path.Combine(t.Sub("outside"), "spare");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");

        // Another regular file takes the path's place after its device and inode were read: only checking what was
        // opened tells them apart. The ID then names a file the path no longer holds, so each change looks it up anew.
        fs.BeforeChange = path =>
        {
            File.WriteAllText(spare, "host");
            File.Move(spare, path, overwrite: true);
            return ValueTask.CompletedTask;
        };

        Assert.Equal(FsStatus.Io, (await WriteAsync(fs, id, 0, "1234")).Status);
        Assert.Equal(FsStatus.Superseded, (await WriteAsync(fs, id, 0, "1234")).Status);
        var mode = await fs.SetAttrAsync(await IdOfAsync(fs, "file"), new(Octal("600")), Caller);
        var size = await fs.SetAttrAsync(await IdOfAsync(fs, "file"), new(Size: 1), Caller);
        Assert.Equal((FsStatus.Io, FsStatus.Io), (mode.Status, size.Status));

        Assert.Equal("host", File.ReadAllText(leaf));
        Assert.NotEqual((UnixFileMode)Octal("600"), ModeOf(leaf));
    }

    [Fact]
    public async Task ChangesToAFifoTheHostMadeAreRefused_WithoutWaitingForAPeer()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        MakeFifo(Path.Combine(root, "fifo"));
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "fifo");
        var cancellation = TestContext.Current.CancellationToken;

        // On another thread, so an open that waits fails the test rather than hanging it.
        var results = await Task.Run(
                async () => new[]
                {
                    (await WriteAsync(fs, id, 0, "x")).Status,
                    (await fs.SetAttrAsync(id, new(Size: 0), Caller)).Status,
                    (await fs.SetAttrAsync(id, new(Octal("600")), Caller)).Status,
                },
                cancellation)
            .WaitAsync(TimeSpan.FromSeconds(10), cancellation);

        Assert.Equal([FsStatus.Io, FsStatus.Io, FsStatus.Io], results);
    }

    [Fact]
    public async Task NewEntriesNeverFollowOrReplaceASymlinkTheHostPlantsAtTheName()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var outside = t.Sub("outside");
        using var fs = OpenTree(root);
        fs.BeforeChange = path =>
        {
            File.CreateSymbolicLink(path, Path.Combine(outside, Path.GetFileName(path)));
            return ValueTask.CompletedTask;
        };

        Assert.Equal(FsStatus.Exists, (await fs.CreateAsync(NodeIds.RootId, "file", Octal("644"), Caller)).Status);
        Assert.Equal(FsStatus.Exists, (await fs.MakeSymlinkAsync(NodeIds.RootId, "link", "x", Caller)).Status);
        Directory.CreateDirectory(Path.Combine(outside, "dir"));
        Assert.Equal(
            FsStatus.Exists, (await fs.MakeDirectoryAsync(NodeIds.RootId, "dir", Octal("755"), Caller)).Status);

        Assert.Equal(["dir"], Directory.EnumerateFileSystemEntries(outside).Select(Path.GetFileName));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(outside, "dir")));
        Assert.Equal(0, fs.Descriptors.Count);
    }

    [Fact]
    public async Task RemovalsNeverFollowASymlinkTheHostSwapsIn()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "file"), "ours");
        t.Sub("tree", "dir");
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "file"), "host");
        t.Sub("outside", "dir");
        using var fs = OpenTree(root);
        fs.BeforeChange = path =>
        {
            if (Directory.Exists(path))
                Directory.Delete(path);
            else
                File.Delete(path);
            File.CreateSymbolicLink(path, Path.Combine(outside, Path.GetFileName(path)));
            return ValueTask.CompletedTask;
        };

        await fs.RemoveAsync(NodeIds.RootId, "file", Caller);
        await fs.RemoveDirectoryAsync(NodeIds.RootId, "dir", Caller);

        Assert.Equal("host", File.ReadAllText(Path.Combine(outside, "file")));
        Assert.True(Directory.Exists(Path.Combine(outside, "dir")));
    }

    [Fact]
    public async Task EveryChangeWaitsWhileTheGateIsHeldExclusive_AndASymlinkWhileItsHeldShared()
    {
        using var t = new TempDir();
        var (fs, changes) = await ChangesAsync(t);
        using var _ = fs;

        foreach (var (_, change) in changes)
        {
            var gate = await fs.Gate.ExclusiveAsync();
            await AssertWaitsAsync(change, gate.Dispose);
        }

        var shared = await fs.Gate.SharedAsync();
        await AssertWaitsAsync(
            async () => Assert.Equal(
                FsStatus.Ok, (await fs.MakeSymlinkAsync(NodeIds.RootId, "another", "x", Caller)).Status),
            shared.Dispose);
    }

    [Fact]
    public async Task EveryChangeWaitsForTheStripesOfThePathsItUses()
    {
        using var t = new TempDir();
        var (fs, changes) = await ChangesAsync(t);
        using var _ = fs;

        foreach (var (paths, change) in changes)
        {
            // Each stripe alone holds the change back; a fresh export per stripe would only repeat the setup.
            foreach (var path in paths[..^1])
            {
                var stripe = await fs.Locks.LockAsync(path);
                var running = Task.Run(change, TestContext.Current.CancellationToken);
                await Task.Delay(50, TestContext.Current.CancellationToken);
                Assert.False(running.IsCompleted);
                stripe.Dispose();
                await running.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                await UndoAsync(fs);
            }

            var last = await fs.Locks.LockAsync(paths[^1]);
            await AssertWaitsAsync(change, last.Dispose);
            await UndoAsync(fs);
        }
    }

    /// <summary>Opens a working tree and lists each change with the paths whose stripes it takes.</summary>
    private static async Task<(ExportFileSystem Fs, List<(string[] Paths, Func<Task> Run)> Changes)> ChangesAsync(
        TempDir t)
    {
        var root = t.Sub("tree");
        var file = Path.Combine(root, "file");
        File.WriteAllText(file, "ours");
        var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "file");
        List<(string[], Func<Task>)> changes =
        [
            ([file], async () => Assert.Equal(
                FsStatus.Ok, (await fs.SetAttrAsync(id, new(MTime: Then), Caller)).Status)),
            ([file], async () => Assert.Equal(FsStatus.Ok, (await WriteAsync(fs, id, 0, "OURS")).Status)),
            ([root, Path.Combine(root, "new")], async () => Assert.Equal(
                FsStatus.Ok, (await fs.CreateAsync(NodeIds.RootId, "new", Octal("644"), Caller)).Status)),
            ([root, Path.Combine(root, "made")], async () => Assert.Equal(
                FsStatus.Ok, (await fs.MakeDirectoryAsync(NodeIds.RootId, "made", Octal("755"), Caller)).Status)),
            ([root, Path.Combine(root, "gone")], async () =>
            {
                File.WriteAllText(Path.Combine(root, "gone"), "");
                Assert.Equal(FsStatus.Ok, (await fs.RemoveAsync(NodeIds.RootId, "gone", Caller)).Status);
            }),
            ([root, Path.Combine(root, "empty")], async () =>
            {
                Directory.CreateDirectory(Path.Combine(root, "empty"));
                Assert.Equal(FsStatus.Ok, (await fs.RemoveDirectoryAsync(NodeIds.RootId, "empty", Caller)).Status);
            }),
            ([root, Path.Combine(root, "link")], async () => Assert.Equal(
                FsStatus.Ok, (await fs.MakeSymlinkAsync(NodeIds.RootId, "link", "x", Caller)).Status)),
        ];
        return (fs, changes);
    }

    /// <summary>Removes what the listed changes made, so each can run again.</summary>
    private static async Task UndoAsync(ExportFileSystem fs)
    {
        foreach (var name in new[] { "new", "link" })
            await fs.RemoveAsync(NodeIds.RootId, name, Caller);
        await fs.RemoveDirectoryAsync(NodeIds.RootId, "made", Caller);
    }

    [Fact]
    public async Task AChangeHoldsTheGateAndItsStripesUntilItIsMade()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var head = Path.Combine(root, "HEAD");
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "HEAD");
        var cancellation = TestContext.Current.CancellationToken;
        var changing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fs.BeforeChange = async _ =>
        {
            changing.TrySetResult();
            await release.Task;
        };

        var writing = Task.Run(async () => await WriteAsync(fs, id, 0, "ref: refs/heads/next\n"), cancellation);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
        var exclusive = fs.Gate.ExclusiveAsync().AsTask();
        var stripe = fs.Locks.LockAsync(head).AsTask();
        try
        {
            await Task.Delay(200, cancellation);
            Assert.False(exclusive.IsCompleted);
            Assert.False(stripe.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(new WriteResult(FsStatus.Ok, 21), await writing.WaitAsync(TimeSpan.FromSeconds(30), cancellation));
        (await stripe.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Dispose();
        (await exclusive.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Dispose();
    }

    [Fact]
    public async Task ChangesReadsAndRenameResolutionsRunTogetherWithoutDeadlock()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        t.Sub("tree", "a");
        t.Sub("tree", "b");
        using var fs = OpenTree(root);
        var a = await IdOfAsync(fs, "a");
        var b = await IdOfAsync(fs, "b");
        var cancellation = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        stop.CancelAfter(TimeSpan.FromSeconds(1));
        var operations = 0;

        async Task RunAsync(int worker)
        {
            var random = new Random(worker);
            var buffer = new byte[16];
            while (!stop.IsCancellationRequested)
            {
                var (directory, other) = random.Next(2) == 0 ? (a, b) : (b, a);
                var name = "n" + random.Next(4);
                switch (random.Next(8))
                {
                    case 0:
                        var created = await fs.CreateAsync(directory, name, Octal("644"), Caller);
                        if (created.Status == FsStatus.Ok)
                            await fs.WriteAsync(created.Attributes.Id, 0, "data"u8.ToArray());
                        break;
                    case 1:
                        await fs.RemoveAsync(directory, name, Caller);
                        break;
                    case 2:
                        await fs.MakeDirectoryAsync(directory, name, Octal("755"), Caller);
                        break;
                    case 3:
                        await fs.RemoveDirectoryAsync(directory, name, Caller);
                        break;
                    case 4:
                        var found = await fs.LookupAsync(directory, name, Caller);
                        if (found.Status == FsStatus.Ok && found.Value.Type == FsNodeType.File)
                        {
                            await fs.SetAttrAsync(found.Value.Id, new(Size: 2, MTime: Then), Caller);
                            await fs.ReadAsync(found.Value.Id, 0, buffer);
                        }
                        break;
                    case 5:
                        await fs.MakeSymlinkAsync(directory, name, "x", Caller);
                        break;
                    case 6:
                        using (await fs.Gate.SharedAsync())
                            (await fs.ResolveRenameLockedAsync(directory, name, other, name, Caller)).Locks.Dispose();
                        break;
                    default:
                        await fs.ReadDirAsync(directory, 0, 10, Caller);
                        break;
                }

                Interlocked.Increment(ref operations);
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() => RunAsync(worker), cancellation)))
            .WaitAsync(TimeSpan.FromSeconds(30), cancellation);

        Assert.True(operations > 100);
    }

    /// <summary>Starts an operation, checks it waits, then releases what it waits for and lets it finish.</summary>
    private static async Task AssertWaitsAsync(Func<Task> operation, Action release)
    {
        var running = Task.Run(operation, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);

        release();
        await running.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    /// <summary>Makes a FIFO, which .NET has no call for.</summary>
    private static void MakeFifo(string path)
    {
        using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [path])) ?? throw new IOException("no mkfifo");
        mkfifo.WaitForExit();
        Assert.Equal(0, mkfifo.ExitCode);
    }
}

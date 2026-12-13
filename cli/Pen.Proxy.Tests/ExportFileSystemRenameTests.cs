using System.Buffers.Binary;
using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Shared.Git;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class ExportFileSystemRenameTests
{
    private static readonly FsCaller Caller = new(1234, 5678);

    /// <summary>The loose object every hand-made git dir holds, as it existed before the export was opened.</summary>
    private const string ExistingObject = "objects/01/23456789abcdef0123456789abcdef012345";

    private static uint Octal(string mode) => Convert.ToUInt32(mode, 8);

    /// <summary>Lays out a git dir by hand: HEAD, config, an index, objects, a ref and a submodule's git dir.</summary>
    private static string MakeGitDir(TempDir t)
    {
        var root = t.Sub("repo.git");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(root, "config"), "[core]\n");
        File.WriteAllText(Path.Combine(root, "index"), "DIRC");
        t.Sub("repo.git", "objects", "01");
        File.WriteAllText(Path.Combine(root, ExistingObject), "trusted");
        File.SetUnixFileMode(Path.Combine(root, ExistingObject), (UnixFileMode)Octal("444"));
        t.Sub("repo.git", "objects", "info");
        File.WriteAllText(Path.Combine(root, "objects", "info", "commit-graph"), "graph");
        File.WriteAllText(Path.Combine(t.Sub("repo.git", "refs", "heads"), "main"), "1111\n");
        t.Sub("repo.git", "refs", "tags");
        t.Sub("repo.git", "rebase-merge");
        t.Sub("repo.git", "sequencer");
        var sub = t.Sub("repo.git", "modules", "sub");
        File.WriteAllText(Path.Combine(sub, "HEAD"), "ref: refs/heads/main\n");
        t.Sub("repo.git", "modules", "sub", "objects");
        t.Sub("repo.git", "modules", "sub", "refs");
        return root;
    }

    /// <summary>
    /// Makes a repo with git in <paramref name="format"/>, whose index holds <paramref name="gitlinks"/>, and a
    /// submodule's git dir under modules/sub whose index holds <paramref name="submoduleGitlinks"/>.
    /// </summary>
    /// <returns>The repo's git dir.</returns>
    private static string MakeRepo(
        TempDir t, string format, string[] gitlinks, string[]? submoduleGitlinks = null)
    {
        var work = t.Sub("work");
        Git.Run(work, "init", "-q", $"--object-format={format}");
        var gitDir = Path.Combine(work, ".git");
        File.WriteAllBytes(Path.Combine(gitDir, "index"), IndexWith(t, format, 2, gitlinks));
        if (submoduleGitlinks is not null)
        {
            var sub = Path.Combine(gitDir, "modules", "sub");
            Git.Run(work, "init", "-q", "--bare", $"--object-format={format}", sub);
            File.WriteAllBytes(Path.Combine(sub, "index"), IndexWith(t, format, 2, submoduleGitlinks));
        }
        return gitDir;
    }

    /// <summary>Has git write an index in <paramref name="version"/> holding files and gitlinks.</summary>
    /// <param name="t">The temporary directory a scratch repo goes in.</param>
    /// <param name="format">The object format, as git init's --object-format takes it.</param>
    /// <param name="version">The index version.</param>
    /// <param name="gitlinks">Submodule paths to add as gitlinks.</param>
    /// <param name="skipWorktree">
    /// Whether to mark the files skip-worktree, which needs version 3 or 4. Version 3 always does: git writes an index
    /// with no extended flags as version 2.
    /// </param>
    private static byte[] IndexWith(TempDir t, string format, int version, string[] gitlinks, bool skipWorktree = false)
    {
        var repo = t.Sub("scratch-" + Guid.NewGuid().ToString("N"));
        Git.Run(repo, "init", "-q", $"--object-format={format}");
        var blob = Git.Run(repo, "hash-object", "-w", "/dev/null").Trim();
        string[] files = ["a", "dir/b", "dir/sub/c", "src/part/file.cs", "z"];
        List<string> add = ["update-index", "--add"];
        foreach (var file in files)
            add.AddRange(["--cacheinfo", $"100644,{blob},{file}"]);
        foreach (var gitlink in gitlinks)
            add.AddRange(["--cacheinfo", $"160000,{blob},{gitlink}"]);
        Git.Run(repo, [.. add]);
        if (skipWorktree || version == 3)
            Git.Run(repo, ["update-index", "--skip-worktree", .. files]);
        Git.Run(repo, "update-index", "--index-version", version.ToString());
        var index = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
        Assert.Equal((uint)version, BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(4)));
        return index;
    }

    private static ExportFileSystem OpenGitDir(string root, int? maxIndexSize = null)
    {
        var options = new GitFilterOptions();
        if (maxIndexSize is { } size)
            options.MaxIndexSize = size;
        return GitFilterTesting.Open(root, GitFilterTesting.ForGitDir(root), options);
    }

    private static ExportFileSystem OpenTree(string root) => GitFilterTesting.Open(root, Policy.ForWorkingTree());

    /// <summary>Looks a path up from the root, one name at a time; "" is the root.</summary>
    private static async Task<ulong> IdOfAsync(ExportFileSystem fs, string relative)
    {
        var id = NodeIds.RootId;
        if (relative.Length == 0)
            return id;
        foreach (var name in relative.Split('/'))
        {
            var found = await fs.LookupAsync(id, name, Caller);
            Assert.Equal(FsStatus.Ok, found.Status);
            id = found.Value.Id;
        }
        return id;
    }

    /// <summary>Creates a file through the server and writes it, in pieces no larger than a write takes.</summary>
    /// <returns>The new file's ID.</returns>
    private static async Task<ulong> CreateAsync(ExportFileSystem fs, string relative, byte[] content)
    {
        var directory = await IdOfAsync(fs, Path.GetDirectoryName(relative) ?? "");
        var created = await fs.CreateAsync(directory, Path.GetFileName(relative), Octal("644"), Caller);
        Assert.Equal(FsStatus.Ok, created.Status);
        for (var offset = 0; offset < content.Length; offset += ExportFileSystem.MaxWriteCount)
        {
            var piece = content.AsMemory(offset, Math.Min(ExportFileSystem.MaxWriteCount, content.Length - offset));
            Assert.Equal(FsStatus.Ok, (await fs.WriteAsync(created.Attributes.Id, offset, piece)).Status);
        }
        return created.Attributes.Id;
    }

    private static Task<ulong> CreateAsync(ExportFileSystem fs, string relative, string content) =>
        CreateAsync(fs, relative, Encoding.UTF8.GetBytes(content));

    /// <summary>Renames one path in the export to another, through the server.</summary>
    private static async Task<FsChange> RenameAsync(ExportFileSystem fs, string from, string to)
    {
        var fromDirectory = await IdOfAsync(fs, Path.GetDirectoryName(from) ?? "");
        var toDirectory = await IdOfAsync(fs, Path.GetDirectoryName(to) ?? "");
        return await fs.RenameAsync(fromDirectory, Path.GetFileName(from), toDirectory, Path.GetFileName(to), Caller);
    }

    /// <summary>Creates a file with some content and renames it onto a path, as Git puts a lock file in place.
    /// </summary>
    private static async Task<FsChange> PutAsync(ExportFileSystem fs, string from, string to, byte[] content)
    {
        await CreateAsync(fs, from, content);
        return await RenameAsync(fs, from, to);
    }

    private static Task<FsChange> PutAsync(ExportFileSystem fs, string from, string to, string content) =>
        PutAsync(fs, from, to, Encoding.UTF8.GetBytes(content));

    private static void AssertRefused(FsChange change, string path)
    {
        Assert.Equal(FsStatus.Refused, change.Status);
        Assert.Equal(path, change.Refusal?.Path);
        Assert.False(string.IsNullOrEmpty(change.Refusal?.Reason));
    }

    // The index check

    [Theory]
    [InlineData("sha1", 2, false)]
    [InlineData("sha1", 3, true)]
    [InlineData("sha1", 4, false)]
    [InlineData("sha1", 4, true)]
    [InlineData("sha256", 2, false)]
    [InlineData("sha256", 3, true)]
    [InlineData("sha256", 4, false)]
    [InlineData("sha256", 4, true)]
    public async Task AnIndexWhoseGitlinksTheIndexHasReplacesIt(string format, int version, bool skipWorktree)
    {
        using var t = new TempDir();
        string[] gitlinks = ["mod", "vendor/lib", "src/part/mod"];
        var root = MakeRepo(t, format, gitlinks);
        using var fs = OpenGitDir(root);
        var index = IndexWith(t, format, version, gitlinks, skipWorktree);

        var change = await PutAsync(fs, "index.lock", "index", index);

        Assert.Equal(FsStatus.Ok, change.Status);
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(root, "index")));
        Assert.False(File.Exists(Path.Combine(root, "index.lock")));
        Assert.Equal(change.Attributes.Id, await IdOfAsync(fs, "index"));
    }

    [Theory]
    [InlineData("sha1", 2)]
    [InlineData("sha1", 3)]
    [InlineData("sha1", 4)]
    [InlineData("sha256", 2)]
    [InlineData("sha256", 4)]
    public async Task AnIndexAddingAGitlinkIsRefused(string format, int version)
    {
        using var t = new TempDir();
        var root = MakeRepo(t, format, ["mod"]);
        var before = File.ReadAllBytes(Path.Combine(root, "index"));
        using var fs = OpenGitDir(root);

        // Version 4 compresses "mod-evil" against "mod" before it.
        var change = await PutAsync(fs, "index.lock", "index", IndexWith(t, format, version, ["mod", "mod-evil"]));

        AssertRefused(change, "index");
        Assert.Contains("mod-evil", change.Refusal?.Reason);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(root, "index")));
        Assert.True(File.Exists(Path.Combine(root, "index.lock")));
    }

    [Fact]
    public async Task AGitlinkMovedToAnotherPathIsRefused()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["mod"]);
        using var fs = OpenGitDir(root);

        AssertRefused(await PutAsync(fs, "index.lock", "index", IndexWith(t, "sha1", 2, ["mod2"])), "index");
        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "next-index-1", "index", IndexWith(t, "sha1", 2, []))).Status);
    }

    [Fact]
    public async Task AGitlinkTheHostRemovedSinceTheExportOpenedMayComeBack()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["mod"]);
        using var fs = OpenGitDir(root);
        File.WriteAllBytes(Path.Combine(root, "index"), IndexWith(t, "sha1", 3, []));

        var change = await PutAsync(fs, "index.lock", "index", IndexWith(t, "sha1", 2, ["mod"]));

        Assert.Equal(FsStatus.Ok, change.Status);
    }

    [Fact]
    public async Task AGitlinkTheAgentRemovedMayComeBack()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["mod"]);
        using var fs = OpenGitDir(root);

        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "index.lock", "index", IndexWith(t, "sha1", 2, []))).Status);
        Assert.Equal(
            FsStatus.Ok, (await PutAsync(fs, "index.lock", "index", IndexWith(t, "sha1", 2, ["mod"]))).Status);
    }

    [Fact]
    public async Task AGitlinkTheHostAddedSinceTheExportOpenedIsKept()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", []);
        using var fs = OpenGitDir(root);
        AssertRefused(await PutAsync(fs, "index.lock", "index", IndexWith(t, "sha1", 2, ["late"])), "index");

        File.WriteAllBytes(Path.Combine(root, "index"), IndexWith(t, "sha1", 4, ["late"]));

        Assert.Equal(FsStatus.Ok, (await RenameAsync(fs, "index.lock", "index")).Status);
    }

    [Fact]
    public async Task TheIndexBeingReplacedIsReadAgainWhenItsTimeChanges_ThoughItsSizeDoesnt()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["aa"]);
        var path = Path.Combine(root, "index");
        var started = File.GetLastWriteTimeUtc(path);
        using var fs = OpenGitDir(root);
        var bb = IndexWith(t, "sha1", 2, ["bb"]);
        Assert.Equal(new FileInfo(path).Length, bb.Length);

        // Written in place, so the file keeps its device and inode too.
        File.WriteAllBytes(path, bb);
        File.SetLastWriteTimeUtc(path, started.AddSeconds(10));

        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "index.lock", "index", bb)).Status);
    }

    [Fact]
    public async Task TheIndexBeingReplacedIsReadAgainWhenItsSizeChanges_ThoughItsTimeDoesnt()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["aa"]);
        var path = Path.Combine(root, "index");
        var started = File.GetLastWriteTimeUtc(path);
        using var fs = OpenGitDir(root);
        var longer = IndexWith(t, "sha1", 2, ["a-gitlink-with-a-longer-name"]);
        Assert.NotEqual(new FileInfo(path).Length, longer.Length);

        File.WriteAllBytes(path, longer);
        File.SetLastWriteTimeUtc(path, started);

        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "index.lock", "index", longer)).Status);
    }

    [Fact]
    public async Task TheIndexBeingReplacedIsntReadAgainWhileItsSizeAndTimeStay()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["aa"]);
        var path = Path.Combine(root, "index");
        var started = File.GetLastWriteTimeUtc(path);
        using var fs = OpenGitDir(root);
        var bb = IndexWith(t, "sha1", 2, ["bb"]);

        // Git never writes an index in place; this one keeps everything the gitlinks read from it are kept by.
        File.WriteAllBytes(path, bb);
        File.SetLastWriteTimeUtc(path, started);

        AssertRefused(await PutAsync(fs, "index.lock", "index", bb), "index");
    }

    [Theory]
    [InlineData("")]
    [InlineData("DIRC")]
    [InlineData("not an index at all, but long enough to hold a header and a checksum")]
    public async Task WhatIsntAnIndexIsRefused(string content)
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", []);
        using var fs = OpenGitDir(root);

        AssertRefused(await PutAsync(fs, "index.lock", "index", content), "index");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(100)]
    public async Task ATruncatedIndexIsRefused(int cut)
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["mod"]);
        using var fs = OpenGitDir(root);
        var index = IndexWith(t, "sha1", 2, ["mod"]);

        AssertRefused(await PutAsync(fs, "index.lock", "index", index[..^cut]), "index");
    }

    [Fact]
    public async Task AnIndexWithAnotherVersionOrFormatIsRefused()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha256", []);
        using var fs = OpenGitDir(root);
        var index = IndexWith(t, "sha256", 2, []);
        BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(4), 5);

        AssertRefused(await PutAsync(fs, "index.lock", "index", index), "index");
        AssertRefused(await PutAsync(fs, "next-index-1", "index", IndexWith(t, "sha1", 2, [])), "index");
    }

    [Fact]
    public async Task SparseDirectoryEntriesAndSplitIndexesAreRefused()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", []);
        using var fs = OpenGitDir(root);

        // A sparse index's directory entry, which git expands from a tree it reads, gitlinks included.
        var header = new byte[12];
        "DIRC"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), 1);
        var entry = new byte[64 + 8];
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(24), 0x4000);
        BinaryPrimitives.WriteUInt16BigEndian(entry.AsSpan(60), 4);
        "dir/"u8.CopyTo(entry.AsSpan(62));
        byte[] sparse = [.. header, .. entry, .. new byte[20]];
        AssertRefused(await PutAsync(fs, "index.lock", "index", sparse), "index");

        var repo = t.Sub("split");
        Git.Run(repo, "init", "-q");
        Git.Run(repo, "-c", "core.splitIndex=true", "update-index", "--split-index");
        var split = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
        AssertRefused(await PutAsync(fs, "next-index-2", "index", split), "index");
    }

    [Fact]
    public async Task AnIndexIsRefusedWhenTheRepoFormatCantBeTold()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", []);
        File.WriteAllText(
            Path.Combine(root, "config"),
            "[core]\n\trepositoryformatversion = 1\n[extensions]\n\tobjectformat = md5\n");
        using var fs = OpenGitDir(root);

        AssertRefused(await PutAsync(fs, "index.lock", "index", IndexWith(t, "sha1", 2, [])), "index");
    }

    [Fact]
    public async Task AnIndexLargerThanTheLimitIsRefused()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", []);
        using var fs = OpenGitDir(root, maxIndexSize: 1 << 20);
        var index = IndexWith(t, "sha1", 2, []);
        byte[] large = [.. index, .. new byte[(1 << 20) + 1 - index.Length]];

        AssertRefused(await PutAsync(fs, "index.lock", "index", large), "index");
    }

    [Fact]
    public async Task ASubmodulesIndexIsCheckedAgainstItsOwnGitlinks()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["mod"], submoduleGitlinks: ["inner"]);
        using var fs = OpenGitDir(root);

        AssertRefused(
            await PutAsync(fs, "modules/sub/index.lock", "modules/sub/index", IndexWith(t, "sha1", 2, ["mod"])),
            "modules/sub/index");
        AssertRefused(await PutAsync(fs, "index.lock", "index", IndexWith(t, "sha1", 2, ["inner"])), "index");
        Assert.Equal(
            FsStatus.Ok,
            (await PutAsync(fs, "modules/sub/next-index-1", "modules/sub/index", IndexWith(t, "sha1", 3, ["inner"])))
                .Status);
    }

    [Fact]
    public async Task AnIndexMovedAwayAndBackIsCheckedAgain()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", []);
        using var fs = OpenGitDir(root);
        File.WriteAllBytes(Path.Combine(root, "index"), IndexWith(t, "sha1", 2, ["late"]));

        Assert.Equal(FsStatus.Ok, (await RenameAsync(fs, "index", "index.stash.1")).Status);

        // With no index in place, only the first index's gitlinks are let through.
        AssertRefused(await RenameAsync(fs, "index.stash.1", "index"), "index");
    }

    // Snapshots

    [Fact]
    public async Task ACheckedIndexIsItsNewSnapshot_AndTheOneItReplacedIsServedWhileLookedUp()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["mod"]);
        var before = File.ReadAllBytes(Path.Combine(root, "index"));
        using var fs = OpenGitDir(root);
        var old = await IdOfAsync(fs, "index");
        var index = IndexWith(t, "sha1", 4, ["mod"]);
        var lockId = await CreateAsync(fs, "index.lock", index);

        var change = await RenameAsync(fs, "index.lock", "index");

        Assert.Equal(FsStatus.Ok, change.Status);
        var id = change.Attributes.Id;
        Assert.NotEqual(lockId, id);
        Assert.NotEqual(old, id);
        Assert.Equal(id, await IdOfAsync(fs, "index"));
        Assert.Equal(index, await ReadAllAsync(fs, id));
        Assert.Equal(before, await ReadAllAsync(fs, old));
        Assert.Equal(before.Length, (await fs.GetAttrAsync(old, Caller)).Value.Size);
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(lockId, Caller)).Status);

        fs.Forget(old, 1);

        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(old, Caller)).Status);
        Assert.Equal(FileSnapshots.RoomFor(Path.Join(fs.Root, "index"), index.Length), fs.Snapshots.HeldBytes);
    }

    [Fact]
    public async Task AReplacedVersionNothingHoldsIsForgotten_AndAFirstIndexReplacesNone()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", []);
        File.Delete(Path.Combine(root, "index"));
        using var fs = OpenGitDir(root);

        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "index.lock", "index", IndexWith(t, "sha1", 2, []))).Status);
        var first = await IdOfAsync(fs, "index");
        fs.Forget(first, 1);
        var second = IndexWith(t, "sha1", 3, []);
        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "index.lock", "index", second)).Status);

        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(first, Caller)).Status);
        Assert.Equal(
            (1, FileSnapshots.RoomFor(Path.Join(fs.Root, "index"), second.Length)),
            (fs.Snapshots.Count, fs.Snapshots.HeldBytes));
    }

    [Fact]
    public async Task OtherRenamesMoveTheirId_AndRetireTheSnapshotTheyReplace()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var head = await IdOfAsync(fs, "HEAD");
        var id = await CreateAsync(fs, "HEAD.lock", "ref: refs/heads/next\n");

        var change = await RenameAsync(fs, "HEAD.lock", "HEAD");

        Assert.Equal((FsStatus.Ok, id), (change.Status, change.Attributes.Id));
        Assert.Equal(0, fs.Snapshots.Count);
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(head, Caller)).Status);

        // The ID the create's reply handed out was read from the host, so the version a lookup takes gets its own.
        var version = await IdOfAsync(fs, "HEAD");
        Assert.NotEqual(id, version);
        Assert.Equal("ref: refs/heads/next\n"u8.ToArray(), await ReadAllAsync(fs, version));
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(id, Caller)).Status);
    }

    private static async Task<byte[]> ReadAllAsync(ExportFileSystem fs, ulong id)
    {
        var buffer = new byte[ExportFileSystem.MaxReadCount];
        var read = await fs.ReadAsync(id, 0, buffer);
        Assert.Equal((FsStatus.Ok, true), (read.Status, read.IsEndOfFile));
        return buffer[..read.Count];
    }

    // Content rules and the policy

    [Theory]
    [InlineData("HEAD.lock", "HEAD", "$(touch /tmp/pwned)\n")]
    [InlineData("rebase-merge/todo.new", "rebase-merge/git-rebase-todo", "pick 1 a\nexec touch /tmp/pwned\n")]
    [InlineData("rebase-merge/done.new", "rebase-merge/done", "x touch /tmp/pwned\n")]
    [InlineData("rebase-merge/strategy.new", "rebase-merge/strategy", "evil\n")]
    [InlineData("rebase-merge/head-name.new", "rebase-merge/head-name", "$(evil)\n")]
    [InlineData("rebase-merge/msgnum.new", "rebase-merge/msgnum", "1; evil\n")]
    [InlineData("sequencer/opts.lock", "sequencer/opts", "[options]\n\tstrategy = evil\n")]
    [InlineData("modules/sub/HEAD.lock", "modules/sub/HEAD", "garbage\n")]
    public async Task ContentRulesApplyToWhatARenamePutsInPlace(string from, string to, string content)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var target = Path.Combine(root, to);
        var before = File.Exists(target) ? File.ReadAllText(target) : null;
        using var fs = OpenGitDir(root);

        AssertRefused(await PutAsync(fs, from, to, content), to);

        Assert.Equal(before, File.Exists(target) ? File.ReadAllText(target) : null);
    }

    [Theory]
    [InlineData("HEAD.lock", "HEAD", "ref: refs/heads/next\n")]
    [InlineData("rebase-merge/todo.new", "rebase-merge/git-rebase-todo", "pick 1 a\nreword 2 b\n")]
    [InlineData("rebase-merge/head-name.new", "rebase-merge/head-name", "refs/heads/topic\n")]
    [InlineData("sequencer/opts.lock", "sequencer/opts", "[options]\n\tstrategy = ort\n")]
    [InlineData("modules/sub/HEAD.lock", "modules/sub/HEAD", "0123456789abcdef0123456789abcdef01234567\n")]
    [InlineData("refs/heads/main.lock", "refs/heads/main", "anything a ref holds\n")]
    public async Task WhatTheRulesAllowIsPutInPlace(string from, string to, string content)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);

        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, from, to, content)).Status);

        Assert.Equal(content, File.ReadAllText(Path.Combine(root, to)));
    }

    [Fact]
    public async Task AFileTooLargeForItsContentRuleIsRefused()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var content = "ref: refs/heads/" + new string('x', GitDirFiles.MaxLength) + "\n";

        AssertRefused(await PutAsync(fs, "HEAD.lock", "HEAD", content), "HEAD");
    }

    [Theory]
    [InlineData("config")]
    [InlineData("hooks/pre-commit")]
    [InlineData("info/exclude")]
    [InlineData("objects/info/alternates")]
    [InlineData("head")]
    [InlineData("Head")]
    [InlineData("refs/heads/.hidden")]
    [InlineData("refs/heads/x/objects")]
    [InlineData("modules/sub/config")]
    public async Task RenamesOntoWhatThePolicyRefusesAreRefused(string to)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        t.Sub("repo.git", "hooks");
        t.Sub("repo.git", "info");
        t.Sub("repo.git", "refs", "heads", "x");
        using var fs = OpenGitDir(root);
        var entries = Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order().ToList();

        AssertRefused(await PutAsync(fs, "refs/heads/new", to, "ref: refs/heads/main\n"), to);

        entries.Add(Path.Combine(root, "refs", "heads", "new"));
        Assert.Equal(entries.Order(), Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public async Task AGitDirsHeadCanBeReplacedButNotMovedAway()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);

        AssertRefused(await RenameAsync(fs, "HEAD", "ORIG_HEAD"), "ORIG_HEAD");
        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "HEAD.lock", "HEAD", "ref: refs/heads/x\n")).Status);
    }

    // Objects

    [Fact]
    public async Task ARenameOntoAnObjectThatExistedIsRefusedAsExisting()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);

        var change = await PutAsync(fs, "objects/01/tmp_obj_1", ExistingObject, "forged");

        Assert.Equal(FsStatus.Exists, change.Status);
        Assert.Equal(ExistingObject, change.Refusal?.Path);
        Assert.False(string.IsNullOrEmpty(change.Refusal?.Reason));

        Assert.Equal("trusted", File.ReadAllText(Path.Combine(root, ExistingObject)));
    }

    [Fact]
    public async Task AnObjectRemovedCantBeReplacedByARename_InAnySpelling()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        Assert.Equal(
            FsStatus.Ok,
            (await fs.RemoveAsync(await IdOfAsync(fs, "objects/01"), Path.GetFileName(ExistingObject), Caller)).Status);

        AssertRefused(await PutAsync(fs, "objects/01/tmp_obj_1", ExistingObject, "forged"), ExistingObject);
        var upper = "objects/01/" + Path.GetFileName(ExistingObject).ToUpperInvariant();
        AssertRefused(await RenameAsync(fs, "objects/01/tmp_obj_1", upper), upper);
        Assert.False(File.Exists(Path.Combine(root, ExistingObject)));
    }

    [Fact]
    public async Task AnObjectMovedAwayIsRetired_AndStaysImmutableWhereItWent()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        const string Moved = "objects/01/moved";

        Assert.Equal(FsStatus.Ok, (await RenameAsync(fs, ExistingObject, Moved)).Status);

        AssertRefused(await PutAsync(fs, "objects/01/tmp_obj_1", ExistingObject, "forged"), ExistingObject);
        AssertRefused(await RenameAsync(fs, Moved, ExistingObject), ExistingObject);
        AssertRefused(await RenameAsync(fs, Moved, "ORIG_HEAD"), "ORIG_HEAD");
        var write = await fs.WriteAsync(await IdOfAsync(fs, Moved), 0, "forged"u8.ToArray());
        Assert.Equal(FsStatus.Refused, write.Status);
        Assert.Equal("trusted", File.ReadAllText(Path.Combine(root, Moved)));
    }

    [Theory]
    [InlineData(ExistingObject, "ORIG_HEAD")]
    [InlineData(ExistingObject, "modules/sub/ORIG_HEAD")]
    [InlineData("objects/info/commit-graph", "MERGE_MSG")]
    public async Task AFileInObjectsTheServerDidntCreateCantBeMovedOutOfObjects(string from, string to)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var content = File.ReadAllText(Path.Combine(root, from));

        AssertRefused(await RenameAsync(fs, from, to), to);

        Assert.Equal(content, File.ReadAllText(Path.Combine(root, from)));
        Assert.False(File.Exists(Path.Combine(root, to)));
    }

    [Fact]
    public async Task AnObjectHardLinkedFromAnotherRepoCantBeChangedThroughTheExport()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);

        // A local clone hard-links its objects to the repo it was cloned from.
        var otherRepos = Path.Combine(t.Sub("other.git", "objects", "01"), Path.GetFileName(ExistingObject));
        File.CreateHardLink(otherRepos, Path.Combine(root, ExistingObject));
        using var fs = OpenGitDir(root);

        var rename = await RenameAsync(fs, ExistingObject, "ORIG_HEAD");
        var name = rename.Status == FsStatus.Ok ? "ORIG_HEAD" : ExistingObject;
        var write = await fs.WriteAsync(await IdOfAsync(fs, name), 0, "forged"u8.ToArray());

        Assert.Equal("trusted", File.ReadAllText(otherRepos));
        Assert.Equal(FsStatus.Refused, write.Status);
        AssertRefused(rename, "ORIG_HEAD");
    }

    [Fact]
    public async Task AnObjectTheServerCreatedStaysWritableOnceInPlace_AndCanBeReplaced()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        const string Name = "objects/01/fedcba9876543210fedcba9876543210fedcba";

        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "objects/01/tmp_obj_1", Name, "new")).Status);
        Assert.Equal(FsStatus.Ok, (await fs.WriteAsync(await IdOfAsync(fs, Name), 0, "NEW"u8.ToArray())).Status);
        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, "objects/01/tmp_obj_2", Name, "again")).Status);

        Assert.Equal("again", File.ReadAllText(Path.Combine(root, Name)));
    }

    [Fact]
    public async Task FilesInObjectsOtherThanLooseObjectsMayBeReplaced_RemovedOrNot()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        const string Graph = "objects/info/commit-graph";

        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, Graph + ".lock", Graph, "rewritten")).Status);
        Assert.Equal(
            FsStatus.Ok, (await fs.RemoveAsync(await IdOfAsync(fs, "objects/info"), "commit-graph", Caller)).Status);
        Assert.Equal(FsStatus.Ok, (await PutAsync(fs, Graph + ".lock", Graph, "again")).Status);
    }

    [Fact]
    public async Task OnlyLooseObjectsPathsAreRetired_SoOtherFilesInObjectsMayBeCreatedAgain()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        File.WriteAllText(Path.Combine(t.Sub("repo.git", "objects", "pack"), "pack-1.pack"), "pack");
        using var fs = OpenGitDir(root);
        const string Graph = "objects/info/commit-graph";
        const string Pack = "objects/pack/pack-1.pack";

        Assert.Equal(FsStatus.Ok, (await RenameAsync(fs, Graph, Graph + "-old")).Status);
        Assert.Equal(
            FsStatus.Ok, (await fs.RemoveAsync(await IdOfAsync(fs, "objects/pack"), "pack-1.pack", Caller)).Status);

        await CreateAsync(fs, Graph, "graph");
        await CreateAsync(fs, Pack, "pack");
        Assert.Equal("pack", File.ReadAllText(Path.Combine(root, Pack)));
    }

    [Fact]
    public async Task OnAFileSystemThatFoldsNames_ARenameOntoAnotherSpellingOfAnObjectIsRefused()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var upper = "objects/01/" + Path.GetFileName(ExistingObject).ToUpperInvariant();
        var folding = new NameFolding();
        folding.Alias(Path.Combine(root, ExistingObject), Path.GetFileName(upper));
        using var fs = GitFilterTesting.OpenFolding(root, GitFilterTesting.ForGitDir(root), folding);

        var change = await PutAsync(fs, "objects/01/tmp_obj_1", upper, "forged");

        Assert.Equal(FsStatus.Exists, change.Status);
        Assert.Equal("trusted", File.ReadAllText(Path.Combine(root, ExistingObject)));
    }

    // Directories, symlinks and IDs

    [Theory]
    [InlineData("refs/tags", "refs/old-tags")]
    [InlineData("rebase-merge", "rebase-apply")]
    [InlineData("objects/01", "objects/02")]
    public async Task DirectoriesInAGitDirArentMoved(string from, string to)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);

        AssertRefused(await RenameAsync(fs, from, to), to);

        Assert.True(Directory.Exists(Path.Combine(root, from)));
    }

    [Fact]
    public async Task SymlinksInAGitDirArentMoved()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        File.CreateSymbolicLink(Path.Combine(root, "refs", "heads", "link"), "/etc/passwd");
        using var fs = OpenGitDir(root);

        AssertRefused(await RenameAsync(fs, "refs/heads/link", "HEAD"), "HEAD");

        Assert.Equal("ref: refs/heads/main\n", File.ReadAllText(Path.Combine(root, "HEAD")));
    }

    [Fact]
    public async Task ADirectoryInAWorkingTreeMovesWithItsIds()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(t.Sub("tree", "a", "inner"), "file"), "ours");
        t.Sub("tree", "b");
        using var fs = OpenTree(root);
        var inner = await IdOfAsync(fs, "a/inner");
        var file = await IdOfAsync(fs, "a/inner/file");

        var change = await RenameAsync(fs, "a", "b/moved");

        Assert.Equal(FsStatus.Ok, change.Status);
        Assert.Equal(inner, await IdOfAsync(fs, "b/moved/inner"));
        Assert.Equal(file, await IdOfAsync(fs, "b/moved/inner/file"));
        Assert.Equal(FsStatus.NotFound, (await fs.LookupAsync(NodeIds.RootId, "a", Caller)).Status);
        var buffer = new byte[8];
        Assert.Equal(4, (await fs.ReadAsync(file, 0, buffer)).Count);
    }

    [Fact]
    public async Task RenamesFollowRenameTwosRulesForDirectories()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        t.Sub("tree", "a", "sub");
        File.WriteAllText(Path.Combine(t.Sub("tree", "full"), "file"), "");
        File.WriteAllText(Path.Combine(root, "file"), "");
        t.Sub("tree", "empty");
        using var fs = OpenTree(root);

        Assert.Equal(FsStatus.Invalid, (await RenameAsync(fs, "a", "a/sub/a")).Status);
        Assert.Equal(FsStatus.Invalid, (await RenameAsync(fs, "a", "a/inside")).Status);
        Assert.Equal(FsStatus.IsDirectory, (await RenameAsync(fs, "file", "empty")).Status);
        Assert.Equal(FsStatus.NotDirectory, (await RenameAsync(fs, "a", "file")).Status);
        Assert.Equal(FsStatus.NotEmpty, (await RenameAsync(fs, "a", "full")).Status);
        Assert.Equal(FsStatus.NotFound, (await fs.RenameAsync(1, "gone", 1, "x", Caller)).Status);
        Assert.Equal(FsStatus.Ok, (await RenameAsync(fs, "a", "empty")).Status);
        Assert.Equal(FsStatus.Ok, (await RenameAsync(fs, "file", "file")).Status);

        Assert.True(Directory.Exists(Path.Combine(root, "empty", "sub")));
        Assert.True(File.Exists(Path.Combine(root, "file")));
    }

    [Fact]
    public async Task NamesThatArentOneWellFormedNameAreInvalid()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "file"), "");
        using var fs = OpenTree(root);

        foreach (var name in new[] { "", ".", "..", "a/b", "a\0b", "\ud800" })
        {
            Assert.Equal(FsStatus.Invalid, (await fs.RenameAsync(1, "file", 1, name, Caller)).Status);
            Assert.Equal(FsStatus.Invalid, (await fs.RenameAsync(1, name, 1, "other", Caller)).Status);
        }
        Assert.True(File.Exists(Path.Combine(root, "file")));
    }

    [Fact]
    public async Task ARenameOntoASymlinkReplacesTheLinkNotWhatItPointsAt()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var outside = Path.Combine(t.Sub("outside"), "file");
        File.WriteAllText(outside, "host");
        File.CreateSymbolicLink(Path.Combine(root, "link"), outside);
        File.WriteAllText(Path.Combine(root, "file"), "ours");
        using var fs = OpenTree(root);

        Assert.Equal(FsStatus.Ok, (await RenameAsync(fs, "file", "link")).Status);
        Assert.Equal(FsStatus.Ok, (await RenameAsync(fs, "link", "moved")).Status);

        Assert.Equal("host", File.ReadAllText(outside));
        Assert.Equal("ours", File.ReadAllText(Path.Combine(root, "moved")));
        Assert.Null(new FileInfo(Path.Combine(root, "moved")).LinkTarget);
    }

    [Fact]
    public async Task AnIdFromAnotherExportIsStale()
    {
        using var t = new TempDir();
        var first = t.Sub("first");
        t.Sub("first", "dir");
        var second = t.Sub("second");
        File.WriteAllText(Path.Combine(second, "file"), "");
        using var one = OpenTree(first);
        using var other = OpenTree(second);
        var directory = await IdOfAsync(one, "dir");

        var change = await other.RenameAsync(NodeIds.RootId, "file", directory, "file", Caller);

        Assert.Equal(FsStatus.Stale, change.Status);
        Assert.True(File.Exists(Path.Combine(second, "file")));
    }

    [Fact]
    public async Task ARenameAcrossGitDirsIsCheckedByItsTarget()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);

        AssertRefused(await PutAsync(fs, "modules/sub/HEAD.lock", "HEAD", "garbage\n"), "HEAD");
        AssertRefused(await RenameAsync(fs, "modules/sub/HEAD.lock", "modules/sub/config"), "modules/sub/config");
        Assert.Equal(
            FsStatus.Ok, (await PutAsync(fs, "refs/heads/next", "modules/sub/HEAD", "ref: refs/heads/x\n")).Status);
    }

    // Locks

    [Fact]
    public async Task ARenameWaitsForTheStripesOfItsSourceTargetAndTargetDirectory_AndTheGate()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        t.Sub("tree", "a");
        t.Sub("tree", "b");
        using var fs = OpenTree(root);
        var a = await IdOfAsync(fs, "a");
        var b = await IdOfAsync(fs, "b");
        string[] stripes = [Path.Combine(root, "a", "x"), Path.Combine(root, "b", "y"), Path.Combine(root, "b")];
        var cancellation = TestContext.Current.CancellationToken;

        async Task RoundTripAsync()
        {
            File.WriteAllText(Path.Combine(root, "a", "x"), "");
            Assert.Equal(FsStatus.Ok, (await fs.RenameAsync(a, "x", b, "y", Caller)).Status);
            File.Delete(Path.Combine(root, "b", "y"));
        }

        foreach (var path in stripes)
        {
            var stripe = await fs.Locks.LockAsync(path);
            await AssertWaitsAsync(RoundTripAsync, stripe.Dispose, cancellation);
        }

        var gate = await fs.Gate.ExclusiveAsync();
        await AssertWaitsAsync(RoundTripAsync, gate.Dispose, cancellation);

        // A directory takes the gate exclusive, so even a shared holder holds it back.
        var shared = await fs.Gate.SharedAsync();
        await AssertWaitsAsync(
            async () => Assert.Equal(FsStatus.Ok, (await fs.RenameAsync(1, "a", b, "a", Caller)).Status),
            shared.Dispose,
            cancellation);
    }

    [Fact]
    public async Task ARenameHoldsTheGateAndItsStripesFromItsChecksUntilItIsMade()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["mod"]);
        using var fs = OpenGitDir(root);
        await CreateAsync(fs, "index.lock", IndexWith(t, "sha1", 2, ["mod"]));
        var cancellation = TestContext.Current.CancellationToken;
        var changing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fs.BeforeChange = async _ =>
        {
            changing.TrySetResult();
            await release.Task;
        };

        var renaming = Task.Run(async () => await RenameAsync(fs, "index.lock", "index"), cancellation);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
        var waiting = new[] { Path.Combine(root, "index.lock"), Path.Combine(root, "index"), root }
            .Select(path => fs.Locks.LockAsync(path).AsTask())
            .ToList();
        var exclusive = fs.Gate.ExclusiveAsync().AsTask();
        try
        {
            await Task.Delay(200, cancellation);
            Assert.All(waiting, stripe => Assert.False(stripe.IsCompleted));
            Assert.False(exclusive.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(FsStatus.Ok, (await renaming.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Status);
        foreach (var stripe in waiting)
            (await stripe.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Dispose();
        (await exclusive.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Dispose();
    }

    [Fact]
    public async Task RenamesOntoTheIndexesOfDifferentGitDirsAreCheckedOneAtATime()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", []);
        for (var i = 0; i < 8; i++)
            Git.Run(root, "init", "-q", "--bare", Path.Combine(root, "modules", $"s{i}"));

        // The two renames' stripes mustn't overlap, or they'd wait on each other for that alone.
        string[] first = [Path.Combine(root, "index.lock"), Path.Combine(root, "index"), root];
        var firstStripes = first.Select(PathLocks.StripeOf).ToHashSet();
        var other = Enumerable.Range(0, 8)
            .Select(i => $"modules/s{i}")
            .First(gitDir => new[] { "index.lock", "index", "" }
                .Select(name => PathLocks.StripeOf(Path.TrimEndingDirectorySeparator(Path.Join(root, gitDir, name))))
                .All(stripe => !firstStripes.Contains(stripe)));
        using var fs = OpenGitDir(root);
        await CreateAsync(fs, "index.lock", IndexWith(t, "sha1", 2, []));
        await CreateAsync(fs, other + "/index.lock", IndexWith(t, "sha1", 2, []));

        // Looked up first, since a lookup in the root would wait for the first rename's stripe of it.
        var otherId = await IdOfAsync(fs, other);
        var cancellation = TestContext.Current.CancellationToken;
        var entered = 0;
        var changing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fs.BeforeChange = async _ =>
        {
            Interlocked.Increment(ref entered);
            changing.TrySetResult();
            await release.Task;
        };

        var renaming = Task.Run(async () => await RenameAsync(fs, "index.lock", "index"), cancellation);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
        var waiting = Task.Run(
            async () => await fs.RenameAsync(otherId, "index.lock", otherId, "index", Caller), cancellation);
        try
        {
            await Task.Delay(200, cancellation);
            Assert.Equal(1, Volatile.Read(ref entered));
            Assert.False(waiting.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(FsStatus.Ok, (await renaming.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Status);
        Assert.Equal(FsStatus.Ok, (await waiting.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Status);
        Assert.Equal(2, entered);
    }

    [Fact]
    public async Task RenamesBothWaysRunWithChangesAndReadsWithoutDeadlock()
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
        stop.CancelAfter(TimeSpan.FromSeconds(2));
        var renamed = 0;

        async Task RunAsync(int worker)
        {
            var random = new Random(worker);
            var buffer = new byte[16];
            while (!stop.IsCancellationRequested)
            {
                var (directory, other) = random.Next(2) == 0 ? (a, b) : (b, a);
                var name = "n" + random.Next(4);
                var otherName = "n" + random.Next(4);
                switch (random.Next(8))
                {
                    case 0:
                    case 1:
                        if ((await fs.RenameAsync(directory, name, other, otherName, Caller)).Status == FsStatus.Ok)
                            Interlocked.Increment(ref renamed);
                        break;
                    case 2:
                        await fs.RenameAsync(directory, name, directory, otherName, Caller);
                        break;
                    case 3:
                        var created = await fs.CreateAsync(directory, name, Octal("644"), Caller);
                        if (created.Status == FsStatus.Ok)
                            await fs.WriteAsync(created.Attributes.Id, 0, "data"u8.ToArray());
                        break;
                    case 4:
                        await fs.MakeDirectoryAsync(directory, name, Octal("755"), Caller);
                        break;
                    case 5:
                        await fs.RemoveAsync(directory, name, Caller);
                        await fs.RemoveDirectoryAsync(directory, name, Caller);
                        break;
                    case 6:
                        var found = await fs.LookupAsync(directory, name, Caller);
                        if (found.Status == FsStatus.Ok && found.Value.Type == FsNodeType.File)
                        {
                            await fs.WriteAsync(found.Value.Id, 0, "more"u8.ToArray());
                            await fs.ReadAsync(found.Value.Id, 0, buffer);
                        }
                        break;
                    default:
                        await fs.ReadDirAsync(directory, 0, 10, Caller);
                        break;
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() => RunAsync(worker), cancellation)))
            .WaitAsync(TimeSpan.FromSeconds(60), cancellation);

        Assert.True(renamed > 10);

        // Every ID the server reports for what's left names what's there.
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            var id = await IdOfAsync(fs, Path.GetRelativePath(root, path));
            Assert.Equal(FsStatus.Ok, (await fs.GetAttrAsync(id, Caller)).Status);
        }
    }

    [Fact]
    public async Task AnIndexWrittenWhileItsBeingRenamedIsEitherCheckedOrKeptOut()
    {
        using var t = new TempDir();
        var root = MakeRepo(t, "sha1", ["mod"]);
        using var fs = OpenGitDir(root);
        var allowed = IndexWith(t, "sha1", 2, ["mod"]);
        var forged = IndexWith(t, "sha1", 2, ["bad"]);
        Assert.Equal(allowed.Length, forged.Length);
        var cancellation = TestContext.Current.CancellationToken;

        // Each round, one worker writes an allowed index and renames it into place while another overwrites the
        // same file with a forged one through its ID.
        for (var round = 0; round < 40; round++)
        {
            var name = $"index.stash.{round}";
            var id = await CreateAsync(fs, name, allowed);
            var renaming = Task.Run(async () => await RenameAsync(fs, name, "index"), cancellation);
            var forging = Task.Run(async () => await fs.WriteAsync(id, 0, forged), cancellation);
            await Task.WhenAll(renaming, forging).WaitAsync(TimeSpan.FromSeconds(30), cancellation);

            Assert.True(IndexFile.TryReadGitlinks(
                File.ReadAllBytes(Path.Combine(root, "index")), ObjectFormat.Sha1, out var gitlinks, out _));
            Assert.Equal("mod", Assert.Single(gitlinks));
            File.Delete(Path.Combine(root, name));
        }
    }

    // Host races

    [Fact]
    public async Task ARenameNeverFollowsASymlinkTheHostSwapsInForTheTargetDirectory()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(t.Sub("tree", "a"), "x"), "ours");
        var target = t.Sub("tree", "b");
        var outside = t.Sub("outside");
        using var fs = OpenTree(root);
        fs.BeforeRenameAt = _ =>
        {
            Directory.Delete(target);
            File.CreateSymbolicLink(target, outside);
            return ValueTask.CompletedTask;
        };

        Assert.NotEqual(FsStatus.Ok, (await RenameAsync(fs, "a/x", "b/x")).Status);

        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        Assert.Equal("ours", File.ReadAllText(Path.Combine(root, "a", "x")));
    }

    [Fact]
    public async Task ARenameNeverFollowsASymlinkTheHostSwapsInForTheSourceDirectory()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var source = t.Sub("tree", "a");
        File.WriteAllText(Path.Combine(source, "x"), "ours");
        t.Sub("tree", "b");
        var secretDirectory = t.Sub("outside", "secret");
        var secret = Path.Combine(secretDirectory, "x");
        File.WriteAllText(secret, "host");
        var movedAway = Path.Combine(t.Path, "outside", "a");
        using var fs = OpenTree(root);
        fs.BeforeRenameAt = _ =>
        {
            Directory.Move(source, movedAway);
            File.CreateSymbolicLink(source, secretDirectory);
            return ValueTask.CompletedTask;
        };

        await RenameAsync(fs, "a/x", "b/x");

        Assert.Equal("host", File.ReadAllText(secret));
        var moved = Path.Combine(root, "b", "x");
        Assert.True(!File.Exists(moved) || File.ReadAllText(moved) == "ours");
    }

    [Fact]
    public async Task ARenameNeverUsesADirectoryTheHostSwapsBeforeItsOpened()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "x"), "ours");
        var on = t.Sub("tree", "on");
        t.Sub("tree", "on", "b");
        var other = t.Sub("outside", "other");
        t.Sub("outside", "other", "b");
        using var fs = OpenTree(root);
        await IdOfAsync(fs, "on/b");

        // A directory on the way becomes a symlink to another with the same name in it, so only checking the
        // directory opened tells them apart.
        fs.BeforeChange = _ =>
        {
            Directory.Move(on, Path.Combine(t.Path, "outside", "on"));
            File.CreateSymbolicLink(on, other);
            return ValueTask.CompletedTask;
        };

        Assert.Equal(FsStatus.Io, (await RenameAsync(fs, "x", "on/b/x")).Status);

        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(other, "b")));
        Assert.Equal("ours", File.ReadAllText(Path.Combine(root, "x")));
    }

    [Fact]
    public async Task ASourceTheHostSwapsAfterItsIdIsResolved_IsntMovedUnderThatId()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var from = Path.Combine(root, "a");
        File.WriteAllText(from, "ours");
        var spare = Path.Combine(t.Sub("outside"), "spare");
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "a");

        // The host puts another file in the source's place once the rename has stat'ed it to find its ID.
        var swaps = 0;
        fs.Ids.BetweenFastLookups = path =>
        {
            if (path != from || swaps > 0)
                return;
            swaps++;
            File.WriteAllText(spare, "host");
            File.Move(spare, from, overwrite: true);
        };

        Assert.Equal(FsStatus.Io, (await RenameAsync(fs, "a", "b")).Status);

        Assert.Equal(1, swaps);
        Assert.Equal("host", File.ReadAllText(from));
        Assert.False(File.Exists(Path.Combine(root, "b")));
        Assert.NotEqual(id, await IdOfAsync(fs, "a"));
    }

    [Theory]
    [InlineData("000")]
    [InlineData("200")]
    public async Task AFileItsOwnerCantReadIsRenamedWithItsId(string mode)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux holds a file it can't read, with O_PATH");
        Assert.SkipWhen(Environment.UserName == "root", "permissions don't bind this user");
        using var t = new TempDir();
        var root = t.Sub("tree");
        var from = Path.Combine(root, "a");
        File.WriteAllText(from, "ours");
        File.SetUnixFileMode(from, (UnixFileMode)Octal(mode));
        using var fs = OpenTree(root);
        var id = await IdOfAsync(fs, "a");

        var change = await RenameAsync(fs, "a", "b");

        Assert.Equal(FsStatus.Ok, change.Status);
        Assert.False(File.Exists(from));
        Assert.Equal(id, await IdOfAsync(fs, "b"));
    }

    [Fact]
    public async Task AnUnreadableSourceTheHostSwapsIsStillRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux holds a file it can't read, with O_PATH");
        Assert.SkipWhen(Environment.UserName == "root", "permissions don't bind this user");
        using var t = new TempDir();
        var root = t.Sub("tree");
        var from = Path.Combine(root, "a");
        File.WriteAllText(from, "ours");
        File.SetUnixFileMode(from, UnixFileMode.None);
        var spare = Path.Combine(t.Sub("outside"), "spare");
        using var fs = OpenTree(root);
        await IdOfAsync(fs, "a");
        var swaps = 0;
        fs.Ids.BetweenFastLookups = path =>
        {
            if (path != from || swaps > 0)
                return;
            swaps++;
            File.WriteAllText(spare, "host");
            File.SetUnixFileMode(spare, UnixFileMode.None);
            File.Move(spare, from, overwrite: true);
        };

        Assert.Equal(FsStatus.Io, (await RenameAsync(fs, "a", "b")).Status);

        Assert.Equal(1, swaps);
        Assert.False(File.Exists(Path.Combine(root, "b")));
    }

    [Fact]
    public async Task ASourceThatCantBeOpenedToHoldIsAStatus_NotAnException()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "Linux holds a file it can't read without reading it");
        Assert.SkipWhen(Environment.UserName == "root", "permissions don't bind this user");
        using var t = new TempDir();
        var root = t.Sub("tree");
        var from = Path.Combine(root, "a");
        File.WriteAllText(from, "ours");
        File.SetUnixFileMode(from, UnixFileMode.None);
        using var fs = OpenTree(root);

        var change = await RenameAsync(fs, "a", "b");

        Assert.Equal(FsStatus.AccessDenied, change.Status);
        Assert.True(File.Exists(from));
    }

    [Fact]
    public async Task ASourceTheHostSwapsIsntMovedIntoPlaceUnchecked()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        await CreateAsync(fs, "HEAD.lock", "ref: refs/heads/next\n");
        var outside = Path.Combine(t.Sub("outside"), "evil");
        File.WriteAllText(outside, "$(touch /tmp/pwned)\n");
        fs.BeforeRenameAt = _ =>
        {
            var lockFile = Path.Combine(root, "HEAD.lock");
            File.Delete(lockFile);
            File.CreateSymbolicLink(lockFile, outside);
            return ValueTask.CompletedTask;
        };

        Assert.Equal(FsStatus.Io, (await RenameAsync(fs, "HEAD.lock", "HEAD")).Status);

        Assert.Equal("ref: refs/heads/main\n", File.ReadAllText(Path.Combine(root, "HEAD")));
    }

    /// <summary>Starts an operation, checks it waits, then releases what it waits for and lets it finish.</summary>
    private static async Task AssertWaitsAsync(Func<Task> operation, Action release, CancellationToken cancellation)
    {
        var running = Task.Run(operation, cancellation);
        await Task.Delay(50, cancellation);
        Assert.False(running.IsCompleted);

        release();
        await running.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
    }
}

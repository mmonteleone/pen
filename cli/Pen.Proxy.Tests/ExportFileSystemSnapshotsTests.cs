using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>How an export serves the files Git replaces by rename from snapshots.</summary>
public class ExportFileSystemSnapshotsTests
{
    private static readonly FsCaller Caller = new(1234, 5678);

    private static string MakeGitDir(TempDir t)
    {
        var root = t.Sub("repo.git");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(root, "ORIG_HEAD"), "2222222222222222222222222222222222222222\n");
        File.WriteAllText(Path.Combine(root, "config"), "[core]\n");
        t.Sub("repo.git", "objects");
        File.WriteAllText(Path.Combine(t.Sub("repo.git", "refs", "heads"), "main"), "1111\n");
        return root;
    }

    private static ExportFileSystem OpenGitDir(
        string root, IGitDirFiles? files = null, TimeProvider? time = null, GitFilterOptions? options = null) =>
        new(
            root,
            GitFilterTesting.ForGitDir(root),
            options ?? new GitFilterOptions(),
            time ?? TimeProvider.System,
            files ?? GitFilterTesting.Files,
            GitFilterTesting.NewEvents());

    private static async Task<ulong> IdOfAsync(ExportFileSystem fs, string relative)
    {
        var id = NodeIds.RootId;
        foreach (var name in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var found = await fs.LookupAsync(id, name, Caller);
            Assert.Equal(FsStatus.Ok, found.Status);
            id = found.Value.Id;
        }
        return id;
    }

    private static async Task<string> ReadTextAsync(ExportFileSystem fs, ulong id, ulong handle = 0)
    {
        var buffer = new byte[4096];
        var read = await fs.ReadAsync(id, handle, 0, buffer);
        Assert.Equal(FsStatus.Ok, read.Status);
        return Encoding.UTF8.GetString(buffer, 0, read.Count);
    }

    private static async Task<long> SizeOfAsync(ExportFileSystem fs, ulong id)
    {
        var (status, attributes) = await fs.GetAttrAsync(id, Caller);
        Assert.Equal(FsStatus.Ok, status);
        return attributes.Size;
    }

    [Fact]
    public async Task AttributesAndReadsOfALookedUpVersionAnswerFromIt_TheNextLookupFindingTheHostsNewOne()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "HEAD");

        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/a-longer-name\n");

        Assert.Equal(21, await SizeOfAsync(fs, id));
        Assert.Equal("ref: refs/heads/main\n", await ReadTextAsync(fs, id));
        var next = await IdOfAsync(fs, "HEAD");
        Assert.NotEqual(id, next);
        Assert.Equal("ref: refs/heads/a-longer-name\n", await ReadTextAsync(fs, next));
        Assert.Equal("ref: refs/heads/main\n", await ReadTextAsync(fs, id));
    }

    [Fact]
    public async Task AListingReportsTheAttributesOfTheVersionAnIdAnswersFor()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "HEAD");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/a-longer-name\n");

        var (status, listing) = await fs.ReadDirAsync(NodeIds.RootId, 0, 100, Caller);

        Assert.Equal(FsStatus.Ok, status);
        var head = Assert.Single(listing.Entries, entry => entry.Name == "HEAD");
        Assert.Equal((id, 21L), (head.Attributes.Id, head.Attributes.Size));
    }

    [Fact]
    public async Task ALookupWaitsForAWholeVersionWithoutHoldingTheExportsLocks()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var head = Path.Combine(root, "HEAD");
        var files = new ScriptedGitDirFiles(FileSystemKind.VmShared, GitFilterTesting.Files);
        files.Script(head, ScriptedGitDirFiles.Holding("ref: refs/he"));
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var fs = OpenGitDir(root, files, time);

        var lookup = fs.LookupAsync(NodeIds.RootId, "HEAD", Caller).AsTask();
        while (files.ReadsOf(head) == 0)
            await Task.Delay(1, TestContext.Current.CancellationToken);

        var exclusive = await fs.Gate.ExclusiveAsync().AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        exclusive.Dispose();
        Assert.False(lookup.IsCompleted);

        files.Script(head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"));
        while (!lookup.IsCompleted)
        {
            time.Advance(FileSnapshots.RetryDelay);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        var (status, entry) = await lookup;
        Assert.Equal((FsStatus.Ok, 21L), (status, entry.Size));
        Assert.Equal("ref: refs/heads/main\n", await ReadTextAsync(fs, entry.Id));
    }

    [Fact]
    public async Task AWriteRetiresTheSnapshot_SoTheIdAnswersFromTheHost()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "refs/heads/main");

        var write = await fs.WriteAsync(id, 0, "3333333333\n"u8.ToArray());

        Assert.Equal(FsStatus.Ok, write.Status);
        Assert.Equal(11, await SizeOfAsync(fs, id));
        Assert.Equal("3333333333\n", await ReadTextAsync(fs, id));
        Assert.Equal(0, fs.Snapshots.Count);
    }

    [Fact]
    public async Task ANewModeRetiresTheSnapshot()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "refs/heads/main");

        Assert.Equal(FsStatus.Ok, (await fs.SetAttrAsync(id, new(Convert.ToUInt32("600", 8)), Caller)).Status);

        Assert.Equal(Convert.ToUInt32("600", 8), (await fs.GetAttrAsync(id, Caller)).Value.Mode);
    }

    [Fact]
    public async Task CreatingAFileTheHostRemovedRetiresTheSnapshotItsPathHad()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "ORIG_HEAD");
        File.Delete(Path.Combine(root, "ORIG_HEAD"));

        var created = await fs.CreateAsync(NodeIds.RootId, "ORIG_HEAD", Convert.ToUInt32("644", 8), Caller);

        Assert.Equal((FsStatus.Ok, id), (created.Status, created.Attributes.Id));
        Assert.Equal(0, await SizeOfAsync(fs, id));
        Assert.Equal("", await ReadTextAsync(fs, id));
    }

    [Fact]
    public async Task ARemovalRetiresTheSnapshot_WhichItsOpenHandleStillReads()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var heads = await IdOfAsync(fs, "refs/heads");
        var id = await IdOfAsync(fs, "refs/heads/main");
        var handle = fs.Open(id);

        Assert.Equal(FsStatus.Ok, (await fs.RemoveAsync(heads, "main", Caller)).Status);

        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(id, Caller)).Status);
        Assert.Equal(FsStatus.Stale, (await fs.ReadAsync(id, 0, new byte[8])).Status);
        Assert.Equal("1111\n", await ReadTextAsync(fs, id, handle));
        fs.Release(handle);
        Assert.Equal(0, fs.Snapshots.Count);
    }

    [Fact]
    public async Task ARenameRetiresItsSourcesSnapshot_SoAWriteThroughTheMovedIdIsRead()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var heads = await IdOfAsync(fs, "refs/heads");
        var id = await IdOfAsync(fs, "refs/heads/main");

        Assert.Equal(FsStatus.Ok, (await fs.RenameAsync(heads, "main", heads, "next", Caller)).Status);
        Assert.Equal(FsStatus.Ok, (await fs.WriteAsync(id, 0, "4444444444\n"u8.ToArray())).Status);

        Assert.Equal("4444444444\n", await ReadTextAsync(fs, id));
    }

    [Fact]
    public async Task RefsTheAgentGrowsSparseAreServedFromTheHost_HoldingNothing()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var heads = await IdOfAsync(fs, "refs/heads");

        for (var i = 0; i < 3; i++)
        {
            var created = await fs.CreateAsync(heads, $"big{i}", Convert.ToUInt32("644", 8), Caller);
            Assert.Equal(FsStatus.Ok, created.Status);
            var grown = await fs.SetAttrAsync(created.Attributes.Id, new(Size: 1L << 28), Caller);
            Assert.Equal(FsStatus.Ok, grown.Status);

            var found = await fs.LookupAsync(heads, $"big{i}", Caller);

            Assert.Equal((FsStatus.Ok, 1L << 28), (found.Status, found.Value.Size));
        }
        Assert.Equal(0L, fs.Snapshots.HeldBytes);
    }

    [Fact]
    public void AFileThatCantFitIsntReadIntoMemory()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var packed = Path.Combine(root, "packed-refs");
        using (var file = File.Create(packed))
            file.SetLength(3 << 20);
        using var fs = OpenGitDir(
            root, options: new GitFilterOptions { MaxSnapshotBytes = 1 << 20, MaxIndexSize = 4 << 20 });
        var snapshots = fs.Snapshots;

        var before = GC.GetAllocatedBytesForCurrentThread();
        var look = snapshots.Look(
            packed, new SnapshotPath("", SnapshotKind.PackedRefs), Caller, snapshots.StartLookup());
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(SnapshotOutcome.FromHost, look.Outcome);
        Assert.True(allocated < 1 << 20, $"{allocated} bytes allocated");
        Assert.Equal(0L, snapshots.HeldBytes);
    }

    [Fact]
    public async Task OpeningAFileNoVersionAnswersForNeedsNoHandle()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var objects = await IdOfAsync(fs, "objects");

        Assert.Equal(0UL, fs.Open(objects));
    }

    [Fact]
    public async Task AWorkingTreeHasNoSnapshots()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        using var fs = GitFilterTesting.Open(root, Policy.ForWorkingTree());
        var id = await IdOfAsync(fs, "HEAD");

        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\nand more\n");

        Assert.Equal(30, await SizeOfAsync(fs, id));
        Assert.Equal(0, fs.Snapshots.Count);
    }
}

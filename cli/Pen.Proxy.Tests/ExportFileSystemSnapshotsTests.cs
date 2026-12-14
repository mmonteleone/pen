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
        string root, IGitDirFiles? files = null, TimeProvider? time = null, GitFilterOptions? options = null)
    {
        options ??= new GitFilterOptions();
        return new(
            root,
            GitFilterTesting.ForGitDir(root),
            options,
            time ?? TimeProvider.System,
            files ?? GitFilterTesting.Files,
            GitFilterTesting.NewEvents(),
            new SnapshotBudget(options.MaxSnapshotBytes));
    }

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
    public async Task AWriteThroughAVersion_WhoseFileTheHostChangesTheModeOfAsItsResolved_KeepsTheHostsMode()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var main = Path.Combine(root, "refs", "heads", "main");
        File.SetUnixFileMode(main, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Assert.SkipUnless(
            Native.TryStat(main, out var stat) && stat.BirthTime is not null,
            "the temp dir's file system reports no birth times");
        using var fs = OpenGitDir(root, new ScriptedGitDirFiles(FileSystemKind.Local, GitFilterTesting.Files));
        var id = await IdOfAsync(fs, "refs/heads/main");

        // The host makes the same file writable once the write has stat'ed it to resolve the ID, before the write
        // checks the host's file.
        var writable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        var isChanged = false;
        fs.Ids.BetweenFastLookups = path =>
        {
            if (path != main || isChanged)
                return;
            File.SetUnixFileMode(main, writable);
            isChanged = true;
        };

        var write = await fs.WriteAsync(id, 0, "3333\n"u8.ToArray());

        Assert.Equal((true, FsStatus.Ok), (isChanged, write.Status));
        Assert.Equal(writable, File.GetUnixFileMode(main));
    }

    [Fact]
    public async Task AChangeThroughAVersion_WhosePathTheHostMadeADirectory_NeverGivesTheDirectoryAFileId()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var head = Path.Combine(root, "HEAD");
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "HEAD");

        // The directory takes the path once the write has resolved the ID, before the write checks the host's file.
        var isSwapped = false;
        fs.Ids.BetweenFastLookups = path =>
        {
            if (path != head || isSwapped)
                return;
            File.Delete(path);
            Directory.CreateDirectory(path);
            isSwapped = true;
        };

        var write = await fs.WriteAsync(id, 0, "ref: refs/heads/other\n"u8.ToArray());
        fs.Ids.BetweenFastLookups = null;

        Assert.True(isSwapped);
        Assert.Contains(write.Status, (FsStatus[])[FsStatus.Stale, FsStatus.Superseded]);
        for (var next = id; next < id + 16; next++)
        {
            var isFileAtPath = fs.Ids.TryGetPath(next, out var path, out var type, out var isSuperseded)
                && path == head
                && type == FsNodeType.File
                && !isSuperseded;
            Assert.False(isFileAtPath, $"ID {next} names the directory at HEAD as a regular file");
        }
    }

    [Theory]
    [InlineData("write")]
    [InlineData("times")]
    [InlineData("fsync")]
    public async Task AChangeThroughAVersionsId_WhoseFileTheHostReplaced_IsEstale_LeavingTheHostsFileAlone(
        string change)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var main = Path.Combine(root, "refs", "heads", "main");
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "refs/heads/main");
        Assert.True(fs.Snapshots.AnswersFor(id));
        var then = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.WriteAllText(main + ".new", "2222222222\n");
        File.SetLastWriteTimeUtc(main + ".new", then);
        File.Move(main + ".new", main, overwrite: true);
        var synced = 0;
        fs.AfterSync = _ => synced++;

        var status = change switch
        {
            "write" => (await fs.WriteAsync(id, 0, "3333"u8.ToArray())).Status,
            "times" => (await fs.SetAttrAsync(id, new(MTime: DateTime.UtcNow), Caller)).Status,
            _ => await fs.SyncAsync(id),
        };

        // The ID read the version's bytes, so it names only the file they were read from.
        Assert.Equal(FsStatus.Stale, status);
        Assert.Equal(0, synced);
        Assert.Equal("2222222222\n", File.ReadAllText(main));
        Assert.Equal(then, File.GetLastWriteTimeUtc(main));
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(id, Caller)).Status);
        Assert.NotEqual(id, await IdOfAsync(fs, "refs/heads/main"));
    }

    [Fact]
    public async Task AVersionLetGoAsItsIdIsResolved_LeavesTheHostsFileCheckedAgainstTheId()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var main = Path.Combine(root, "refs", "heads", "main");
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "refs/heads/main");
        File.WriteAllText(main + ".new", "2222222222\n");
        File.Move(main + ".new", main, overwrite: true);

        // The version stops answering once resolving has found it answering, and before the path is stat'ed.
        fs.BeforeResolvedStat = path =>
        {
            if (path == main)
                fs.Snapshots.Retire(path);
        };

        Assert.Equal(FsStatus.Stale, (await fs.CheckOpenToWriteAsync(id, Caller)).Status);
        Assert.False(fs.Snapshots.AnswersFor(id));
        Assert.NotEqual(id, await IdOfAsync(fs, "refs/heads/main"));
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
    public async Task CreatingAFileTheHostRemovedRetiresTheSnapshotItsPathHad_GivingTheNewFileANewId()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        using var fs = OpenGitDir(root);
        var id = await IdOfAsync(fs, "ORIG_HEAD");
        File.Delete(Path.Combine(root, "ORIG_HEAD"));

        var created = await fs.CreateAsync(NodeIds.RootId, "ORIG_HEAD", Convert.ToUInt32("644", 8), Caller);

        Assert.Equal(FsStatus.Ok, created.Status);
        Assert.NotEqual(id, created.Attributes.Id);
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(id, Caller)).Status);
        Assert.Equal(0, await SizeOfAsync(fs, created.Attributes.Id));
        Assert.Equal("", await ReadTextAsync(fs, created.Attributes.Id));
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
    public async Task AnIndexTooLargeToSnapshot_ThatTheHostReplaces_GetsANewId_SoTwoReadersNeverShareOne()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var index = Path.Combine(root, "index");
        File.WriteAllBytes(index, [.. "DIRC"u8, .. new byte[96]]);
        using var fs = OpenGitDir(root, options: new GitFilterOptions { MaxIndexSize = 64 });
        var old = await IdOfAsync(fs, "index");
        var (status, reader) = await fs.OpenToReadAsync(old);
        Assert.Equal(FsStatus.Ok, status);
        using var oldReader = reader;

        // Host Git writes a new index, as large, beside it and renames it over.
        File.WriteAllBytes(Path.Combine(root, "index.lock"), [.. "DIRC"u8, .. Enumerable.Repeat((byte)1, 120)]);
        File.Move(Path.Combine(root, "index.lock"), index, overwrite: true);

        var now = await IdOfAsync(fs, "index");
        Assert.NotEqual(old, now);
        Assert.Equal(FsStatus.Superseded, (await fs.OpenToReadAsync(old)).Status);
        Assert.Equal(FsStatus.Superseded, (await fs.GetAttrAsync(old, Caller)).Status);
        Assert.Equal(124, await SizeOfAsync(fs, now));
        var buffer = new byte[200];
        Assert.Equal(100, ExportFileSystem.ReadFile(oldReader!, 0, buffer).Count);
        Assert.Equal((byte)0, buffer[99]);
        Assert.Equal(0, fs.Snapshots.Count);
    }

    [Fact]
    public async Task ARefWithNoRoomToSnapshot_ThatTheHostReplaces_GetsANewId()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var main = Path.Combine(root, "refs", "heads", "main");
        using var fs = OpenGitDir(root, options: new GitFilterOptions { MaxSnapshotBytes = 4 });
        var old = await IdOfAsync(fs, "refs/heads/main");

        File.WriteAllText(main + ".lock", "2222\n");
        File.Move(main + ".lock", main, overwrite: true);

        var now = await IdOfAsync(fs, "refs/heads/main");
        Assert.NotEqual(old, now);
        Assert.Equal(FsStatus.Superseded, (await fs.GetAttrAsync(old, Caller)).Status);
        Assert.Equal("2222\n", await ReadTextAsync(fs, now));
        Assert.Equal(0, fs.Snapshots.Count);
    }

    [Fact]
    public async Task AFileNeverReadWholeWithinThePatience_ThatTheHostReplaces_GetsANewId()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var head = Path.Combine(root, "HEAD");
        var files = new ScriptedGitDirFiles(FileSystemKind.VmShared, GitFilterTesting.Files);
        files.Script(head, ScriptedGitDirFiles.Changed);
        using var fs = OpenGitDir(root, files, options: new GitFilterOptions { SnapshotPatience = TimeSpan.Zero });
        var old = await IdOfAsync(fs, "HEAD");

        File.WriteAllText(head + ".lock", "ref: refs/heads/other\n");
        File.Move(head + ".lock", head, overwrite: true);

        var now = await IdOfAsync(fs, "HEAD");
        Assert.NotEqual(old, now);
        Assert.Equal(FsStatus.Superseded, (await fs.GetAttrAsync(old, Caller)).Status);
        Assert.Equal("ref: refs/heads/other\n", await ReadTextAsync(fs, now));
    }

    [Fact]
    public async Task AVersionThatStopsAnsweringForItsId_LeavesItNamingOnlyTheFileItWasReadFrom()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var head = Path.Combine(root, "HEAD");
        var files = new ScriptedGitDirFiles(FileSystemKind.VmShared, GitFilterTesting.Files);
        using var fs = OpenGitDir(root, files, options: new GitFilterOptions { SnapshotPatience = TimeSpan.Zero });
        var version = await IdOfAsync(fs, "HEAD");

        // The host replaces HEAD, which then never reads whole: the version is retired, and the host answers.
        File.WriteAllText(head + ".lock", "ref: refs/heads/other\n");
        File.Move(head + ".lock", head, overwrite: true);
        files.Script(head, ScriptedGitDirFiles.Changed);

        var now = await IdOfAsync(fs, "HEAD");
        Assert.NotEqual(version, now);
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(version, Caller)).Status);
        Assert.Equal("ref: refs/heads/other\n", await ReadTextAsync(fs, now));
    }

    [Fact]
    public async Task AVersionLetGoForRoom_LeavesItsIdNamingOnlyTheFileItWasReadFrom()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var head = Path.Combine(root, "HEAD");
        var origHead = Path.Combine(root, "ORIG_HEAD");
        var room = (int)(FileSnapshots.RoomFor(head, 21) + FileSnapshots.RoomFor(origHead, 41) - 1);
        using var fs = OpenGitDir(root, options: new GitFilterOptions { MaxSnapshotBytes = room });
        var version = await IdOfAsync(fs, "HEAD");
        await IdOfAsync(fs, "ORIG_HEAD");
        Assert.False(fs.Snapshots.AnswersFor(version));

        File.WriteAllText(head + ".lock", "ref: refs/heads/other\n");
        File.Move(head + ".lock", head, overwrite: true);

        // The kernel still holds the ID, which read the version's bytes: it never reads the host's new ones.
        Assert.Equal(FsStatus.Stale, (await fs.GetAttrAsync(version, Caller)).Status);
        Assert.Equal(FsStatus.Stale, (await fs.ReadAsync(version, 0, new byte[64])).Status);
        Assert.Equal("ref: refs/heads/other\n", await ReadTextAsync(fs, await IdOfAsync(fs, "HEAD")));
    }

    [Fact]
    public async Task AVersionLetGoForRoom_KeepsItsIdWhileThePathHoldsTheFileItWasReadFrom()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var head = Path.Combine(root, "HEAD");
        var origHead = Path.Combine(root, "ORIG_HEAD");
        var room = (int)(FileSnapshots.RoomFor(head, 21) + FileSnapshots.RoomFor(origHead, 41) - 1);
        using var fs = OpenGitDir(root, options: new GitFilterOptions { MaxSnapshotBytes = room });
        var version = await IdOfAsync(fs, "HEAD");
        await IdOfAsync(fs, "ORIG_HEAD");
        Assert.False(fs.Snapshots.AnswersFor(version));

        Assert.Equal(21, await SizeOfAsync(fs, version));
        Assert.Equal("ref: refs/heads/main\n", await ReadTextAsync(fs, version));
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

        File.WriteAllText(Path.Combine(root, "HEAD.lock"), "ref: refs/heads/main\nand more\n");
        File.Move(Path.Combine(root, "HEAD.lock"), Path.Combine(root, "HEAD"), overwrite: true);

        // Read from the host: the file put there is a new ID's, as any regular file the host replaces is.
        Assert.Equal(FsStatus.Superseded, (await fs.GetAttrAsync(id, Caller)).Status);
        Assert.Equal(30, await SizeOfAsync(fs, await IdOfAsync(fs, "HEAD")));
        Assert.Equal(0, fs.Snapshots.Count);
    }
}

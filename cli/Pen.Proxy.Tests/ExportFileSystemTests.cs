using System.Diagnostics;
using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class ExportFileSystemTests
{
    private static readonly FsCaller Caller = new(1234, 5678);

    private static ExportFileSystem Open(string root) => GitFilterTesting.Open(root, Policy.ForWorkingTree());

    /// <summary>Opens a working tree on the host as if its file system were of a kind.</summary>
    private static ExportFileSystem Open(string root, FileSystemKind kind, TimeProvider? time = null) =>
        new(
            root,
            Policy.ForWorkingTree(),
            new GitFilterOptions(),
            time ?? TimeProvider.System,
            new ScriptedGitDirFiles(kind, GitFilterTesting.Files),
            GitFilterTesting.NewEvents(),
            GitFilterTesting.NewBudget());

    /// <summary>
    /// Opens a working tree on the host as if its file system were of a kind and folded names, whatever the host's
    /// does, with the other spellings a <see cref="NameFolding"/> makes.
    /// </summary>
    private static ExportFileSystem OpenFolding(
        string root, FileSystemKind kind, NameFolding folding, TimeProvider? time = null)
    {
        var fs = new ExportFileSystem(
            root,
            Policy.ForWorkingTree(),
            new GitFilterOptions(),
            time ?? TimeProvider.System,
            new ScriptedGitDirFiles(kind, GitFilterTesting.Files),
            GitFilterTesting.NewEvents(),
            GitFilterTesting.NewBudget())
        {
            FoldsNames = true,
        };
        fs.Names.Listed = folding.Unlisted;
        return fs;
    }

    /// <summary>Opens a working tree on the host as a pinned export.</summary>
    private static ExportFileSystem Open(string root, RootPin pin) =>
        new(
            root,
            Policy.ForWorkingTree(),
            new GitFilterOptions(),
            TimeProvider.System,
            GitFilterTesting.Files,
            GitFilterTesting.NewEvents(),
            GitFilterTesting.NewBudget(),
            pin);

    private static async Task<FsAttributes> LookAsync(ExportFileSystem fs, ulong directoryId, string name)
    {
        var found = await fs.LookupAsync(directoryId, name, Caller);
        Assert.Equal(FsStatus.Ok, found.Status);
        return found.Value;
    }

    private static async Task<FsStatus> LookupStatusAsync(ExportFileSystem fs, ulong directoryId, string name) =>
        (await fs.LookupAsync(directoryId, name, Caller)).Status;

    private static async Task<FsStatus> GetAttrStatusAsync(ExportFileSystem fs, ulong id, FsCaller? caller = null) =>
        (await fs.GetAttrAsync(id, caller ?? Caller)).Status;

    private static async Task<FsStatus> ReadDirStatusAsync(ExportFileSystem fs, ulong directoryId) =>
        (await fs.ReadDirAsync(directoryId, 0, 10, Caller)).Status;

    private static async Task<(ReadResult Result, string Text)> ReadAsync(
        ExportFileSystem fs, ulong id, long offset, int count)
    {
        var buffer = new byte[count];
        var result = await fs.ReadAsync(id, offset, buffer);
        return (result, Encoding.UTF8.GetString(buffer, 0, result.Count));
    }

    private static async Task<List<DirEntry>> ListAllAsync(ExportFileSystem fs, ulong directoryId, int pageSize = 100)
    {
        List<DirEntry> all = [];
        ulong cookie = 0;
        while (true)
        {
            var (status, listing) = await fs.ReadDirAsync(directoryId, cookie, pageSize, Caller);
            Assert.Equal(FsStatus.Ok, status);
            Assert.True(listing.Entries.Count <= pageSize);
            all.AddRange(listing.Entries);
            if (listing.IsComplete)
                return all;
            Assert.NotEmpty(listing.Entries);
            cookie = listing.Entries[^1].Cookie;
        }
    }

    [Fact]
    public async Task TheRootsIdIsOne()
    {
        using var t = new TempDir();
        using var fs = Open(t.Sub("export"));

        var (status, root) = await fs.GetAttrAsync(NodeIds.RootId, Caller);

        Assert.Equal(FsStatus.Ok, status);

        Assert.Equal(1UL, root.Id);
        Assert.Equal(FsNodeType.Directory, root.Type);
    }

    [Fact]
    public async Task APinnedRootWithItsDeviceAndInodeButAnotherBirthTime_IsStale()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        Assert.True(Native.TryStat(root, out var stat));
        // Another birth time, or one where the file system records none.
        var otherBirth = stat.BirthTime is { } born ? born.AddSeconds(1) : DateTime.UnixEpoch;
        using var pinned = Open(root, new RootPin(stat.File, stat.BirthTime));
        using var other = Open(root, new RootPin(stat.File, otherBirth));

        Assert.Equal(FsStatus.Ok, await LookupStatusAsync(pinned, NodeIds.RootId, "HEAD"));
        Assert.Equal(FsStatus.Stale, await LookupStatusAsync(other, NodeIds.RootId, "HEAD"));
        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(other, NodeIds.RootId));
    }

    [Fact]
    public async Task LookupsGiveAFileTheSameIdEachTime()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        Directory.CreateDirectory(Path.Combine(root, "refs", "heads"));
        File.WriteAllText(Path.Combine(root, "refs", "heads", "main"), "abc\n");
        using var fs = Open(root);

        var refs = await LookAsync(fs, NodeIds.RootId, "refs");
        var heads = await LookAsync(fs, refs.Id, "heads");
        var main = await LookAsync(fs, heads.Id, "main");

        Assert.Equal(main.Id, (await LookAsync(fs, heads.Id, "main")).Id);
        Assert.Equal(heads.Id, (await LookAsync(fs, refs.Id, "heads")).Id);
        Assert.Equal(new FsResult<FsAttributes>(FsStatus.Ok, main), await fs.GetAttrAsync(main.Id, Caller));
        Assert.Equal(4, main.Size);
        Assert.Equal(FsNodeType.File, main.Type);
        Assert.NotEqual(NodeIds.RootId, main.Id);
        Assert.Equal(3, new[] { refs.Id, heads.Id, main.Id }.Distinct().Count());
    }

    [Fact]
    public async Task TheOwnerIsTheCaller()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        File.SetUnixFileMode(Path.Combine(root, "HEAD"), (UnixFileMode)0x1A4);
        using var fs = Open(root);
        var other = new FsCaller(1, 2);

        var head = await LookAsync(fs, NodeIds.RootId, "HEAD");
        var (status, asOther) = await fs.GetAttrAsync(head.Id, other);
        Assert.Equal(FsStatus.Ok, status);

        Assert.Equal(Caller, head.Owner);
        Assert.Equal(other, asOther.Owner);
        Assert.Equal(0x1A4u, head.Mode);
        Assert.Equal(1u, head.LinkCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("/a")]
    [InlineData("a\0b")]
    public async Task NamesThatArentOneEntryAreRefused(string name)
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        using var fs = Open(root);

        Assert.Equal(FsStatus.Invalid, await LookupStatusAsync(fs, NodeIds.RootId, name));
    }

    [Fact]
    public async Task ALongNameIsRefused()
    {
        using var t = new TempDir();
        using var fs = Open(t.Sub("export"));

        Assert.Equal(FsStatus.NameTooLong, await LookupStatusAsync(fs, NodeIds.RootId, new string('é', 128)));
        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, NodeIds.RootId, new string('a', 255)));
    }

    [Fact]
    public async Task LookingUpAMissingNameIsNotFound()
    {
        using var t = new TempDir();
        using var fs = Open(t.Sub("export"));

        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, NodeIds.RootId, "missing"));
    }

    [Fact]
    public async Task AnUnknownIdIsStale()
    {
        using var t = new TempDir();
        using var fs = Open(t.Sub("export"));

        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(fs, 0));
        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(fs, 2));
        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(fs, ulong.MaxValue));
    }

    [Fact]
    public async Task AnIdIsStaleOnceItsFileIsRemoved()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var file = Path.Combine(root, "ORIG_HEAD");
        File.WriteAllText(file, "abc\n");
        Directory.CreateDirectory(Path.Combine(root, "dir"));
        using var fs = Open(root);
        var id = (await LookAsync(fs, NodeIds.RootId, "ORIG_HEAD")).Id;
        var dir = (await LookAsync(fs, NodeIds.RootId, "dir")).Id;

        File.Delete(file);
        Directory.Delete(Path.Combine(root, "dir"));

        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(fs, id));
        Assert.Equal(FsStatus.Stale, (await fs.ReadAsync(id, 0, new byte[8])).Status);
        Assert.Equal(FsStatus.Stale, await ReadDirStatusAsync(fs, dir));
        Assert.Equal(FsStatus.Stale, await LookupStatusAsync(fs, dir, "x"));
    }

    [Fact]
    public async Task AnIdIsStaleOnceItsPathHoldsAnotherType_AndThePathGetsANewId()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var path = Path.Combine(root, "thing");
        File.WriteAllText(path, "x");
        using var fs = Open(root);
        var asFile = (await LookAsync(fs, NodeIds.RootId, "thing")).Id;

        File.Delete(path);
        Directory.CreateDirectory(path);

        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(fs, asFile));
        var asDirectory = await LookAsync(fs, NodeIds.RootId, "thing");
        Assert.NotEqual(asFile, asDirectory.Id);
        Assert.Equal(FsNodeType.Directory, asDirectory.Type);
        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(fs, asFile));
    }

    [Fact]
    public async Task IdsFromAnEarlierRunAreStale()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        ulong earlier;
        using (var first = Open(root))
            earlier = (await LookAsync(first, NodeIds.RootId, "HEAD")).Id;

        using var fs = Open(root);

        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(fs, earlier));
        Assert.NotEqual(earlier, (await LookAsync(fs, NodeIds.RootId, "HEAD")).Id);
        Assert.Equal(FsStatus.Ok, await GetAttrStatusAsync(fs, NodeIds.RootId));
    }

    [Fact]
    public async Task AMovedDirectoryKeepsItsIdAndItsFilesIds()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        Directory.CreateDirectory(Path.Combine(root, "from", "inner"));
        File.WriteAllText(Path.Combine(root, "from", "inner", "file"), "moved");
        using var fs = Open(root);
        var from = (await LookAsync(fs, NodeIds.RootId, "from")).Id;
        var inner = (await LookAsync(fs, from, "inner")).Id;
        var file = (await LookAsync(fs, inner, "file")).Id;

        Directory.Move(Path.Combine(root, "from"), Path.Combine(root, "to"));
        fs.Ids.Moved(from, Path.Combine(root, "from"), Path.Combine(root, "to"));

        Assert.Equal(from, (await LookAsync(fs, NodeIds.RootId, "to")).Id);
        Assert.Equal(inner, (await LookAsync(fs, from, "inner")).Id);
        Assert.Equal(file, (await LookAsync(fs, inner, "file")).Id);
        var (result, text) = await ReadAsync(fs, file, 0, 100);
        Assert.Equal(FsStatus.Ok, result.Status);
        Assert.Equal("moved", text);
        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, NodeIds.RootId, "from"));
    }

    [Fact]
    public void TheExportRootMustBeARealDirectory()
    {
        using var t = new TempDir();
        var real = t.Sub("real");
        var link = Path.Combine(t.Path, "link");
        File.CreateSymbolicLink(link, real);
        var file = Path.Combine(t.Path, "file");
        File.WriteAllText(file, "");

        Assert.Throws<IOException>(() => Open(link));
        Assert.Throws<IOException>(() => Open(file));
        Assert.Throws<IOException>(() => Open(Path.Combine(t.Path, "missing")));
        Assert.Throws<ArgumentException>(() => Open("relative"));
        Assert.Throws<ArgumentException>(() => Open(real + "/"));
        Assert.Throws<ArgumentException>(() => Open(Path.Combine(real, "..", "real")));
    }

    [Fact]
    public async Task AnExportRootReplacedByASymlinkServesNothing()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ours");
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "HEAD"), "secret");
        using var fs = Open(root);
        var head = (await LookAsync(fs, NodeIds.RootId, "HEAD")).Id;

        Directory.Move(root, Path.Combine(t.Path, "moved"));
        File.CreateSymbolicLink(root, outside);

        Assert.Equal(FsStatus.SymlinkInPath, await GetAttrStatusAsync(fs, NodeIds.RootId));
        Assert.Equal(FsStatus.SymlinkInPath, await LookupStatusAsync(fs, NodeIds.RootId, "HEAD"));
        Assert.Equal(FsStatus.SymlinkInPath, await ReadDirStatusAsync(fs, NodeIds.RootId));
        var (result, text) = await ReadAsync(fs, head, 0, 100);
        Assert.Equal(FsStatus.SymlinkInPath, result.Status);
        Assert.Equal("", text);
    }

    [Fact]
    public async Task ASymlinkIsReportedAsItself_AndNeverReadThrough()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var outside = t.Sub("outside");
        var secret = Path.Combine(outside, "secret");
        File.WriteAllText(secret, "secret");
        File.SetUnixFileMode(secret, UnixFileMode.UserRead);
        File.CreateSymbolicLink(Path.Combine(root, "dir-link"), outside);
        File.CreateSymbolicLink(Path.Combine(root, "file-link"), secret);
        using var fs = Open(root);

        var dirLink = await LookAsync(fs, NodeIds.RootId, "dir-link");
        var fileLink = await LookAsync(fs, NodeIds.RootId, "file-link");

        Assert.Equal(FsNodeType.Symlink, dirLink.Type);
        Assert.Equal(FsNodeType.Symlink, fileLink.Type);
        Assert.Equal(0x1FFu, fileLink.Mode);
        Assert.Equal(Encoding.UTF8.GetByteCount(secret), fileLink.Size);
        Assert.Equal(new FsResult<string>(FsStatus.Ok, secret), await fs.ReadLinkAsync(fileLink.Id));
        var (result, text) = await ReadAsync(fs, fileLink.Id, 0, 100);
        Assert.Equal(FsStatus.Invalid, result.Status);
        Assert.Equal("", text);
        Assert.Equal(FsStatus.NotDirectory, await LookupStatusAsync(fs, dirLink.Id, "secret"));
        Assert.Equal(FsStatus.NotDirectory, await ReadDirStatusAsync(fs, dirLink.Id));
    }

    [Fact]
    public async Task ADirectoryReplacedByASymlinkRefusesWhatWasUnderIt()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var dir = Path.Combine(root, "objects");
        Directory.CreateDirectory(Path.Combine(dir, "ab"));
        File.WriteAllText(Path.Combine(dir, "ab", "cd"), "ours");
        var outside = t.Sub("outside");
        Directory.CreateDirectory(Path.Combine(outside, "ab"));
        File.WriteAllText(Path.Combine(outside, "ab", "cd"), "secret");
        using var fs = Open(root);
        var objects = (await LookAsync(fs, NodeIds.RootId, "objects")).Id;
        var ab = (await LookAsync(fs, objects, "ab")).Id;
        var cd = (await LookAsync(fs, ab, "cd")).Id;

        Directory.Move(dir, Path.Combine(root, "moved-away"));
        File.CreateSymbolicLink(dir, outside);

        var (result, text) = await ReadAsync(fs, cd, 0, 100);
        Assert.Equal(FsStatus.SymlinkInPath, result.Status);
        Assert.Equal("", text);
        Assert.Equal(FsStatus.SymlinkInPath, await GetAttrStatusAsync(fs, cd));
        Assert.Equal(FsStatus.SymlinkInPath, await ReadDirStatusAsync(fs, ab));
        Assert.Equal(FsStatus.SymlinkInPath, await LookupStatusAsync(fs, ab, "cd"));
        Assert.Equal(FsStatus.Stale, await ReadDirStatusAsync(fs, objects));
        Assert.Equal(FsNodeType.Symlink, (await LookAsync(fs, NodeIds.RootId, "objects")).Type);
    }

    [Fact]
    public async Task ReadingALinkThatIsntOneIsInvalid()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "HEAD"), "x");
        using var fs = Open(root);

        var head = (await LookAsync(fs, NodeIds.RootId, "HEAD")).Id;

        Assert.Equal(new FsResult<string>(FsStatus.Invalid, ""), await fs.ReadLinkAsync(head));
        Assert.Equal(FsStatus.Invalid, (await fs.ReadLinkAsync(NodeIds.RootId)).Status);
    }

    [Fact]
    public async Task ListingsHoldEveryEntry_DotNamesIncluded()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, ".tmp-123-pack"), "");
        File.WriteAllText(Path.Combine(root, "HEAD"), "");
        Directory.CreateDirectory(Path.Combine(root, ".hidden-dir"));
        Directory.CreateDirectory(Path.Combine(root, "objects"));
        File.CreateSymbolicLink(Path.Combine(root, "link"), "/nowhere");
        using var fs = Open(root);

        var entries = await ListAllAsync(fs, NodeIds.RootId);

        Assert.Equal(
            [".", "..", ".hidden-dir", ".tmp-123-pack", "HEAD", "link", "objects"],
            entries.Select(e => e.Name));
        Assert.All(entries.Take(2), e => Assert.Equal(NodeIds.RootId, e.Attributes.Id));
        Assert.Equal((await LookAsync(fs, NodeIds.RootId, ".tmp-123-pack")).Id, entries[3].Attributes.Id);
        Assert.Equal(FsNodeType.Symlink, entries[5].Attributes.Type);
        Assert.All(entries, e => Assert.Equal(Caller, e.Attributes.Owner));
    }

    [Fact]
    public async Task ASubdirectorysDotDotIsItsParent()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        Directory.CreateDirectory(Path.Combine(root, "refs", "heads"));
        using var fs = Open(root);
        var refs = (await LookAsync(fs, NodeIds.RootId, "refs")).Id;
        var heads = (await LookAsync(fs, refs, "heads")).Id;

        var entries = await ListAllAsync(fs, heads);

        Assert.Equal([(".", heads), ("..", refs)], entries.Select(e => (e.Name, e.Attributes.Id)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task ListingsResumeFromACookie(int pageSize)
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        for (var i = 0; i < 12; i++)
            File.WriteAllText(Path.Combine(root, $"{(i % 2 == 0 ? "." : "")}f{i:D2}"), "");
        using var fs = Open(root);
        var whole = await ListAllAsync(fs, NodeIds.RootId);

        var paged = await ListAllAsync(fs, NodeIds.RootId, pageSize);

        Assert.Equal(14, whole.Count);
        Assert.Equal(whole.Select(e => e.Name), paged.Select(e => e.Name));
        Assert.Equal(whole.Select(e => e.Attributes.Id), paged.Select(e => e.Attributes.Id));
    }

    [Fact]
    public async Task AListingPastTheEndIsEmptyAndComplete()
    {
        using var t = new TempDir();
        using var fs = Open(t.Sub("export"));

        var (status, listing) = await fs.ReadDirAsync(NodeIds.RootId, 99, 10, Caller);

        Assert.Equal(FsStatus.Ok, status);

        Assert.Empty(listing.Entries);
        Assert.True(listing.IsComplete);
        Assert.Equal(FsStatus.Invalid, (await fs.ReadDirAsync(NodeIds.RootId, 0, 0, Caller)).Status);
    }

    [Fact]
    public async Task ListingAFileIsRefused()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "HEAD"), "");
        using var fs = Open(root);

        var head = (await LookAsync(fs, NodeIds.RootId, "HEAD")).Id;

        Assert.Equal(FsStatus.NotDirectory, await ReadDirStatusAsync(fs, head));
        Assert.Equal(FsStatus.NotDirectory, await LookupStatusAsync(fs, head, "x"));
    }

    [Fact]
    public async Task ReadsAreBoundedAndReportTheEnd()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "file"), "0123456789");
        using var fs = Open(root);
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;

        Assert.Equal((new ReadResult(FsStatus.Ok, 4, false), "0123"), await ReadAsync(fs, id, 0, 4));
        Assert.Equal((new ReadResult(FsStatus.Ok, 4, false), "4567"), await ReadAsync(fs, id, 4, 4));
        Assert.Equal((new ReadResult(FsStatus.Ok, 2, true), "89"), await ReadAsync(fs, id, 8, 4));
        Assert.Equal((new ReadResult(FsStatus.Ok, 2, false), "01"), await ReadAsync(fs, id, 0, 2));
        Assert.Equal((new ReadResult(FsStatus.Ok, 10, true), "0123456789"), await ReadAsync(fs, id, 0, 10));
        Assert.Equal((new ReadResult(FsStatus.Ok, 0, true), ""), await ReadAsync(fs, id, 10, 4));
        Assert.Equal((new ReadResult(FsStatus.Ok, 0, true), ""), await ReadAsync(fs, id, 1000, 4));
        Assert.Equal(FsStatus.Invalid, (await fs.ReadAsync(id, -1, new byte[4])).Status);
    }

    [Fact]
    public async Task OneReadReturnsAtMostTheLimit()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllBytes(Path.Combine(root, "pack"), new byte[ExportFileSystem.MaxReadCount + 10]);
        using var fs = Open(root);
        var id = (await LookAsync(fs, NodeIds.RootId, "pack")).Id;

        var first = await fs.ReadAsync(id, 0, new byte[ExportFileSystem.MaxReadCount * 2]);
        var rest = await fs.ReadAsync(id, first.Count, new byte[ExportFileSystem.MaxReadCount * 2]);

        Assert.Equal(new ReadResult(FsStatus.Ok, ExportFileSystem.MaxReadCount, false), first);
        Assert.Equal(new ReadResult(FsStatus.Ok, 10, true), rest);
    }

    [Fact]
    public void AReadFillsTheBufferWhenTheFileGivesLessAtATimeBeforeItsEnd()
    {
        // A seq_file in /proc gives about a page a read, as a VM's file sharing can give less than asked for.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux's /proc gives short reads before the end");
        using var file = File.OpenHandle("/proc/self/maps");
        var buffer = new byte[ExportFileSystem.MaxReadCount];
        var once = Native.ReadAt(file, buffer, 0);

        var read = ExportFileSystem.ReadFile(file, 0, buffer);

        Assert.Equal((FsStatus.Ok, true), (read.Status, read.IsEndOfFile));
        Assert.True(read.Count > once, $"{read.Count} bytes read, and {once} by one pread");
        Assert.Equal(0, Native.ReadAt(file, buffer, read.Count));
    }

    [Fact]
    public async Task ReadingADirectoryIsRefused()
    {
        using var t = new TempDir();
        using var fs = Open(t.Sub("export"));

        Assert.Equal(FsStatus.IsDirectory, (await fs.ReadAsync(NodeIds.RootId, 0, new byte[4])).Status);
    }

    [Fact]
    public async Task ARenameSwappingASymlinkInForAFile_UnderTheCoresLocks_IsNeverReadThrough()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var directory = t.Sub("export", "a");
        var leaf = Path.Combine(directory, "secret.txt");
        WriteLookalike(leaf, "ours");
        var outside = Path.Combine(t.Sub("outside"), "host.txt");
        WriteLookalike(outside, "host");
        var link = Path.Combine(directory, "link");
        var spare = Path.Combine(directory, "spare");
        using var fs = Open(root);
        var a = (await LookAsync(fs, NodeIds.RootId, "a")).Id;

        // A symlink made and renamed over the file, then a file renamed back over it, as the core's symlink and
        // rename take their locks. The host file looks like the export's to a check of what was opened, so only
        // holding the locks from resolving until the open keeps it out.
        async Task SwapAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                using (await fs.Gate.SharedAsync())
                using (await fs.Locks.LockAsync(spare))
                    WriteLookalike(spare, "ours");
                using (await fs.Gate.ExclusiveAsync())
                using (await fs.Locks.LockAsync(link))
                    File.CreateSymbolicLink(link, outside);
                using (await fs.Gate.ExclusiveAsync())
                using (await fs.Locks.LockAsync(link, leaf))
                    File.Move(link, leaf, overwrite: true);
                using (await fs.Gate.ExclusiveAsync())
                using (await fs.Locks.LockAsync(spare, leaf))
                    File.Move(spare, leaf, overwrite: true);
                Linger();
            }
        }

        var (ours, host) = await RaceReadsAsync(fs, SwapAsync, async () =>
        {
            var found = await fs.LookupAsync(a, "secret.txt", Caller);
            return found.Status == FsStatus.Ok ? found.Value.Id : null;
        });

        Assert.Equal(0, host);
        Assert.True(ours > 0);
    }

    [Fact]
    public async Task ARenameSwappingASymlinkInForADirectoryOnTheWay_UnderTheCoresLocks_IsNeverReadThrough()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var directory = t.Sub("export", "d");
        var outside = t.Sub("outside");
        WriteLookalike(Path.Combine(directory, "secret.txt"), "ours");
        WriteLookalike(Path.Combine(outside, "secret.txt"), "host");
        var aside = Path.Combine(root, "aside");
        var link = Path.Combine(root, "link");
        using var fs = Open(root);

        // A directory renamed away and a symlink renamed into its place, and back. Each pair runs back to back under
        // the locks either rename takes, as two requests in a row do on an idle server. The host file looks like
        // the export's to a check of what was opened, so only holding the locks from resolving until the open keeps
        // it out.
        async Task SwapAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                using (await fs.Gate.ExclusiveAsync())
                using (await fs.Locks.LockAsync(link))
                    File.CreateSymbolicLink(link, outside);
                using (await fs.Gate.ExclusiveAsync())
                using (await fs.Locks.LockAsync(directory, aside, link))
                {
                    Directory.Move(directory, aside);
                    Directory.Move(link, directory);
                }

                using (await fs.Gate.ExclusiveAsync())
                using (await fs.Locks.LockAsync(aside, directory))
                {
                    File.Delete(directory);
                    Directory.Move(aside, directory);
                }

                Linger();
            }
        }

        var (ours, host) = await RaceReadsAsync(fs, SwapAsync, async () =>
        {
            var d = await fs.LookupAsync(NodeIds.RootId, "d", Caller);
            if (d.Status != FsStatus.Ok)
                return null;
            var found = await fs.LookupAsync(d.Value.Id, "secret.txt", Caller);
            return found.Status == FsStatus.Ok ? found.Value.Id : null;
        });

        Assert.Equal(0, host);
        Assert.True(ours > 0);
    }

    [Fact]
    public async Task AReadHoldsTheGateAndItsFilesStripe_WhileItOpensTheFile()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var file = Path.Combine(root, "file");
        File.WriteAllText(file, "ours");
        using var fs = Open(root);
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;
        var cancellation = TestContext.Current.CancellationToken;
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fs.BeforeOpenToRead = async _ =>
        {
            opening.TrySetResult();
            await release.Task;
        };

        var reading = Task.Run(async () => await ReadAsync(fs, id, 0, 4), cancellation);
        await opening.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
        var exclusive = fs.Gate.ExclusiveAsync().AsTask();
        var stripe = fs.Locks.LockAsync(file).AsTask();
        try
        {
            // Neither can be had until the read has opened the file, however long it takes to get there.
            await Task.Delay(200, cancellation);
            Assert.False(exclusive.IsCompleted);
            Assert.False(stripe.IsCompleted);
            Assert.False(reading.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(
            (new ReadResult(FsStatus.Ok, 4, true), "ours"),
            await reading.WaitAsync(TimeSpan.FromSeconds(30), cancellation));
        (await stripe.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Dispose();
        (await exclusive.WaitAsync(TimeSpan.FromSeconds(30), cancellation)).Dispose();
    }

    [Fact]
    public async Task AFifoTheHostMadeIsRefused_WithoutWaitingForAWriter()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        MakeFifo(Path.Combine(root, "fifo"));
        using var fs = Open(root);
        var id = (await LookAsync(fs, NodeIds.RootId, "fifo")).Id;

        // On another thread, so an open that waits fails the test rather than hanging it.
        var cancellation = TestContext.Current.CancellationToken;
        var result = await Task.Run(async () => await fs.ReadAsync(id, 0, new byte[4]), cancellation)
            .WaitAsync(TimeSpan.FromSeconds(10), cancellation);

        Assert.Equal(new ReadResult(FsStatus.Io, 0, false), result);
    }

    [Fact]
    public async Task ASymlinkTheHostSwapsInForAFile_AsItsOpened_IsNeverFollowed()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var leaf = Path.Combine(t.Sub("export", "a"), "secret.txt");
        File.WriteAllText(leaf, "ours");
        var moved = Path.Combine(t.Sub("outside"), "secret.txt");
        using var fs = Open(root);
        var a = (await LookAsync(fs, NodeIds.RootId, "a")).Id;
        var id = (await LookAsync(fs, a, "secret.txt")).Id;
        // The file itself moves outside the export and a symlink to it takes its place, so the file a followed link
        // opens is the very one stat'ed: only not following the link keeps it out.
        var swapped = false;
        fs.BeforeOpenToRead = _ =>
        {
            if (!swapped)
            {
                File.Move(leaf, moved);
                File.CreateSymbolicLink(leaf, moved);
                swapped = true;
            }

            return ValueTask.CompletedTask;
        };

        var (result, _) = await ReadAsync(fs, id, 0, 4);

        Assert.True(swapped);
        Assert.Equal(new ReadResult(FsStatus.Stale, 0, false), result);
    }

    [Fact]
    public async Task AFileTheHostReplacesWithALookalike_AsItsOpened_IsRefused()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var leaf = Path.Combine(root, "file");
        var spare = Path.Combine(t.Sub("outside"), "spare");
        WriteLookalike(leaf, "ours");
        using var fs = Open(root);
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;
        // Each time the read is about to open, another file with the same mode, size and time takes the path's place:
        // only its inode tells it apart from the file stat'ed.
        var swaps = 0;
        fs.BeforeOpenToRead = _ =>
        {
            WriteLookalike(spare, "host");
            File.Move(spare, leaf, overwrite: true);
            swaps++;
            return ValueTask.CompletedTask;
        };

        var (result, _) = await ReadAsync(fs, id, 0, 4);

        // Tried again, the ID names a file the path no longer holds.
        Assert.Equal(1, swaps);
        Assert.Equal(new ReadResult(FsStatus.Superseded, 0, false), result);
    }

    [Fact]
    public async Task AFileTheHostReplacesWithALookalike_BetweenItsResolutionAndItsOpen_IsRefused()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var leaf = Path.Combine(root, "file");
        var spare = Path.Combine(t.Sub("outside"), "spare");
        WriteLookalike(leaf, "ours");
        using var fs = Open(root);
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;
        // Once the read has stat'ed the path to resolve the ID, and before it opens the file, another file with the
        // same mode, size and time takes the path's place, as rsync -a or cp -p would make it.
        var swaps = 0;
        fs.Ids.BetweenFastLookups = path =>
        {
            if (path != leaf || swaps > 0)
                return;
            WriteLookalike(spare, "host");
            File.Move(spare, leaf, overwrite: true);
            swaps++;
        };

        var (result, _) = await ReadAsync(fs, id, 0, 4);

        // Tried again, the ID names a file the path no longer holds.
        Assert.Equal(1, swaps);
        Assert.Equal(new ReadResult(FsStatus.Superseded, 0, false), result);
    }

    [Theory]
    [InlineData(nameof(FileSystemKind.Local))]
    [InlineData(nameof(FileSystemKind.VmShared))]
    [InlineData(nameof(FileSystemKind.Unknown))]
    [InlineData(nameof(FileSystemKind.Overlay))]
    public async Task AFileTheHostAppendsTo_KeepsItsId_OnlyOnALocalFileSystemThatReportsBirthTimes(string fileSystem)
    {
        var kind = Enum.Parse<FileSystemKind>(fileSystem);
        using var t = new TempDir();
        var root = t.Sub("export");
        var path = Path.Combine(root, "file");
        File.WriteAllText(path, "ours");
        using var fs = Open(root, kind);
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;
        var isKept = kind == FileSystemKind.Local && Native.TryStat(path, out var stat) && stat.BirthTime is not null;

        File.AppendAllText(path, " and the host's");

        // An open to write the agent holds goes on writing the file, or gets ESTALE.
        var written = await fs.WriteAsync(id, 0, "OURS"u8.ToArray());
        var now = (await LookAsync(fs, NodeIds.RootId, "file")).Id;
        if (isKept)
        {
            Assert.Equal((FsStatus.Ok, id), (written.Status, now));
            Assert.Equal("OURS and the host's", (await ReadAsync(fs, id, 0, 100)).Text);
        }
        else
        {
            Assert.Equal(FsStatus.Superseded, written.Status);
            Assert.NotEqual(id, now);
            Assert.Equal("ours and the host's", (await ReadAsync(fs, now, 0, 100)).Text);
        }
    }

    [Theory]
    [InlineData(nameof(FileSystemKind.Overlay))]
    [InlineData(nameof(FileSystemKind.VmShared))]
    public async Task AWriteWhoseOpenMovesTheFilesChangeTime_AsAnOverlayCopyingItUpDoes_GoesThroughUnderItsId(
        string fileSystem)
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var path = Path.Combine(root, "file");
        File.WriteAllText(path, "ours");
        using var fs = Open(root, Enum.Parse<FileSystemKind>(fileSystem));
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;
        Assert.True(Native.TryStat(path, out var before));

        // Copying a lower layer's file up as it's opened to write keeps its inode, mode, size and modification time,
        // and moves its change time.
        var isCopiedUp = false;
        fs.BeforeOpenToWrite = opened =>
        {
            var deadline = Stopwatch.StartNew();
            FileStat after;
            do
            {
                File.SetUnixFileMode(opened, UnixFileMode.UserRead);
                File.SetUnixFileMode(opened, (UnixFileMode)before.Mode);
                Assert.True(Native.TryStat(opened, out after));
            }
            while (after.CTime == before.CTime && deadline.Elapsed < TimeSpan.FromSeconds(5));
            isCopiedUp = after.File == before.File && after.CTime != before.CTime;
        };

        var written = await fs.WriteAsync(id, 0, "OURS"u8.ToArray());

        Assert.True(isCopiedUp);
        Assert.Equal(FsStatus.Ok, written.Status);
        Assert.Equal("OURS", File.ReadAllText(path));
        Assert.Equal(id, (await LookAsync(fs, NodeIds.RootId, "file")).Id);
    }

    [Theory]
    [InlineData(nameof(FileSystemKind.VmShared), "write")]
    [InlineData(nameof(FileSystemKind.Unknown), "write")]
    [InlineData(nameof(FileSystemKind.Overlay), "write")]
    [InlineData(nameof(FileSystemKind.VmShared), "size")]
    [InlineData(nameof(FileSystemKind.VmShared), "mode")]
    [InlineData(nameof(FileSystemKind.Unknown), "mode")]
    [InlineData(nameof(FileSystemKind.Overlay), "mode")]
    public async Task AChangeRefusedAsTheHostRewritesTheFileInPlace_NeverGivesTheIdTheRewrittenFile(
        string fileSystem, string change)
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var leaf = Path.Combine(root, "file");
        File.WriteAllText(leaf, "ours");
        File.SetLastWriteTimeUtc(leaf, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        using var fs = Open(root, Enum.Parse<FileSystemKind>(fileSystem));
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;

        // Once the change is checked, the same file gets more bytes and a later time: another file, where the inode
        // and birth time don't name one, which the change mustn't open or record as the ID's.
        fs.BeforeChange = path =>
        {
            File.AppendAllText(path, " and the host's");
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));
            return ValueTask.CompletedTask;
        };

        var status = change switch
        {
            "write" => (await fs.WriteAsync(id, 0, "OURS"u8.ToArray())).Status,
            "size" => (await fs.SetAttrAsync(id, new(Size: 1), Caller)).Status,
            _ => (await fs.SetAttrAsync(id, new(Mode: 0x180), Caller)).Status,
        };
        fs.BeforeChange = null;

        Assert.Equal(FsStatus.Io, status);
        Assert.Equal("ours and the host's", File.ReadAllText(leaf));
        Assert.NotEqual(id, (await LookAsync(fs, NodeIds.RootId, "file")).Id);
        Assert.Equal(FsStatus.Superseded, await GetAttrStatusAsync(fs, id));
    }

    [Fact]
    public async Task OnAVmShare_AFileTheHostRewritesInPlace_AsItsOpened_IsRefused()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var leaf = Path.Combine(root, "file");
        WriteLookalike(leaf, "ours");
        using var fs = Open(root, FileSystemKind.VmShared);
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;
        // Each time the read is about to open, the same file gets other contents of the same size and a later time:
        // only the time tells it apart from what was stat'ed.
        var rewrites = 0;
        fs.BeforeOpenToRead = path =>
        {
            rewrites++;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
                stream.Write("host"u8);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, rewrites, DateTimeKind.Utc));
            return ValueTask.CompletedTask;
        };

        var (result, _) = await ReadAsync(fs, id, 0, 4);

        // Tried again, the ID names the file as it was, which the path no longer holds.
        Assert.Equal(1, rewrites);
        Assert.Equal(new ReadResult(FsStatus.Superseded, 0, false), result);
    }

    [Fact]
    public async Task OnALocalFileSystemWithBirthTimes_AFileTheHostRewritesInPlaceAsItsOpened_IsOpenedAgainUnderItsId()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var leaf = Path.Combine(root, "file");
        WriteLookalike(leaf, "ours");
        Assert.SkipUnless(
            Native.TryStat(leaf, out var stat) && stat.BirthTime is not null,
            "the temp dir's file system reports no birth times");
        using var fs = Open(root, FileSystemKind.Local);
        var id = (await LookAsync(fs, NodeIds.RootId, "file")).Id;
        var rewrites = 0;
        fs.BeforeOpenToRead = path =>
        {
            if (rewrites++ == 0)
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
                    stream.Write("host"u8);
                File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));
            }

            return ValueTask.CompletedTask;
        };

        var result = await ReadAsync(fs, id, 0, 4);

        // The open saw the file changed since it was stat'ed, and resolved it again: the same file, so the same ID.
        Assert.Equal((2, new ReadResult(FsStatus.Ok, 4, true), "host"), (rewrites, result.Result, result.Text));
    }

    [Fact]
    public async Task AHostSwappingASymlinkInForAFile_IsCaughtByCheckingWhatWasOpened()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var directory = t.Sub("export", "a");
        var leaf = Path.Combine(directory, "secret.txt");
        File.WriteAllText(leaf, "ours");
        var outside = Path.Combine(t.Sub("outside"), "host.txt");
        File.WriteAllText(outside, "host file");
        var link = Path.Combine(directory, "link");
        var spare = Path.Combine(directory, "spare");
        using var fs = Open(root);
        var a = (await LookAsync(fs, NodeIds.RootId, "a")).Id;

        // The host's own renames take none of the core's locks, so only checking that the file opened is the one
        // resolved keeps the host file out.
        Task SwapAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                File.WriteAllText(spare, "ours");
                File.CreateSymbolicLink(link, outside);
                File.Move(link, leaf, overwrite: true);
                File.Move(spare, leaf, overwrite: true);
                Linger();
            }

            return Task.CompletedTask;
        }

        var (ours, host) = await RaceReadsAsync(fs, SwapAsync, async () =>
        {
            var found = await fs.LookupAsync(a, "secret.txt", Caller);
            return found.Status == FsStatus.Ok ? found.Value.Id : null;
        });

        Assert.Equal(0, host);
        Assert.True(ours > 0);
    }

    [Fact]
    public async Task EveryOperationWaitsWhileTheGateIsHeldExclusive()
    {
        using var t = new TempDir();
        var (fs, operations) = await OperationsAsync(t);
        using var _ = fs;

        foreach (var (_, operation) in operations)
        {
            var gate = await fs.Gate.ExclusiveAsync();
            await AssertWaitsAsync(operation, gate.Dispose);
        }
    }

    [Fact]
    public async Task EveryOperationWaitsForTheStripeOfThePathItUses()
    {
        using var t = new TempDir();
        var (fs, operations) = await OperationsAsync(t);
        using var _ = fs;

        foreach (var (path, operation) in operations)
        {
            var stripe = await fs.Locks.LockAsync(path);
            await AssertWaitsAsync(operation, stripe.Dispose);
        }
    }

    /// <summary>Opens an export and lists each kind of operation with the path whose stripe it takes.</summary>
    private static async Task<(ExportFileSystem Fs, List<(string Path, Func<Task> Run)> Operations)> OperationsAsync(
        TempDir t)
    {
        var root = t.Sub("export");
        var head = Path.Combine(root, "HEAD");
        File.WriteAllText(head, "ref: refs/heads/main\n");
        var refs = t.Sub("export", "refs");
        var link = Path.Combine(root, "link");
        File.CreateSymbolicLink(link, "HEAD");
        var fs = Open(root);
        var headId = (await LookAsync(fs, NodeIds.RootId, "HEAD")).Id;
        var refsId = (await LookAsync(fs, NodeIds.RootId, "refs")).Id;
        var linkId = (await LookAsync(fs, NodeIds.RootId, "link")).Id;
        List<(string, Func<Task>)> operations =
        [
            (head, async () => Assert.Equal(FsStatus.Ok, await GetAttrStatusAsync(fs, headId))),
            (head, async () => Assert.Equal(FsStatus.Ok, await LookupStatusAsync(fs, NodeIds.RootId, "HEAD"))),
            (head, async () => Assert.Equal(FsStatus.Ok, (await fs.ReadAsync(headId, 0, new byte[4])).Status)),
            (link, async () => Assert.Equal(FsStatus.Ok, (await fs.ReadLinkAsync(linkId)).Status)),
            (refs, async () => Assert.Equal(FsStatus.Ok, await ReadDirStatusAsync(fs, refsId))),
        ];
        return (fs, operations);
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

    /// <summary>
    /// Writes a 4-character file with a fixed modification time, so files written so have the same type, mode, size
    /// and time and only their contents tell them apart.
    /// </summary>
    private static void WriteLookalike(string path, string text)
    {
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>Makes a FIFO, which .NET has no call for.</summary>
    private static void MakeFifo(string path)
    {
        using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [path])) ?? throw new IOException("no mkfifo");
        mkfifo.WaitForExit();
        Assert.Equal(0, mkfifo.ExitCode);
    }

    /// <summary>Keeps the export as it was for a moment between swaps.</summary>
    /// <remarks>
    /// Readers take the gate once per operation, and a lookup and a read in a row must find the file in place.
    /// </remarks>
    private static void Linger()
    {
        var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20_000;
        while (Stopwatch.GetTimestamp() < until)
            Thread.SpinWait(10);
    }

    /// <summary>The most races <see cref="RaceReadsAsync"/> runs to see a read return the export's content.</summary>
    private const int MaxRaces = 15;

    /// <summary>Reads a file over and over from several tasks while a swapper runs, a second at a time, until a
    /// read has returned the export's content.</summary>
    /// <remarks>
    /// A loaded machine can starve the readers or the swapper for a whole second, with no read finding the file in
    /// place, so the race runs again (at most <see cref="MaxRaces"/> times) until one has. Every read of every race
    /// counts, and a race that returns the host's file ends it, so it fails however many races it took.
    /// </remarks>
    /// <param name="fs">The export to read through.</param>
    /// <param name="swap">Swaps the file until cancelled.</param>
    /// <param name="find">Looks the file up, at the start and once its ID is forgotten.</param>
    /// <returns>How many reads returned the export's content, and how many anything else.</returns>
    private static async Task<(int Ours, int Host)> RaceReadsAsync(
        ExportFileSystem fs, Func<CancellationToken, Task> swap, Func<Task<ulong?>> find)
    {
        var ours = 0;
        var host = 0;
        for (var race = 0; race < MaxRaces && host == 0 && ours == 0; race++)
        {
            var (racedOurs, racedHost) = await RaceReadsOnceAsync(fs, swap, find);
            ours += racedOurs;
            host += racedHost;
        }

        return (ours, host);
    }

    private static async Task<(int Ours, int Host)> RaceReadsOnceAsync(
        ExportFileSystem fs, Func<CancellationToken, Task> swap, Func<Task<ulong?>> find)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(1));
        var ours = 0;
        var host = 0;

        async Task ReadAsync()
        {
            var buffer = new byte[16];
            ulong? id = null;
            while (!stop.IsCancellationRequested)
            {
                id ??= await find();
                if (id is not { } known)
                {
                    await Task.Yield();
                    continue;
                }

                var result = await fs.ReadAsync(known, 0, buffer);
                if (result.Status != FsStatus.Ok)
                {
                    if (!fs.Ids.TryGetPath(known, out _, out _))
                        id = null;
                    continue;
                }

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                Interlocked.Increment(ref text == "ours" ? ref ours : ref host);
            }
        }

        var swapping = Task.Run(() => swap(stop.Token), TestContext.Current.CancellationToken);
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(ReadAsync, TestContext.Current.CancellationToken));
        await Task.WhenAll([swapping, .. readers]);
        return (ours, host);
    }

    [Fact]
    public async Task OnAFileSystemThatFoldsNames_ALookupFindsOnlyTheOnDiskSpelling()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "index"), "");
        File.WriteAllText(Path.Combine(root, "caf\u00e9"), "");
        Directory.CreateDirectory(Path.Combine(root, "refs"));
        using var fs = Open(root);
        Assert.SkipUnless(fs.FoldsNames, "the temp dir's file system tells names apart by case and normalization");

        var index = await LookAsync(fs, NodeIds.RootId, "index");
        var cafe = await LookAsync(fs, NodeIds.RootId, "caf\u00e9");
        var refs = await LookAsync(fs, NodeIds.RootId, "refs");

        foreach (var spelling in new[] { "INDEX", "Index", "indeX", "CAF\u00c9", "cafe\u0301", "REFS", "Refs" })
            Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, NodeIds.RootId, spelling));
        Assert.Equal(index.Id, (await LookAsync(fs, NodeIds.RootId, "index")).Id);
        Assert.Equal(cafe.Id, (await LookAsync(fs, NodeIds.RootId, "caf\u00e9")).Id);
        Assert.Equal(FsNodeType.Directory, refs.Type);
        Assert.Equal(4, fs.Ids.Count);
    }

    [Fact]
    public async Task OnAFileSystemThatFoldsNames_ANewNameSpelledLikeAnEntryAnotherWayIsTaken()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "index"), "");
        File.WriteAllText(Path.Combine(root, "caf\u00e9"), "");
        using var fs = Open(root);
        Assert.SkipUnless(fs.FoldsNames, "the temp dir's file system tells names apart by case and normalization");
        var (_, directory) = await fs.GetAttrAsync(NodeIds.RootId, Caller);

        Assert.Equal(FsStatus.Ok, fs.CheckNewName(root, directory, "index"));
        Assert.Equal(FsStatus.Ok, fs.CheckNewName(root, directory, "index.lock"));
        Assert.Equal(FsStatus.Exists, fs.CheckNewName(root, directory, "INDEX"));
        Assert.Equal(FsStatus.Exists, fs.CheckNewName(root, directory, "cafe\u0301"));

        // A change through the server drops the snapshot; one by the host shows in the directory's time.
        File.WriteAllText(Path.Combine(root, "TMPIDX"), "");
        fs.Names.Invalidate(NodeIds.RootId);
        var (_, changed) = await fs.GetAttrAsync(NodeIds.RootId, Caller);
        Assert.Equal(FsStatus.Exists, fs.CheckNewName(root, changed, "tmpidx"));
        Assert.Equal(FsStatus.Ok, fs.CheckNewName(root, changed, "TMPIDX"));
        Assert.Equal(FsStatus.Ok, (await fs.LookupAsync(NodeIds.RootId, "TMPIDX", Caller)).Status);
    }

    [Fact]
    public async Task OnAFileSystemThatFoldsNames_ANameTheHostAddsWithoutChangingTheDirectorysTime_IsFoundAsSpelled()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var objects = Directory.CreateDirectory(Path.Combine(root, "objects")).FullName;
        File.WriteAllText(Path.Combine(objects, "ab"), "");
        var settled = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(objects, settled);
        var folding = new NameFolding();
        // Where the times are trusted, so the directory's listing is kept.
        using var fs = OpenFolding(root, FileSystemKind.Local, folding);
        var directory = await LookAsync(fs, NodeIds.RootId, "objects");
        await LookAsync(fs, directory.Id, "ab");

        // The host adds entries and the directory keeps its time, as Docker Desktop's file sharing shows it.
        File.WriteAllText(Path.Combine(objects, "cd"), "");
        Directory.SetLastWriteTimeUtc(objects, settled);
        var cd = await LookAsync(fs, directory.Id, "cd");
        File.WriteAllText(Path.Combine(objects, "ef"), "");
        folding.Alias(Path.Combine(objects, "ef"), "EF");
        folding.Alias(Path.Combine(objects, "cd"), "CD");
        Directory.SetLastWriteTimeUtc(objects, settled);

        Assert.Equal(FsNodeType.File, cd.Type);
        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, directory.Id, "EF"));
        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, directory.Id, "CD"));
        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, directory.Id, "gh"));
        Assert.Equal(FsNodeType.File, (await LookAsync(fs, directory.Id, "ef")).Type);
        Assert.Equal(settled, (await fs.GetAttrAsync(directory.Id, Caller)).Value.MTime);
    }

    [Fact]
    public async Task OnAFileSystemThatFoldsNames_AKeptListingThatLacksANameTheHostAdded_LetsNoOtherSpellingBeMade()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var heads = Directory.CreateDirectory(Path.Combine(root, "heads")).FullName;
        File.WriteAllText(Path.Combine(heads, "main"), "");
        var settled = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(heads, settled);
        var folding = new NameFolding();
        using var fs = OpenFolding(root, FileSystemKind.Local, folding);
        var directory = await LookAsync(fs, NodeIds.RootId, "heads");
        var (_, attributes) = await fs.GetAttrAsync(directory.Id, Caller);
        Assert.Equal(FsStatus.Ok, fs.CheckNewName(heads, attributes, "main"));

        File.WriteAllText(Path.Combine(heads, "topic"), "");
        folding.Alias(Path.Combine(heads, "topic"), "TOPIC");
        Directory.SetLastWriteTimeUtc(heads, settled);
        var (_, unchanged) = await fs.GetAttrAsync(directory.Id, Caller);
        Assert.Equal(attributes.MTime, unchanged.MTime);
        Assert.Equal(FsStatus.Exists, fs.CheckNewName(heads, unchanged, "TOPIC"));

        File.WriteAllText(Path.Combine(heads, "next"), "");
        folding.Alias(Path.Combine(heads, "next"), "Next");
        Directory.SetLastWriteTimeUtc(heads, settled);
        Assert.Equal(FsStatus.Ok, fs.CheckNewName(heads, unchanged, "next"));
        Assert.Equal(FsStatus.Exists, fs.CheckNewName(heads, unchanged, "Next"));
        Assert.Equal(FsStatus.Ok, fs.CheckNewName(heads, unchanged, "other"));
    }

    [Fact]
    public async Task WhereStatsArentTrusted_AListingShowsWhatTheHostAddsWithoutChangingTheDirectorysTime()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var heads = Directory.CreateDirectory(Path.Combine(root, "heads")).FullName;
        File.WriteAllText(Path.Combine(heads, "a"), "");
        var settled = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(heads, settled);
        // The clock stands still, so a listing kept for lookups never runs out here.
        using var fs = Open(root, FileSystemKind.VmShared, new ManualTimeProvider(DateTimeOffset.UtcNow));
        var directory = await LookAsync(fs, NodeIds.RootId, "heads");
        Assert.Equal([".", "..", "a"], (await ListAllAsync(fs, directory.Id)).Select(e => e.Name));

        File.WriteAllText(Path.Combine(heads, "b"), "");
        Directory.SetLastWriteTimeUtc(heads, settled);
        Assert.Equal([".", "..", "a", "b"], (await ListAllAsync(fs, directory.Id)).Select(e => e.Name));
        Assert.Equal(FsStatus.Ok, await LookupStatusAsync(fs, directory.Id, "b"));

        File.Delete(Path.Combine(heads, "a"));
        Directory.SetLastWriteTimeUtc(heads, settled);
        Assert.Equal([".", "..", "b"], (await ListAllAsync(fs, directory.Id)).Select(e => e.Name));
        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, directory.Id, "a"));
        Assert.Equal(settled, (await fs.GetAttrAsync(directory.Id, Caller)).Value.MTime);
    }

    [Fact]
    public async Task WhereStatsArentTrusted_ALaterPageGoesOnFromTheListingItsFirstMade()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var heads = Directory.CreateDirectory(Path.Combine(root, "heads")).FullName;
        File.WriteAllText(Path.Combine(heads, "a"), "");
        File.WriteAllText(Path.Combine(heads, "c"), "");
        var settled = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(heads, settled);
        using var fs = Open(root, FileSystemKind.VmShared, new ManualTimeProvider(DateTimeOffset.UtcNow));
        var directory = await LookAsync(fs, NodeIds.RootId, "heads");

        var (status, first) = await fs.ReadDirAsync(directory.Id, 0, 3, Caller);
        File.WriteAllText(Path.Combine(heads, "b"), "");
        Directory.SetLastWriteTimeUtc(heads, settled);
        var (_, rest) = await fs.ReadDirAsync(directory.Id, first.Entries[^1].Cookie, 10, Caller);

        Assert.Equal(FsStatus.Ok, status);
        Assert.Equal([".", "..", "a"], first.Entries.Select(e => e.Name));
        Assert.Equal(["c"], rest.Entries.Select(e => e.Name));
        Assert.True(rest.IsComplete);
    }

    [Fact]
    public async Task OnAShareThatFoldsNames_AListingKeptForLookupsRunsOutAfterItsLifetime()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var heads = Directory.CreateDirectory(Path.Combine(root, "heads")).FullName;
        File.WriteAllText(Path.Combine(heads, "topic"), "");
        var settled = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(heads, settled);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var folding = new NameFolding();
        using var fs = OpenFolding(root, FileSystemKind.VmShared, folding, clock);
        var directory = await LookAsync(fs, NodeIds.RootId, "heads");
        await LookAsync(fs, directory.Id, "topic");

        // The host respells the name and the directory keeps its time.
        File.Move(Path.Combine(heads, "topic"), Path.Combine(heads, "Topic"));
        folding.Alias(Path.Combine(heads, "Topic"), "topic");
        Directory.SetLastWriteTimeUtc(heads, settled);
        // Within its lifetime the kept listing answers a name it has on its own.
        var kept = await LookupStatusAsync(fs, directory.Id, "topic");
        clock.Advance(new GitFilterOptions().UntrustedListingLifetime);

        Assert.Equal(FsStatus.Ok, kept);
        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, directory.Id, "topic"));
        Assert.Equal(FsNodeType.File, (await LookAsync(fs, directory.Id, "Topic")).Type);
    }

    [Fact]
    public async Task OnAFileSystemThatTellsNamesApart_EverySpellingIsItsOwn()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "index"), "");
        using var fs = Open(root);
        Assert.SkipWhen(fs.FoldsNames, "the temp dir's file system folds names");
        var (_, directory) = await fs.GetAttrAsync(NodeIds.RootId, Caller);

        Assert.Equal(FsStatus.NotFound, await LookupStatusAsync(fs, NodeIds.RootId, "INDEX"));
        Assert.Equal(FsStatus.Ok, fs.CheckNewName(root, directory, "INDEX"));
    }

    [Fact]
    public async Task OpeningAnExportLeavesNothingBehind()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "HEAD"), "");
        using var fs = Open(root);

        Assert.Equal(["HEAD"], Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName));
        Assert.Equal([".", "..", "HEAD"], (await ListAllAsync(fs, NodeIds.RootId)).Select(e => e.Name));
    }

    [Fact]
    public async Task AListingSeesTheHostsChanges()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        File.WriteAllText(Path.Combine(root, "b"), "");
        using var fs = Open(root);
        var before = await ListAllAsync(fs, NodeIds.RootId);
        var time = Directory.GetLastWriteTimeUtc(root);

        File.WriteAllText(Path.Combine(root, "a"), "");
        File.Delete(Path.Combine(root, "b"));
        Directory.SetLastWriteTimeUtc(root, time.AddSeconds(1));

        Assert.Equal([".", "..", "b"], before.Select(e => e.Name));
        Assert.Equal([".", "..", "a"], (await ListAllAsync(fs, NodeIds.RootId)).Select(e => e.Name));
    }

    [Fact]
    public async Task ASupersededIdIsntStale_AndThePathAnswersForItsNewId()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var head = Path.Combine(root, "HEAD");
        File.WriteAllText(head, "ref: refs/heads/main\n");
        using var fs = Open(root);
        var first = (await LookAsync(fs, NodeIds.RootId, "HEAD")).Id;

        Assert.True(fs.Ids.TryNewVersion(head, out var second));

        Assert.NotEqual(first, second);
        Assert.Equal(FsStatus.Superseded, await GetAttrStatusAsync(fs, first));
        Assert.Equal(FsStatus.Superseded, (await fs.ReadAsync(first, 0, new byte[4])).Status);
        Assert.Equal(second, (await LookAsync(fs, NodeIds.RootId, "HEAD")).Id);
        Assert.Equal(FsStatus.Ok, await GetAttrStatusAsync(fs, second));
        Assert.True(fs.Ids.ForgetVersion(first));
        Assert.Equal(FsStatus.Stale, await GetAttrStatusAsync(fs, first));
    }

    [Fact]
    public async Task AnIdSupersededWhileItWaitsForItsStripeIsntStale()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var head = Path.Combine(root, "HEAD");
        File.WriteAllText(head, "ref: refs/heads/main\n");
        using var fs = Open(root);
        var first = (await LookAsync(fs, NodeIds.RootId, "HEAD")).Id;

        var stripe = await fs.Locks.LockAsync(head);
        var waiting = Task.Run(async () => await GetAttrStatusAsync(fs, first), TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        Assert.True(fs.Ids.TryNewVersion(head, out _));
        stripe.Dispose();

        Assert.Equal(
            FsStatus.Superseded,
            await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AChangeToANameWaitsForTheDirectorysStripe_AndTheNamesOwn()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var refs = t.Sub("export", "refs");
        using var fs = Open(root);
        var refsId = (await LookAsync(fs, NodeIds.RootId, "refs")).Id;

        foreach (var path in new[] { refs, Path.Combine(refs, "new") })
        {
            var stripe = await fs.Locks.LockAsync(path);
            await AssertWaitsAsync(
                async () =>
                {
                    using var gate = await fs.Gate.SharedAsync();
                    var resolved = await fs.ResolveEntryLockedAsync(refsId, "new", Caller);
                    using var locks = resolved.Locks;
                    Assert.Equal(FsStatus.Ok, resolved.Status);
                    Assert.Equal(refs, resolved.Path);
                    Assert.Equal(refsId, resolved.Attributes.Id);
                },
                stripe.Dispose);
        }
    }

    [Fact]
    public async Task ARenameWaitsForTheStripesOfItsSourceItsTargetAndTheTargetsDirectory()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var from = t.Sub("export", "from");
        var to = t.Sub("export", "to");
        File.WriteAllText(Path.Combine(from, "a"), "");
        using var fs = Open(root);
        var fromId = (await LookAsync(fs, NodeIds.RootId, "from")).Id;
        var toId = (await LookAsync(fs, NodeIds.RootId, "to")).Id;

        foreach (var path in new[] { Path.Combine(from, "a"), Path.Combine(to, "b"), to })
        {
            var stripe = await fs.Locks.LockAsync(path);
            await AssertWaitsAsync(
                async () =>
                {
                    using var gate = await fs.Gate.SharedAsync();
                    var resolved = await fs.ResolveRenameLockedAsync(fromId, "a", toId, "b", Caller);
                    using var locks = resolved.Locks;
                    Assert.Equal(FsStatus.Ok, resolved.Status);
                    Assert.Equal((from, to), (resolved.FromDirectory, resolved.ToDirectory));
                    Assert.Equal((fromId, toId), (resolved.FromAttributes.Id, resolved.ToAttributes.Id));
                },
                stripe.Dispose);
        }
    }

    [Fact]
    public async Task ARenameNeedsTwoDirectoriesAndTwoNames()
    {
        using var t = new TempDir();
        var root = t.Sub("export");
        var file = Path.Combine(root, "file");
        File.WriteAllText(file, "");
        using var fs = Open(root);
        var fileId = (await LookAsync(fs, NodeIds.RootId, "file")).Id;

        async Task<FsStatus> RenameStatusAsync(ulong fromId, string fromName, ulong toId, string toName)
        {
            using var gate = await fs.Gate.SharedAsync();
            var resolved = await fs.ResolveRenameLockedAsync(fromId, fromName, toId, toName, Caller);
            resolved.Locks.Dispose();
            return resolved.Status;
        }

        Assert.Equal(FsStatus.NotDirectory, await RenameStatusAsync(fileId, "a", NodeIds.RootId, "b"));
        Assert.Equal(FsStatus.NotDirectory, await RenameStatusAsync(NodeIds.RootId, "file", fileId, "b"));
        Assert.Equal(FsStatus.Invalid, await RenameStatusAsync(NodeIds.RootId, "..", NodeIds.RootId, "b"));
        Assert.Equal(FsStatus.Invalid, await RenameStatusAsync(NodeIds.RootId, "file", NodeIds.RootId, "a/b"));
        Assert.Equal(FsStatus.Stale, await RenameStatusAsync(NodeIds.RootId, "file", 2, "b"));
        Assert.Equal(FsStatus.Ok, await RenameStatusAsync(NodeIds.RootId, "file", NodeIds.RootId, "b"));

        // Every stripe was released.
        using var all = await fs.Locks.LockAsync(file, Path.Combine(root, "b"), root).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task OnALinuxFileSystemThatIsntAVmShare_OpeningAnExportWritesNothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy tells a file system's kind only on Linux");
        using var t = new TempDir();
        var root = t.Sub("export");
        Assert.SkipWhen(
            FileSystemTypes.Classify(Native.FileSystemType(root)) == FileSystemKind.VmShared,
            "the temp dir is on a VM's file sharing, where the name-folding probe makes a scratch file");
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(root, time);

        using var fs = Open(root);

        Assert.Equal(time, Directory.GetLastWriteTimeUtc(root));
        Assert.Equal(FsStatus.Ok, await GetAttrStatusAsync(fs, NodeIds.RootId));
    }
}

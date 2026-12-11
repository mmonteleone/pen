using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Proxy.GitFilter.Fuse;
using Pen.Proxy.Platform;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class FuseServerTests
{
    private const string ExistingObject = "objects/01/23456789abcdef0123456789abcdef012345";
    private const string Todo = "rebase-merge/git-rebase-todo";
    private const ulong Root = NodeIds.RootId;
    private const uint ReadOnly = 0;
    private const uint WriteOnly = 1;
    private const uint ReadWrite = 2;
    private const uint CreateExclusive = 0xC0;
    private const uint Create = 0x40;
    private const uint Truncate = 0x200;
    private const string Pack = "objects/pack/pack-1.pack";

    /// <summary>Requests are served one at a time unless a test says otherwise, so they're answered in order.</summary>
    private static readonly GitFilterOptions InOrder = new() { MaxConcurrentRequests = 1 };

    private static uint Octal(string mode) => Convert.ToUInt32(mode, 8);

    /// <summary>Lays out a git dir with an existing object, a ref, a todo list and a submodule's git dir.</summary>
    private static string MakeGitDir(TempDir t)
    {
        var root = t.Sub("repo.git");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(root, "config"), "[core]\n");
        File.WriteAllText(Path.Combine(root, "index"), "DIRC");
        t.Sub("repo.git", "objects", "01");
        File.WriteAllText(Path.Combine(root, ExistingObject), "trusted");
        File.SetUnixFileMode(Path.Combine(root, ExistingObject), (UnixFileMode)Octal("444"));
        t.Sub("repo.git", "objects", "pack");
        File.WriteAllText(Path.Combine(root, Pack), "PACK old");
        File.WriteAllText(Path.Combine(t.Sub("repo.git", "refs", "heads"), "main"), "1111\n");
        File.WriteAllText(Path.Combine(t.Sub("repo.git", "rebase-merge"), "git-rebase-todo"), "pick 1 first\n");
        var sub = t.Sub("repo.git", "modules", "sub");
        File.WriteAllText(Path.Combine(sub, "HEAD"), "ref: refs/heads/main\n");
        t.Sub("repo.git", "modules", "sub", "objects");
        t.Sub("repo.git", "modules", "sub", "refs");
        return root;
    }

    private static Task<FuseTestSession> StartAsync(string root) => FuseTestSession.StartAsync(root, InOrder);

    private static void AssertError(int errno, FuseReply reply) => Assert.Equal(-errno, reply.Error);

    private static void AssertRefusal(FuseTestSession s, GitChange operation, string path)
    {
        var refusal = s.Refusal();
        Assert.Equal((s.Export.Root, operation, path), (refusal.Export, refusal.Operation, refusal.Path));
        Assert.False(string.IsNullOrEmpty(refusal.Reason));
    }

    private static Task<FuseReply> CreateAsync(
        FuseTestSession s, ulong directory, string name, uint flags, ulong unique = 0, string mode = "644") =>
        s.SendAsync(
            FuseOpcode.Create,
            directory,
            FuseTestSession.Bytes(new FuseLayout.CreateIn { Flags = flags, Mode = 0x8000 | Octal(mode) }, name),
            unique: unique);

    private static Task<FuseReply> SetAttrAsync(FuseTestSession s, ulong id, FuseLayout.SetAttrIn set) =>
        s.SendAsync(FuseOpcode.SetAttr, id, FuseTestSession.Bytes(set));

    /// <summary>Gets the handle a CREATE reply gives, after its entry.</summary>
    private static ulong HandleOf(FuseReply created) =>
        MemoryMarshal.Read<FuseLayout.OpenOut>(created.Body.AsSpan(Unsafe.SizeOf<FuseLayout.EntryOut>())).Fh;

    /// <summary>Waits for a task, failing the test if it takes too long.</summary>
    private static Task Within(Task task) =>
        task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

    private static Task<FuseReply> RenameAsync(
        FuseTestSession s, ulong fromDirectory, string from, ulong toDirectory, string to, uint? flags = null) =>
        flags is { } given
            ? s.SendAsync(
                FuseOpcode.Rename2,
                fromDirectory,
                FuseTestSession.Bytes(new FuseLayout.Rename2In { NewDir = toDirectory, Flags = given }, from, to))
            : s.SendAsync(
                FuseOpcode.Rename,
                fromDirectory,
                FuseTestSession.Bytes(new FuseLayout.RenameIn { NewDir = toDirectory }, from, to));

    private static Task<FuseReply> FsyncAsync(FuseTestSession s, FuseOpcode opcode, ulong id, ulong handle) =>
        s.SendAsync(opcode, id, FuseTestSession.Bytes(new FuseLayout.FsyncIn { Fh = handle }));

    private static Task<FuseReply> AccessAsync(
        FuseTestSession s, ulong id, uint mask, uint uid = FuseTestSession.Uid) =>
        s.SendAsync(FuseOpcode.Access, id, FuseTestSession.Bytes(new FuseLayout.AccessIn { Mask = mask }), uid: uid);

    // INIT

    [Fact]
    public async Task InitNegotiatesMinor31_WithA64ByteReplyAndOnlyTheWantedFlags()
    {
        using var t = new TempDir();
        await using var s = FuseTestSession.StartUninitialized(MakeGitDir(t));

        var reply = await s.InitAsync(7, 40, FuseTestSession.AllFlags);

        Assert.Equal(64, reply.Body.Length);
        var init = reply.Read<FuseLayout.InitOut>();
        Assert.Equal((7u, 31u), (init.Major, init.Minor));
        Assert.Equal(FuseServer.WantedFlags, init.Flags);
        Assert.Equal((uint)(1 << 20), init.MaxWrite);
        Assert.Equal((ushort)((1 << 20) / Environment.SystemPageSize), init.MaxPages);
        Assert.Equal((128u * 1024, 1u), (init.MaxReadahead, init.TimeGran));
    }

    [Fact]
    public async Task InitNeverTakesTheWriteBackCacheReaddirplusOrAtomicTruncation()
    {
        const uint AtomicOTrunc = 1 << 3;
        const uint DoReaddirplus = 1 << 13;
        const uint ReaddirplusAuto = 1 << 14;
        const uint WritebackCache = 1 << 16;
        const uint PosixLocks = 1 << 1;
        using var t = new TempDir();
        await using var s = FuseTestSession.StartUninitialized(MakeGitDir(t));

        var init = (await s.InitAsync(7, 31, FuseTestSession.AllFlags)).Read<FuseLayout.InitOut>();

        Assert.Equal(0u, init.Flags & (AtomicOTrunc | DoReaddirplus | ReaddirplusAuto | WritebackCache | PosixLocks));
    }

    [Fact]
    public async Task InitKeepsAnOlderKernelsMinorVersionAndOnlyTheFlagsItOffers()
    {
        using var t = new TempDir();
        await using var s = FuseTestSession.StartUninitialized(MakeGitDir(t));

        var init = (await s.InitAsync(7, 27, 1)).Read<FuseLayout.InitOut>();

        Assert.Equal((7u, 27u, 1u), (init.Major, init.Minor, init.Flags));
    }

    [Fact]
    public async Task ANewerMajorVersionGetsOursAlone_AndTheConnectionWaitsForInitAgain()
    {
        using var t = new TempDir();
        await using var s = FuseTestSession.StartUninitialized(MakeGitDir(t));

        var init = (await s.InitAsync(8, 0, FuseTestSession.AllFlags)).Read<FuseLayout.InitOut>();

        Assert.Equal((7u, 0u, 0u), (init.Major, init.Minor, init.Flags));
        AssertError(LinuxErrno.EIO, await s.SendAsync(FuseOpcode.Statfs, Root, []));
        Assert.Equal(0, (await s.InitAsync(7, 31, 0)).Error);
        Assert.Equal(0, (await s.SendAsync(FuseOpcode.Statfs, Root, [])).Error);
    }

    [Theory]
    [InlineData(6, 31)]
    [InlineData(7, 22)]
    public async Task InitRefusesAProtocolTooOldForItsReply(uint major, uint minor)
    {
        using var t = new TempDir();
        await using var s = FuseTestSession.StartUninitialized(MakeGitDir(t));

        AssertError(LinuxErrno.EPROTO, await s.InitAsync(major, minor, FuseTestSession.AllFlags));
        AssertError(LinuxErrno.EIO, await s.LookupAsync(Root, "HEAD"));
    }

    [Fact]
    public async Task RequestsBeforeInitAndASecondInitAreRefused()
    {
        using var t = new TempDir();
        await using var s = FuseTestSession.StartUninitialized(MakeGitDir(t));

        AssertError(LinuxErrno.EIO, await s.LookupAsync(Root, "HEAD"));
        Assert.Equal(0, (await s.InitAsync(7, 31, 0)).Error);
        AssertError(LinuxErrno.EPROTO, await s.InitAsync(7, 31, 0));
    }

    // Requests that change nothing

    [Fact]
    public async Task ALookupNamesTheCallerAsOwner_ValidForNoTime()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));

        var entry = (await s.SendAsync(FuseOpcode.Lookup, Root, FuseTestSession.Names("config"), uid: 4321, gid: 8765))
            .Read<FuseLayout.EntryOut>();

        Assert.Equal((4321u, 8765u), (entry.Attr.Uid, entry.Attr.Gid));
        Assert.Equal(
            (0UL, 0UL, 0u, 0u), (entry.EntryValid, entry.AttrValid, entry.EntryValidNsec, entry.AttrValidNsec));
        Assert.Equal((entry.NodeId, 7UL, 0x81A4u), (entry.Attr.Ino, entry.Attr.Size, entry.Attr.Mode & ~0x12u));
        var attr = (await s.SendAsync(FuseOpcode.GetAttr, entry.NodeId, new byte[16], uid: 99, gid: 98))
            .Read<FuseLayout.AttrOut>();
        Assert.Equal((99u, 98u, 0UL), (attr.Attr.Uid, attr.Attr.Gid, attr.AttrValid));
    }

    [Fact]
    public async Task AMissingNameIsEnoent_ButAnIdNoLongerKnownIsEstale()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));

        AssertError(LinuxErrno.ENOENT, await s.LookupAsync(Root, "MERGE_HEAD"));
        AssertError(LinuxErrno.ESTALE, await s.GetAttrAsync(0x7777_0000_0001));
        AssertError(LinuxErrno.ESTALE, await s.LookupAsync(0x7777_0000_0001, "HEAD"));
    }

    [Fact]
    public async Task StatfsAnswersSoDockerCanBindTheMount()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));

        var statfs = (await s.SendAsync(FuseOpcode.Statfs, Root, [])).Read<FuseLayout.StatfsOut>();

        Assert.Equal((4096u, 255u, 4096u), (statfs.BSize, statfs.NameLen, statfs.FrSize));
        Assert.True(statfs.BAvail > 0 && statfs.FFree > 0);
    }

    [Fact]
    public async Task ADirectoryIsListedWithCookiesAReadCanResumeFrom()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var refs = await s.IdOfAsync("refs");
        Assert.Equal(0, (await s.SendAsync(FuseOpcode.OpenDir, refs, new byte[8])).Error);

        List<string> names = [];
        ulong cookie = 0;
        while (true)
        {
            var reply = await s.SendAsync(
                FuseOpcode.ReadDir, refs, FuseTestSession.Bytes(new FuseLayout.ReadIn { Offset = cookie, Size = 40 }));
            if (reply.Body.Length == 0)
                break;
            var dirent = MemoryMarshal.Read<FuseLayout.Dirent>(reply.Body);
            Assert.Equal(FuseLayout.DirentSize((int)dirent.NameLen), reply.Body.Length);
            names.Add(Encoding.UTF8.GetString(reply.Body, FuseLayout.DirentNameOffset, (int)dirent.NameLen));
            cookie = dirent.Off;
        }

        Assert.Equal([".", "..", "heads"], names);
        AssertError(LinuxErrno.ENOTDIR, await s.SendAsync(FuseOpcode.OpenDir, await s.IdOfAsync("HEAD"), new byte[8]));
    }

    [Theory]
    [InlineData((uint)FuseOpcode.GetXattr)]
    [InlineData((uint)FuseOpcode.SetXattr)]
    [InlineData((uint)FuseOpcode.ListXattr)]
    [InlineData((uint)FuseOpcode.RemoveXattr)]
    [InlineData((uint)FuseOpcode.GetLk)]
    [InlineData((uint)FuseOpcode.SetLk)]
    [InlineData((uint)FuseOpcode.Fallocate)]
    [InlineData((uint)FuseOpcode.ReadDirPlus)]
    [InlineData((uint)FuseOpcode.Lseek)]
    [InlineData((uint)FuseOpcode.CopyFileRange)]
    [InlineData((uint)FuseOpcode.TmpFile)]
    [InlineData((uint)FuseOpcode.Ioctl)]
    [InlineData(9999u)]
    public async Task WhatIsntServedIsEnosys(uint opcode)
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));

        AssertError(LinuxErrno.ENOSYS, await s.SendAsync((FuseOpcode)opcode, Root, new byte[64]));
    }

    // Refusals, at the call that asked

    [Fact]
    public async Task OpeningTheIndexToWriteIsRefusedAtOpen_ButReadingItIsnt()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));
        var index = await s.IdOfAsync("index");

        AssertError(LinuxErrno.EACCES, await s.OpenAsync(index, ReadWrite));

        AssertRefusal(s, GitChange.Open, "index");
        Assert.Equal(0, s.Server.Files.Count);
        Assert.Equal(0, (await s.OpenAsync(index, ReadOnly)).Error);
    }

    [Fact]
    public async Task OpeningAnObjectTheServerDidntCreateToWriteIsRefusedAtOpen()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));

        AssertError(LinuxErrno.EACCES, await s.OpenAsync(await s.IdOfAsync(ExistingObject), WriteOnly));

        AssertRefusal(s, GitChange.Open, ExistingObject);
    }

    [Fact]
    public async Task AContentRuleRefusesAtWrite_AndAWriteItAllowsIsMade()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var todo = await s.IdOfAsync(Todo);
        var handle = await s.OpenHandleAsync(todo, WriteOnly);

        AssertError(LinuxErrno.EACCES, await s.WriteAsync(todo, handle, 0, "exec evil\n"u8.ToArray()));

        AssertRefusal(s, GitChange.Write, Todo);
        Assert.Equal("pick 1 first\n", File.ReadAllText(Path.Combine(root, Todo)));
        var written = (await s.WriteAsync(todo, handle, 0, "pick 2 other\n"u8.ToArray())).Read<FuseLayout.WriteOut>();
        Assert.Equal(13u, written.Size);
        Assert.Equal("pick 2 other\n", File.ReadAllText(Path.Combine(root, Todo)));
    }

    [Fact]
    public async Task AWriteNeedsAHandleOpenedToWriteOnItsNode()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));
        var todo = await s.IdOfAsync(Todo);
        var reader = await s.OpenHandleAsync(todo, ReadOnly);
        var writer = await s.OpenHandleAsync(todo, WriteOnly);

        AssertError(LinuxErrno.EBADF, await s.WriteAsync(todo, reader, 0, "pick 2 other\n"u8.ToArray()));
        AssertError(LinuxErrno.EBADF, await s.WriteAsync(todo, 999, 0, "pick 2 other\n"u8.ToArray()));
        AssertError(LinuxErrno.EBADF, await s.WriteAsync(await s.IdOfAsync("HEAD"), writer, 0, "x"u8.ToArray()));
    }

    [Fact]
    public async Task AFileOpenedToWriteReadsWhatsAtItsPath_NotASnapshotVersion()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var main = await s.IdOfAsync("refs/heads/main");
        var handle = await s.OpenHandleAsync(main, ReadWrite);

        Assert.Equal(0, (await s.WriteAsync(main, handle, 0, "2222\n"u8.ToArray())).Error);

        Assert.Equal("2222\n"u8.ToArray(), (await s.ReadAsync(main, handle, 0, 4096)).Body);
        Assert.Equal(0, (await s.ReleaseAsync(main, handle)).Error);
    }

    [Fact]
    public async Task TruncatingTheIndexAndMakingHeadUnusableAreRefusedAtSetattr()
    {
        const uint SetMode = 1;
        const uint SetSize = 8;
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);

        AssertError(
            LinuxErrno.EACCES,
            await SetAttrAsync(s, await s.IdOfAsync("index"), new() { Valid = SetSize, Size = 0 }));
        AssertRefusal(s, GitChange.SetAttributes, "index");
        AssertError(LinuxErrno.EACCES, await SetAttrAsync(s, await s.IdOfAsync("HEAD"), new() { Valid = SetMode }));
        AssertRefusal(s, GitChange.SetAttributes, "HEAD");

        Assert.Equal("DIRC", File.ReadAllText(Path.Combine(root, "index")));
        Assert.Equal(Octal("644"), (uint)File.GetUnixFileMode(Path.Combine(root, "HEAD")) & Octal("777"));
    }

    [Fact]
    public async Task SetattrChangesTimesAndMode_AndAChownIsOnlyAllowedToTheCaller()
    {
        const uint SetMode = 1;
        const uint SetUid = 2;
        const uint SetGid = 4;
        const uint SetMTime = 32;
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var todo = await s.IdOfAsync(Todo);

        var changed = await SetAttrAsync(s, todo, new()
        {
            Valid = SetMode | SetMTime | SetUid | SetGid,
            Mode = 0x8000 | Octal("600"),
            MTime = 1_000_000_000,
            MTimeNsec = 500,
            Uid = FuseTestSession.Uid,
            Gid = FuseTestSession.Gid,
        });

        var attr = changed.Read<FuseLayout.AttrOut>().Attr;
        Assert.Equal((0x8000 | Octal("600"), 1_000_000_000UL), (attr.Mode, attr.MTime));
        var expected = DateTime.UnixEpoch.AddSeconds(1_000_000_000).AddTicks(5);
        Assert.Equal(expected, File.GetLastWriteTimeUtc(Path.Combine(root, Todo)));
        AssertError(LinuxErrno.EPERM, await SetAttrAsync(s, todo, new() { Valid = SetUid, Uid = 0 }));
        AssertError(LinuxErrno.EPERM, await SetAttrAsync(s, todo, new() { Valid = SetGid, Gid = 0 }));
        Assert.Empty(s.Refusals());
    }

    [Fact]
    public async Task CreatingWhatTheRulesRefuseIsRefusedAtCreate()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);

        AssertError(LinuxErrno.EACCES, await CreateAsync(s, Root, "evil", WriteOnly | CreateExclusive));

        AssertRefusal(s, GitChange.Create, "evil");
        Assert.False(File.Exists(Path.Combine(root, "evil")));
        Assert.Equal(0, s.Server.Files.Count);
    }

    [Fact]
    public async Task ACreateRepliesWithTheEntryAndAnOpenFileToWriteThrough()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var heads = await s.IdOfAsync("refs/heads");

        var reply = await CreateAsync(s, heads, "topic.lock", WriteOnly | CreateExclusive);

        Assert.Equal(128 + 16, reply.Body.Length);
        var entry = reply.Read<FuseLayout.EntryOut>();
        var handle = HandleOf(reply);
        Assert.Equal(FuseTestSession.Uid, entry.Attr.Uid);
        Assert.Equal(0, (await s.WriteAsync(entry.NodeId, handle, 0, "2222\n"u8.ToArray())).Error);
        Assert.Equal("2222\n", File.ReadAllText(Path.Combine(root, "refs/heads/topic.lock")));
        AssertError(LinuxErrno.EEXIST, await CreateAsync(s, heads, "topic.lock", WriteOnly | CreateExclusive));
    }

    [Fact]
    public async Task ACreateWithoutExclOfANameAlreadyMadeOpensWhatsThere()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var head = await s.IdOfAsync("HEAD");

        var reply = await CreateAsync(s, Root, "HEAD", ReadOnly | Create);

        var entry = reply.Read<FuseLayout.EntryOut>();
        Assert.Equal((head, 21UL), (entry.NodeId, entry.Attr.Size));
        Assert.Equal("ref: refs/heads/main\n"u8.ToArray(), (await s.ReadAsync(head, HandleOf(reply), 0, 4096)).Body);
        Directory.CreateDirectory(Path.Combine(root, "objects/pack/made"));
        var packs = await s.IdOfAsync("objects/pack");
        AssertError(LinuxErrno.EISDIR, await CreateAsync(s, packs, "made", ReadOnly | Create));
        AssertError(LinuxErrno.EEXIST, await CreateAsync(s, Root, "HEAD", ReadOnly | CreateExclusive));
        Assert.Equal(1, s.Server.Files.Count);
        Assert.Empty(s.Refusals());
    }

    [Fact]
    public async Task ACreateWithoutExclTruncatesWhatsThereThroughTheChecks()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var packs = await s.IdOfAsync("objects/pack");
        var made = await CreateAsync(s, packs, "tmp_pack_1", WriteOnly | CreateExclusive);
        var id = made.Read<FuseLayout.EntryOut>().NodeId;
        Assert.Equal(0, (await s.WriteAsync(id, HandleOf(made), 0, "PACK partial"u8.ToArray())).Error);

        var reply = await CreateAsync(s, packs, "tmp_pack_1", WriteOnly | Create | Truncate);

        var entry = reply.Read<FuseLayout.EntryOut>();
        Assert.Equal((id, 0UL), (entry.NodeId, entry.Attr.Size));
        Assert.Equal(0, (await s.WriteAsync(id, HandleOf(reply), 0, "PACK"u8.ToArray())).Error);
        Assert.Equal("PACK", File.ReadAllText(Path.Combine(root, "objects/pack/tmp_pack_1")));
        AssertError(LinuxErrno.EACCES, await CreateAsync(s, Root, "index", ReadOnly | Create | Truncate));
        AssertRefusal(s, GitChange.Open, "index");
        AssertError(LinuxErrno.EACCES, await CreateAsync(s, packs, "pack-1.pack", WriteOnly | Create));
        AssertRefusal(s, GitChange.Open, Pack);
        Assert.Equal("DIRC", File.ReadAllText(Path.Combine(root, "index")));
        Assert.Equal(2, s.Server.Files.Count);
    }

    [Fact]
    public async Task ACreateWithoutExclWhoseTruncatedFileIsAnotherIdsByThen_IsEstale_GivingItsReferenceBack()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var todo = Path.Combine(root, Todo);
        await using var s = await StartAsync(root);
        var rebase = await s.IdOfAsync("rebase-merge");

        // Once the truncation is made, and before it's stat'ed, the host puts another file at the path, which a
        // lookup finds under a new ID.
        var isTruncating = false;
        var looked = 0UL;
        s.Export.BeforeChange = path =>
        {
            isTruncating = path == todo;
            return ValueTask.CompletedTask;
        };
        s.Export.Ids.BetweenFastLookups = path =>
        {
            if (path != todo || !isTruncating)
                return;
            isTruncating = false;
            Assert.True(s.Export.Ids.TryIdOf(todo, FsNodeType.File, out looked));
            File.WriteAllText(todo + ".new", "pick 2 second\n");
            File.Move(todo + ".new", todo, overwrite: true);
            Assert.True(Native.TryStat(todo, out var replaced));
            Assert.True(s.Export.Ids.TryIdOfFile(todo, replaced, isChange: false, out _));
        };

        var reply = await CreateAsync(s, rebase, "git-rebase-todo", WriteOnly | Create | Truncate);

        AssertError(LinuxErrno.ESTALE, reply);
        Assert.Equal(0, s.Server.Files.Count);
        Assert.NotEqual(0UL, looked);
        Assert.False(s.Export.Ids.TryGetPath(looked, out _, out _));
    }

    [Fact]
    public async Task AnFstatFallingBackToAHeldFileThatAReleaseClosed_IsEstale()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var pack = await s.IdOfAsync(Pack);
        var handle = await s.OpenHandleAsync(pack, ReadOnly);
        File.Delete(Path.Combine(root, Pack));

        // A RELEASE on another request closes the file just after the fallback found it.
        Assert.True(s.Server.Files.TryGet(handle, out var open));
        open.File!.Dispose();

        AssertError(LinuxErrno.ESTALE, await s.GetAttrAsync(pack));
        Assert.Equal(0, (await s.ReleaseAsync(pack, handle)).Error);
    }

    [Fact]
    public async Task SetuidIsRefused_AndSetgidOnAFile_ButNotSetgidOnADirectory()
    {
        const uint SetMode = 1;
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var heads = await s.IdOfAsync("refs/heads");
        var todo = await s.IdOfAsync(Todo);

        AssertError(
            LinuxErrno.EACCES, await SetAttrAsync(s, todo, new() { Valid = SetMode, Mode = 0x8000 | Octal("4755") }));
        AssertRefusal(s, GitChange.SetAttributes, Todo);
        AssertError(
            LinuxErrno.EACCES, await SetAttrAsync(s, todo, new() { Valid = SetMode, Mode = 0x8000 | Octal("2755") }));
        AssertRefusal(s, GitChange.SetAttributes, Todo);
        AssertError(LinuxErrno.EACCES, await CreateAsync(s, heads, "a", WriteOnly | CreateExclusive, mode: "4755"));
        AssertRefusal(s, GitChange.Create, "refs/heads/a");
        AssertError(LinuxErrno.EACCES, await CreateAsync(s, heads, "b", WriteOnly | CreateExclusive, mode: "2755"));
        AssertRefusal(s, GitChange.Create, "refs/heads/b");
        AssertError(
            LinuxErrno.EACCES,
            await s.SendAsync(
                FuseOpcode.Mknod,
                heads,
                FuseTestSession.Bytes(new FuseLayout.MknodIn { Mode = 0x8000 | Octal("4755") }, "c")));
        AssertRefusal(s, GitChange.Create, "refs/heads/c");
        AssertError(
            LinuxErrno.EACCES,
            await s.SendAsync(
                FuseOpcode.Mkdir, heads, FuseTestSession.Bytes(new FuseLayout.MkdirIn { Mode = Octal("4755") }, "d")));
        AssertRefusal(s, GitChange.MakeDirectory, "refs/heads/d");

        var shared = await s.SendAsync(
            FuseOpcode.Mkdir, heads, FuseTestSession.Bytes(new FuseLayout.MkdirIn { Mode = Octal("2775") }, "e"));
        Assert.Equal(0, shared.Error);
        var directory = shared.Read<FuseLayout.EntryOut>().NodeId;
        Assert.Equal(0, (await SetAttrAsync(s, directory, new() { Valid = SetMode, Mode = Octal("2770") })).Error);
        Assert.Equal(Octal("2770"), (uint)File.GetUnixFileMode(Path.Combine(root, "refs/heads/e")));
        Assert.Equal(Octal("644"), (uint)File.GetUnixFileMode(Path.Combine(root, Todo)) & Octal("7777"));
        Assert.False(File.Exists(Path.Combine(root, "refs/heads/a")));
        Assert.Empty(s.Refusals());
    }

    [Fact]
    public async Task MakingADirectoryOrSymlinkTheRulesRefuseIsRefused()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);

        AssertError(
            LinuxErrno.EACCES,
            await s.SendAsync(
                FuseOpcode.Mkdir,
                Root,
                FuseTestSession.Bytes(new FuseLayout.MkdirIn { Mode = Octal("755") }, "hooks")));
        AssertRefusal(s, GitChange.MakeDirectory, "hooks");
        AssertError(
            LinuxErrno.EACCES,
            await s.SendAsync(FuseOpcode.Symlink, Root, FuseTestSession.Names("evil", "/etc/passwd")));
        AssertRefusal(s, GitChange.MakeSymlink, "evil");

        Assert.False(Directory.Exists(Path.Combine(root, "hooks")));
        Assert.False(File.Exists(Path.Combine(root, "evil")));
    }

    [Fact]
    public async Task MknodMakesOnlyRegularFiles()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var heads = await s.IdOfAsync("refs/heads");

        AssertError(
            LinuxErrno.EPERM,
            await s.SendAsync(
                FuseOpcode.Mknod,
                heads,
                FuseTestSession.Bytes(new FuseLayout.MknodIn { Mode = 0x1000 | Octal("644") }, "fifo")));
        var made = await s.SendAsync(
            FuseOpcode.Mknod,
            heads,
            FuseTestSession.Bytes(new FuseLayout.MknodIn { Mode = 0x8000 | Octal("644") }, "made"));

        Assert.Equal(0x8000 | Octal("644"), made.Read<FuseLayout.EntryOut>().Attr.Mode);
        Assert.False(File.Exists(Path.Combine(root, "refs/heads/fifo")));
        Assert.Empty(s.Refusals());
    }

    [Fact]
    public async Task RemovingWhatGitNeedsIsRefusedAtUnlinkAndRmdir()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);

        AssertError(LinuxErrno.EACCES, await s.SendAsync(FuseOpcode.Unlink, Root, FuseTestSession.Names("HEAD")));
        AssertRefusal(s, GitChange.Remove, "HEAD");
        AssertError(LinuxErrno.EACCES, await s.SendAsync(FuseOpcode.Rmdir, Root, FuseTestSession.Names("refs")));
        AssertRefusal(s, GitChange.RemoveDirectory, "refs");

        Assert.True(File.Exists(Path.Combine(root, "HEAD")));
    }

    [Fact]
    public async Task RenamingHeadAwayIsRefusedAtRename()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);

        AssertError(LinuxErrno.EACCES, await RenameAsync(s, Root, "HEAD", Root, "ORIG_HEAD"));

        AssertRefusal(s, GitChange.Rename, "ORIG_HEAD");
        Assert.True(File.Exists(Path.Combine(root, "HEAD")));
    }

    [Fact]
    public async Task ARenameOntoAnObjectThatExistedIsEexist_SoGitTakesTheObjectAsThere()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var fanOut = await s.IdOfAsync("objects/01");
        var created = await CreateAsync(s, fanOut, "tmp_obj_1", WriteOnly | CreateExclusive);
        Assert.Equal(0, created.Error);

        AssertError(
            LinuxErrno.EEXIST,
            await RenameAsync(s, fanOut, "tmp_obj_1", fanOut, Path.GetFileName(ExistingObject)));

        AssertRefusal(s, GitChange.Rename, ExistingObject);
        Assert.Equal("trusted", File.ReadAllText(Path.Combine(root, ExistingObject)));
    }

    [Fact]
    public async Task ARenameThatExchangesOrLeavesAWhiteoutIsRefused()
    {
        const uint Exchange = 2;
        const uint Whiteout = 4;
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var heads = await s.IdOfAsync("refs/heads");
        Assert.Equal(0, (await CreateAsync(s, heads, "main.lock", WriteOnly | CreateExclusive)).Error);

        AssertError(LinuxErrno.EINVAL, await RenameAsync(s, heads, "main.lock", heads, "main", Exchange));
        AssertError(LinuxErrno.EINVAL, await RenameAsync(s, heads, "main.lock", heads, "main", Whiteout));

        Assert.Equal("1111\n", File.ReadAllText(Path.Combine(root, "refs/heads/main")));
        Assert.True(File.Exists(Path.Combine(root, "refs/heads/main.lock")));
    }

    [Fact]
    public async Task ARenameWithNoReplaceLeavesAnExistingTargetAlone()
    {
        const uint NoReplace = 1;
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var heads = await s.IdOfAsync("refs/heads");
        var created = await CreateAsync(s, heads, "main.lock", WriteOnly | CreateExclusive);
        var entry = created.Read<FuseLayout.EntryOut>();
        var handle = HandleOf(created);
        Assert.Equal(0, (await s.WriteAsync(entry.NodeId, handle, 0, "2222\n"u8.ToArray())).Error);

        AssertError(LinuxErrno.EEXIST, await RenameAsync(s, heads, "main.lock", heads, "main", NoReplace));
        Assert.Equal("1111\n", File.ReadAllText(Path.Combine(root, "refs/heads/main")));

        Assert.Equal(0, (await RenameAsync(s, heads, "main.lock", heads, "topic", NoReplace)).Error);
        Assert.Equal("2222\n", File.ReadAllText(Path.Combine(root, "refs/heads/topic")));
        Assert.Equal(0, (await RenameAsync(s, heads, "topic", heads, "main")).Error);
        Assert.Equal("2222\n", File.ReadAllText(Path.Combine(root, "refs/heads/main")));
        Assert.Empty(s.Refusals());
    }

    [Fact]
    public async Task HardLinksAreRefused_QuietlyForGitsOwnFallbackToRename()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var fanOut = await s.IdOfAsync("objects/01");
        var temporary = (await CreateAsync(s, fanOut, "tmp_obj_1", WriteOnly | CreateExclusive))
            .Read<FuseLayout.EntryOut>().NodeId;

        AssertError(
            LinuxErrno.EACCES,
            await s.SendAsync(
                FuseOpcode.Link,
                fanOut,
                FuseTestSession.Bytes(new FuseLayout.LinkIn { OldNodeId = temporary }, "abcd")));
        Assert.Empty(s.Refusals());
        AssertError(
            LinuxErrno.EACCES,
            await s.SendAsync(
                FuseOpcode.Link,
                Root,
                FuseTestSession.Bytes(new FuseLayout.LinkIn { OldNodeId = await s.IdOfAsync("HEAD") }, "linked")));

        AssertRefusal(s, GitChange.Link, "linked");
        Assert.False(File.Exists(Path.Combine(root, "linked")));
    }

    [Fact]
    public async Task AccessAnswersAsTheOwner_DroppingWriteForWhatNoWriteMayChange()
    {
        const uint Exists = 0;
        const uint Execute = 1;
        const uint Write = 2;
        const uint Read = 4;
        using var t = new TempDir();
        var root = MakeGitDir(t);
        File.WriteAllText(Path.Combine(root, "description"), "secret");
        File.SetUnixFileMode(Path.Combine(root, "description"), (UnixFileMode)Octal("200"));
        await using var s = await StartAsync(root);
        var index = await s.IdOfAsync("index");
        var head = await s.IdOfAsync("HEAD");
        var objectId = await s.IdOfAsync(ExistingObject);
        var description = await s.IdOfAsync("description");

        AssertError(LinuxErrno.EACCES, await AccessAsync(s, index, Write));
        AssertError(LinuxErrno.EACCES, await AccessAsync(s, objectId, Write));
        Assert.Equal(0, (await AccessAsync(s, index, Read | Exists)).Error);
        Assert.Equal(0, (await AccessAsync(s, head, Read | Write)).Error);
        Assert.Equal(0, (await AccessAsync(s, objectId, Read)).Error);
        Assert.Equal(0, (await AccessAsync(s, Root, Read | Write | Execute)).Error);
        AssertError(LinuxErrno.EACCES, await AccessAsync(s, head, Execute));
        AssertError(LinuxErrno.EACCES, await AccessAsync(s, description, Read));
        Assert.Equal(0, (await AccessAsync(s, description, Read, uid: 0)).Error);
        AssertError(LinuxErrno.EACCES, await AccessAsync(s, head, Execute, uid: 0));
        AssertError(LinuxErrno.EACCES, await AccessAsync(s, index, Write, uid: 0));

        Assert.Empty(s.Refusals());
    }

    // Reads, handles and references

    [Fact]
    public async Task AReadNearTheLargestOffsetIsClampedRatherThanOverflowing()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));
        var objectId = await s.IdOfAsync(ExistingObject);
        var handle = await s.OpenHandleAsync(objectId, ReadOnly);

        var nearEnd = await s.ReadAsync(objectId, handle, long.MaxValue - 10, 4096);
        Assert.Equal(0, nearEnd.Error);
        Assert.Empty(nearEnd.Body);
        AssertError(LinuxErrno.EINVAL, await s.ReadAsync(objectId, handle, (ulong)long.MaxValue + 1, 4096));
        Assert.Equal("trusted"u8.ToArray(), (await s.ReadAsync(objectId, handle, 0, 4096)).Body);
        Assert.Equal("ted"u8.ToArray(), (await s.ReadAsync(objectId, handle, 4, 4096)).Body);
        AssertError(LinuxErrno.EBADF, await s.ReadAsync(objectId, 999, 0, 4096));
    }

    [Fact]
    public async Task AFileOpenOnASnapshotVersionReadsAndStatsThatVersionAfterTheServerReplacesIt()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var head = await s.IdOfAsync("HEAD");
        var handle = await s.OpenHandleAsync(head, ReadOnly);

        // git's own replacement: HEAD.lock written and renamed over HEAD, which takes the version's ID away.
        var created = await CreateAsync(s, Root, "HEAD.lock", WriteOnly | CreateExclusive);
        var lockEntry = created.Read<FuseLayout.EntryOut>();
        var lockHandle = HandleOf(created);
        var replacement = "ref: refs/heads/other\n"u8.ToArray();
        Assert.Equal(0, (await s.WriteAsync(lockEntry.NodeId, lockHandle, 0, replacement)).Error);
        Assert.Equal(0, (await s.ReleaseAsync(lockEntry.NodeId, lockHandle)).Error);
        Assert.Equal(0, (await RenameAsync(s, Root, "HEAD.lock", Root, "HEAD")).Error);

        Assert.Equal("ref: refs/heads/main\n"u8.ToArray(), (await s.ReadAsync(head, handle, 0, 4096)).Body);
        Assert.Equal(21UL, (await s.GetAttrAsync(head, handle)).Read<FuseLayout.AttrOut>().Attr.Size);
        AssertError(LinuxErrno.ESTALE, await s.GetAttrAsync(head));
        Assert.Equal(0, (await s.ReleaseAsync(head, handle)).Error);
        AssertError(LinuxErrno.ESTALE, await s.GetAttrAsync(head, handle));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileOpenToReadReadsAndStatsWhatItOpened_AfterTheServerRemovesOrReplacesIt(bool isReplaced)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var packs = await s.IdOfAsync("objects/pack");
        var pack = await s.IdOfAsync(Pack);
        var handle = await s.OpenHandleAsync(pack, ReadOnly);

        if (isReplaced)
        {
            // gc's own replacement: a new pack written beside it and renamed over it.
            var created = await CreateAsync(s, packs, "tmp_pack_1", WriteOnly | CreateExclusive);
            var entry = created.Read<FuseLayout.EntryOut>();
            Assert.Equal(0, (await s.WriteAsync(entry.NodeId, HandleOf(created), 0, "PACK newer"u8.ToArray())).Error);
            Assert.Equal(0, (await s.ReleaseAsync(entry.NodeId, HandleOf(created))).Error);
            Assert.Equal(0, (await RenameAsync(s, packs, "tmp_pack_1", packs, "pack-1.pack")).Error);
        }
        else
        {
            Assert.Equal(0, (await s.SendAsync(FuseOpcode.Unlink, packs, FuseTestSession.Names("pack-1.pack"))).Error);
        }

        Assert.Equal("PACK old"u8.ToArray(), (await s.ReadAsync(pack, handle, 0, 4096)).Body);
        Assert.Equal("old"u8.ToArray(), (await s.ReadAsync(pack, handle, 5, 4096)).Body);
        Assert.Equal(8UL, (await s.GetAttrAsync(pack, handle)).Read<FuseLayout.AttrOut>().Attr.Size);

        // fstat(2) names no handle: the ID answers from the file open on it, and once that's released, not at all.
        Assert.Equal(8UL, (await s.GetAttrAsync(pack)).Read<FuseLayout.AttrOut>().Attr.Size);
        Assert.Equal(0, (await s.ReleaseAsync(pack, handle)).Error);
        AssertError(LinuxErrno.ESTALE, await s.GetAttrAsync(pack));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileOpenToReadReadsAndStatsWhatItOpened_AfterTheHostRemovesOrReplacesIt(bool isReplaced)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var pack = await s.IdOfAsync(Pack);
        var handle = await s.OpenHandleAsync(pack, ReadOnly);

        if (isReplaced)
        {
            File.WriteAllText(Path.Combine(root, "objects/pack/tmp_pack_1"), "PACK newer");
            File.Move(Path.Combine(root, "objects/pack/tmp_pack_1"), Path.Combine(root, Pack), overwrite: true);
        }
        else
        {
            File.Delete(Path.Combine(root, Pack));
        }

        Assert.Equal("PACK old"u8.ToArray(), (await s.ReadAsync(pack, handle, 0, 4096)).Body);
        Assert.Equal(8UL, (await s.GetAttrAsync(pack, handle)).Read<FuseLayout.AttrOut>().Attr.Size);
        Assert.Equal(8UL, (await s.GetAttrAsync(pack)).Read<FuseLayout.AttrOut>().Attr.Size);
        if (isReplaced)
        {
            var now = await s.IdOfAsync(Pack);
            Assert.NotEqual(pack, now);
            Assert.Equal(10UL, (await s.GetAttrAsync(now)).Read<FuseLayout.AttrOut>().Attr.Size);
        }
        Assert.Equal(0, (await s.ReleaseAsync(pack, handle)).Error);
    }

    [Fact]
    public async Task AFileTheHostReplacesUnderAReaderGetsANewId_SoNoIdAnswersForTwoFiles()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var info = t.Sub("repo.git", "objects", "info");
        var graph = Path.Combine(info, "commit-graph");
        File.WriteAllText(graph, "CGPH old");
        await using var s = await StartAsync(root);
        var old = await s.IdOfAsync("objects/info/commit-graph");
        var reader = await s.OpenHandleAsync(old, ReadOnly);

        // Host Git's maintenance writes a new graph beside it and renames it over.
        File.WriteAllText(Path.Combine(info, "tmp_graph"), "CGPH newer!");
        File.Move(Path.Combine(info, "tmp_graph"), graph, overwrite: true);

        var now = await s.IdOfAsync("objects/info/commit-graph");
        Assert.NotEqual(old, now);
        var newReader = await s.OpenHandleAsync(now, ReadOnly);
        Assert.Equal("CGPH old"u8.ToArray(), (await s.ReadAsync(old, reader, 0, 4096)).Body);
        Assert.Equal("CGPH newer!"u8.ToArray(), (await s.ReadAsync(now, newReader, 0, 4096)).Body);
        Assert.Equal(8UL, (await s.GetAttrAsync(old)).Read<FuseLayout.AttrOut>().Attr.Size);
        Assert.Equal(11UL, (await s.GetAttrAsync(now)).Read<FuseLayout.AttrOut>().Attr.Size);
        AssertError(LinuxErrno.ESTALE, await s.OpenAsync(old, ReadOnly));

        // The old ID is kept while the kernel holds it, and goes once it forgets it.
        Assert.Equal(0, (await s.ReleaseAsync(old, reader)).Error);
        Assert.True(s.Export.Ids.TryGetPath(old, out _, out _, out var isSuperseded) && isSuperseded);
        s.Post(FuseOpcode.Forget, old, FuseTestSession.Bytes(new FuseLayout.ForgetIn { NLookup = 1 }));
        await s.SendAsync(FuseOpcode.Statfs, Root, []);
        Assert.False(s.Export.Ids.TryGetPath(old, out _, out _));
    }

    [Fact]
    public async Task OnAVmShare_AFileTheHostRewritesInPlace_KeepingItsSizeAndTime_GetsANewIdByItsChangeTime()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var path = Path.Combine(root, Pack);
        await using var s = await FuseTestSession.StartAsync(
            root, InOrder, new ScriptedGitDirFiles(FileSystemKind.VmShared, GitFilterTesting.Files));
        var id = await s.IdOfAsync(Pack);

        // Device, inode, size and modification time stay as they were.
        var mtime = File.GetLastWriteTimeUtc(path);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
            stream.Write("PACK new"u8);
        File.SetLastWriteTimeUtc(path, mtime);

        Assert.NotEqual(id, await s.IdOfAsync(Pack));
    }

    [Fact]
    public async Task TheServersOwnWritesTruncationsModesAndRenamesKeepAFilesId()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        File.WriteAllText(Path.Combine(root, "rebase-merge", "author-script"), "the host's\n");
        await using var s = await StartAsync(root);
        var rebase = await s.IdOfAsync("rebase-merge");
        var created = await CreateAsync(s, rebase, "message", WriteOnly | CreateExclusive);
        var id = created.Read<FuseLayout.EntryOut>().NodeId;
        var handle = HandleOf(created);

        Assert.Equal(0, (await s.WriteAsync(id, handle, 0, "first\n"u8.ToArray())).Error);
        Assert.Equal(id, await s.IdOfAsync("rebase-merge/message"));
        Assert.Equal(0, (await s.WriteAsync(id, handle, 6, "second\n"u8.ToArray())).Error);
        Assert.Equal(0, (await SetAttrAsync(s, id, new() { Valid = 1, Mode = Octal("600") })).Error);
        Assert.Equal(0, (await SetAttrAsync(s, id, new() { Valid = 1 << 3, Size = 3 })).Error);
        Assert.Equal(0, (await s.ReleaseAsync(id, handle)).Error);
        Assert.Equal(id, await s.IdOfAsync("rebase-merge/message"));
        Assert.Equal(0, (await RenameAsync(s, rebase, "message", rebase, "message-squash")).Error);
        Assert.Equal(id, await s.IdOfAsync("rebase-merge/message-squash"));

        // A file the host made, written through an open to write, which stays on its ID between writes.
        var script = await s.IdOfAsync("rebase-merge/author-script");
        var writer = await s.OpenHandleAsync(script, WriteOnly);
        Assert.Equal(0, (await s.WriteAsync(script, writer, 0, "ours"u8.ToArray())).Error);
        Assert.Equal(0, (await s.WriteAsync(script, writer, 4, "!!"u8.ToArray())).Error);
        Assert.Equal(script, await s.IdOfAsync("rebase-merge/author-script"));
        Assert.Equal("ours!!st's\n", File.ReadAllText(Path.Combine(root, "rebase-merge", "author-script")));
    }

    [Fact]
    public async Task AnOpenOrCreateThatFailsUnexpectedlyGivesItsSlotBack()
    {
        using var t = new TempDir();
        await using var s = await FuseTestSession.StartAsync(
            MakeGitDir(t), new GitFilterOptions { MaxConcurrentRequests = 1, MaxOpenFiles = 1 });
        var pack = await s.IdOfAsync(Pack);
        var heads = await s.IdOfAsync("refs/heads");
        s.Export.BeforeOpenToRead = _ => throw new InvalidOperationException("broken");
        s.Export.BeforeChange = _ => throw new InvalidOperationException("broken");

        AssertError(LinuxErrno.EIO, await s.OpenAsync(pack, ReadOnly));
        AssertError(LinuxErrno.EIO, await CreateAsync(s, heads, "x.lock", WriteOnly | CreateExclusive));

        Assert.Equal(0, s.Server.Files.Count);
        s.Export.BeforeOpenToRead = null;
        Assert.Equal(0, (await s.OpenAsync(pack, ReadOnly)).Error);
    }

    [Fact]
    public async Task ACreateWithoutExclThatFailsUnexpectedlyAfterItsLookup_GivesItsReferenceBack()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        var todo = Path.Combine(root, Todo);
        await using var s = await StartAsync(root);
        var rebase = await s.IdOfAsync("rebase-merge");

        // The truncation the lookup leads to fails unexpectedly.
        var looked = 0UL;
        s.Export.BeforeChange = path =>
        {
            if (path == todo)
                Assert.True(s.Export.Ids.TryIdOf(todo, FsNodeType.File, out looked));
            throw new InvalidOperationException("broken");
        };

        AssertError(LinuxErrno.EIO, await CreateAsync(s, rebase, "git-rebase-todo", WriteOnly | Create | Truncate));
        Assert.Equal(0, s.Server.Files.Count);

        // Replaced by the host, the file the kernel never got an ID for is forgotten, not kept as superseded.
        s.Export.BeforeChange = null;
        File.WriteAllText(todo + ".new", "pick 2 second\n");
        File.Move(todo + ".new", todo, overwrite: true);
        Assert.True(Native.TryStat(todo, out var replaced));
        Assert.True(s.Export.Ids.TryIdOfFile(todo, replaced, isChange: false, out var now));
        Assert.NotEqual(0UL, looked);
        Assert.NotEqual(looked, now);
        Assert.False(s.Export.Ids.TryGetPath(looked, out _, out _));
    }

    [Fact]
    public async Task FsyncFlushesTheFileAHandleIsOn_AndFsyncdirTheDirectory()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        List<FileId> synced = [];
        s.Export.AfterSync = file => synced.Add(Native.FileIdOf(file));
        var pack = await s.IdOfAsync(Pack);
        var reader = await s.OpenHandleAsync(pack, ReadOnly);
        var todo = await s.IdOfAsync(Todo);
        var writer = await s.OpenHandleAsync(todo, ReadWrite);
        var head = await s.IdOfAsync("HEAD");
        var onVersion = await s.OpenHandleAsync(head, ReadOnly);
        var packs = await s.IdOfAsync("objects/pack");
        var created = await CreateAsync(s, packs, "tmp_pack_1", WriteOnly | CreateExclusive);
        var made = created.Read<FuseLayout.EntryOut>().NodeId;

        Assert.Equal(0, (await FsyncAsync(s, FuseOpcode.Fsync, pack, reader)).Error);
        Assert.Equal(0, (await FsyncAsync(s, FuseOpcode.Fsync, todo, writer)).Error);
        Assert.Equal(0, (await FsyncAsync(s, FuseOpcode.Fsync, made, HandleOf(created))).Error);
        Assert.Equal(0, (await FsyncAsync(s, FuseOpcode.FsyncDir, packs, 0)).Error);
        Assert.Equal(0, (await FsyncAsync(s, FuseOpcode.Fsync, head, onVersion)).Error);
        AssertError(LinuxErrno.EBADF, await FsyncAsync(s, FuseOpcode.Fsync, pack, writer));

        FileId[] expected = [.. new[] { Pack, Todo, "objects/pack/tmp_pack_1", "objects/pack" }.Select(relative =>
        {
            Assert.True(Native.TryGetFileId(Path.Combine(root, relative), out var file));
            return file;
        })];
        Assert.Equal(expected, synced);
    }

    [Fact]
    public async Task AReadOnlyOpenHoldsAHostDescriptorUntilReleased_ButASnapshotVersionsOpenHoldsNone()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var pack = await s.IdOfAsync(Pack);
        var released = await s.OpenHandleAsync(pack, ReadOnly);
        var kept = await s.OpenHandleAsync(pack, ReadOnly);
        var head = await s.IdOfAsync("HEAD");
        var onVersion = await s.OpenHandleAsync(head, ReadOnly);
        var writer = await s.OpenHandleAsync(await s.IdOfAsync(Todo), ReadWrite);

        Assert.True(s.Server.Files.TryGet(released, out var releasedFile));
        Assert.True(s.Server.Files.TryGet(kept, out var keptFile));
        Assert.True(s.Server.Files.TryGet(onVersion, out var versionFile));
        Assert.True(s.Server.Files.TryGet(writer, out var writerFile));
        Assert.Null(versionFile.File);
        Assert.NotEqual(0UL, versionFile.Snapshot);
        Assert.Null(writerFile.File);
        Assert.Equal(0, (await s.ReleaseAsync(pack, released)).Error);
        Assert.True(releasedFile.File!.IsClosed);
        Assert.False(keptFile.File!.IsClosed);

        // The files still open when the connection ends are closed.
        s.Channel.Unmount();
        await Within(s.Running);
        Assert.True(keptFile.File.IsClosed);
        Assert.Equal(0, s.Server.Files.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALookupWhoseReplyIsntDeliveredGivesItsReferenceBack(bool isDelivered)
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var unique = s.NextUnique();
        if (!isDelivered)
            s.Channel.RefuseReplyTo(unique);
        var first = (await s.LookupAsync(Root, "HEAD", unique)).Read<FuseLayout.EntryOut>().NodeId;

        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/other\n");
        Assert.NotEqual(first, await s.IdOfAsync("HEAD"));

        // The superseded version is kept only while the kernel holds a reference to it.
        Assert.Equal(isDelivered ? 0 : -LinuxErrno.ESTALE, (await s.GetAttrAsync(first)).Error);
    }

    [Fact]
    public async Task ForgetAndBatchForgetGiveReferencesBack_ToleratingIdsNeverCounted()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var head = await s.IdOfAsync("HEAD");
        var subHead = await s.IdOfAsync("modules/sub/HEAD");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/other\n");
        File.WriteAllText(Path.Combine(root, "modules/sub/HEAD"), "ref: refs/heads/other\n");
        await s.IdOfAsync("HEAD");
        await s.IdOfAsync("modules/sub/HEAD");
        Assert.Equal(0, (await s.GetAttrAsync(head)).Error);

        s.Post(FuseOpcode.Forget, 0x7777_0000_0001, FuseTestSession.Bytes(new FuseLayout.ForgetIn { NLookup = 5 }));
        s.Post(FuseOpcode.Forget, head, FuseTestSession.Bytes(new FuseLayout.ForgetIn { NLookup = 1 }));
        s.Post(
            FuseOpcode.BatchForget,
            0,
            [
                .. FuseTestSession.Bytes(new FuseLayout.BatchForgetIn { Count = 2 }),
                .. FuseTestSession.Bytes(new FuseLayout.ForgetOne { NodeId = 0x7777_0000_0002, NLookup = 1 }),
                .. FuseTestSession.Bytes(new FuseLayout.ForgetOne { NodeId = subHead, NLookup = 1 }),
            ]);

        AssertError(LinuxErrno.ESTALE, await s.GetAttrAsync(head));
        AssertError(LinuxErrno.ESTALE, await s.GetAttrAsync(subHead));
        Assert.Equal(0, (await s.ReleaseAsync(head, 12345)).Error);
    }

    [Fact]
    public async Task ACreateCountsAReferenceToItsSnapshotPathsId_WhichForgetGivesBack()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var heads = await s.IdOfAsync("refs/heads");
        var created = await CreateAsync(s, heads, "topic", WriteOnly | CreateExclusive);
        var id = created.Read<FuseLayout.EntryOut>().NodeId;
        var handle = HandleOf(created);
        Assert.Equal(0, (await s.WriteAsync(id, handle, 0, "2222\n"u8.ToArray())).Error);
        Assert.Equal(0, (await s.ReleaseAsync(id, handle)).Error);

        // A lookup gives the ref a version of its own; the kernel still holds the ID the create handed out.
        Assert.NotEqual(id, await s.IdOfAsync("refs/heads/topic"));
        Assert.True(s.Export.Ids.TryGetPath(id, out _, out _, out var isSuperseded) && isSuperseded);
        AssertError(LinuxErrno.ESTALE, await s.GetAttrAsync(id));

        s.Post(FuseOpcode.Forget, id, FuseTestSession.Bytes(new FuseLayout.ForgetIn { NLookup = 1 }));
        await s.SendAsync(FuseOpcode.Statfs, Root, []);
        Assert.False(s.Export.Ids.TryGetPath(id, out _, out _, out _));
    }

    [Fact]
    public async Task AnOpenOrCreateWhoseReplyIsntDeliveredIsClosed()
    {
        using var t = new TempDir();
        var root = MakeGitDir(t);
        await using var s = await StartAsync(root);
        var head = await s.IdOfAsync("HEAD");

        var openUnique = s.NextUnique();
        s.Channel.RefuseReplyTo(openUnique);
        await s.OpenAsync(head, ReadOnly, openUnique);
        var createUnique = s.NextUnique();
        s.Channel.RefuseReplyTo(createUnique);
        await CreateAsync(s, await s.IdOfAsync("refs/heads"), "topic.lock", WriteOnly | CreateExclusive, createUnique);

        // The reply is taken before the server learns it wasn't delivered; the one worker is done once it answers.
        await s.SendAsync(FuseOpcode.Statfs, Root, []);
        Assert.Equal(0, s.Server.Files.Count);
    }

    [Fact]
    public async Task OpenFilesAreBounded()
    {
        using var t = new TempDir();
        await using var s = await FuseTestSession.StartAsync(
            MakeGitDir(t), new GitFilterOptions { MaxConcurrentRequests = 1, MaxOpenFiles = 2 });
        var head = await s.IdOfAsync("HEAD");
        var first = await s.OpenHandleAsync(head, ReadOnly);
        await s.OpenHandleAsync(head, ReadOnly);

        AssertError(LinuxErrno.ENFILE, await s.OpenAsync(head, ReadOnly));
        var heads = await s.IdOfAsync("refs/heads");
        AssertError(LinuxErrno.ENFILE, await CreateAsync(s, heads, "x.lock", WriteOnly | CreateExclusive));
        Assert.Equal(0, (await s.ReleaseAsync(head, first)).Error);
        Assert.Equal(0, (await s.OpenAsync(head, ReadOnly)).Error);
    }

    // The request loop

    [Fact]
    public async Task RequestsAreServedConcurrently_UpToTheLimit()
    {
        using var t = new TempDir();
        await using var s = await FuseTestSession.StartAsync(
            MakeGitDir(t), new GitFilterOptions { MaxConcurrentRequests = 2 });
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (firstUnique, secondUnique) = (s.NextUnique(), s.NextUnique());
        var firstHeld = s.Channel.HoldReplyTo(firstUnique, proceed.Task);
        var secondHeld = s.Channel.HoldReplyTo(secondUnique, proceed.Task);

        var first = s.SendAsync(FuseOpcode.Statfs, Root, [], unique: firstUnique);
        var second = s.SendAsync(FuseOpcode.Statfs, Root, [], unique: secondUnique);
        await Within(Task.WhenAll(firstHeld, secondHeld));
        var third = s.SendAsync(FuseOpcode.Statfs, Root, []);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var wasAnswered = third.IsCompleted;
        proceed.SetResult();

        Assert.False(wasAnswered);
        Assert.Equal(0, (await first).Error);
        Assert.Equal(0, (await second).Error);
        Assert.Equal(0, (await third).Error);
    }

    [Fact]
    public async Task AnUnmountEndsTheServer()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));

        s.Channel.Unmount();

        await Within(s.Running);
    }

    [Fact]
    public async Task ABrokenConnectionEndsTheServerWithItsFailure()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));

        s.Channel.Break();
        _ = s.Channel.Post(FuseTestSession.Request(FuseOpcode.Statfs, Root, [], s.NextUnique(), 0, 0));

        await Assert.ThrowsAsync<IOException>(() => Within(s.Running));
    }

    [Fact]
    public async Task ARequestWhoseLengthDisagreesWithItsHeaderEndsTheServer()
    {
        using var t = new TempDir();
        await using var s = await StartAsync(MakeGitDir(t));
        var request = FuseTestSession.Request(FuseOpcode.Statfs, Root, [], s.NextUnique(), 0, 0);
        request[0]++;

        _ = s.Channel.Post(request);

        await Assert.ThrowsAsync<IOException>(() => Within(s.Running));
    }
}

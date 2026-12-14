using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
using Pen.Shared.Control;
using Pen.Shared.Git;

namespace Pen.Proxy.Tests;

public sealed class FileSnapshotsTests : IDisposable
{
    private const string Root = "/export";
    private const string Head = Root + "/HEAD";
    private const string Index = Root + "/index";
    private const string Config = Root + "/config";
    private const string PackedRefs = Root + "/packed-refs";
    private const string RefA = Root + "/refs/heads/a";
    private const string RefB = Root + "/refs/heads/b";
    private const string RefC = Root + "/refs/heads/c";
    private static readonly FsCaller Caller = new(1000, 1000);
    private static readonly DateTimeOffset Start = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(Start);
    private readonly EventPublisher _events = GitFilterTesting.NewEvents();
    private readonly EventSubscription _published;
    private readonly NodeIds _ids = new(Root);

    public FileSnapshotsTests() => _published = _events.Subscribe();

    public void Dispose() => _published.Dispose();

    private ScriptedGitDirFiles Files { get; set; } = new(FileSystemKind.VmShared);

    private FileSnapshots Open(GitFilterOptions? options = null, SnapshotBudget? budget = null)
    {
        options ??= new GitFilterOptions();
        return new(Root, _ids, Files, options, _time, _events, budget ?? new SnapshotBudget(options.MaxSnapshotBytes));
    }

    /// <summary>Looks a path up as the export does, moving the clock on for each wait it asks for.</summary>
    /// <returns>How the lookup ended, and how many times it waited.</returns>
    private (SnapshotLook Look, int Waits) Look(FileSnapshots snapshots, string path, SnapshotKind kind)
    {
        var started = snapshots.StartLookup();
        for (var waits = 0; ; waits++)
        {
            var look = snapshots.Look(path, new SnapshotPath("", kind), Caller, started);
            if (look.Outcome != SnapshotOutcome.Wait)
                return (look, waits);
            _time.Advance(FileSnapshots.RetryDelay);
        }
    }

    /// <summary>Looks a path up and checks a version served it right away.</summary>
    /// <returns>The version's ID.</returns>
    private ulong Served(FileSnapshots snapshots, string path, SnapshotKind kind = SnapshotKind.Ref) =>
        Served(snapshots, path, kind, waits: 0);

    /// <summary>
    /// Looks a path up and checks a new version served it, after the one wait for a second read to find the same bytes
    /// that a file without a checksum takes where stats aren't trusted.
    /// </summary>
    /// <returns>The version's ID.</returns>
    private ulong ServedNew(FileSnapshots snapshots, string path, SnapshotKind kind = SnapshotKind.Ref) =>
        Served(snapshots, path, kind, Files.KindOf(Root) == FileSystemKind.Local || kind == SnapshotKind.Index ? 0 : 1);

    private ulong Served(FileSnapshots snapshots, string path, SnapshotKind kind, int waits)
    {
        var look = Look(snapshots, path, kind);
        Assert.Equal((SnapshotOutcome.Served, waits), (look.Look.Outcome, look.Waits));
        return look.Look.Attributes.Id;
    }

    private static string Text(FileSnapshots snapshots, ulong id, ulong handle = 0)
    {
        var buffer = new byte[4096];
        Assert.True(snapshots.TryRead(id, handle, 0, buffer, out var read));
        Assert.Equal((FsStatus.Ok, true), (read.Status, read.IsEndOfFile));
        return Encoding.UTF8.GetString(buffer, 0, read.Count);
    }

    private List<ProxyEvent> Published()
    {
        List<ProxyEvent> events = [];
        while (_published.Reader.TryRead(out var next))
            events.Add(next);
        return events;
    }

    /// <summary>Makes a SHA-1 index with no entries and an extension Git ignores, holding <paramref name="mark"/>.
    /// </summary>
    private static byte[] IndexHolding(byte mark, bool skipHash = false)
    {
        var body = new byte[12 + 8 + 1];
        "DIRC"u8.CopyTo(body);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), 2);
        "ZZZZ"u8.CopyTo(body.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), 1);
        body[20] = mark;
        return [.. body, .. skipHash ? new byte[20] : SHA1.HashData(body)];
    }

    /// <summary>Makes a SHA-1 index of a size, with no entries and an extension Git ignores.</summary>
    private static byte[] IndexOfSize(int size)
    {
        var body = new byte[size - 20];
        "DIRC"u8.CopyTo(body);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), 2);
        "ZZZZ"u8.CopyTo(body.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), (uint)(body.Length - 20));
        return [.. body, .. SHA1.HashData(body)];
    }

    /// <summary>Makes a read of a file of lines, <paramref name="size"/> bytes long.</summary>
    private static GitDirFileRead Lines(int size, byte fill = (byte)'1')
    {
        var bytes = Enumerable.Repeat(fill, size).ToArray();
        bytes[^1] = (byte)'\n';
        return ScriptedGitDirFiles.Holding(bytes);
    }

    // Reading until the file looks whole

    [Fact]
    public void AMissingFileNeverServedIsLeftToTheHost_WithoutWaiting()
    {
        var snapshots = Open();
        Files.Script(Head, ScriptedGitDirFiles.Missing);

        var (look, waits) = Look(snapshots, Head, SnapshotKind.Ref);

        Assert.Equal((SnapshotOutcome.FromHost, 0, 1), (look.Outcome, waits, Files.ReadsOf(Head)));
    }

    [Fact]
    public void AServedFileGoneMissingIsReadAgainUntilItsBack_AsANewVersion()
    {
        var snapshots = Open();
        Files.Script(
            Head,
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Missing,
            ScriptedGitDirFiles.Missing,
            ScriptedGitDirFiles.Holding("ref: refs/heads/next\n"));
        var first = ServedNew(snapshots, Head);

        var (look, waits) = Look(snapshots, Head, SnapshotKind.Ref);

        Assert.Equal((SnapshotOutcome.Served, 3), (look.Outcome, waits));
        Assert.NotEqual(first, look.Attributes.Id);
        Assert.Equal("ref: refs/heads/next\n", Text(snapshots, look.Attributes.Id));
        Assert.Equal("ref: refs/heads/main\n", Text(snapshots, first));
        Assert.Empty(Published());
    }

    [Fact]
    public void AServedFileStillMissingWhenPatienceRunsOutIsLeftToTheHost_AndNotWaitedForAgain()
    {
        var snapshots = Open();
        Files.Script(
            Head,
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Missing);
        var first = ServedNew(snapshots, Head);

        var (look, waits) = Look(snapshots, Head, SnapshotKind.Ref);

        Assert.Equal(SnapshotOutcome.FromHost, look.Outcome);
        Assert.Equal(400 / 5, waits);
        Assert.False(snapshots.TryGetAttributes(first, Caller, out _));
        Assert.Equal(0, snapshots.Count);
        var again = Look(snapshots, Head, SnapshotKind.Ref);
        Assert.Equal((SnapshotOutcome.FromHost, 0), (again.Look.Outcome, again.Waits));
        Assert.Empty(Published());
    }

    [Fact]
    public void AnEmptyReadOfAFileThatWasntEmptyIsReadAgain()
    {
        var snapshots = Open();
        Files.Script(
            Head,
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding(""),
            ScriptedGitDirFiles.Holding("ref: refs/heads/next\n"));
        ServedNew(snapshots, Head);

        var (look, waits) = Look(snapshots, Head, SnapshotKind.Ref);

        Assert.Equal((SnapshotOutcome.Served, 2), (look.Outcome, waits));
        Assert.Equal("ref: refs/heads/next\n", Text(snapshots, look.Attributes.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileEmptyFromTheStartIsWhole(bool isConfig)
    {
        var kind = isConfig ? SnapshotKind.Config : SnapshotKind.Ref;
        var snapshots = Open();
        Files.Script(Config, ScriptedGitDirFiles.Holding(""));

        var id = ServedNew(snapshots, Config, kind);

        Assert.Equal((1, FileSnapshots.RoomFor(Config, 0)), (snapshots.Count, snapshots.HeldBytes));
        Assert.Equal("", Text(snapshots, id));
    }

    [Fact]
    public void AnEmptyIndexIsNeverWhole()
    {
        var snapshots = Open();
        Files.Script(Index, ScriptedGitDirFiles.Holding(""), ScriptedGitDirFiles.Holding(IndexHolding(1)));

        var (look, waits) = Look(snapshots, Index, SnapshotKind.Index);

        Assert.Equal((SnapshotOutcome.Served, 1), (look.Outcome, waits));
    }

    [Fact]
    public void ARefCutShortIsReadAgain()
    {
        var snapshots = Open();
        Files.Script(
            Head,
            ScriptedGitDirFiles.Holding("ref: refs/he"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"));

        var (look, waits) = Look(snapshots, Head, SnapshotKind.Ref);

        Assert.Equal((SnapshotOutcome.Served, 2), (look.Outcome, waits));
        Assert.Equal("ref: refs/heads/main\n", Text(snapshots, look.Attributes.Id));
    }

    [Fact]
    public void ATruncatedIndexIsReadAgain_AndTheWholeOneServed()
    {
        var snapshots = Open();
        var index = IndexHolding(1);
        Files.Script(
            Index,
            ScriptedGitDirFiles.Holding(index[..^5]),
            ScriptedGitDirFiles.Holding(index[..8]),
            ScriptedGitDirFiles.Holding(index));

        var (look, waits) = Look(snapshots, Index, SnapshotKind.Index);

        Assert.Equal((SnapshotOutcome.Served, 2), (look.Outcome, waits));
        Assert.Equal(index.Length, look.Attributes.Size);
    }

    [Fact]
    public void AnIndexReplacedUnderTheReadIsReadAgain()
    {
        var snapshots = Open();
        var old = IndexHolding(1);
        var replacement = IndexHolding(2);
        byte[] torn = [.. old[..21], .. replacement[21..]];
        Files.Script(
            Index,
            ScriptedGitDirFiles.Holding(old),
            ScriptedGitDirFiles.Holding(torn),
            ScriptedGitDirFiles.Changed,
            ScriptedGitDirFiles.Holding(replacement));
        var first = Served(snapshots, Index, SnapshotKind.Index);

        var (look, waits) = Look(snapshots, Index, SnapshotKind.Index);

        Assert.Equal((SnapshotOutcome.Served, 2), (look.Outcome, waits));
        Assert.NotEqual(first, look.Attributes.Id);
        var buffer = new byte[64];
        Assert.True(snapshots.TryRead(look.Attributes.Id, 0, 0, buffer, out var read));
        Assert.Equal(replacement, buffer[..read.Count]);
    }

    [Fact]
    public void AnIndexWithoutItsChecksumIsWholeOnlyIfItParses_AndTakenOnceTwoReadsFindIt()
    {
        var snapshots = Open();
        var skipped = IndexHolding(1, skipHash: true);
        byte[] cutAfterHeader = [.. skipped[..12], .. new byte[20]];
        BinaryPrimitives.WriteUInt32BigEndian(cutAfterHeader.AsSpan(8), 1);
        Files.Script(Index, ScriptedGitDirFiles.Holding(skipped));

        Served(snapshots, Index, SnapshotKind.Index, waits: 1);
        Assert.Equal(2, Files.ReadsOf(Index));
        Assert.False(FileSnapshots.IsWhole(SnapshotKind.Index, cutAfterHeader, null, ObjectFormat.Sha1));
    }

    [Fact]
    public void AnIndexIsCheckedWithItsRepoFormatsChecksum()
    {
        var body = IndexHolding(1)[..^20];
        byte[] sha256 = [.. body, .. SHA256.HashData(body)];

        Assert.True(FileSnapshots.IsWhole(SnapshotKind.Index, sha256, null, ObjectFormat.Sha256));
        Assert.False(FileSnapshots.IsWhole(SnapshotKind.Index, sha256, null, ObjectFormat.Sha1));
        Assert.True(FileSnapshots.IsWhole(SnapshotKind.Index, sha256, null, null));
        Assert.True(FileSnapshots.IsWhole(SnapshotKind.Index, IndexHolding(1), null, null));
    }

    [Fact]
    public void WhenPatienceRunsOut_WhatWasReadIsServed_AnEventSaysSo_AndTheSameBytesArentWaitedForAgain()
    {
        var snapshots = Open();
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main"));

        var (look, waits) = Look(snapshots, Head, SnapshotKind.Ref);

        Assert.Equal((SnapshotOutcome.Served, 80), (look.Outcome, waits));
        Assert.Equal("ref: refs/heads/main", Text(snapshots, look.Attributes.Id));
        var incomplete = Assert.IsType<SnapshotIncomplete>(Assert.Single(Published()));
        Assert.Equal((Root, "HEAD", 400L), (incomplete.Export, incomplete.Path, incomplete.WaitedMilliseconds));
        Assert.Equal(look.Attributes.Id, Served(snapshots, Head));
        Assert.Empty(Published());
    }

    [Fact]
    public void WhereStatsArentTrusted_ANewVersionIsTakenOnlyOnceTwoReadsInARowFindIt()
    {
        var snapshots = Open();
        var whole = "# pack-refs with: peeled fully-peeled sorted \n1111 refs/heads/a\n2222 refs/heads/b\n";
        var cutAtALine = whole[..whole.IndexOf("2222", StringComparison.Ordinal)];
        Files.Script(
            PackedRefs,
            ScriptedGitDirFiles.Holding(cutAtALine),
            ScriptedGitDirFiles.Holding(whole),
            ScriptedGitDirFiles.Holding(whole));

        var (look, waits) = Look(snapshots, PackedRefs, SnapshotKind.PackedRefs);

        Assert.Equal((SnapshotOutcome.Served, 2, 3), (look.Outcome, waits, Files.ReadsOf(PackedRefs)));
        Assert.Equal(whole, Text(snapshots, look.Attributes.Id));
        Assert.Empty(Published());
    }

    [Fact]
    public void AChangeThroughTheServerDropsTheReadAWaitingLookupLeft()
    {
        var snapshots = Open();
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"));
        var started = snapshots.StartLookup();
        Assert.Equal(SnapshotOutcome.Wait, snapshots.Look(Head, new SnapshotPath("", SnapshotKind.Ref), Caller, started)
            .Outcome);

        snapshots.Retire(Head);

        Assert.Equal(1, Look(snapshots, Head, SnapshotKind.Ref).Waits);
    }

    [Fact]
    public void ReadsLeftByWaitingLookupsAreBounded_PastTheBoundAllAreDropped()
    {
        var snapshots = Open();
        for (var i = 0; i <= FileSnapshots.MaxUnsettled; i++)
        {
            var path = Root + "/refs/heads/u" + i;
            Files.Script(path, ScriptedGitDirFiles.Holding("1\n"));
            var look = snapshots.Look(path, new SnapshotPath("", SnapshotKind.Ref), Caller, snapshots.StartLookup());
            Assert.Equal(SnapshotOutcome.Wait, look.Outcome);
        }

        Assert.Equal(1, Look(snapshots, Root + "/refs/heads/u0", SnapshotKind.Ref).Waits);
        Assert.Equal(0, Look(snapshots, Root + "/refs/heads/u" + FileSnapshots.MaxUnsettled, SnapshotKind.Ref).Waits);
    }

    [Fact]
    public void AConfigThatEndedInANewlineIsntWholeWithoutOne()
    {
        var snapshots = Open();
        Files.Script(
            Config,
            ScriptedGitDirFiles.Holding("[core]\n\tbare = false\n"),
            ScriptedGitDirFiles.Holding("[core]\n\tbare = false\n"),
            ScriptedGitDirFiles.Holding("[core]\n\tbare = tr"),
            ScriptedGitDirFiles.Holding("[core]\n\tbare = tr"),
            ScriptedGitDirFiles.Holding("[core]\n\tbare = true\n"));
        ServedNew(snapshots, Config, SnapshotKind.Config);

        var (look, waits) = Look(snapshots, Config, SnapshotKind.Config);

        Assert.Equal((SnapshotOutcome.Served, 3), (look.Outcome, waits));
        Assert.Equal("[core]\n\tbare = true\n", Text(snapshots, look.Attributes.Id));
        Assert.False(FileSnapshots.IsWhole(SnapshotKind.Config, "[core]"u8, "[user]\n"u8.ToArray(), null));
        Assert.True(FileSnapshots.IsWhole(SnapshotKind.Config, "[core]"u8, "[user]"u8.ToArray(), null));
        Assert.True(FileSnapshots.IsWhole(SnapshotKind.Config, "[core]"u8, null, null));
    }

    [Fact]
    public void AFileThatKeepsChangingWhileReadIsLeftToTheHost_AndAnEventSaysSo()
    {
        var snapshots = Open();
        Files.Script(Head, ScriptedGitDirFiles.Changed);

        var (look, waits) = Look(snapshots, Head, SnapshotKind.Ref);

        Assert.Equal((SnapshotOutcome.FromHost, 80), (look.Outcome, waits));
        Assert.IsType<SnapshotIncomplete>(Assert.Single(Published()));
    }

    [Fact]
    public void TheSnapshotEventIsSentAsData()
    {
        ProxyEvent incomplete = new SnapshotIncomplete(Start, "/git", "refs/heads/main", 400);

        var json = JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Event(incomplete), ControlJson.Default.ControlReply);

        var expected = """
            {"type":"event","event":{"kind":"snapshot-incomplete","time":"2026-12-08T12:00:00+00:00",
            "export":"/git","path":"refs/heads/main","waitedMilliseconds":400}}
            """.ReplaceLineEndings("");
        Assert.Equal(expected, json);
        Assert.Equal(
            new ControlReply.Event(incomplete), JsonSerializer.Deserialize(json, ControlJson.Default.ControlReply));
    }

    // Versions and their IDs

    [Fact]
    public void TheSameBytesKeepTheirId_NewBytesGetANewOne_AndTheOldIsSupersededWhileLookedUp()
    {
        var snapshots = Open();
        Files.Script(
            Head,
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/next\n"));
        var first = ServedNew(snapshots, Head);
        Assert.Equal(first, Served(snapshots, Head));

        var second = ServedNew(snapshots, Head);

        Assert.NotEqual(first, second);
        Assert.True(_ids.TryGetPath(first, out _, out _, out var isSuperseded) && isSuperseded);
        Assert.True(snapshots.TryGetAttributes(first, Caller, out var old));
        Assert.Equal(21, old.Size);
        snapshots.Forget(first, 1);
        Assert.True(snapshots.TryGetAttributes(first, Caller, out _));

        snapshots.Forget(first, 1);

        Assert.False(snapshots.TryGetAttributes(first, Caller, out _));
        Assert.False(_ids.TryGetPath(first, out _, out _));
        Assert.Equal(1, snapshots.Count);
    }

    [Fact]
    public void ASupersededVersionIsStillServedToItsOpener_UntilReleased()
    {
        var snapshots = Open();
        Files.Script(
            Head,
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/next\n"));
        var first = ServedNew(snapshots, Head);
        var handle = snapshots.Open(first);
        snapshots.Forget(first, 1);
        ServedNew(snapshots, Head);

        Assert.Equal("ref: refs/heads/main\n", Text(snapshots, first, handle));
        Assert.Equal("ref: refs/heads/main\n", Text(snapshots, first));

        snapshots.Release(handle);

        Assert.False(snapshots.TryGetAttributes(first, Caller, out _));
        Assert.False(snapshots.TryRead(first, 0, 0, new byte[8], out _));
        Assert.False(_ids.TryGetPath(first, out _, out _));
        Assert.Equal(1, snapshots.Count);
    }

    [Fact]
    public void ASupersededVersionGoesOnlyOnceBothForgottenAndReleased()
    {
        var snapshots = Open();
        Files.Script(
            Head,
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/next\n"));
        var first = ServedNew(snapshots, Head);
        var handle = snapshots.Open(first);
        ServedNew(snapshots, Head);

        snapshots.Release(handle);
        Assert.True(snapshots.TryGetAttributes(first, Caller, out _));
        snapshots.Release(handle);
        Assert.True(snapshots.TryGetAttributes(first, Caller, out _));
        snapshots.Forget(first, 1);

        Assert.False(snapshots.TryGetAttributes(first, Caller, out _));
    }

    [Fact]
    public void ASupersededVersionForgottenWhileAHandleHasItOpenStaysForTheHandle_UntilReleased()
    {
        var snapshots = Open();
        Files.Script(
            Head,
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"),
            ScriptedGitDirFiles.Holding("ref: refs/heads/next\n"));
        var first = ServedNew(snapshots, Head);
        var handle = snapshots.Open(first);
        ServedNew(snapshots, Head);

        snapshots.Forget(first, 1);

        Assert.Equal("ref: refs/heads/main\n", Text(snapshots, first, handle));
        Assert.Equal(2, snapshots.Count);
        snapshots.Release(handle);
        Assert.False(snapshots.TryGetAttributes(first, Caller, out _));
        Assert.False(_ids.TryGetPath(first, out _, out _));
        Assert.Equal(1, snapshots.Count);
    }

    [Fact]
    public void ARetiredVersionIsServedOnlyToItsOpenHandles()
    {
        var snapshots = Open();
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"));
        var id = ServedNew(snapshots, Head);
        var handle = snapshots.Open(id);

        snapshots.Retire(Head);

        Assert.False(snapshots.TryGetAttributes(id, Caller, out _));
        Assert.False(snapshots.TryRead(id, 0, 0, new byte[8], out _));
        Assert.Equal("ref: refs/heads/main\n", Text(snapshots, id, handle));
        Assert.Equal(0UL, snapshots.Open(id));
        snapshots.Release(handle);
        Assert.Equal((0, 0L), (snapshots.Count, snapshots.HeldBytes));
    }

    [Fact]
    public void AtMostTheBoundOfSupersededVersionsIsHeldPerPath_ThoseNotOpenGoingFirst()
    {
        var snapshots = Open(new GitFilterOptions { MaxSupersededVersions = 2 });
        List<ulong> ids = [];
        for (var i = 1; i <= 5; i++)
        {
            Files.Script(Head, ScriptedGitDirFiles.Holding($"{i}\n"));
            ids.Add(ServedNew(snapshots, Head));
            if (i == 2)
                snapshots.Open(ids[1]);
        }

        Assert.Equal(3, snapshots.Count);
        Assert.Equal(
            [false, true, false, true, true],
            ids.Select(id => snapshots.TryGetAttributes(id, Caller, out _)));
        Assert.Equal("2\n", Text(snapshots, ids[1]));
    }

    [Fact]
    public void AHandleOnAVersionLetGoForTheBoundReadsAsStale()
    {
        var snapshots = Open(new GitFilterOptions { MaxSupersededVersions = 1 });
        Files.Script(Head, ScriptedGitDirFiles.Holding("1\n"));
        var first = ServedNew(snapshots, Head);
        var firstHandle = snapshots.Open(first);
        Files.Script(Head, ScriptedGitDirFiles.Holding("2\n"));
        var second = ServedNew(snapshots, Head);
        snapshots.Open(second);
        Files.Script(Head, ScriptedGitDirFiles.Holding("3\n"));
        ServedNew(snapshots, Head);

        Assert.True(snapshots.TryRead(first, firstHandle, 0, new byte[8], out var read));

        Assert.Equal(FsStatus.Stale, read.Status);
        Assert.Equal("2\n", Text(snapshots, second));
    }

    [Fact]
    public void SnapshotsStayWithinTheirBytes_TheOldestNotOpenGoingFirst()
    {
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = 1 << 20 });
        var size = 400 * 1024;
        List<ulong> ids = [];
        for (var i = 1; i <= 3; i++)
        {
            Files.Script(Config, ScriptedGitDirFiles.Holding(Enumerable.Repeat((byte)i, size).ToArray()));
            ids.Add(ServedNew(snapshots, Config, SnapshotKind.Config));
        }

        Assert.Equal(
            [false, true, true],
            ids.Select(id => snapshots.TryGetAttributes(id, Caller, out _)));
        Assert.Equal(2 * FileSnapshots.RoomFor(Config, size), snapshots.HeldBytes);

        snapshots.Open(ids[1]);
        snapshots.Open(ids[2]);
        Files.Script(Config, ScriptedGitDirFiles.Holding(Enumerable.Repeat((byte)4, size).ToArray()));

        Assert.Equal(SnapshotOutcome.FromHost, Look(snapshots, Config, SnapshotKind.Config).Look.Outcome);
        Assert.Equal(2 * FileSnapshots.RoomFor(Config, size), snapshots.HeldBytes);
        Assert.True(snapshots.TryGetAttributes(ids[1], Caller, out _));
    }

    [Fact]
    public void AVersionLargerThanAllTheBytesIsNeverHeld_NorLetsAnyOtherGo()
    {
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = 1 << 20 });
        Files.Script(Config, ScriptedGitDirFiles.Holding("[core]\n"));
        var first = ServedNew(snapshots, Config, SnapshotKind.Config);
        Files.Script(Config, ScriptedGitDirFiles.Holding(new byte[(1 << 20) + 1]));

        Assert.Equal(SnapshotOutcome.FromHost, Look(snapshots, Config, SnapshotKind.Config).Look.Outcome);
        Assert.Equal((1, FileSnapshots.RoomFor(Config, 7)), (snapshots.Count, snapshots.HeldBytes));
        Assert.True(snapshots.TryGetAttributes(first, Caller, out _));
    }

    [Fact]
    public void ARefOverItsLimitIsServedFromTheHostUnread_WhilePackedRefsMayBeAsLargeAsAnIndex()
    {
        var snapshots = Open();
        Files.Script(RefA, Lines(GitDirFiles.MaxLength + 1));
        Files.Script(Head, Lines(GitDirFiles.MaxLength + 1));
        Files.Script(PackedRefs, Lines(GitDirFiles.MaxLength + 1));

        Assert.Equal(SnapshotOutcome.FromHost, Look(snapshots, RefA, SnapshotKind.Ref).Look.Outcome);
        Assert.Equal(SnapshotOutcome.FromHost, Look(snapshots, Head, SnapshotKind.Ref).Look.Outcome);
        Assert.Empty(Files.Admissions);
        Assert.Equal(0L, snapshots.HeldBytes);

        ServedNew(snapshots, PackedRefs, SnapshotKind.PackedRefs);
        Assert.Equal(FileSnapshots.RoomFor(PackedRefs, GitDirFiles.MaxLength + 1), snapshots.HeldBytes);
    }

    [Fact]
    public void AFileThatCantFitIsntRead_AndLetsNothingGo()
    {
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = 1 << 20 });
        var size = 600 * 1024;
        Files.Script(RefA, Lines(size));
        var a = ServedNew(snapshots, RefA);
        var handle = snapshots.Open(a);
        Files.Script(PackedRefs, Lines(size));

        Assert.Equal(SnapshotOutcome.FromHost, Look(snapshots, PackedRefs, SnapshotKind.PackedRefs).Look.Outcome);

        Assert.Equal((PackedRefs, (long)size, false), Files.Admissions[^1]);
        Assert.Equal(FileSnapshots.RoomFor(RefA, size), snapshots.HeldBytes);
        Assert.True(snapshots.TryGetAttributes(a, Caller, out _));
        snapshots.Release(handle);
    }

    [Fact]
    public void TheReadsUnderWayHoldTheirRoom()
    {
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = 1 << 20 });
        var size = 600 * 1024;
        Files.Script(RefA, Lines(size));
        Files.Script(RefB, Lines(size, (byte)'2'));
        SnapshotOutcome? duringA = null;
        Files.DuringRead = path =>
        {
            if (path == RefA && duringA is null)
                duringA = Look(snapshots, RefB, SnapshotKind.Ref).Look.Outcome;
        };

        ServedNew(snapshots, RefA);

        Assert.Equal(SnapshotOutcome.FromHost, duringA);
        Assert.Equal((RefB, (long)size, false), Files.Admissions.Single(admission => admission.Path == RefB));
        Assert.Equal(FileSnapshots.RoomFor(RefA, size), snapshots.HeldBytes);
    }

    [Fact]
    public void ALookupWhoseReadLetsItsPathsVersionGoForRoom_ServesWhatItReadUnderANewId()
    {
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = 1 << 20 });
        var size = 600 * 1024;
        Files.Script(RefA, Lines(size));
        var first = ServedNew(snapshots, RefA);

        var again = Served(snapshots, RefA);

        // Once its version went, the earlier ID answered from the host, so it never answers from a version again.
        Assert.NotEqual(first, again);
        Assert.False(snapshots.TryGetAttributes(first, Caller, out _));
        Assert.True(_ids.TryGetPath(first, out _, out _, out var isSuperseded) && isSuperseded);
        Assert.True(snapshots.TryGetAttributes(again, Caller, out var attributes));
        Assert.Equal(size, attributes.Size);
        Assert.Equal((1, FileSnapshots.RoomFor(RefA, size)), (snapshots.Count, snapshots.HeldBytes));
    }

    [Fact]
    public void CurrentVersionsNoHandleHasOpenGoToMakeRoom_ThoseNoLookupReturnedFirst()
    {
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = 1 << 20 });
        var size = 300 * 1024;
        Files.Script(RefA, Lines(size));
        Files.Script(RefB, Lines(size, (byte)'2'));
        Files.Script(RefC, Lines(size, (byte)'3'));
        var opened = ServedNew(snapshots, RefA);
        var handle = snapshots.Open(opened);
        var forgotten = ServedNew(snapshots, RefB);
        snapshots.Forget(forgotten, 1);
        var lookedUp = ServedNew(snapshots, RefC);
        Files.Script(Index, ScriptedGitDirFiles.Holding(IndexOfSize(size)));

        var index = Served(snapshots, Index, SnapshotKind.Index);

        Assert.Equal(
            [true, false, true, true],
            new[] { opened, forgotten, lookedUp, index }.Select(id => snapshots.TryGetAttributes(id, Caller, out _)));
        Assert.Equal(
            FileSnapshots.RoomFor(RefA, size) + FileSnapshots.RoomFor(RefC, size) + FileSnapshots.RoomFor(Index, size),
            snapshots.HeldBytes);

        // With none left that no lookup returned, one that a lookup did goes; the one open stays.
        Files.Script(PackedRefs, Lines(size, (byte)'4'));
        var packed = ServedNew(snapshots, PackedRefs, SnapshotKind.PackedRefs);

        Assert.Equal(3, snapshots.Count);
        Assert.True(snapshots.HeldBytes <= 1 << 20);
        Assert.True(snapshots.TryGetAttributes(opened, Caller, out _));
        Assert.True(snapshots.TryGetAttributes(packed, Caller, out _));
        Assert.Single(new[] { lookedUp, index }, id => snapshots.TryGetAttributes(id, Caller, out _));
        snapshots.Release(handle);
    }

    [Fact]
    public void AFileWhoseVersionWentForRoomIsStillReadAgainWhileMissing_UntilAChangeThroughTheServer()
    {
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = 1 << 20 });
        var size = 600 * 1024;
        Files.Script(RefA, Lines(size));
        ServedNew(snapshots, RefA);
        Files.Script(RefB, Lines(size, (byte)'2'));
        var b = ServedNew(snapshots, RefB);
        Assert.Equal(1, snapshots.Count);
        Files.Script(RefA, ScriptedGitDirFiles.Missing, ScriptedGitDirFiles.Missing, Lines(size, (byte)'3'));

        var (look, waits) = Look(snapshots, RefA, SnapshotKind.Ref);

        Assert.Equal((SnapshotOutcome.Served, 3), (look.Outcome, waits));
        Assert.False(snapshots.TryGetAttributes(b, Caller, out _));
        snapshots.Retire(RefB);
        Files.Script(RefB, ScriptedGitDirFiles.Missing);
        var again = Look(snapshots, RefB, SnapshotKind.Ref);
        Assert.Equal((SnapshotOutcome.FromHost, 0), (again.Look.Outcome, again.Waits));
    }

    [Fact]
    public void OnlyTheLatestPathsWhoseVersionsWentForRoomAreRemembered()
    {
        var first = Root + "/refs/heads/p0";
        var second = Root + "/refs/heads/p1";
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = (int)FileSnapshots.RoomFor(first, 64) });
        for (var i = 0; i < FileSnapshots.MaxEvictedPaths + 2; i++)
        {
            var path = Root + "/refs/heads/p" + i;
            Files.Script(path, ScriptedGitDirFiles.Holding("1\n"));
            ServedNew(snapshots, path);
        }
        Files.Script(first, ScriptedGitDirFiles.Missing);
        Files.Script(second, ScriptedGitDirFiles.Missing);

        Assert.Equal(0, Look(snapshots, first, SnapshotKind.Ref).Waits);
        Assert.Equal(400 / 5, Look(snapshots, second, SnapshotKind.Ref).Waits);
    }

    [Fact]
    public void ManyEmptyVersionsStayWithinTheBytes()
    {
        var budget = 16 * 1024;
        var snapshots = Open(new GitFilterOptions { MaxSnapshotBytes = budget });
        for (var i = 0; i < 200; i++)
        {
            var path = Root + "/refs/heads/e" + i;
            Files.Script(path, ScriptedGitDirFiles.Holding(""));
            ServedNew(snapshots, path);
        }

        Assert.InRange(snapshots.HeldBytes, 1, budget);
        Assert.InRange(snapshots.Count, 1, budget / FileSnapshots.VersionOverhead);
    }

    /// <summary>Another export's snapshots, sharing <paramref name="budget"/>, with IDs of their own.</summary>
    private FileSnapshots OpenOther(string root, SnapshotBudget budget) =>
        new(root, new NodeIds(root), Files, new GitFilterOptions(), _time, _events, budget);

    [Fact]
    public void EveryExportsSnapshotsStayWithinOneBudget_TheExportLookedUpInLeastRecentlyLettingGoFirst()
    {
        var budget = new SnapshotBudget(1 << 20);
        var first = Open(budget: budget);
        var second = OpenOther("/git/second", budget);
        var third = OpenOther("/git/third", budget);
        var size = 400 * 1024;
        Files.Script(Config, ScriptedGitDirFiles.Holding(Enumerable.Repeat((byte)1, size).ToArray()));
        Files.Script("/git/second/config", ScriptedGitDirFiles.Holding(Enumerable.Repeat((byte)2, size).ToArray()));
        Files.Script("/git/third/config", ScriptedGitDirFiles.Holding(Enumerable.Repeat((byte)3, size).ToArray()));
        var firstId = ServedNew(first, Config, SnapshotKind.Config);
        var secondId = ServedNew(second, "/git/second/config", SnapshotKind.Config);

        var thirdId = ServedNew(third, "/git/third/config", SnapshotKind.Config);

        Assert.False(first.TryGetAttributes(firstId, Caller, out _));
        Assert.True(second.TryGetAttributes(secondId, Caller, out _));
        Assert.True(third.TryGetAttributes(thirdId, Caller, out _));
        Assert.Equal((0L, second.HeldBytes + third.HeldBytes), (first.HeldBytes, budget.Used));
        Assert.InRange(budget.Used, 1, budget.MaxBytes);
    }

    [Fact]
    public void AVersionThatFitsInNoExportIsServedFromItsPath_AndLetsNothingOpenGo()
    {
        var budget = new SnapshotBudget(1 << 20);
        var first = Open(budget: budget);
        var second = OpenOther("/git/second", budget);
        var size = 400 * 1024;
        Files.Script(Config, ScriptedGitDirFiles.Holding(Enumerable.Repeat((byte)1, size).ToArray()));
        Files.Script("/git/second/config", ScriptedGitDirFiles.Holding(Enumerable.Repeat((byte)2, size).ToArray()));
        Files.Script("/git/second/packed-refs", Lines(size));
        var firstId = ServedNew(first, Config, SnapshotKind.Config);
        var secondId = ServedNew(second, "/git/second/config", SnapshotKind.Config);
        first.Open(firstId);
        second.Open(secondId);
        var used = budget.Used;

        var look = Look(second, "/git/second/packed-refs", SnapshotKind.PackedRefs);

        Assert.Equal(SnapshotOutcome.FromHost, look.Look.Outcome);
        Assert.True(first.TryGetAttributes(firstId, Caller, out _));
        Assert.True(second.TryGetAttributes(secondId, Caller, out _));
        Assert.Equal(used, budget.Used);
    }

    [Fact]
    public void ACheckedIndexPlacedTakesRoomAnotherExportLetsGo()
    {
        var budget = new SnapshotBudget(1 << 20);
        var other = OpenOther("/git/other", budget);
        var snapshots = Open(budget: budget);
        Files.Script("/git/other/config", ScriptedGitDirFiles.Holding(new byte[700 * 1024]));
        var otherId = ServedNew(other, "/git/other/config", SnapshotKind.Config);
        Assert.True(_ids.TryIdOf(Index, FsNodeType.File, out var old));
        Assert.True(_ids.TryNewVersion(Index, out var placed));
        var index = IndexOfSize(400 * 1024);

        snapshots.Placed(Index, placed, old, index, default);

        Assert.True(snapshots.TryGetAttributes(placed, Caller, out _));
        Assert.False(other.TryGetAttributes(otherId, Caller, out _));
        Assert.Equal(FileSnapshots.RoomFor(Index, index.Length), budget.Used);
    }

    [Fact]
    public void ACheckedIndexPlacedTakesOverAsCurrent_KeepingTheOneItReplacedWhileLookedUp()
    {
        var snapshots = Open();
        Files.Script(Index, ScriptedGitDirFiles.Holding(IndexHolding(1)));
        var first = Served(snapshots, Index, SnapshotKind.Index);
        Assert.True(_ids.TryNewVersion(Index, out var placed));

        snapshots.Placed(Index, placed, first, IndexHolding(2), new FsAttributes(0, FsNodeType.File, 0x1A4, 0,
            Start.UtcDateTime, Start.UtcDateTime, Caller));

        Assert.True(snapshots.TryGetAttributes(placed, Caller, out var attributes));
        Assert.Equal((IndexHolding(2).Length, 0x1A4u), (attributes.Size, attributes.Mode));
        Assert.True(snapshots.TryGetAttributes(first, Caller, out _));
        Files.Script(Index, ScriptedGitDirFiles.Holding(IndexHolding(2)));
        Assert.Equal(placed, Served(snapshots, Index, SnapshotKind.Index));
        snapshots.Forget(first, 1);
        Assert.False(_ids.TryGetPath(first, out _, out _));
    }

    [Fact]
    public void AReplacedIdNoVersionAnswersForAndNoLookupReturnedIsForgotten()
    {
        var snapshots = Open();
        Assert.True(_ids.TryIdOf(Index, FsNodeType.File, out var old));
        Assert.True(_ids.TryNewVersion(Index, out var placed));

        snapshots.Placed(Index, placed, old, IndexHolding(1), default);

        Assert.False(_ids.TryGetPath(old, out _, out _));
        Assert.True(snapshots.TryGetAttributes(placed, Caller, out _));
    }

    [Fact]
    public void AnIdTheHostAnsweredForNeverAnswersFromAVersion_ALaterVersionGetsItsOwn()
    {
        var snapshots = Open();
        Files.Script(Head, ScriptedGitDirFiles.Changed);
        Assert.Equal(SnapshotOutcome.FromHost, Look(snapshots, Head, SnapshotKind.Ref).Look.Outcome);

        // The export answers that lookup with the path's ID, which a reader then reads from the host.
        Assert.True(_ids.TryIdOf(Head, FsNodeType.File, out var fromHost));
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"));

        var version = ServedNew(snapshots, Head);

        Assert.NotEqual(fromHost, version);
        Assert.False(snapshots.TryRead(fromHost, 0, 0, new byte[8], out _));
        Assert.False(snapshots.TryGetAttributes(fromHost, Caller, out _));
        Assert.Equal("ref: refs/heads/main\n", Text(snapshots, version));
    }

    [Fact]
    public void AnIdLookedUpWhileItsVersionWasRetiredStaysSupersededUntilForgotten()
    {
        var snapshots = Open();
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"));
        var first = ServedNew(snapshots, Head);
        snapshots.Retire(Head);

        var second = ServedNew(snapshots, Head);

        Assert.NotEqual(first, second);
        Assert.False(snapshots.TryGetAttributes(first, Caller, out _));
        Assert.True(_ids.TryGetPath(first, out _, out _, out var isSuperseded) && isSuperseded);
        snapshots.Forget(first, 1);
        Assert.False(_ids.TryGetPath(first, out _, out _));
    }

    [Fact]
    public void AVersionAnswersOnlyForItsPathsCurrentId()
    {
        var snapshots = Open();
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n"));
        var first = ServedNew(snapshots, Head);

        // The host put a directory there and a file back, which a listing found.
        Assert.True(_ids.TryIdOf(Head, FsNodeType.Directory, out _));
        Assert.True(_ids.TryIdOf(Head, FsNodeType.File, out var now));

        var version = Served(snapshots, Head);
        Assert.NotEqual(now, version);
        Assert.False(_ids.TryGetPath(now, out _, out _));
        Assert.False(snapshots.TryGetAttributes(first, Caller, out _));
        Assert.Equal(1, snapshots.Count);
    }

    // The stat shortcut

    private static FileStat StatAt(DateTimeOffset changed, long inode = 7) =>
        new(new FileId(1, (ulong)inode), 0x1A4, 21, changed.UtcDateTime, changed.UtcDateTime, changed.UtcDateTime);

    [Fact]
    public void OnALocalFileSystemAnUnchangedStatSkipsTheRead_AndAChangedOneDoesnt()
    {
        Files = new ScriptedGitDirFiles(FileSystemKind.Local);
        var snapshots = Open();
        var stat = StatAt(Start - TimeSpan.FromSeconds(10));
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n", stat));
        Files.SetStat(Head, stat);
        var id = Served(snapshots, Head);

        Assert.Equal(id, Served(snapshots, Head));
        Assert.Equal(1, Files.ReadsOf(Head));

        Files.SetStat(Head, StatAt(Start - TimeSpan.FromSeconds(10), inode: 8));
        Served(snapshots, Head);
        Assert.Equal(2, Files.ReadsOf(Head));
    }

    [Fact]
    public void OnALocalFileSystemAStatTooCloseToTheFilesChangeIsntTrusted()
    {
        Files = new ScriptedGitDirFiles(FileSystemKind.Local);
        var snapshots = Open();
        var stat = StatAt(Start - TimeSpan.FromSeconds(1));
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n", stat));
        Files.SetStat(Head, stat);
        Served(snapshots, Head);

        Served(snapshots, Head);
        Assert.Equal(2, Files.ReadsOf(Head));

        _time.Advance(TimeSpan.FromSeconds(1));
        Served(snapshots, Head);
        Served(snapshots, Head);
        Assert.Equal(3, Files.ReadsOf(Head));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ElsewhereEveryLookupReads(bool isVmShare)
    {
        Files = new ScriptedGitDirFiles(isVmShare ? FileSystemKind.VmShared : FileSystemKind.Unknown);
        var snapshots = Open();
        var stat = StatAt(Start - TimeSpan.FromSeconds(10));
        Files.Script(Head, ScriptedGitDirFiles.Holding("ref: refs/heads/main\n", stat));
        Files.SetStat(Head, stat);

        ServedNew(snapshots, Head);
        var reads = Files.ReadsOf(Head);
        Served(snapshots, Head);

        Assert.Equal(reads + 1, Files.ReadsOf(Head));
    }
}

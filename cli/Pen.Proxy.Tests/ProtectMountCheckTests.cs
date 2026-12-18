using System.Runtime.InteropServices;
using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.Platform;
using Pen.Proxy.Protection;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary><see cref="ProtectMountCheck"/>: each protected path's mount is the one on top at it at the first look,
/// known after that by its ID and device; one the table no longer lists, that's covered, or that's under another
/// path is lost, but not one under another spelling of the same directory where the file system folds names; a lost
/// path, and each below a lost directory bound over itself, is unprotected from then; and each path no mount protects
/// is looked at for what pen-mount would make of it.</summary>
public sealed class ProtectMountCheckTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeTarget _target = new();
    private readonly string _vscode;
    private readonly string _envrc;

    public ProtectMountCheckTests()
    {
        _vscode = _dir.Sub(".vscode");
        _envrc = Path.Combine(_dir.Path, ".envrc");
        File.WriteAllText(_envrc, "x");
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void EachMountOnTopIsTheOneFirstFound_AndATableWithTheSameBytesIsntParsedAgain()
    {
        var check = Check();
        var table = Table(Mount(41, _vscode), Mount(42, _envrc));

        Assert.Null(check.FindLost(table));
        Assert.Empty(check.Unprotected!);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            Assert.Null(check.FindLost(table));

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1, check.Parsed);
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("replaced")]
    [InlineData("covered")]
    [InlineData("hidden above")]
    [InlineData("another device")]
    [InlineData("renamed")]
    public void AMountNoLongerOnTopAtItsPathIsLost(string how)
    {
        var check = Check();
        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc))));

        var table = how switch
        {
            "gone" => Table(Mount(41, _vscode)),
            // Linux detaches the mount on a file the host replaced; start.sh's next bind gets another ID.
            "replaced" => Table(Mount(41, _vscode), Mount(43, _envrc)),
            "covered" => Table(Mount(41, _vscode), Mount(42, _envrc), Mount(43, _envrc, parent: 42)),
            // A bind of the project over itself, made after it, hides what was mounted in it before.
            "hidden above" => Table(Mount(41, _vscode), Mount(42, _envrc), Mount(43, _dir.Path)),
            "another device" => Table(Mount(41, _vscode), Mount(42, _envrc, device: "0:99")),
            // A rename on the host carries the agent's mount along to the new path.
            _ => Table(Mount(41, _vscode), Mount(42, _envrc + ".old")),
        };

        Assert.Equal(how == "hidden above" ? _vscode : _envrc, check.FindLost(table));
    }

    [Fact]
    public void AMountUnderAnotherSpellingOfTheSameDirectory_WhereTheFileSystemFoldsNames_IsntLost()
    {
        var spelled = Path.Combine(_dir.Path, ".VSCODE");
        Assert.SkipUnless(Directory.Exists(spelled), "this file system tells names apart");
        var check = Check();
        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc))));

        // As the table shows it once the agent has looked the other spelling up.
        var table = Table(Mount(41, spelled), Mount(42, _envrc));

        Assert.Null(check.FindLost(table));
        Assert.Null(check.FindLost(table));
        Assert.Equal(3, check.Parsed);
    }

    [Fact]
    public void AMountFirstFoundUnderAnotherSpellingOfTheSameDirectory_WhereTheFileSystemFoldsNames_ProtectsIt()
    {
        var spelled = Path.Combine(_dir.Path, ".VSCODE");
        Assert.SkipUnless(Directory.Exists(spelled), "this file system tells names apart");
        var check = Check();

        Assert.Null(check.FindLost(Table(Mount(41, spelled), Mount(42, _envrc))));
        Assert.Empty(check.Unprotected!);
        Assert.Equal(_vscode, check.FindLost(Table(Mount(42, _envrc))));
    }

    [Fact]
    public void AMountUnderAnotherSpellingOfADirectoryThatsAnotherDirectory_IsLost()
    {
        var spelled = Path.Combine(_dir.Path, ".VSCODE");
        Assert.SkipWhen(Directory.Exists(spelled), "this file system folds names");
        var check = Check();
        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc))));
        // The host renamed .vscode to .VSCODE, carrying the mount along, and made another .vscode.
        Directory.CreateDirectory(spelled);

        var table = Table(Mount(41, spelled), Mount(42, _envrc));
        Assert.Equal(_vscode, check.FindLost(table));
        // Nor is it the path's at a first look, so the path is protected again.
        var fresh = Check();
        Assert.Null(fresh.FindLost(table));
        Assert.Equal([_vscode], fresh.Unprotected!.Select(path => path.Path));
        Assert.Equal([ProtectableState.Protectable], fresh.States);
        Assert.Equal(new(_vscode, Changed: false), fresh.LookAtUnprotected());
    }

    [Fact]
    public void AMountUnderAnotherSpellingOfAFileWithTwoNames_IsLost()
    {
        var spelled = Path.Combine(_dir.Path, ".ENVRC");
        Assert.SkipWhen(File.Exists(spelled), "this file system folds names");
        var check = Check();
        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc))));
        // Two names of one file, which a file system that tells names apart keeps as hard links: a lookup of .envrc
        // may find a name that has no mount on it.
        Assert.Equal(0, Link(_envrc, spelled));

        Assert.Equal(_envrc, check.FindLost(Table(Mount(41, _vscode), Mount(42, spelled))));
    }

    [Fact]
    public void AMountUnderAnotherNameOfTheSameFile_IsLost()
    {
        var other = Path.Combine(_dir.Path, "other");
        Assert.Equal(0, Link(_envrc, other));
        var check = Check();
        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc))));

        Assert.Equal(_envrc, check.FindLost(Table(Mount(41, _vscode), Mount(42, other))));
    }

    [Fact]
    public void APathWithNoMountAtTheFirstLookIsUnprotected_UntilThereIsSomethingToProtect()
    {
        File.Delete(_envrc);
        var check = Check();

        Assert.Null(check.FindLost(Table(Mount(41, _vscode))));
        Assert.Equal([_envrc], check.Unprotected!.Select(path => path.Path));
        Assert.Equal(new(null, Changed: false), check.LookAtUnprotected());
        // Neither is a mount at it later: start.sh never mounted there.
        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc))));

        File.WriteAllText(_envrc, "back");
        Assert.Equal(new(_envrc, Changed: true), check.LookAtUnprotected());
        Assert.Equal([ProtectableState.Protectable], check.States);
    }

    [Fact]
    public void ALostPathIsUnprotectedFromThen_AndNamedOnceWithWhatsThere()
    {
        var check = Check();
        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc))));
        var table = Table(Mount(41, _vscode));
        Assert.Equal(_envrc, check.FindLost(table));
        List<(string Path, ProtectLoss Reason)> named = [];

        Assert.Equal(ProtectableState.Protectable, check.MarkLost(_envrc, named));

        Assert.Equal([(_envrc, ProtectLoss.Replaced)], named);
        Assert.Equal([_envrc], check.Unprotected!.Select(path => path.Path));
        Assert.Null(check.FindLost(table));
        // Named once, though a later loss above it would take it away again.
        named.Clear();
        check.MarkLost(_envrc, named);
        Assert.Empty(named);
    }

    [Fact]
    public void ALostDirectoryBoundOverItself_TakesAwayEachPathBelowIt_EachWithWhatsThere()
    {
        var claude = _dir.Sub(".claude");
        var settings = Path.Combine(claude, "settings.json");
        File.WriteAllText(settings, "{}");
        var gone = Path.Combine(claude, "gone.json");
        var fifo = Path.Combine(claude, "fifo");
        Assert.Equal(0, MakeFifo(fifo, 0x1b6));
        var check = Check(
            new() { Path = claude, Kind = ProtectedPathKind.SelfBind },
            ReadOnly(settings),
            ReadOnly(gone),
            ReadOnly(fifo),
            ReadOnly(_envrc));
        Assert.Null(check.FindLost(Table(
            Mount(41, claude), Mount(42, settings, parent: 41), Mount(43, fifo, parent: 41), Mount(44, _envrc))));
        var table = Table(Mount(44, _envrc));
        Assert.Equal(claude, check.FindLost(table));
        List<(string Path, ProtectLoss Reason)> named = [];

        Assert.Equal(ProtectableState.Protectable, check.MarkLost(claude, named));

        Assert.Equal(
            [
                (settings, ProtectLoss.Replaced),
                (gone, ProtectLoss.Removed),
                (fifo, ProtectLoss.Unprotectable),
            ],
            named);
        Assert.Equal([gone, claude, settings, fifo], check.Unprotected!.Select(path => path.Path));
        Assert.Null(check.FindLost(table));
        // Each was looked at as it was taken as lost.
        Assert.Equal(new(claude, Changed: false), check.LookAtUnprotected());
        Assert.Empty(check.NewlyRefused);

        File.CreateSymbolicLink(gone, settings);
        Assert.Equal(new(claude, Changed: true), check.LookAtUnprotected());
        Assert.Equal([gone], check.NewlyRefused);
        Assert.Equal(
            [
                ProtectableState.Refused,
                ProtectableState.Protectable,
                ProtectableState.Protectable,
                ProtectableState.Refused,
            ],
            check.States);
    }

    [Fact]
    public void AWritableMountWhereThePathIsMadeReadOnly_DoesntProtectIt_AtTheFirstLookOrLater()
    {
        var claude = _dir.Sub(".claude");
        var check = Check(
            new() { Path = claude, Kind = ProtectedPathKind.SelfBind }, ReadOnly(_vscode), ReadOnly(_envrc));

        // A bind over itself is read-write; pen-mount's bind at .vscode was left before it was made read-only.
        Assert.Null(check.FindLost(Table(
            Mount(41, claude, options: "rw,relatime"), Mount(42, _vscode, options: "rw,relatime"),
            Mount(43, _envrc))));
        Assert.Equal([_vscode], check.Unprotected!.Select(path => path.Path));
        Assert.Equal([ProtectableState.Protectable], check.States);
        Assert.Equal(new(_vscode, Changed: false), check.LookAtUnprotected());

        // Made writable later, it's lost, as replaced, so start.sh's pen-mount makes it read-only.
        var table = Table(
            Mount(41, claude, options: "rw,relatime"), Mount(42, _vscode, options: "rw,relatime"),
            Mount(43, _envrc, options: "rw"));
        Assert.Equal(_envrc, check.FindLost(table));
        List<(string Path, ProtectLoss Reason)> named = [];
        Assert.Equal(ProtectableState.Protectable, check.MarkLost(_envrc, named));
        Assert.Equal([(_envrc, ProtectLoss.Replaced)], named);
        Assert.Null(check.FindLost(table));
    }

    [Fact]
    public void TheRecordSaysWhichMountProtectsEachPath_AsTheTargetIdentifiesTheOneOnTop()
    {
        var mcp = Path.Combine(_dir.Path, ".mcp.json");
        var claude = _dir.Sub(".claude");
        var check = Check(
            ReadOnly(_vscode),
            ReadOnly(_envrc),
            ReadOnly(mcp),
            new() { Path = claude, Kind = ProtectedPathKind.SelfBind });
        Assert.All(
            check.ToRecord(_dir.Path, DateTimeOffset.UnixEpoch).Paths,
            entry => Assert.Equal(ProtectMountState.Unknown, entry.State));
        _target.Identities[_vscode] = Identity(_vscode, 41, 1041);
        // What the target identifies at .envrc isn't the mount the table had on top there a moment before.
        _target.Identities[_envrc] = Identity(_envrc, 99, 1099);
        _target.Identities[claude] = Identity(claude, 44, 1044);

        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc), Mount(44, claude))));
        var started = new DateTimeOffset(2026, 12, 18, 1, 2, 3, TimeSpan.Zero);
        var record = check.ToRecord(_dir.Path, started);

        Assert.Equal(_dir.Path, record.Tree);
        Assert.Equal(started, record.RunStarted);
        Assert.Equal(
            [
                new(".vscode", true, ProtectMountState.Protected, _target.Identities[_vscode], null),
                new(".envrc", true, ProtectMountState.Protected, null, null),
                new(".mcp.json", true, ProtectMountState.Unprotected, null, null),
                new(".claude", false, ProtectMountState.Protected, _target.Identities[claude], null),
            ],
            record.Paths);
        Assert.True(check.IsRecordOfThese(record, _dir.Path));
        Assert.False(check.IsRecordOfThese(record with { Tree = _vscode }, _dir.Path));
        Assert.False(check.IsRecordOfThese(record with { Paths = record.Paths.Reverse().ToArray() }, _dir.Path));
        Assert.False(Check().IsRecordOfThese(record, _dir.Path));
    }

    [Fact]
    public void ARestart_TakesAsLostEachPathTheLastRunHadProtected_ThatAnotherMountProtectsNow_OrNoneDoes()
    {
        var claude = _dir.Sub(".claude");
        var settings = Path.Combine(claude, "settings.json");
        File.WriteAllText(settings, "{}");
        var mcp = Path.Combine(_dir.Path, ".mcp.json");
        File.WriteAllText(mcp, "{}");
        var link = Path.Combine(_dir.Path, "link");
        var check = Check(
            ReadOnly(_vscode),
            ReadOnly(_envrc),
            new() { Path = claude, Kind = ProtectedPathKind.SelfBind },
            ReadOnly(settings),
            ReadOnly(mcp),
            ReadOnly(link));
        // The last run had each protected but .mcp.json, which wasn't there, and had recorded .envrc as lost; link
        // was a file.
        File.WriteAllText(link, "");
        var previous = Previous(
            (_vscode, true, 41, 1041, null),
            (_envrc, true, -1, null, ProtectLoss.Replaced),
            (claude, false, 43, 1043, null),
            (settings, true, 44, 1044, null),
            (mcp, true, -1, null, null),
            (link, true, 45, 1045, null));
        // Since: .vscode kept its mount; .envrc was protected again; the host replaced .claude, and start.sh bound
        // it and the file in it again; .mcp.json was made and protected; link is now a symlink, which pen-mount
        // refuses.
        File.Delete(link);
        File.CreateSymbolicLink(link, _envrc);
        _target.Identities[_vscode] = Identity(_vscode, 41, 1041);
        _target.Identities[_envrc] = Identity(_envrc, 52, 1052);
        _target.Identities[claude] = Identity(claude, 43, 1053);
        _target.Identities[settings] = Identity(settings, 44, 1054);
        _target.Identities[mcp] = Identity(mcp, 55, 1055);
        Assert.Null(check.FindLost(Table(
            Mount(41, _vscode), Mount(52, _envrc), Mount(43, claude, options: "rw"), Mount(44, settings, parent: 43),
            Mount(55, mcp))));
        List<(string Path, ProtectLoss Reason)> named = [];

        var lost = check.TakeLostSince(previous, named);

        Assert.Equal(
            [
                (claude, ProtectLoss.Replaced, true),
                (settings, ProtectLoss.Replaced, true),
                (link, ProtectLoss.Unprotectable, false),
            ],
            lost);
        Assert.Equal([(settings, ProtectLoss.Replaced), (link, ProtectLoss.Unprotectable)], named);
        // What this run found protected, and the losses it and the runs before recorded, are the next run's to
        // start from.
        var record = check.ToRecord(_dir.Path, DateTimeOffset.UnixEpoch);
        Assert.Equal(
            [
                (".envrc", ProtectLoss.Replaced),
                (".claude/settings.json", ProtectLoss.Replaced),
                ("link", ProtectLoss.Unprotectable),
            ],
            record.FindLost());
        Assert.Equal(_target.Identities[settings], record.Paths[3].Mount);
        // Nor is a path the last run recorded named again when it's lost in this one.
        Assert.Equal(_envrc, check.FindLost(Table(
            Mount(41, _vscode), Mount(43, claude, options: "rw"), Mount(44, settings, parent: 43), Mount(55, mcp))));
        named.Clear();
        check.MarkLost(_envrc, named);
        Assert.Empty(named);
    }

    [Theory]
    [InlineData("the same mount", null)]
    [InlineData("another mount", "replaced")]
    [InlineData("another file under the same ID", "replaced")]
    [InlineData("another ID, with no unique ID", "replaced")]
    [InlineData("the same ID and file, with no unique ID", "unverified")]
    [InlineData("a mount it can't identify", "unverified")]
    [InlineData("a mount the last run never looked at", "unverified")]
    public void ARestart_TakesAPathAsPossiblyLost_WhereItCantTellTheMountFromTheOneBefore(string now, string? expected)
    {
        var check = Check(ReadOnly(_vscode), ReadOnly(_envrc));
        var was = Identity(_vscode, 41, 1041);
        var top = now == "another ID, with no unique ID" ? 51 : 41;
        ProtectMountIdentity? found = now switch
        {
            "the same mount" => was,
            "another mount" => was with { UniqueId = 1051 },
            // ext4 gives a file made at once in a removed one's place its inode; its birth time tells them apart.
            "another file under the same ID" => was with { Birth = "2.000000000" },
            "another ID, with no unique ID" => was with { UniqueId = null, Id = 51 },
            "the same ID and file, with no unique ID" => was with { UniqueId = null },
            _ => null,
        };
        if (now == "another file under the same ID")
            was = was with { Birth = "1.000000000" };
        if (now.EndsWith("with no unique ID", StringComparison.Ordinal))
            was = was with { UniqueId = null };
        if (found is not null)
            _target.Identities[_vscode] = found;
        _target.Identities[_envrc] = Identity(_envrc, 42, 1042);
        var before = now == "a mount the last run never looked at"
            ? new ProtectRecordEntry(".vscode", true, ProtectMountState.Unknown, null, null)
            : new ProtectRecordEntry(".vscode", true, ProtectMountState.Protected, was, null);
        var previous = Previous((_envrc, true, 42, 1042, null));
        previous = previous with { Paths = [before, .. previous.Paths] };
        Assert.Null(check.FindLost(Table(Mount(top, _vscode), Mount(42, _envrc))));
        List<(string Path, ProtectLoss Reason)> named = [];

        check.TakeLostSince(previous, named);

        Assert.Equal(
            expected is null ? [] : [(_vscode, expected == "replaced" ? ProtectLoss.Replaced : ProtectLoss.Unverified)],
            named);
    }

    [Fact]
    public void ARecordItCantRead_TakesEachPathAsPossiblyLost_OrLostWhereNoMountProtectsItNow()
    {
        File.Delete(_envrc);
        var check = Check(ReadOnly(_vscode), ReadOnly(_envrc));
        _target.Identities[_vscode] = Identity(_vscode, 41, 1041);
        Assert.Null(check.FindLost(Table(Mount(41, _vscode))));
        List<(string Path, ProtectLoss Reason)> named = [];

        check.TakeLostSince(null, named);

        Assert.Equal([(_vscode, ProtectLoss.Unverified), (_envrc, ProtectLoss.Removed)], named);
    }

    [Fact]
    public void APossibleLoss_IsReplacedByAPlainerOne_ButNoLossIsNamedTwiceOtherwise()
    {
        var check = Check(ReadOnly(_vscode), ReadOnly(_envrc));
        var previous = Previous(
            (_vscode, true, 41, null, ProtectLoss.Unverified), (_envrc, true, 42, 1042, ProtectLoss.Removed));
        _target.Identities[_vscode] = Identity(_vscode, 41, null);
        _target.Identities[_envrc] = Identity(_envrc, 42, 1042);
        Assert.Null(check.FindLost(Table(Mount(41, _vscode), Mount(42, _envrc))));
        List<(string Path, ProtectLoss Reason)> named = [];

        check.TakeLostSince(previous, named);
        Assert.Empty(named);
        Assert.Equal(_vscode, check.FindLost(Table(Mount(42, _envrc))));
        check.MarkLost(_vscode, named);

        Assert.Equal([(_vscode, ProtectLoss.Replaced)], named);
        Assert.Equal(
            [(".vscode", ProtectLoss.Replaced), (".envrc", ProtectLoss.Removed)],
            check.ToRecord(_dir.Path, DateTimeOffset.UnixEpoch).FindLost());
    }

    [Fact]
    public void WhatPenMountWouldRefuseIsntSomethingToProtect_AndWhatItFindsAbsentIsntRefused()
    {
        var link = Path.Combine(_dir.Path, "link");
        var through = Path.Combine(_dir.Path, "through");
        Directory.CreateSymbolicLink(through, _vscode);
        File.CreateSymbolicLink(link, _envrc);
        var fifo = Path.Combine(_dir.Path, "fifo");
        Assert.Equal(0, MakeFifo(fifo, 0x1b6));
        var file = Path.Combine(_vscode, "file");
        File.WriteAllText(file, "");
        var check = Check();

        Assert.Equal(ProtectableState.Refused, check.Classify(ReadOnly(link)));
        Assert.Equal(ProtectableState.Refused, check.Classify(ReadOnly(Path.Combine(through, "file"))));
        Assert.Equal(ProtectableState.Refused, check.Classify(ReadOnly(fifo)));
        Assert.Equal(ProtectableState.Refused,
            check.Classify(new() { Path = file, Kind = ProtectedPathKind.SelfBind }));
        Assert.Equal(ProtectableState.Absent, check.Classify(ReadOnly(Path.Combine(_dir.Path, "missing"))));
        // pen-mount finds nothing (ENOTDIR) below a file.
        Assert.Equal(ProtectableState.Absent, check.Classify(ReadOnly(Path.Combine(file, "below"))));
        Assert.Equal(ProtectableState.Protectable, check.Classify(ReadOnly(file)));
        Assert.Equal(ProtectableState.Protectable, check.Classify(ReadOnly(_vscode)));
        Assert.Equal(ProtectableState.Protectable,
            check.Classify(new() { Path = _vscode, Kind = ProtectedPathKind.SelfBind }));
    }

    private ProtectMountCheck Check() => Check(ReadOnly(_vscode), ReadOnly(_envrc));

    private ProtectMountCheck Check(params ProtectedPath[] paths) => new(paths, _target, Native.TryStatEntry);

    /// <summary>A record of the last run, under the temp directory, for <paramref name="entries"/>' paths: each a
    /// path and a mount ID, -1 for none, the mount's ID never reused, or a loss.</summary>
    private ProtectRecord Previous(
        params (string Path, bool ReadOnly, int Mount, ulong? Unique, ProtectLoss? Lost)[] entries) =>
        new(_dir.Path, DateTimeOffset.UnixEpoch,
        [
            .. entries.Select(entry => new ProtectRecordEntry(
                entry.Path[(_dir.Path.Length + 1)..],
                entry.ReadOnly,
                entry.Mount < 0 ? ProtectMountState.Unprotected : ProtectMountState.Protected,
                entry.Mount < 0 ? null : Identity(entry.Path, entry.Mount, entry.Unique),
                entry.Lost)),
        ]);

    /// <summary>Makes what the target says of the mount at <paramref name="path"/>: its root is what's at the path
    /// now.</summary>
    private static ProtectMountIdentity Identity(string path, int id, ulong? unique)
    {
        Assert.True(Native.TryStatEntry(path, out var entry));
        return new(unique, id, "0:40", entry.Stat.File.Inode, null);
    }

    private static ProtectedPath ReadOnly(string path) => new() { Path = path, Kind = ProtectedPathKind.ReadOnly };

    /// <summary>Makes the table: the root, the project at the temp directory, and <paramref name="lines"/>.</summary>
    private byte[] Table(params string[] lines) =>
        Encoding.UTF8.GetBytes("29 1 0:30 / / rw,relatime - overlay overlay rw\n" +
            $"40 29 0:40 / {_dir.Path} rw,relatime - ext4 /dev/sda1 rw\n" +
            string.Concat(lines.Select(line => line + "\n")));

    private static string Mount(
        int id, string path, int parent = 40, string device = "0:40", string options = "ro,relatime") =>
        $"{id} {parent} {device} {path} {path} {options} - ext4 /dev/sda1 rw";

    /// <summary>A target that identifies the mounts the test gives it, by path.</summary>
    private sealed class FakeTarget : IProtectTarget
    {
        public Dictionary<string, ProtectMountIdentity> Identities { get; } = new(StringComparer.Ordinal);

        public bool IsGone() => false;

        public ReadOnlySpan<byte> ReadMounts() => throw new NotSupportedException("the test gives the check tables");

        public ProtectMountIdentity? IdentifyMountAt(string path) => Identities.GetValueOrDefault(path);
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existing, string alias);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo(string path, uint mode);
}

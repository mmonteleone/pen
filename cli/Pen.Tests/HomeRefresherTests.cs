using System.Text;
using Pen.Homes;

namespace Pen.Tests;

/// <summary>
/// HomeRefresher applies plans to a real home on disk from staged layers: it installs and follows what the home
/// hasn't changed, keeps what it has, never opens or follows links and special files, skips what it can't reach while
/// siblings update, recovers an interrupted refresh from its pending record without replaying bytes, and stops,
/// writing nothing, on a home or record it can't trust.
/// </summary>
public class HomeRefresherTests
{
    private static ManagedState? StateOf(HomeDisk disk, string path) => disk.Entry(path)?.State;

    private static HomeWarningKind[] Kinds(HomeUpdateResult result) =>
        [.. result.Warnings.Select(warning => warning.Kind)];

    private static string[] TemporaryFiles(HomeDisk disk) =>
    [
        .. disk.Snapshot().Keys
            .Where(path => Path.GetFileName(path).StartsWith(".pen-home-new.", StringComparison.Ordinal)),
        .. System.IO.Directory.EnumerateFiles(disk.RuntimeDir, ".home-record.*"),
    ];

    // ---- installing and following ----

    [Fact]
    public void EveryLayer_IsInstalled_TheHighestWinning_WithItsExecutableBit_AndFollowed()
    {
        using var disk = new HomeDisk();
        var defaults = disk.Stage(HomeLayer.Defaults).File(".codex/config.toml", "defaults")
            .File(".codex/AGENTS.md", "defaults guide").Read();
        var inherited = disk.Stage(HomeLayer.Inherited).File(".bashrc", "personal")
            .File(".codex/AGENTS.md", "personal guide").Read();
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "seed guide")
            .File(".local/bin/tool", "#!/bin/sh\n", executable: true).Read();

        var result = disk.Refresh(defaults, inherited, seed);

        Assert.True(result.Complete);
        Assert.Empty(result.Warnings);
        Assert.Equal("defaults", disk.Read(".codex/config.toml"));
        Assert.Equal("personal", disk.Read(".bashrc"));
        Assert.Equal("seed guide", disk.Read(".codex/AGENTS.md"));
        Assert.True(disk.IsExecutable(".local/bin/tool"));
        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(disk.At(".local/bin/tool")));
        Assert.Equal((UnixFileMode)0b110_100_100, File.GetUnixFileMode(disk.At(".bashrc")));
        Assert.Equal(HomeLayer.Seed, disk.Entry(".codex/AGENTS.md")?.Layer);
        Assert.Equal(HomeLayer.Defaults, disk.Entry(".codex/config.toml")?.Layer);
        Assert.Equal(ManagedState.Following, StateOf(disk, ".local/bin"));
        Assert.Equal(1, disk.Manifest.Generation);
        Assert.False(File.Exists(disk.PendingPath));
        Assert.Empty(TemporaryFiles(disk));
        // The records are the user's alone.
        Assert.Equal((UnixFileMode)0b110_000_000, File.GetUnixFileMode(disk.ManifestPath));
    }

    [Fact]
    public void AnExistingHomeWithNoManifest_AdoptsMatchingFilesUnrewritten_KeepsDifferingOnesLocal_AndInstallsTheRest()
    {
        using var disk = new HomeDisk();
        disk.Write(".bash_history", "ls\n");
        disk.Write(".codex/AGENTS.md", "guide");
        disk.Write(".codex/config.toml", "the agent's own");
        disk.Write(".codex/sessions/1.jsonl", "{}");
        var adopted = Native.Stat(disk.At(".codex/AGENTS.md"), follow: false)!.Value.Inode;
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "guide")
            .File(".codex/config.toml", "starter").File(".claude/CLAUDE.md", "claude").Read();

        var result = disk.Refresh(seed);

        Assert.True(result.Complete);
        Assert.Equal(adopted, Native.Stat(disk.At(".codex/AGENTS.md"), follow: false)!.Value.Inode);
        Assert.Equal(ManagedState.Following, StateOf(disk, ".codex/AGENTS.md"));
        Assert.Equal("the agent's own", disk.Read(".codex/config.toml"));
        Assert.Equal(ManagedState.Local, StateOf(disk, ".codex/config.toml"));
        Assert.Equal("claude", disk.Read(".claude/CLAUDE.md"));
        Assert.Equal("ls\n", disk.Read(".bash_history"));
        Assert.Equal("{}", disk.Read(".codex/sessions/1.jsonl"));
        Assert.Null(disk.Entry(".bash_history"));
        Assert.Null(disk.Entry(".codex/sessions"));

        // The adopted copy follows its next version, and the local one stays.
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "guide 2")
            .File(".codex/config.toml", "starter 2").File(".claude/CLAUDE.md", "claude").Read());
        Assert.Equal("guide 2", disk.Read(".codex/AGENTS.md"));
        Assert.Equal("the agent's own", disk.Read(".codex/config.toml"));
    }

    [Fact]
    public void AFollowedFile_FallsBackToALowerLayerWhenTheSeedWithdraws_AndIsRemovedWithItsDirectoryOnceEveryLayerHas()
    {
        using var disk = new HomeDisk();
        disk.Write(".codex/notes.txt", "unrelated");
        disk.Refresh(disk.Stage(HomeLayer.Inherited).File(".claude/skills/a/SKILL.md", "personal").Read(),
            disk.Stage(HomeLayer.Seed).File(".claude/skills/a/SKILL.md", "seed").Read());
        Assert.Equal("seed", disk.Read(".claude/skills/a/SKILL.md"));

        disk.Refresh(disk.Stage(HomeLayer.Inherited).File(".claude/skills/a/SKILL.md", "personal").Read());
        Assert.Equal("personal", disk.Read(".claude/skills/a/SKILL.md"));
        Assert.Equal(HomeLayer.Inherited, disk.Entry(".claude/skills/a/SKILL.md")?.Layer);

        var result = disk.Refresh();
        Assert.True(result.Complete);
        Assert.False(Path.Exists(disk.At(".claude")));
        Assert.Empty(disk.Manifest.Entries);
        Assert.Equal("unrelated", disk.Read(".codex/notes.txt"));
    }

    [Fact]
    public void AnIdenticalSaveByRename_StillFollows_WhileADifferentOneBecomesLocal()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").File(".claude/CLAUDE.md", "one")
            .Read());

        disk.SaveByRename(".codex/AGENTS.md", "one");
        disk.SaveByRename(".claude/CLAUDE.md", "mine");
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").File(".claude/CLAUDE.md", "two")
            .Read());

        Assert.Equal("two", disk.Read(".codex/AGENTS.md"));
        Assert.Equal(ManagedState.Following, StateOf(disk, ".codex/AGENTS.md"));
        Assert.Equal("mine", disk.Read(".claude/CLAUDE.md"));
        Assert.Equal(ManagedState.Local, StateOf(disk, ".claude/CLAUDE.md"));
    }

    [Fact]
    public void AnOwnerExecutableChange_InTheSourceIsInstalled_AndInTheHomeMakesTheFileLocal()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File("bin/a", "a").File("bin/b", "b").Read());

        File.SetUnixFileMode(disk.At("bin/b"), (UnixFileMode)0b111_101_101);
        disk.Refresh(disk.Stage(HomeLayer.Seed).File("bin/a", "a", executable: true).File("bin/b", "b2").Read());

        Assert.True(disk.IsExecutable("bin/a"));
        Assert.True(disk.Entry("bin/a")?.Executable);
        Assert.Equal("b", disk.Read("bin/b"));
        Assert.Equal(ManagedState.Local, StateOf(disk, "bin/b"));
    }

    [Fact]
    public void AFileDeletedInTheHome_IsRemembered_AndOneMadeAgainThere_StaysLocal()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").Read());

        File.Delete(disk.At(".codex/AGENTS.md"));
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").Read());
        Assert.False(Path.Exists(disk.At(".codex/AGENTS.md")));
        Assert.Equal(ManagedState.Deleted, StateOf(disk, ".codex/AGENTS.md"));

        disk.Write(".codex/AGENTS.md", "two");
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "three").Read());
        Assert.Equal("two", disk.Read(".codex/AGENTS.md"));
        Assert.Equal(ManagedState.Deleted, StateOf(disk, ".codex/AGENTS.md"));
    }

    [Fact]
    public void ARefreshThatChangesNothing_WritesNothing()
    {
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "rc").Read();
        disk.Refresh(seed);
        var written = File.GetLastWriteTimeUtc(disk.ManifestPath);
        var bytes = File.ReadAllBytes(disk.ManifestPath);

        var result = disk.Refresh(seed);

        Assert.True(result.Complete);
        Assert.Equal(bytes, File.ReadAllBytes(disk.ManifestPath));
        Assert.Equal(written, File.GetLastWriteTimeUtc(disk.ManifestPath));
    }

    // ---- reset ----

    [Fact]
    public void Reset_PutsTheWinningFileBackInPlaceOfALocalOverride()
    {
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "seed").Read();
        disk.Refresh(seed);
        disk.SaveByRename(".codex/AGENTS.md", "mine");
        disk.Refresh(seed);
        Assert.Equal(ManagedState.Local, StateOf(disk, ".codex/AGENTS.md"));

        var result = disk.Reset(".codex/AGENTS.md", seed);

        Assert.True(result.Complete);
        Assert.Null(result.ResetRefused);
        Assert.Equal("seed", disk.Read(".codex/AGENTS.md"));
        Assert.Equal(ManagedState.Following, StateOf(disk, ".codex/AGENTS.md"));
    }

    [Fact]
    public void Reset_ReplacesALinkOverride_NeverWritingWhereItLeads()
    {
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "seed").Read();
        disk.Refresh(seed);
        var target = Path.Combine(disk.Outside, "host-file");
        File.WriteAllText(target, "host");
        File.Delete(disk.At(".codex/AGENTS.md"));
        File.CreateSymbolicLink(disk.At(".codex/AGENTS.md"), target);
        disk.Refresh(seed);

        var result = disk.Reset(".codex/AGENTS.md", seed);

        Assert.True(result.Complete);
        Assert.Equal("seed", disk.Read(".codex/AGENTS.md"));
        Assert.Equal("host", File.ReadAllText(target));
    }

    [Fact]
    public void Reset_OfAPathPenDoesntManage_IsRefused_WritingNothing()
    {
        using var disk = new HomeDisk();
        disk.Write(".bashrc", "mine");
        var before = disk.Snapshot();

        var result = disk.Reset(".bashrc", disk.Stage(HomeLayer.Seed).File(".bashrc", "seed").Read());

        Assert.Equal(HomeResetRefusal.NotManaged, result.ResetRefused?.Reason);
        Assert.Equal(before, disk.Snapshot());
        Assert.False(File.Exists(disk.ManifestPath));
    }

    // ---- interrupted refreshes ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ARefreshInterruptedPartWay_IsRecoveredByTheNext_WhichConverges(int made)
    {
        using var disk = new HomeDisk();
        var first = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").File(".codex/old.md", "old").Read();
        disk.Refresh(first);
        var second = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").File(".claude/CLAUDE.md", "c")
            .Read();

        var plan = disk.Interrupt(made, second);
        Assert.True(plan.Actions.Count > made);
        Assert.True(File.Exists(disk.PendingPath));

        var result = disk.Refresh(second);

        Assert.True(result.Recovered);
        Assert.True(result.Complete);
        Assert.Empty(result.Warnings);
        Assert.False(File.Exists(disk.PendingPath));
        Assert.Equal("two", disk.Read(".codex/AGENTS.md"));
        Assert.Equal("c", disk.Read(".claude/CLAUDE.md"));
        Assert.False(Path.Exists(disk.At(".codex/old.md")));
        // What the interrupted refresh did is Pen's, not the home's: nothing is local or remembered as deleted.
        Assert.All(disk.Manifest.Entries, entry => Assert.Equal(ManagedState.Following, entry.State));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ARefreshStoppedPartWay_LeavesItsPendingRecord_WhichTheNextRecoversAndConverges(int made)
    {
        using var disk = new HomeDisk();
        var first = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").File(".codex/old.md", "old").Read();
        disk.Refresh(first);
        var manifest = File.ReadAllBytes(disk.ManifestPath);
        var second = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").File(".claude/CLAUDE.md", "c")
            .Read();
        var looked = 0;
        var stopping = new HomeRefresher(disk.Host, HomeDisk.Key)
        {
            // As a Pen killed just before its next action.
            Looked = _ =>
            {
                if (++looked > made)
                    throw new StoppedException();
            },
        };

        Assert.Throws<StoppedException>(() => stopping.Refresh(HomeDisk.AllLayers([second])));

        Assert.True(File.Exists(disk.PendingPath));
        Assert.Equal(manifest, File.ReadAllBytes(disk.ManifestPath));
        var result = disk.Refresh(second);

        Assert.True(result.Recovered);
        Assert.True(result.Complete);
        Assert.Empty(result.Warnings);
        Assert.False(File.Exists(disk.PendingPath));
        Assert.Equal("two", disk.Read(".codex/AGENTS.md"));
        Assert.Equal("c", disk.Read(".claude/CLAUDE.md"));
        Assert.False(Path.Exists(disk.At(".codex/old.md")));
        Assert.All(disk.Manifest.Entries, entry => Assert.Equal(ManagedState.Following, entry.State));
        Assert.Empty(TemporaryFiles(disk));
    }

    [Fact]
    public void ARefreshInterruptedWhileRemovingADirectory_IsRecovered_WithoutRememberingItsRemovalsAsDeletions()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File("skills/a/x.md", "x").File("skills/a/y.md", "y").Read());

        var plan = disk.Interrupt(1);
        Assert.Equal(HomeActionKind.RemoveFile, plan.Actions[0].Kind);

        var result = disk.Refresh();

        Assert.True(result.Recovered);
        Assert.False(Path.Exists(disk.At("skills")));
        Assert.Empty(disk.Manifest.Entries);
    }

    [Fact]
    public void ACrashAfterTheManifestIsWritten_LeavesItsRecord_WhichTheNextRefreshDeletesUnreplayed()
    {
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "rc").Read();
        var plan = disk.Interrupt(1, seed);
        File.WriteAllBytes(disk.ManifestPath, plan.ComposeManifest(_ => true).Format());
        // Changed since: a replay would undo it.
        disk.SaveByRename(".bashrc", "mine");

        var result = disk.Refresh(seed);

        Assert.False(result.Recovered);
        Assert.False(File.Exists(disk.PendingPath));
        Assert.Equal("mine", disk.Read(".bashrc"));
        Assert.Equal(ManagedState.Local, StateOf(disk, ".bashrc"));
    }

    [Fact]
    public void AnInterruptedRecord_WhosePathsHoldSomethingElseNow_CommitsNoneOfIt()
    {
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "seed").Read();
        disk.Interrupt(0, seed);
        // A file where the directory the record makes was to be: what's below it is blocked.
        disk.Write(".codex", "a file");

        var result = disk.Refresh(seed);

        Assert.True(result.Recovered);
        Assert.Equal("a file", disk.Read(".codex"));
        Assert.Equal(ManagedState.Local, StateOf(disk, ".codex"));
        Assert.Null(disk.Entry(".codex/AGENTS.md"));
        Assert.Equal([HomeWarningKind.NotADirectory], Kinds(result));
    }

    // ---- what can't be trusted stops it ----

    public static TheoryData<string, string> UntrustedRecords => new()
    {
        { HomeRefresher.ManifestName, "not json" },
        { HomeRefresher.ManifestName, """{"version":2}""" },
        { HomeRefresher.ManifestName, "{other home}" },
        { HomeRefresher.PendingName, "{" },
        { HomeRefresher.PendingName, "{other home}" },
        { HomeRefresher.PendingName, "{later}" },
    };

    [Theory]
    [MemberData(nameof(UntrustedRecords))]
    public void ARecordPenCantTrust_StopsIt_WritingNothing(string name, string content)
    {
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "rc").Read();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".profile", "p").Read());
        var manifest = disk.Manifest;
        var bytes = content switch
        {
            "{other home}" when name == HomeRefresher.ManifestName =>
                (manifest with { Home = manifest.Home with { Inode = manifest.Home.Inode + 1 } }).Format(),
            "{other home}" => new HomePendingRecord(HomePendingRecord.CurrentVersion, manifest.Generation,
                manifest.Home with { Inode = manifest.Home.Inode + 1 }, [], []).Format(),
            "{later}" => new HomePendingRecord(HomePendingRecord.CurrentVersion, manifest.Generation + 3,
                manifest.Home, [], []).Format(),
            _ => Encoding.UTF8.GetBytes(content),
        };
        File.WriteAllBytes(Path.Combine(disk.RuntimeDir, name), bytes);
        var home = disk.Snapshot();
        var records = System.IO.Directory.EnumerateFiles(disk.RuntimeDir).Order()
            .Select(path => (path, File.ReadAllText(path))).ToList();

        var error = Assert.Throws<PenException>(() => disk.Refresh(seed));

        Assert.StartsWith("not starting: pen can't use", error.Message);
        Assert.Contains(name, error.Message);
        Assert.Contains("move it aside", error.Text());
        Assert.Equal(home, disk.Snapshot());
        Assert.Equal(records, System.IO.Directory.EnumerateFiles(disk.RuntimeDir).Order()
            .Select(path => (path, File.ReadAllText(path))).ToList());
    }

    [Fact]
    public void ARecordAboutAnotherInode_StopsIt_NamingTheLikelyCauses_AndWhatMovingItAsideCosts()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".profile", "p").Read());
        var manifest = disk.Manifest;
        File.WriteAllBytes(disk.ManifestPath,
            (manifest with { Home = manifest.Home with { Inode = manifest.Home.Inode + 1 } }).Format());

        var error = Assert.Throws<PenException>(() => disk.Refresh());

        Assert.Contains("removed and made again, or restored from a backup", error.Message);
        Assert.Contains("forgetting what it deleted and changed", error.Text());
        Assert.Equal("p", disk.Read(".profile"));
    }

    [Fact]
    public void ARecordFromBeforeTheHomesDeviceWasNumberedAnew_IsAccepted_AndSavedUnderItsDeviceNow()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".profile", "p").File(".bashrc", "rc").Read());
        File.Delete(disk.At(".bashrc"));
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".profile", "p").File(".bashrc", "rc").Read());
        var identity = disk.Manifest.Home;
        var seed = disk.Stage(HomeLayer.Seed).File(".profile", "p2").File(".bashrc", "rc2").Read();
        disk.Interrupt(0, seed);
        var renumbered = identity with { Device = identity.Device + 1 };
        File.WriteAllBytes(disk.ManifestPath, (disk.Manifest with { Home = renumbered }).Format());
        var pending = HomePendingRecord.Parse(File.ReadAllBytes(disk.PendingPath));
        File.WriteAllBytes(disk.PendingPath, (pending with { Home = renumbered }).Format());

        var result = disk.Refresh(seed);

        Assert.True(result.Recovered);
        Assert.True(result.Complete);
        Assert.Equal(identity, disk.Manifest.Home);
        Assert.Equal("p2", disk.Read(".profile"));
        // What the home deleted is still remembered.
        Assert.Null(disk.Read(".bashrc"));
        Assert.Equal(ManagedState.Deleted, StateOf(disk, ".bashrc"));
    }

    [Fact]
    public void AManifestFromBeforeTheHomesDeviceWasNumberedAnew_IsLeftAsItWas_WhenThePendingRecordStopsIt()
    {
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".profile", "p").Read();
        disk.Refresh(seed);
        var manifest = disk.Manifest;
        var renumbered = manifest.Home with { Device = manifest.Home.Device + 1 };
        File.WriteAllBytes(disk.ManifestPath, (manifest with { Home = renumbered }).Format());
        File.WriteAllBytes(disk.PendingPath, new HomePendingRecord(HomePendingRecord.CurrentVersion,
            manifest.Generation + 3, renumbered, [], []).Format());
        var records = System.IO.Directory.EnumerateFiles(disk.RuntimeDir).Order()
            .Select(path => (path, Convert.ToBase64String(File.ReadAllBytes(path)))).ToList();

        var error = Assert.Throws<PenException>(() => disk.Refresh(seed));

        Assert.Contains(HomeRefresher.PendingName, error.Message);
        Assert.Equal(records, System.IO.Directory.EnumerateFiles(disk.RuntimeDir).Order()
            .Select(path => (path, Convert.ToBase64String(File.ReadAllBytes(path)))).ToList());
    }

    [Fact]
    public void AManifestThatIsntARegularFile_StopsIt()
    {
        using var disk = new HomeDisk();
        var target = Path.Combine(disk.Outside, "manifest");
        File.WriteAllText(target, "{}");
        File.CreateSymbolicLink(disk.ManifestPath, target);

        var error = Assert.Throws<PenException>(() => disk.Refresh());

        Assert.Contains("it isn't a regular file", error.Message);
        Assert.Equal("{}", File.ReadAllText(target));
    }

    [Theory]
    [InlineData("symlink", "is a symlink")]
    [InlineData("file", "isn't a directory")]
    [InlineData("fifo", "isn't a directory")]
    [InlineData("missing", "is gone")]
    [InlineData("shut", "couldn't open")]
    public void AnUnsafeHomeRoot_StopsIt(string kind, string expected)
    {
        Assert.SkipWhen(kind == "shut" && Native.GetUid() == 0, "root opens everything");
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "rc").Read();
        if (kind != "shut")
            System.IO.Directory.Delete(disk.HomeDir);
        if (kind == "symlink")
            File.CreateSymbolicLink(disk.HomeDir, disk.Outside);
        else if (kind == "file")
            File.WriteAllText(disk.HomeDir, "");
        else if (kind == "fifo")
            HomeDisk.MakeFifo(disk.HomeDir);
        else if (kind == "shut")
            File.SetUnixFileMode(disk.RuntimeDir, UnixFileMode.None);
        PenException error;
        try
        {
            error = Assert.Throws<PenException>(() => disk.Refresh(seed));
        }
        finally
        {
            if (kind == "shut")
                File.SetUnixFileMode(disk.RuntimeDir, (UnixFileMode)0b111_000_000);
        }

        Assert.Contains(expected, error.Message);
        Assert.False(File.Exists(disk.ManifestPath));
        Assert.Empty(System.IO.Directory.EnumerateFileSystemEntries(disk.Outside));
    }

    // ---- what changes between planning and making a change ----

    [Fact]
    public void ADirectorySwappedForALinkAfterPlanning_IsNeverWrittenThrough()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").File(".codex/old.md", "old").Read());
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").File(".codex/new.md", "new").Read();
        var plan = disk.Plan(seed);
        Assert.Equal([HomeActionKind.InstallFile, HomeActionKind.ReplaceFile, HomeActionKind.RemoveFile],
            plan.Actions.Select(action => action.Kind).Order());
        // What the link leads to holds what the plan was made over.
        var outside = disk.Outside;
        System.IO.Directory.Move(disk.At(".codex"), Path.Combine(outside, "codex"));
        File.CreateSymbolicLink(disk.At(".codex"), Path.Combine(outside, "codex"));

        var applied = disk.Apply(plan.Actions, [seed]);

        Assert.Empty(applied.Done);
        Assert.Equal("one", File.ReadAllText(Path.Combine(outside, "codex", "AGENTS.md")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(outside, "codex", "old.md")));
        Assert.False(Path.Exists(Path.Combine(outside, "codex", "new.md")));
        Assert.Equal(["AGENTS.md", "old.md"],
            System.IO.Directory.EnumerateFileSystemEntries(Path.Combine(outside, "codex")).Select(Path.GetFileName)
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AFileRewrittenInPlaceAfterPlanning_IsKept_AndItsReplaceSkipped()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".bashrc", "one").Read());
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "two").Read();
        var plan = disk.Plan(seed);
        File.WriteAllText(disk.At(".bashrc"), "mine");

        var applied = disk.Apply(plan.Actions, [seed]);

        Assert.Empty(applied.Done);
        Assert.Equal([HomeWarningKind.ChangeFailed], applied.Warnings.Select(warning => warning.Kind));
        Assert.Equal("mine", disk.Read(".bashrc"));
    }

    [Fact]
    public void AFileRewrittenInPlaceJustBeforeItsReplace_IsKept_EvenAtItsOldSize()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".bashrc", "one").Read());
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "two").Read();
        var plan = disk.Plan(seed);
        Assert.Equal(HomeActionKind.ReplaceFile, Assert.Single(plan.Actions).Kind);

        var applied = disk.Apply(plan.Actions, [seed], looked: _ =>
        {
            // Past the file system's clock tick, so the write shows as a later time.
            Thread.Sleep(50);
            using var file = new FileStream(disk.At(".bashrc"), FileMode.Open, FileAccess.Write);
            file.Write("own"u8);
        });

        Assert.Empty(applied.Done);
        Assert.Equal([HomeWarningKind.ChangeFailed], applied.Warnings.Select(warning => warning.Kind));
        Assert.Equal("own", disk.Read(".bashrc"));
        Assert.Empty(TemporaryFiles(disk));
    }

    [Fact]
    public void AFileMadeAtAnInstallPathJustBeforeTheInstall_IsKept_AndTheInstallSkipped()
    {
        using var disk = new HomeDisk();
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "rc").Read();
        var plan = disk.Plan(seed);

        var applied = disk.Apply(plan.Actions, [seed], looked: _ => disk.Write(".bashrc", "mine"));

        Assert.Empty(applied.Done);
        Assert.Equal("mine", disk.Read(".bashrc"));
        Assert.Equal([".bashrc"], disk.Snapshot().Keys);
    }

    [Theory]
    [InlineData("two")]
    [InlineData(null)]
    public void AFileSavedByRenameJustBeforeItsReplaceOrRemoval_IsKept(string? next)
    {
        const string path = ".bashrc";
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(path, "one").Read());
        var seed = next is null ? null : disk.Stage(HomeLayer.Seed).File(path, next).Read();
        StagedLayer[] layers = seed is null ? [] : [seed];
        var plan = disk.Plan(layers);
        Assert.Equal(next is null ? HomeActionKind.RemoveFile : HomeActionKind.ReplaceFile,
            Assert.Single(plan.Actions).Kind);

        var applied = disk.Apply(plan.Actions, layers, looked: _ => disk.SaveByRename(path, "mine"));

        Assert.Empty(applied.Done);
        Assert.Equal("mine", disk.Read(path));
        Assert.Equal([path], disk.Snapshot().Keys);
    }

    [Fact]
    public void AnInterruptedRemoval_WhoseDirectoryIsALinkNow_IsNotTakenAsDone()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File("skills/a/x.md", "x").File("skills/b.md", "b").Read());
        var plan = disk.Interrupt(0, disk.Stage(HomeLayer.Seed).File("skills/b.md", "b").Read());
        Assert.Equal([HomeActionKind.RemoveFile, HomeActionKind.RemoveDirectory],
            plan.Actions.Select(action => action.Kind));
        // The link leads where nothing is at the removal's path.
        var outside = disk.Outside;
        System.IO.Directory.Delete(disk.At("skills/a"), recursive: true);
        File.CreateSymbolicLink(disk.At("skills/a"), outside);

        var result = disk.Refresh(disk.Stage(HomeLayer.Seed).File("skills/b.md", "b").Read());

        Assert.True(result.Recovered);
        Assert.NotNull(disk.Entry("skills/a/x.md"));
        Assert.Empty(System.IO.Directory.EnumerateFileSystemEntries(outside));
    }

    // ---- links, special files and what's in the way ----

    [Fact]
    public void ALinkAtAManagedFile_IsKeptLocal_WarnedOfOnce_AndNeverWrittenThrough()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").Read());
        var target = Path.Combine(disk.Outside, "host-file");
        File.WriteAllText(target, "host");
        File.Delete(disk.At(".codex/AGENTS.md"));
        File.CreateSymbolicLink(disk.At(".codex/AGENTS.md"), target);

        var first = disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").Read());
        var second = disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "three").Read());

        Assert.Equal([HomeWarningKind.NotARegularFile], Kinds(first));
        Assert.Empty(second.Warnings);
        Assert.Equal("host", File.ReadAllText(target));
        Assert.Equal(target, new FileInfo(disk.At(".codex/AGENTS.md")).LinkTarget);
        Assert.Equal(ManagedState.Local, StateOf(disk, ".codex/AGENTS.md"));
    }

    [Fact]
    public void ALinkInPlaceOfAManagedDirectory_MasksItsSubtree_WarnedOfOnce_AndIsNeverEntered()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".claude/skills/a.md", "a").Read());
        var outside = disk.Outside;
        System.IO.Directory.Delete(disk.At(".claude/skills"), recursive: true);
        File.CreateSymbolicLink(disk.At(".claude/skills"), outside);
        var seed = disk.Stage(HomeLayer.Seed).File(".claude/skills/a.md", "a2").File(".claude/skills/b.md", "b")
            .Read();

        var first = disk.Refresh(seed);
        var second = disk.Refresh(seed);

        Assert.Equal([HomeWarningKind.NotADirectory], Kinds(first));
        Assert.Empty(second.Warnings);
        Assert.Empty(System.IO.Directory.EnumerateFileSystemEntries(outside));
        Assert.Equal(ManagedState.Local, StateOf(disk, ".claude/skills"));
    }

    [Fact]
    public void AFileInPlaceOfAManagedDirectory_MasksItsSubtree_EvenOnceItsADirectoryAgain()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File("skills/a.md", "a").Read());
        System.IO.Directory.Delete(disk.At("skills"), recursive: true);
        disk.Write("skills", "a file");
        var seed = disk.Stage(HomeLayer.Seed).File("skills/a.md", "a").File("skills/b.md", "b").Read();

        var first = disk.Refresh(seed);
        File.Delete(disk.At("skills"));
        System.IO.Directory.CreateDirectory(disk.At("skills"));
        var second = disk.Refresh(seed);

        Assert.Equal([HomeWarningKind.NotADirectory], Kinds(first));
        Assert.Empty(second.Warnings);
        Assert.Empty(System.IO.Directory.EnumerateFileSystemEntries(disk.At("skills")));
    }

    [Fact]
    public async Task AFifoAtAManagedFile_IsNeverOpened_AndIsKeptLocal_WarnedOfOnce()
    {
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".bashrc", "one").File(".profile", "one").Read());
        File.Delete(disk.At(".bashrc"));
        HomeDisk.MakeFifo(disk.At(".bashrc"));
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "two").File(".profile", "two").Read();

        // A FIFO opened for reading would block until a writer came.
        var cancel = TestContext.Current.CancellationToken;
        var first = await Task.Run(() => disk.Refresh(seed), cancel).WaitAsync(TimeSpan.FromSeconds(10), cancel);
        var second = disk.Refresh(seed);

        Assert.Equal([HomeWarningKind.NotARegularFile], Kinds(first));
        Assert.Empty(second.Warnings);
        Assert.Equal("two", disk.Read(".profile"));
        Assert.True(Native.Stat(disk.At(".bashrc"), follow: false) is { IsRegularFile: false, IsDirectory: false });
    }

    [Fact]
    public void AnUnreadableDirectory_IsSkippedWithItsSubtree_WhileSiblingsUpdate_AndIsUpdatedOnceItCanBeRead()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root reads everything");
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").File(".claude/CLAUDE.md", "one")
            .Read());
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").File(".claude/CLAUDE.md", "two")
            .Read();
        File.SetUnixFileMode(disk.At(".codex"), UnixFileMode.None);
        HomeUpdateResult shut;
        try
        {
            shut = disk.Refresh(seed);
        }
        finally
        {
            File.SetUnixFileMode(disk.At(".codex"), (UnixFileMode)0b111_101_101);
        }

        // macOS can't open it to search it; Linux opens it (O_PATH) but can't look at what's in it.
        Assert.Equal([HomeWarningKind.Inaccessible], Kinds(shut));
        Assert.StartsWith(".codex", shut.Warnings[0].Path, StringComparison.Ordinal);
        Assert.Equal("one", disk.Read(".codex/AGENTS.md"));
        Assert.Equal("two", disk.Read(".claude/CLAUDE.md"));
        Assert.Equal(ManagedState.Following, StateOf(disk, ".codex/AGENTS.md"));

        var open = disk.Refresh(seed);
        Assert.Empty(open.Warnings);
        Assert.Equal("two", disk.Read(".codex/AGENTS.md"));
    }

    [Fact]
    public void AnUnwritableDirectory_FailsItsChanges_WhileSiblingsUpdate_AndIsRetriedLater()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root writes everything");
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").File(".claude/CLAUDE.md", "one")
            .Read());
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").File(".claude/CLAUDE.md", "two")
            .File(".codex/new.md", "new").Read();
        File.SetUnixFileMode(disk.At(".codex"), (UnixFileMode)0b101_101_101);
        HomeUpdateResult shut;
        try
        {
            shut = disk.Refresh(seed);
        }
        finally
        {
            File.SetUnixFileMode(disk.At(".codex"), (UnixFileMode)0b111_101_101);
        }

        Assert.False(shut.Complete);
        Assert.All(shut.Warnings, warning => Assert.Equal(HomeWarningKind.ChangeFailed, warning.Kind));
        Assert.Equal(["two", "one"], [disk.Read(".claude/CLAUDE.md")!, disk.Read(".codex/AGENTS.md")!]);
        Assert.Equal(FakeHome.Fingerprint("one"), disk.Entry(".codex/AGENTS.md")?.Installed);
        Assert.Null(disk.Entry(".codex/new.md"));
        Assert.Empty(TemporaryFiles(disk));

        var open = disk.Refresh(seed);
        Assert.True(open.Complete);
        Assert.Equal(["two", "new"], [disk.Read(".codex/AGENTS.md")!, disk.Read(".codex/new.md")!]);
    }

    [Fact]
    public void ADirectoryTheHomeCanWriteButNotRead_SkipsItsChangesWithAWarning_WhileSiblingsUpdate()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root reads everything");
        using var disk = new HomeDisk();
        disk.Refresh(disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "one").File(".claude/CLAUDE.md", "one")
            .Read());
        var seed = disk.Stage(HomeLayer.Seed).File(".codex/AGENTS.md", "two").File(".claude/CLAUDE.md", "two")
            .File(".codex/new.md", "new").Read();
        File.SetUnixFileMode(disk.At(".codex"), (UnixFileMode)0b011_000_000);
        HomeUpdateResult shut;
        try
        {
            shut = disk.Refresh(seed);
        }
        finally
        {
            File.SetUnixFileMode(disk.At(".codex"), (UnixFileMode)0b111_101_101);
        }

        Assert.False(shut.Complete);
        Assert.Contains(shut.Warnings, warning => warning is
            { Kind: HomeWarningKind.ChangeFailed, Path: ".codex/new.md", Found: ObservedKind.Inaccessible });
        Assert.All(shut.Warnings, warning => Assert.StartsWith(".codex/", warning.Path, StringComparison.Ordinal));
        Assert.False(File.Exists(disk.PendingPath));
        Assert.Equal("two", disk.Read(".claude/CLAUDE.md"));
        Assert.Equal("one", disk.Read(".codex/AGENTS.md"));
        Assert.False(Path.Exists(disk.At(".codex/new.md")));
        Assert.Null(disk.Entry(".codex/new.md"));
        Assert.Empty(TemporaryFiles(disk));

        var open = disk.Refresh(seed);
        Assert.True(open.Complete);
        Assert.Empty(open.Warnings);
        Assert.Equal(["two", "new"], [disk.Read(".codex/AGENTS.md")!, disk.Read(".codex/new.md")!]);
    }

    [Fact]
    public void ASourceFileChangedAfterItsSnapshot_IsNotInstalled_AndIsOnceItsReadAgain()
    {
        using var disk = new HomeDisk();
        var staged = disk.Stage(HomeLayer.Seed).File(".bashrc", "planned").File(".profile", "p");
        var seed = staged.Read();
        staged.File(".bashrc", "changed since");

        var result = disk.Refresh(seed);

        var warning = Assert.Single(result.Warnings);
        Assert.Equal((HomeWarningKind.SourceUnknown, ".bashrc", SourceProblem.ChangedDuringCopy, HomeLayer.Seed),
            (warning.Kind, warning.Path, warning.Problem, warning.Layer));
        Assert.Null(disk.Read(".bashrc"));
        Assert.Null(disk.Entry(".bashrc"));
        Assert.Equal("p", disk.Read(".profile"));
        Assert.Empty(TemporaryFiles(disk));

        disk.Refresh(staged.Read());
        Assert.Equal("changed since", disk.Read(".bashrc"));
    }

    // ---- staged layers ----

    [Fact]
    public void AStagedLayer_IsReadLikeAHome_WithWhatItCantReadUnknown()
    {
        using var disk = new HomeDisk();
        var staged = disk.Stage(HomeLayer.Inherited).File("a/b.md", "b").File("run", "x", executable: true)
            .Dir("empty");
        File.CreateSymbolicLink(staged.At("a/link"), "/etc/passwd");
        HomeDisk.MakeFifo(staged.At("pipe"));
        staged.Problem("c/d.md", SourceProblem.Unreadable).Problem("a", SourceProblem.IncompleteListing);

        var snapshot = staged.Read().Snapshot;

        Assert.Equal(FakeHome.Fingerprint("b"), snapshot.Files["a/b.md"]);
        Assert.Equal(FakeHome.Fingerprint("x", executable: true), snapshot.Files["run"]);
        Assert.Equal(["a", "empty"], snapshot.Directories.Order(StringComparer.Ordinal));
        Assert.Equal(SourceProblem.UnsafeLink, snapshot.Unknown["a/link"]);
        Assert.Equal(SourceProblem.Unreadable, snapshot.Unknown["pipe"]);
        Assert.Equal(SourceProblem.IncompleteListing, snapshot.Unknown["a"]);
        // Staging didn't make c: all of it is unknown.
        Assert.Equal(SourceProblem.Unreadable, snapshot.Unknown["c"]);
    }

    [Fact]
    public void AStagedDirectoryThatCantBeOpened_IsAnUnavailableLayer()
    {
        using var disk = new HomeDisk();

        var layer = StagedLayer.Read(HomeLayer.Seed, Path.Combine(disk.Outside, "missing"),
            new Dictionary<string, SourceProblem>());

        Assert.Equal(SourceProblem.Unreadable, layer.Snapshot.Unknown[HomePath.Root]);
    }

    // ---- names the file system folds ----

    [Fact]
    public void ANameTheHomeHoldsUnderAnotherCase_IsSkippedAndWarned_LeavingTheHomesOwnFileAlone()
    {
        using var disk = new HomeDisk();
        Assert.SkipUnless(PathChecks.MayFoldCase(disk.HomeDir), "this file system tells case apart");
        disk.Write(".BASHRC", "mine");
        disk.Write(".Codex/AGENTS.md", "mine too");
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "seed").File(".codex/AGENTS.md", "seed").Read();

        var result = disk.Refresh(seed);

        Assert.Equal([HomeWarningKind.NameCollision, HomeWarningKind.NameCollision], Kinds(result));
        Assert.Equal(["mine", "mine too"], [disk.Read(".BASHRC")!, disk.Read(".Codex/AGENTS.md")!]);
        Assert.Equal([".BASHRC", ".Codex", ".Codex/AGENTS.md"], disk.Snapshot().Keys);
        Assert.False(File.Exists(disk.ManifestPath));
    }

    [Fact]
    public void AnInterruptedInstall_FoundOnlyUnderAnotherCase_IsNotTakenAsDone()
    {
        using var disk = new HomeDisk();
        Assert.SkipUnless(PathChecks.MayFoldCase(disk.HomeDir), "this file system tells case apart");
        var seed = disk.Stage(HomeLayer.Seed).File(".bashrc", "seed").Read();
        disk.Interrupt(0, seed);
        disk.Write(".BASHRC", "seed");

        var result = disk.Refresh(seed);

        Assert.True(result.Recovered);
        Assert.Null(disk.Entry(".bashrc"));
        Assert.Equal([HomeWarningKind.NameCollision], Kinds(result));
        Assert.Equal([".BASHRC"], disk.Snapshot().Keys);
    }

    [Fact]
    public void ANameTheHomeHoldsUnderAnotherNormalization_IsSkippedAndWarned()
    {
        using var disk = new HomeDisk();
        disk.Write("cafe\u0301.md", "mine");
        Assert.SkipWhen(Native.Stat(disk.At("caf\u00e9.md"), follow: false) is null,
            "this file system tells normalization forms apart");
        var seed = disk.Stage(HomeLayer.Seed).File("caf\u00e9.md", "seed").Read();

        var result = disk.Refresh(seed);

        Assert.Equal([HomeWarningKind.NameCollision], Kinds(result));
        Assert.Equal("mine", disk.Read("cafe\u0301.md"));
        Assert.False(File.Exists(disk.ManifestPath));
    }

    /// <summary>Thrown from a refresh's <see cref="HomeRefresher.Looked"/> to stop it there, as a Pen killed then
    /// would.</summary>
    private sealed class StoppedException : Exception;
}

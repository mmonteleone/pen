using Pen.Homes;
using static Pen.Tests.FakeLayer;

namespace Pen.Tests;

/// <summary>
/// HomePlanner refreshes a home from its layers copy-on-write: it installs and follows what the home hasn't changed,
/// keeps what it has changed or deleted until reset, withdraws only unchanged copies and empty directories, and
/// holds back wherever a source or the home couldn't be read.
/// </summary>
public class HomePlannerTests
{
    private static (HomeActionKind Kind, string Path)[] Steps(HomePlan plan) =>
        [.. plan.Actions.Select(action => (action.Kind, action.Path))];

    private static void AssertRefused(HomeResetRefusal reason, string path, HomeResetResult result)
    {
        var refused = Assert.IsType<HomeResetResult.Refused>(result);
        Assert.Equal((reason, path), (refused.Reason, refused.Path));
    }

    private static ManagedState? StateOf(HomeScenario scenario, string path) => scenario.Entry(path)?.State;

    // ---- installing and following ----

    [Fact]
    public void ANewSourceFile_IsInstalledWithItsDirectory_AndFollowed()
    {
        var home = new HomeScenario();

        var plan = home.Refresh(Seed().File(".codex/AGENTS.md", "seed"));

        Assert.Equal([(HomeActionKind.CreateDirectory, ".codex"), (HomeActionKind.InstallFile, ".codex/AGENTS.md")],
            Steps(plan));
        Assert.Empty(plan.Warnings);
        Assert.Equal("seed", home.Home.Read(".codex/AGENTS.md"));
        Assert.Equal(ManagedEntry.FollowingFile(".codex/AGENTS.md", HomeLayer.Seed, FakeHome.Fingerprint("seed")),
            home.Entry(".codex/AGENTS.md"));
        Assert.Equal(ManagedEntry.FollowingDirectory(".codex", HomeLayer.Seed), home.Entry(".codex"));
        Assert.Equal(1, home.Manifest.Generation);
    }

    [Fact]
    public void AFollowedFile_TakesItsSourcesNewVersion()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".codex/AGENTS.md", "one"));

        var plan = home.Refresh(Seed().File(".codex/AGENTS.md", "two"));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(HomeActionKind.ReplaceFile, action.Kind);
        Assert.Equal(PathFingerprint.Of(FakeHome.Fingerprint("one")), action.Before);
        Assert.Equal("two", home.Home.Read(".codex/AGENTS.md"));
        Assert.Equal(FakeHome.Fingerprint("two"), home.Entry(".codex/AGENTS.md")?.Installed);
    }

    [Fact]
    public void AFollowedFile_FollowsTheNextLayerWhenTheSeedWithdraws_AndIsRemovedWhenEveryLayerHas()
    {
        var home = new HomeScenario();
        home.Refresh(Inherited().File(".codex/AGENTS.md", "personal"), Seed().File(".codex/AGENTS.md", "seed"));
        Assert.Equal("seed", home.Home.Read(".codex/AGENTS.md"));

        home.Refresh(Inherited().File(".codex/AGENTS.md", "personal"), Seed());
        Assert.Equal("personal", home.Home.Read(".codex/AGENTS.md"));
        Assert.Equal(HomeLayer.Inherited, home.Entry(".codex/AGENTS.md")?.Layer);
        Assert.Equal(HomeLayer.Inherited, home.Entry(".codex")?.Layer);

        var plan = home.Refresh(Inherited(), Seed());
        Assert.Equal([(HomeActionKind.RemoveFile, ".codex/AGENTS.md"), (HomeActionKind.RemoveDirectory, ".codex")],
            Steps(plan));
        Assert.Empty(home.Home.Paths);
        Assert.Empty(home.Manifest.Entries);
    }

    [Fact]
    public void TheSameBytesFromAnotherLayer_ChangeOnlyTheLayerFollowed()
    {
        var home = new HomeScenario();
        home.Refresh(Inherited().File(".bashrc", "same"), Seed().File(".bashrc", "same"));

        var plan = home.Refresh(Inherited().File(".bashrc", "same"), Seed());

        Assert.Empty(plan.Actions);
        Assert.Equal(HomeLayer.Inherited, home.Entry(".bashrc")?.Layer);
        Assert.Equal(ManagedState.Following, StateOf(home, ".bashrc"));
    }

    [Fact]
    public void DirectoriesMergeByChildName_AcrossEveryLayer()
    {
        var home = new HomeScenario();

        home.Refresh(Defaults().File(".agent/x", "d"), Inherited().File(".agent/y", "i"), Seed().File(".agent/z", "s"));

        Assert.Equal("d", home.Home.Read(".agent/x"));
        Assert.Equal("i", home.Home.Read(".agent/y"));
        Assert.Equal("s", home.Home.Read(".agent/z"));
        Assert.Equal(HomeLayer.Seed, home.Entry(".agent")?.Layer);
        Assert.Equal(HomeLayer.Defaults, home.Entry(".agent/x")?.Layer);
    }

    [Fact]
    public void ActionsMakeDirectoriesFirst_AndRemoveEmptyOnesLast()
    {
        var home = new HomeScenario();

        var install = home.Refresh(Seed().File("a/b/c/d", "x").File("a/e", "y"));
        var withdraw = home.Refresh(Seed());

        Assert.Equal(
            [
                (HomeActionKind.CreateDirectory, "a"), (HomeActionKind.CreateDirectory, "a/b"),
                (HomeActionKind.CreateDirectory, "a/b/c"), (HomeActionKind.InstallFile, "a/b/c/d"),
                (HomeActionKind.InstallFile, "a/e"),
            ],
            Steps(install));
        Assert.Equal(
            [
                (HomeActionKind.RemoveFile, "a/b/c/d"), (HomeActionKind.RemoveDirectory, "a/b/c"),
                (HomeActionKind.RemoveDirectory, "a/b"), (HomeActionKind.RemoveFile, "a/e"),
                (HomeActionKind.RemoveDirectory, "a"),
            ],
            Steps(withdraw));
    }

    // ---- what the home changes ----

    [Fact]
    public void AFollowedFileChangedInTheHome_BecomesLocal_AndStaysLocalThroughUpdatesAndWithdrawal()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".claude/settings.json", "seed"));
        home.Home.File(".claude/settings.json", "agent saved this");

        var changed = home.Refresh(Seed().File(".claude/settings.json", "seed"));
        var updated = home.Refresh(Seed().File(".claude/settings.json", "seed 2"));
        var withdrawn = home.Refresh(Seed().Dir(".claude"));

        Assert.Empty(changed.Actions);
        Assert.Empty(changed.Warnings);
        Assert.Empty(updated.Actions);
        Assert.Empty(withdrawn.Actions);
        Assert.Equal(ManagedState.Local, StateOf(home, ".claude/settings.json"));
        Assert.Equal(FakeHome.Fingerprint("seed"), home.Entry(".claude/settings.json")?.Installed);
        Assert.Equal("agent saved this", home.Home.Read(".claude/settings.json"));
    }

    [Fact]
    public void AFollowedFileChangedInTheHome_AsItsSourceWithdraws_IsKeptLocal_WithTheDirectoryHoldingIt()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".bashrc", "seed").File(".tool/a", "a").File(".tool/b", "b"));
        home.Home.File(".bashrc", "mine").File(".tool/a", "mine too");

        var plan = home.Refresh(Seed());

        Assert.Equal([(HomeActionKind.RemoveFile, ".tool/b")], Steps(plan));
        Assert.Empty(plan.Warnings);
        Assert.Equal("mine", home.Home.Read(".bashrc"));
        Assert.Equal("mine too", home.Home.Read(".tool/a"));
        Assert.Equal(ManagedState.Local, StateOf(home, ".bashrc"));
        Assert.Equal(ManagedState.Local, StateOf(home, ".tool/a"));
        // The home keeps something in the directory, so it's the home's.
        Assert.Equal(ItemKind.Directory, home.Home.KindAt(".tool"));
        Assert.Null(home.Entry(".tool"));
    }

    [Fact]
    public void AnIdenticalRewrite_StillFollows()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".pi/settings.json", "{}"));
        // A save by rename: another inode, the same bytes and owner executable bit.
        home.Home.Remove(".pi/settings.json").File(".pi/settings.json", "{}");

        var same = home.Refresh(Seed().File(".pi/settings.json", "{}"));
        var updated = home.Refresh(Seed().File(".pi/settings.json", "{\"x\":1}"));

        Assert.False(same.ChangesAnything);
        Assert.Equal([(HomeActionKind.ReplaceFile, ".pi/settings.json")], Steps(updated));
        Assert.Equal(ManagedState.Following, StateOf(home, ".pi/settings.json"));
    }

    [Fact]
    public void TheOwnerExecutableBit_IsComparedWithTheBytes()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File("bin/tool", "#!/bin/sh"));

        var source = home.Refresh(Seed().File("bin/tool", "#!/bin/sh", executable: true));
        Assert.Equal([(HomeActionKind.ReplaceFile, "bin/tool")], Steps(source));
        Assert.True(home.Home.IsExecutable("bin/tool"));

        home.Home.File("bin/tool", "#!/bin/sh", executable: false);
        var local = home.Refresh(Seed().File("bin/tool", "#!/bin/sh", executable: true));
        Assert.Empty(local.Actions);
        Assert.Equal(ManagedState.Local, StateOf(home, "bin/tool"));
    }

    [Fact]
    public void AnInstalledFileDeletedInTheHome_IsRemembered_AcrossUpstreamRemovalAndReappearance()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".codex/AGENTS.md", "seed"));
        home.Home.Remove(".codex/AGENTS.md");

        home.Refresh(Seed().File(".codex/AGENTS.md", "seed"));
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".codex/AGENTS.md"));
        home.Refresh(Seed().Dir(".codex"));
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".codex/AGENTS.md"));
        var back = home.Refresh(Seed().File(".codex/AGENTS.md", "seed 2"));

        Assert.Empty(back.Actions);
        Assert.Null(home.Home.KindAt(".codex/AGENTS.md"));
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".codex/AGENTS.md"));
    }

    [Fact]
    public void ADeletedFileMadeAgainInTheHome_StaysLocal()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".bashrc", "seed"));
        home.Home.Remove(".bashrc");
        home.Refresh(Seed().File(".bashrc", "seed"));
        home.Home.File(".bashrc", "seed");

        var plan = home.Refresh(Seed().File(".bashrc", "seed 2"));

        Assert.False(plan.ChangesAnything);
        Assert.Equal("seed", home.Home.Read(".bashrc"));
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".bashrc"));
    }

    [Fact]
    public void ARememberedDeletion_OutlivesItsDirectoryBeingRemovedAndComingBack()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".skills/a", "a").File(".skills/b", "b"));
        home.Home.Remove(".skills/a");
        home.Refresh(Seed().File(".skills/a", "a").File(".skills/b", "b"));

        var gone = home.Refresh(Seed());
        var back = home.Refresh(Seed().File(".skills/a", "a").File(".skills/b", "b"));

        Assert.Contains((HomeActionKind.RemoveDirectory, ".skills"), Steps(gone));
        Assert.Equal(
            [(HomeActionKind.CreateDirectory, ".skills"), (HomeActionKind.InstallFile, ".skills/b")], Steps(back));
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".skills/a"));
    }

    [Fact]
    public void AnUnrelatedLocalFile_IsLeftAlone_AndKeepsItsDirectory()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".config/tool/a", "a"));
        home.Home.File(".config/tool/mine", "mine");

        var plan = home.Refresh(Seed());

        Assert.Equal([(HomeActionKind.RemoveFile, ".config/tool/a")], Steps(plan));
        Assert.Equal("mine", home.Home.Read(".config/tool/mine"));
        Assert.Empty(home.Manifest.Entries);
        Assert.DoesNotContain(".config/tool/mine",
            HomePlanner.ListIncomingPaths(home.Manifest, Sources(Seed().File(".config/tool/a", "a"))));
    }

    // ---- existing homes ----

    [Fact]
    public void AnExistingHome_AdoptsMatchingCopies_KeepsDifferingOnesLocal_AndInstallsWhatsMissing()
    {
        var home = new HomeScenario();
        home.Home.File(".codex/AGENTS.md", "seed").File(".claude/CLAUDE.md", "mine").File(".bash_history", "ls");
        var seed = Seed().File(".codex/AGENTS.md", "seed").File(".claude/CLAUDE.md", "seed")
            .File(".pi/agent/AGENTS.md", "pi");

        var first = home.Refresh(seed);

        Assert.Equal(
            [
                (HomeActionKind.CreateDirectory, ".pi"), (HomeActionKind.CreateDirectory, ".pi/agent"),
                (HomeActionKind.InstallFile, ".pi/agent/AGENTS.md"),
            ],
            Steps(first));
        Assert.Equal(ManagedState.Following, StateOf(home, ".codex/AGENTS.md"));
        Assert.Equal(ManagedState.Local, StateOf(home, ".claude/CLAUDE.md"));
        Assert.Null(home.Entry(".claude/CLAUDE.md")?.Digest);
        Assert.Null(home.Entry(".bash_history"));

        home.Refresh(Seed().File(".codex/AGENTS.md", "seed 2").File(".claude/CLAUDE.md", "seed 2"));
        Assert.Equal("seed 2", home.Home.Read(".codex/AGENTS.md"));
        Assert.Equal("mine", home.Home.Read(".claude/CLAUDE.md"));

        var withdrawn = home.Refresh(Seed().File(".claude/CLAUDE.md", "seed 2"));
        Assert.Contains((HomeActionKind.RemoveFile, ".codex/AGENTS.md"), Steps(withdrawn));
        Assert.Equal("ls", home.Home.Read(".bash_history"));
    }

    [Fact]
    public void ARecordedOverride_IsNeverReclassified_WhenASourceLaterMatchesIt()
    {
        var home = new HomeScenario();
        home.Home.File(".gitconfig", "mine");
        home.Refresh(Seed().File(".gitconfig", "seed"));

        var plan = home.Refresh(Seed().File(".gitconfig", "mine"));
        var later = home.Refresh(Seed().File(".gitconfig", "seed 3"));

        Assert.False(plan.ChangesAnything);
        Assert.Empty(later.Actions);
        Assert.Equal(ManagedState.Local, StateOf(home, ".gitconfig"));
        Assert.Equal("mine", home.Home.Read(".gitconfig"));
    }

    // ---- types and masks ----

    [Fact]
    public void AHigherFile_HidesALowerLayersChildren()
    {
        var fresh = new HomeScenario();
        var plan = fresh.Refresh(Defaults().File(".tool/a", "a").File(".tool/b", "b"), Seed().File(".tool", "file"));
        Assert.Equal([(HomeActionKind.InstallFile, ".tool")], Steps(plan));

        var home = new HomeScenario();
        home.Refresh(Defaults().File(".tool/a", "a").File(".tool/b", "b"));
        var replaced = home.Refresh(Defaults().File(".tool/a", "a").File(".tool/b", "b"), Seed().File(".tool", "file"));
        Assert.Equal(
            [
                (HomeActionKind.RemoveFile, ".tool/a"), (HomeActionKind.RemoveFile, ".tool/b"),
                (HomeActionKind.RemoveDirectory, ".tool"), (HomeActionKind.InstallFile, ".tool"),
            ],
            Steps(replaced));
        Assert.Equal("file", home.Home.Read(".tool"));
        Assert.Equal([".tool"], home.Manifest.Entries.Select(entry => entry.Path));
    }

    [Fact]
    public void AMiddleLayersFile_HidesALowerLayersChildren_UnderAHigherLayersDirectory()
    {
        var home = new HomeScenario();

        var plan = home.Refresh(Defaults().File(".tool/x", "x").File(".tool/a/y", "y"),
            Inherited().File(".tool", "file"), Seed().Dir(".tool/a"));

        Assert.Equal([(HomeActionKind.CreateDirectory, ".tool"), (HomeActionKind.CreateDirectory, ".tool/a")],
            Steps(plan));
        Assert.Equal([".tool", ".tool/a"], home.Home.Paths);
    }

    [Fact]
    public void ASourceDirectoryBecomingAFile_KeepsAPopulatedDirectoryLocal_AndWarnsOnce()
    {
        var home = new HomeScenario();
        home.Refresh(Defaults().File(".tool/a", "a"));
        home.Home.File(".tool/mine", "mine");
        FakeLayer[] layers = [Defaults().File(".tool/a", "a"), Seed().File(".tool", "file")];

        var first = home.Refresh(layers);
        var second = home.Refresh(layers);

        Assert.Equal([(HomeActionKind.RemoveFile, ".tool/a")], Steps(first));
        var warning = Assert.Single(first.Warnings);
        Assert.Equal(
            new HomeWarning(HomeWarningKind.DirectoryInPlaceOfFile, ".tool") { Found = ObservedKind.Directory },
            warning);
        Assert.Equal(ManagedState.Local, StateOf(home, ".tool"));
        Assert.Equal(ManagedKind.File, home.Entry(".tool")?.Kind);
        Assert.False(second.ChangesAnything);
        Assert.Empty(second.Warnings);
        Assert.Equal("mine", home.Home.Read(".tool/mine"));
    }

    [Fact]
    public void ASourceDirectoryBecomingAFile_LeavesTheDirectoryAndItsTracking_WhileSomethingInItCantBeLookedAt()
    {
        var home = new HomeScenario();
        home.Refresh(Defaults().File(".tool/a", "a"));
        var before = home.Manifest.Entries;
        home.Home.Put(".tool/a", ItemKind.Inaccessible);
        FakeLayer[] layers = [Defaults().File(".tool/a", "a"), Seed().File(".tool", "file")];

        var skipped = home.Refresh(layers);

        Assert.Empty(skipped.Actions);
        Assert.Equal([new HomeWarning(HomeWarningKind.Inaccessible, ".tool/a") { Found = ObservedKind.Inaccessible }],
            skipped.Warnings);
        Assert.Equal(before, home.Manifest.Entries);

        home.Home.File(".tool/a", "a");
        var retried = home.Refresh(layers);
        Assert.Equal(
            [
                (HomeActionKind.RemoveFile, ".tool/a"), (HomeActionKind.RemoveDirectory, ".tool"),
                (HomeActionKind.InstallFile, ".tool"),
            ],
            Steps(retried));
        Assert.Equal("file", home.Home.Read(".tool"));
    }

    [Fact]
    public void ASourceDirectoryBecomingAFile_LeavesTheDirectoryAndItsTracking_WhileItsNamesCantBeListed()
    {
        var home = new HomeScenario();
        home.Refresh(Defaults().File(".tool/a", "a"));
        home.Home.SetListable(".tool", false);
        FakeLayer[] layers = [Defaults().File(".tool/a", "a"), Seed().File(".tool", "file")];

        var held = home.Refresh(layers);

        // Without the names, what a lookup finds may be the home's under another spelling.
        Assert.Empty(held.Actions);
        Assert.Equal([new HomeWarning(HomeWarningKind.NameCollision, ".tool/a") { Found = ObservedKind.File }],
            held.Warnings);
        Assert.Equal(ItemKind.Directory, home.Home.KindAt(".tool"));
        Assert.Equal(ManagedEntry.FollowingDirectory(".tool", HomeLayer.Defaults), home.Entry(".tool"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".tool/a"));

        home.Home.SetListable(".tool", true);
        var retried = home.Refresh(layers);
        Assert.Equal(
            [
                (HomeActionKind.RemoveFile, ".tool/a"), (HomeActionKind.RemoveDirectory, ".tool"),
                (HomeActionKind.InstallFile, ".tool"),
            ],
            Steps(retried));
    }

    [Fact]
    public void ASourceFileBecomingADirectory_ReplacesAnUnchangedFile()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".tool", "file"));

        var plan = home.Refresh(Seed().File(".tool/a", "a"));

        Assert.Equal(
            [
                (HomeActionKind.RemoveFile, ".tool"), (HomeActionKind.CreateDirectory, ".tool"),
                (HomeActionKind.InstallFile, ".tool/a"),
            ],
            Steps(plan));
        Assert.Equal(ManagedKind.Directory, home.Entry(".tool")?.Kind);
        Assert.Equal("a", home.Home.Read(".tool/a"));
    }

    [Fact]
    public void ASourceFileBecomingADirectory_LeavesAChangedFileLocal_MaskingWhatsBelowIt()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".tool", "file"));
        home.Home.File(".tool", "edited");

        var plan = home.Refresh(Seed().File(".tool/a", "a"));

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Warnings);
        Assert.Equal(ManagedState.Local, StateOf(home, ".tool"));
        Assert.Equal("edited", home.Home.Read(".tool"));
    }

    [Fact]
    public void ADirectoryTheHomeMadeWhereAFollowedFileWas_IsAdopted_WhenTheSourceBecomesADirectory()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".tool", "file"));
        home.Home.Remove(".tool").Dir(".tool").File(".tool/mine", "mine");

        var plan = home.Refresh(Seed().File(".tool/a", "a"));

        Assert.Equal([(HomeActionKind.InstallFile, ".tool/a")], Steps(plan));
        Assert.Equal(ManagedEntry.FollowingDirectory(".tool", HomeLayer.Seed), home.Entry(".tool"));
    }

    [Fact]
    public void ADirectoryTheHomeDeleted_MasksNewChildren_EvenOnceMadeAgain_UntilReset()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".skills/a", "a"));
        home.Home.Remove(".skills");

        var deleted = home.Refresh(Seed().File(".skills/a", "a"));
        var added = home.Refresh(Seed().File(".skills/a", "a").File(".skills/b", "b"));
        home.Home.Dir(".skills");
        var remade = home.Refresh(Seed().File(".skills/a", "a").File(".skills/b", "b"));

        Assert.Empty(deleted.Actions);
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".skills"));
        Assert.False(added.ChangesAnything);
        Assert.False(remade.ChangesAnything);
        Assert.Empty(remade.Warnings);
        Assert.Null(home.Home.KindAt(".skills/b"));
    }

    [Theory]
    [InlineData(ItemKind.File)]
    [InlineData(ItemKind.Symlink)]
    [InlineData(ItemKind.Special)]
    public void SomethingElseInPlaceOfAManagedDirectory_IsKeptLocal_MaskingItsSubtree_AndWarnedOfOnce(ItemKind kind)
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".skills/a", "a"));
        home.Home.Remove(".skills").Put(".skills", kind);
        if (kind == ItemKind.File)
            home.Home.File(".skills", "a file");

        var first = home.Refresh(Seed().File(".skills/a", "a 2").File(".skills/b", "b"));
        var second = home.Refresh(Seed().File(".skills/a", "a 3").File(".skills/b", "b"));

        Assert.Empty(first.Actions);
        var warning = Assert.Single(first.Warnings);
        Assert.Equal(HomeWarningKind.NotADirectory, warning.Kind);
        Assert.Equal(".skills", warning.Path);
        Assert.Equal(ManagedState.Local, StateOf(home, ".skills"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".skills/a"));
        Assert.False(second.ChangesAnything);
        Assert.Empty(second.Warnings);
    }

    [Fact]
    public void SomethingElseWhereASourceFirstSuppliesADirectory_IsKeptLocal_AndWarnedOfOnce()
    {
        var home = new HomeScenario();
        home.Home.Put(".skills", ItemKind.Symlink);

        var first = home.Refresh(Seed().File(".skills/a", "a"));
        var second = home.Refresh(Seed().File(".skills/a", "a"));

        Assert.Empty(first.Actions);
        Assert.Equal([HomeWarningKind.NotADirectory], first.Warnings.Select(warning => warning.Kind));
        Assert.Equal(ManagedKind.Directory, home.Entry(".skills")?.Kind);
        Assert.Empty(second.Warnings);
    }

    [Theory]
    [InlineData(ItemKind.Symlink)]
    [InlineData(ItemKind.Special)]
    public void ALinkOrSpecialFileAtAManagedFile_IsKeptLocal_NeverOpened_AndWarnedOfOnlyOnTheChange(ItemKind kind)
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".bashrc", "seed"));
        home.Home.Remove(".bashrc").Put(".bashrc", kind);

        var first = home.Refresh(Seed().File(".bashrc", "seed 2"));
        var second = home.Refresh(Seed().File(".bashrc", "seed 3"));

        Assert.Empty(first.Actions);
        var found = kind == ItemKind.Symlink ? ObservedKind.Symlink : ObservedKind.Special;
        Assert.Equal([new HomeWarning(HomeWarningKind.NotARegularFile, ".bashrc") { Found = found }], first.Warnings);
        Assert.Equal(ManagedState.Local, StateOf(home, ".bashrc"));
        Assert.False(second.ChangesAnything);
        Assert.Empty(second.Warnings);
        Assert.Equal(kind, home.Home.KindAt(".bashrc"));
    }

    [Fact]
    public void ALinkWhereASourceFirstSuppliesAFile_IsKeptLocal_AndWarnedOfOnce()
    {
        var home = new HomeScenario();
        home.Home.Put(".bashrc", ItemKind.Symlink);

        var first = home.Refresh(Seed().File(".bashrc", "seed"));
        var second = home.Refresh(Seed().File(".bashrc", "seed"));

        Assert.Equal([HomeWarningKind.NotARegularFile], first.Warnings.Select(warning => warning.Kind));
        Assert.Equal(ManagedState.Local, StateOf(home, ".bashrc"));
        Assert.Empty(second.Warnings);
    }

    [Fact]
    public void ADirectoryWhereASourceFirstSuppliesAFile_IsKeptLocal_AndWarnedOfOnce()
    {
        var home = new HomeScenario();
        home.Home.File(".tool/inside", "mine");

        var first = home.Refresh(Seed().File(".tool", "file"));
        var second = home.Refresh(Seed().File(".tool", "file"));

        Assert.Equal([HomeWarningKind.DirectoryInPlaceOfFile], first.Warnings.Select(warning => warning.Kind));
        Assert.Empty(second.Warnings);
        Assert.Equal("mine", home.Home.Read(".tool/inside"));
    }

    // ---- the home can't be reached ----

    [Fact]
    public void AnInaccessiblePath_IsSkippedWithItsSubtree_KeepingItsTracking_WhileSiblingsUpdate_AndRetriedLater()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".a/x", "x").File(".b/y", "y"));
        home.Home.Put(".a", ItemKind.Inaccessible);
        var before = home.Manifest.Entries;

        var skipped = home.Refresh(Seed().File(".a/x", "x 2").File(".b/y", "y 2"));

        Assert.Equal([(HomeActionKind.ReplaceFile, ".b/y")], Steps(skipped));
        Assert.Equal([new HomeWarning(HomeWarningKind.Inaccessible, ".a") { Found = ObservedKind.Inaccessible }],
            skipped.Warnings);
        Assert.Equal(before.Where(entry => entry.Path.StartsWith(".a", StringComparison.Ordinal)),
            home.Manifest.Entries.Where(entry => entry.Path.StartsWith(".a", StringComparison.Ordinal)));

        home.Home.Remove(".a").File(".a/x", "x");
        var retried = home.Refresh(Seed().File(".a/x", "x 2").File(".b/y", "y 2"));
        Assert.Equal([(HomeActionKind.ReplaceFile, ".a/x")], Steps(retried));
    }

    [Fact]
    public void ABlockedParent_IsSkipped_AndAPathTheScanDidntReport_CountsAsInaccessible()
    {
        var manifest = HomeManifest.Empty(HomeScenario.Identity);
        var sources = Sources(Seed().File(".a/x", "x").File(".b/y", "y"));
        Dictionary<string, ObservedEntry> observed = new(StringComparer.Ordinal)
        {
            [HomePath.Root] = ObservedEntry.OfDirectory(new HashSet<string> { ".a", ".b" }),
            [".a"] = ObservedEntry.BlockedParent,
            [".b"] = ObservedEntry.OfDirectory(new HashSet<string> { "y" }),
        };

        var plan = new HomePlanner(manifest, sources, observed).PlanRefresh();

        Assert.Equal(
            [
                new HomeWarning(HomeWarningKind.Inaccessible, ".a") { Found = ObservedKind.BlockedParent },
                new HomeWarning(HomeWarningKind.Inaccessible, ".b/y") { Found = ObservedKind.Inaccessible },
            ],
            plan.Warnings);
        Assert.Equal([new ManagedEntryUpdate(".b", ManagedEntry.FollowingDirectory(".b", HomeLayer.Seed))],
            plan.Updates);
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void AWithdrawnDirectoryWhoseNamesCantBeListed_IsKeptAndTracked_UntilTheyCanBe()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".tool/a", "a"));
        home.Home.SetListable(".tool", false);

        var held = home.Refresh(Seed());

        Assert.Empty(held.Actions);
        Assert.Equal([new HomeWarning(HomeWarningKind.NameCollision, ".tool/a") { Found = ObservedKind.File }],
            held.Warnings);
        Assert.Equal(ItemKind.Directory, home.Home.KindAt(".tool"));
        Assert.Equal(ManagedEntry.FollowingDirectory(".tool", HomeLayer.Seed), home.Entry(".tool"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".tool/a"));

        home.Home.SetListable(".tool", true);
        var retried = home.Refresh(Seed());
        Assert.Equal([(HomeActionKind.RemoveFile, ".tool/a"), (HomeActionKind.RemoveDirectory, ".tool")],
            Steps(retried));
        Assert.Empty(home.Manifest.Entries);
    }

    [Fact]
    public void ANameTheHomeHoldsUnderAnotherSpelling_IsSkipped_KeepingItsTracking_AndWarned()
    {
        // A file system that folds names: .x lists BAR, an NFD café and Foo, and a lookup of café or foo finds the
        // home's file under the other spelling.
        var manifest = HomeManifest.Empty(HomeScenario.Identity) with
        {
            Entries =
            [
                ManagedEntry.FollowingDirectory(".x", HomeLayer.Seed),
                ManagedEntry.FollowingFile(".x/bar", HomeLayer.Seed, FakeHome.Fingerprint("bar")),
            ],
        };
        var sources = Sources(Seed().File(".x/bar", "bar").File(".x/caf\u00e9", "seed").File(".x/foo", "seed"));
        Dictionary<string, ObservedEntry> observed = new(StringComparer.Ordinal)
        {
            [HomePath.Root] = ObservedEntry.OfDirectory(new HashSet<string> { ".x" }),
            [".x"] = ObservedEntry.OfDirectory(new HashSet<string> { "BAR", "cafe\u0301", "Foo" }),
            [".x/bar"] = ObservedEntry.Missing,
            [".x/caf\u00e9"] = ObservedEntry.OfFile(FakeHome.Fingerprint("mine")),
            [".x/foo"] = ObservedEntry.OfFile(FakeHome.Fingerprint("mine too")),
        };

        var plan = new HomePlanner(manifest, sources, observed).PlanRefresh();

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Updates);
        Assert.Equal(
            [
                new HomeWarning(HomeWarningKind.NameCollision, ".x/bar"),
                new HomeWarning(HomeWarningKind.NameCollision, ".x/caf\u00e9") { Found = ObservedKind.File },
                new HomeWarning(HomeWarningKind.NameCollision, ".x/foo") { Found = ObservedKind.File },
            ],
            plan.Warnings);
    }

    [Fact]
    public void ATopLevelNameTheHomeHoldsUnderAnotherSpelling_IsSkipped_AndInstalledOnceItsGone()
    {
        // A file system that folds names: the home lists .claude and an NFD café, and a lookup of .Claude or the NFC
        // café finds the home's own under the other spelling. The seed now spells the directory .Claude.
        var x = FakeHome.Fingerprint("x");
        var manifest = HomeManifest.Empty(HomeScenario.Identity) with
        {
            Entries =
            [
                ManagedEntry.FollowingDirectory(".claude", HomeLayer.Seed),
                ManagedEntry.FollowingFile(".claude/x", HomeLayer.Seed, x),
            ],
        };
        var sources = Sources(Seed().File(".Claude/x", "x").File("caf\u00e9", "seed"));
        Dictionary<string, ObservedEntry> observed = new(StringComparer.Ordinal)
        {
            [HomePath.Root] = ObservedEntry.OfDirectory(new HashSet<string> { ".claude", "cafe\u0301" }),
            [".Claude"] = ObservedEntry.OfDirectory(new HashSet<string> { "x" }),
            [".Claude/x"] = ObservedEntry.OfFile(x),
            [".claude"] = ObservedEntry.OfDirectory(new HashSet<string> { "x" }),
            [".claude/x"] = ObservedEntry.OfFile(x),
            ["caf\u00e9"] = ObservedEntry.OfFile(FakeHome.Fingerprint("mine")),
        };

        var first = new HomePlanner(manifest, sources, observed).PlanRefresh();

        // Its unchanged copy under the old spelling is withdrawn, and the new spelling isn't taken for it.
        Assert.Equal([(HomeActionKind.RemoveFile, ".claude/x"), (HomeActionKind.RemoveDirectory, ".claude")],
            Steps(first));
        Assert.Empty(first.Updates);
        Assert.Equal(
            [
                new HomeWarning(HomeWarningKind.NameCollision, ".Claude") { Found = ObservedKind.Directory },
                new HomeWarning(HomeWarningKind.NameCollision, "caf\u00e9") { Found = ObservedKind.File },
            ],
            first.Warnings);
        Assert.Empty(first.Manifest.Entries);

        observed = new(StringComparer.Ordinal)
        {
            [HomePath.Root] = ObservedEntry.OfDirectory(new HashSet<string> { "cafe\u0301" }),
            [".Claude"] = ObservedEntry.Missing,
            [".Claude/x"] = ObservedEntry.Missing,
            ["caf\u00e9"] = ObservedEntry.OfFile(FakeHome.Fingerprint("mine")),
        };
        var second = new HomePlanner(first.Manifest, sources, observed).PlanRefresh();

        Assert.Equal([(HomeActionKind.CreateDirectory, ".Claude"), (HomeActionKind.InstallFile, ".Claude/x")],
            Steps(second));
        Assert.Equal([new HomeWarning(HomeWarningKind.NameCollision, "caf\u00e9") { Found = ObservedKind.File }],
            second.Warnings);
    }

    [Fact]
    public void AManagedNameItsDirectoryListsOnlyUnderAnotherNormalization_WithNoLookup_IsSkipped_NotTakenAsDeleted()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File("caf\u00e9.md", "one"));
        // The listing has the decomposed spelling, and nothing reports a lookup of the composed one.
        var observed = new Dictionary<string, ObservedEntry>(StringComparer.Ordinal)
        {
            [HomePath.Root] = ObservedEntry.OfDirectory(new HashSet<string>(StringComparer.Ordinal) { "cafe\u0301.md" }),
        };

        var plan = new HomePlanner(home.Manifest, Sources(Seed().File("caf\u00e9.md", "two")), observed)
            .PlanRefresh();

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Updates);
        var warning = Assert.Single(plan.Warnings);
        Assert.Equal((HomeWarningKind.Inaccessible, "caf\u00e9.md"), (warning.Kind, warning.Path));
    }

    [Fact]
    public void WhatALookupFindsInTheHomeWhoseNamesCantBeListed_IsSkipped_WhileWhatsMissingIsInstalled()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".claude/x", "one"));
        home.Home.SetListable(HomePath.Root, false);
        FakeLayer[] layers = [Seed().File(".claude/x", "two").File(".new", "new")];

        var held = home.Refresh(layers);

        Assert.Equal([(HomeActionKind.InstallFile, ".new")], Steps(held));
        Assert.Equal([new HomeWarning(HomeWarningKind.NameCollision, ".claude") { Found = ObservedKind.Directory }],
            held.Warnings);
        Assert.Equal("one", home.Home.Read(".claude/x"));
        Assert.Equal(FakeHome.Fingerprint("one"), home.Entry(".claude/x")?.Installed);

        home.Home.SetListable(HomePath.Root, true);
        var retried = home.Refresh(layers);
        Assert.Equal([(HomeActionKind.ReplaceFile, ".claude/x")], Steps(retried));
        Assert.Empty(retried.Warnings);
    }

    [Fact]
    public void AFollowedFileUnderADirectoryPenNoLongerManages_IsRememberedAsDeleted_WhenTheHomeRemovesThem()
    {
        var home = new HomeScenario();
        FakeLayer[] layers = [Seed().File(".d/a", "a").File(".d/b", "b")];
        home.Refresh(layers);
        home.Home.File(".d/mine", "mine").Put(".d/a", ItemKind.Inaccessible);

        // Withdrawn: .d/a is skipped, keeping its tracking, and .d holds the home's own file, so Pen forgets it.
        var withdrawn = home.Refresh(Seed());
        Assert.Equal([(HomeActionKind.RemoveFile, ".d/b")], Steps(withdrawn));
        Assert.Null(home.Entry(".d"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".d/a"));

        home.Home.Remove(".d");
        var plan = home.Refresh(layers);

        Assert.Equal([(HomeActionKind.CreateDirectory, ".d"), (HomeActionKind.InstallFile, ".d/b")], Steps(plan));
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".d/a"));
        Assert.Null(home.Home.KindAt(".d/a"));
    }

    [Fact]
    public void AFailedAction_KeepsItsPathsEntry_SkipsWhatsBelowIt_AndTheNextRefreshRetries()
    {
        var home = new HomeScenario();
        FakeLayer[] layers = [Seed().File(".a/x", "x").File(".b/y", "y").File(".c", "c")];

        var plan = home.Refresh(action => action.Path is ".a" or ".c", layers);

        Assert.Equal(5, plan.Actions.Count);
        Assert.Null(home.Entry(".a"));
        Assert.Null(home.Entry(".a/x"));
        Assert.Null(home.Entry(".c"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".b/y"));
        Assert.Null(home.Home.KindAt(".a"));

        var retried = home.Refresh(layers);
        Assert.Equal(
            [
                (HomeActionKind.CreateDirectory, ".a"), (HomeActionKind.InstallFile, ".a/x"),
                (HomeActionKind.InstallFile, ".c"),
            ],
            Steps(retried));
    }

    [Fact]
    public void AFailedRemoval_LeavesItsDirectoryInPlace_AndItsEntryFollowing()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".a/x", "x"));

        home.Refresh(action => action.Kind == HomeActionKind.RemoveFile, Seed());

        Assert.Equal(ManagedState.Following, StateOf(home, ".a/x"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".a"));
        Assert.Equal("x", home.Home.Read(".a/x"));
        var retried = home.Refresh(Seed());
        Assert.Equal([(HomeActionKind.RemoveFile, ".a/x"), (HomeActionKind.RemoveDirectory, ".a")], Steps(retried));
    }

    // ---- sources that couldn't be read ----

    [Fact]
    public void AnUnreadableSeedFile_IsNeverReplacedByALowerLayer_NorWithdrawn()
    {
        var home = new HomeScenario();
        home.Refresh(Inherited().File(".codex/AGENTS.md", "personal"), Seed().File(".codex/AGENTS.md", "seed"));

        var plan = home.Refresh(Inherited().File(".codex/AGENTS.md", "personal"),
            Seed().Unknown(".codex/AGENTS.md", SourceProblem.Unreadable));

        Assert.False(plan.ChangesAnything);
        Assert.Equal(
            [
                new HomeWarning(HomeWarningKind.SourceUnknown, ".codex/AGENTS.md")
                {
                    Layer = HomeLayer.Seed, Problem = SourceProblem.Unreadable,
                },
            ],
            plan.Warnings);
        Assert.Equal("seed", home.Home.Read(".codex/AGENTS.md"));
        Assert.Equal(HomeLayer.Seed, home.Entry(".codex/AGENTS.md")?.Layer);
    }

    [Fact]
    public void AnUnreadableSeedFile_KeepsALowerLayersFileFromBeingInstalled()
    {
        var home = new HomeScenario();

        var plan = home.Refresh(Inherited().File(".codex/AGENTS.md", "personal"),
            Seed().Unknown(".codex/AGENTS.md", SourceProblem.ChangedDuringCopy));

        Assert.Equal([(HomeActionKind.CreateDirectory, ".codex")], Steps(plan));
        Assert.Null(home.Home.KindAt(".codex/AGENTS.md"));
    }

    [Fact]
    public void AnIncompleteSeedListing_HoldsBackLowerLayersBelowIt_EvenForTrackedChildren_WhileOthersUpdate()
    {
        var home = new HomeScenario();
        home.Refresh(Defaults().File(".skills/a", "a").File(".skills/b", "b").File(".other/z", "z"));

        var plan = home.Refresh(
            Defaults().File(".skills/a", "a 2").File(".skills/c", "c").File(".other/z", "z 2"),
            Seed().Unknown(".skills", SourceProblem.IncompleteListing).File(".skills/s", "s"));

        // The seed's own listed child is under its incomplete listing too, so it's unknown as well.
        Assert.Equal([(HomeActionKind.ReplaceFile, ".other/z")], Steps(plan));
        Assert.Equal([new HomeWarning(HomeWarningKind.SourceUnknown, ".skills")
            {
                Layer = HomeLayer.Seed, Problem = SourceProblem.IncompleteListing,
            }],
            plan.Warnings);
        Assert.Equal("a", home.Home.Read(".skills/a"));
        Assert.Equal("b", home.Home.Read(".skills/b"));
        Assert.Null(home.Home.KindAt(".skills/c"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".skills/b"));
    }

    [Fact]
    public void AnUnavailableLayer_DecidesNothing_ThatItCouldHaveSupplied()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".bashrc", "seed"));

        var plan = home.Refresh(Inherited().File(".profile", "personal"),
            new FakeLayer(HomeLayer.Seed).Unknown(HomePath.Root, SourceProblem.UnsafeLink));

        Assert.False(plan.ChangesAnything);
        Assert.Equal([HomePath.Root], plan.Warnings.Select(warning => warning.Path));
        Assert.Equal("seed", home.Home.Read(".bashrc"));
    }

    [Fact]
    public void ALowerLayerThatCouldntBeRead_DoesntMatter_WhereAHigherOneDecides()
    {
        var home = new HomeScenario();

        var plan = home.Refresh(Inherited().Unknown(".bashrc", SourceProblem.Unreadable), Seed().File(".bashrc", "s"));

        Assert.Equal([(HomeActionKind.InstallFile, ".bashrc")], Steps(plan));
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void ListIncomingPaths_HasTheHome_ThenEachDirectoryAboveWhatLayersAndTheManifestName_ParentsFirst()
    {
        var manifest = HomeManifest.Empty(HomeScenario.Identity) with
        {
            Entries = [new ManagedEntry("x/y/z", ManagedKind.File, HomeLayer.Seed, ManagedState.Deleted, null, false)],
        };
        var sources = Sources(Seed().File("a/b", "b").Unknown("c", SourceProblem.Collision));

        Assert.Equal([HomePath.Root, "a", "a/b", "c", "x", "x/y", "x/y/z"],
            HomePlanner.ListIncomingPaths(manifest, sources));
    }

    // ---- reset ----

    [Fact]
    public void Reset_PutsTheWinningFileBackInPlaceOfALocalOverride()
    {
        var home = new HomeScenario();
        home.Refresh(Inherited().File(".claude/settings.json", "personal"));
        home.Home.File(".claude/settings.json", "agent");
        home.Refresh(Inherited().File(".claude/settings.json", "personal"));

        var plan = home.Reset(".claude/settings.json", Inherited().File(".claude/settings.json", "personal 2"));

        Assert.Equal([(HomeActionKind.ReplaceFile, ".claude/settings.json")], Steps(plan));
        Assert.Equal("personal 2", home.Home.Read(".claude/settings.json"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".claude/settings.json"));
    }

    [Fact]
    public void Reset_OfADeletion_InstallsTheWinningFile_AndOfAMatchingOverride_RewritesNothing()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".bashrc", "seed").File(".profile", "seed"));
        home.Home.Remove(".bashrc").File(".profile", "mine");
        home.Refresh(Seed().File(".bashrc", "seed").File(".profile", "seed"));

        var deleted = home.Reset(".bashrc", Seed().File(".bashrc", "seed").File(".profile", "mine"));
        var matching = home.Reset(".profile", Seed().File(".bashrc", "seed").File(".profile", "mine"));

        Assert.Equal([(HomeActionKind.InstallFile, ".bashrc")], Steps(deleted));
        Assert.Empty(matching.Actions);
        Assert.Equal(ManagedState.Following, StateOf(home, ".profile"));
    }

    [Fact]
    public void Reset_ReplacesALinkOverride_ItselfNeverFollowed()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".bashrc", "seed"));
        home.Home.Remove(".bashrc").Put(".bashrc", ItemKind.Symlink);
        home.Refresh(Seed().File(".bashrc", "seed"));

        var plan = home.Reset(".bashrc", Seed().File(".bashrc", "seed"));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(HomeActionKind.ReplaceFile, action.Kind);
        Assert.Equal(PathFingerprint.Symlink, action.Before);
        Assert.Equal("seed", home.Home.Read(".bashrc"));
    }

    [Fact]
    public void Reset_OnceEveryLayerHasWithdrawn_RemovesTheTrackedOverride_AndForgetsIt()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".bashrc", "seed").File(".profile", "seed"));
        home.Home.File(".bashrc", "mine").Remove(".profile");
        home.Refresh(Seed().File(".bashrc", "seed").File(".profile", "seed"));

        var local = home.Reset(".bashrc", Seed());
        var deleted = home.Reset(".profile", Seed());

        Assert.Equal([(HomeActionKind.RemoveFile, ".bashrc")], Steps(local));
        Assert.Empty(deleted.Actions);
        Assert.Equal([new ManagedEntryUpdate(".profile", null)], deleted.Updates);
        Assert.Empty(home.Manifest.Entries);
        Assert.Empty(home.Home.Paths);
    }

    [Fact]
    public void Reset_ClearsADirectoryMask_PuttingBackWhatsMissing_AndKeepingRemadeFilesAndOverrides()
    {
        var home = new HomeScenario();
        FakeLayer Layer() => Seed().File(".skills/a", "a").File(".skills/b", "b").File(".skills/c", "c");
        home.Refresh(Layer());
        home.Home.Remove(".skills/c");
        home.Refresh(Layer());
        home.Home.Remove(".skills");
        home.Refresh(Layer());
        home.Home.File(".skills/a", "remade");
        var masked = home.Refresh(Layer().File(".skills/d", "d"));
        Assert.False(masked.ChangesAnything);
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".skills"));

        var plan = home.Reset(".skills", Layer().File(".skills/d", "d"));

        Assert.Equal([(HomeActionKind.InstallFile, ".skills/b"), (HomeActionKind.InstallFile, ".skills/d")],
            Steps(plan));
        Assert.Equal(ManagedState.Following, StateOf(home, ".skills"));
        Assert.Equal(ManagedState.Local, StateOf(home, ".skills/a"));
        Assert.Equal("remade", home.Home.Read(".skills/a"));
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".skills/c"));
        Assert.Null(home.Home.KindAt(".skills/c"));
    }

    [Fact]
    public void Reset_OfADeletedDirectory_MakesItAgain_WithEverythingButItsOwnOverrides()
    {
        var home = new HomeScenario();
        FakeLayer Layer() => Seed().File(".skills/a", "a").File(".skills/b", "b");
        home.Refresh(Layer());
        home.Home.Remove(".skills/b");
        home.Refresh(Layer());
        home.Home.Remove(".skills");
        home.Refresh(Layer());

        var plan = home.Reset(".skills", Layer());

        Assert.Equal([(HomeActionKind.CreateDirectory, ".skills"), (HomeActionKind.InstallFile, ".skills/a")],
            Steps(plan));
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".skills/b"));
    }

    [Fact]
    public void Reset_OfAFileInPlaceOfAManagedDirectory_PutsTheDirectoryBack()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".skills/a", "a"));
        home.Home.Remove(".skills").File(".skills", "a file");
        home.Refresh(Seed().File(".skills/a", "a"));

        var plan = home.Reset(".skills", Seed().File(".skills/a", "a"));

        Assert.Equal(
            [
                (HomeActionKind.RemoveFile, ".skills"), (HomeActionKind.CreateDirectory, ".skills"),
                (HomeActionKind.InstallFile, ".skills/a"),
            ],
            Steps(plan));
        Assert.Equal(ManagedState.Following, StateOf(home, ".skills/a"));
    }

    [Fact]
    public void Reset_OfAFollowedPathThatsUnchanged_ChangesNothing()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".bashrc", "seed"));

        var plan = home.Reset(".bashrc", Seed().File(".bashrc", "seed"));

        Assert.False(plan.ChangesAnything);
    }

    [Fact]
    public void Reset_IsRefused_WhereASourceIsUncertain_AtThePathOrBelowIt()
    {
        var home = new HomeScenario();
        home.Refresh(Inherited().File(".bashrc", "personal").File(".skills/a", "a"));
        home.Home.File(".bashrc", "mine").Remove(".skills");
        home.Refresh(Inherited().File(".bashrc", "personal").File(".skills/a", "a"));

        var file = home.PlanReset(".bashrc", Inherited().File(".bashrc", "personal"),
            Seed().Unknown(".bashrc", SourceProblem.Unreadable));
        var directory = home.PlanReset(".skills", Inherited().File(".skills/a", "a"),
            Seed().Unknown(".skills", SourceProblem.IncompleteListing));

        var refused = Assert.IsType<HomeResetResult.Refused>(file);
        Assert.Equal(HomeResetRefusal.SourceUncertain, refused.Reason);
        Assert.Equal(HomeLayer.Seed, Assert.Single(refused.Problems).Layer);
        Assert.Equal(HomeResetRefusal.SourceUncertain, Assert.IsType<HomeResetResult.Refused>(directory).Reason);
    }

    [Fact]
    public void Reset_IsRefused_ForAPathPenDoesntManage_OrThatIsntAHomePath()
    {
        var home = new HomeScenario();
        home.Home.File(".bash_history", "ls");

        AssertRefused(HomeResetRefusal.NotManaged, ".bash_history", home.PlanReset(".bash_history", Seed()));
        AssertRefused(HomeResetRefusal.InvalidPath, "../x", home.PlanReset("../x", Seed()));
    }

    [Fact]
    public void Reset_IsRefused_ForAPopulatedDirectoryInPlaceOfAFile()
    {
        var home = new HomeScenario();
        home.Home.File(".tool/inside", "mine");
        home.Refresh(Seed().File(".tool", "file"));

        var result = home.PlanReset(".tool", Seed().File(".tool", "file"));

        AssertRefused(HomeResetRefusal.Populated, ".tool", result);
        Assert.Equal("mine", home.Home.Read(".tool/inside"));
    }

    [Fact]
    public void Reset_IsRefused_WhereThePathOrSomethingBelowItCantBeReached()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".a/b/x", "x").File(".c", "c"));
        home.Home.Remove(".a");
        home.Refresh(Seed().File(".a/b/x", "x").File(".c", "c"));
        home.Home.Dir(".a").Put(".a/b", ItemKind.Inaccessible).Put(".c", ItemKind.Inaccessible);

        var below = home.PlanReset(".a", Seed().File(".a/b/x", "x").File(".c", "c"));
        var at = home.PlanReset(".c", Seed().File(".a/b/x", "x").File(".c", "c"));

        Assert.Equal(HomeResetRefusal.Inaccessible, Assert.IsType<HomeResetResult.Refused>(below).Reason);
        Assert.Equal(HomeResetRefusal.Inaccessible, Assert.IsType<HomeResetResult.Refused>(at).Reason);
    }

    [Fact]
    public void Reset_IsRefused_ForADirectoryInPlaceOfAFile_WhoseNamesCantBeListed()
    {
        var home = new HomeScenario();
        home.Home.File(".tool/inside", "mine");
        home.Refresh(Seed().File(".tool", "file"));
        home.Home.Remove(".tool/inside").SetListable(".tool", false);

        var result = home.PlanReset(".tool", Seed().File(".tool", "file"));

        AssertRefused(HomeResetRefusal.Inaccessible, ".tool", result);
        Assert.Equal([new HomeWarning(HomeWarningKind.Inaccessible, ".tool") { Found = ObservedKind.Directory }],
            Assert.IsType<HomeResetResult.Refused>(result).Problems);
        home.Home.SetListable(".tool", true);
        var plan = home.Reset(".tool", Seed().File(".tool", "file"));
        Assert.Equal([(HomeActionKind.RemoveDirectory, ".tool"), (HomeActionKind.InstallFile, ".tool")],
            Steps(plan));
    }

    [Fact]
    public void Reset_IsRefused_WhereThePathsNameIsTheHomesUnderAnotherSpelling()
    {
        var seed = FakeHome.Fingerprint("seed");
        var manifest = HomeManifest.Empty(HomeScenario.Identity) with
        {
            Entries =
            [
                ManagedEntry.FollowingDirectory(".x", HomeLayer.Seed),
                ManagedEntry.FollowingFile(".x/foo", HomeLayer.Seed, seed) with { State = ManagedState.Deleted },
            ],
        };
        Dictionary<string, ObservedEntry> observed = new(StringComparer.Ordinal)
        {
            [HomePath.Root] = ObservedEntry.OfDirectory(new HashSet<string> { ".x" }),
            [".x"] = ObservedEntry.OfDirectory(new HashSet<string> { "Foo" }),
            [".x/foo"] = ObservedEntry.Missing,
        };

        var result = new HomePlanner(manifest, Sources(Seed().File(".x/foo", "seed")), observed).PlanReset(".x/foo");

        AssertRefused(HomeResetRefusal.Inaccessible, ".x/foo", result);
        Assert.Equal([new HomeWarning(HomeWarningKind.NameCollision, ".x/foo")],
            Assert.IsType<HomeResetResult.Refused>(result).Problems);
    }

    [Fact]
    public void Reset_IsRefused_WhereATopLevelNameIsTheHomesUnderAnotherSpelling()
    {
        var manifest = HomeManifest.Empty(HomeScenario.Identity) with
        {
            Entries =
            [
                ManagedEntry.FollowingFile(".Tool", HomeLayer.Seed, FakeHome.Fingerprint("seed"))
                    with { State = ManagedState.Deleted },
            ],
        };
        Dictionary<string, ObservedEntry> observed = new(StringComparer.Ordinal)
        {
            [HomePath.Root] = ObservedEntry.OfDirectory(new HashSet<string> { ".tool" }),
            [".Tool"] = ObservedEntry.OfDirectory(new HashSet<string>()),
        };

        var result = new HomePlanner(manifest, Sources(Seed().File(".Tool", "seed")), observed).PlanReset(".Tool");

        AssertRefused(HomeResetRefusal.Inaccessible, ".Tool", result);
        Assert.Equal([new HomeWarning(HomeWarningKind.NameCollision, ".Tool") { Found = ObservedKind.Directory }],
            Assert.IsType<HomeResetResult.Refused>(result).Problems);
    }

    [Fact]
    public void Reset_IsRefused_WhileTheNamesOfADirectoryAboveThePathCantBeListed()
    {
        var home = new HomeScenario();
        FakeLayer[] layers = [Seed().File(".codex/a", "a")];
        home.Refresh(layers);
        home.Home.Remove(".codex/a");
        home.Refresh(layers);
        home.Home.SetListable(HomePath.Root, false);

        var result = home.PlanReset(".codex/a", layers);

        AssertRefused(HomeResetRefusal.Inaccessible, ".codex/a", result);
        Assert.Equal([new HomeWarning(HomeWarningKind.NameCollision, ".codex") { Found = ObservedKind.Directory }],
            Assert.IsType<HomeResetResult.Refused>(result).Problems);
        home.Home.SetListable(HomePath.Root, true);
        Assert.Equal([(HomeActionKind.InstallFile, ".codex/a")], Steps(home.Reset(".codex/a", layers)));
    }

    [Fact]
    public void Reset_IsRefused_BelowADirectoryThatsStillMasked()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".skills/a", "a"));
        home.Home.Remove(".skills");
        home.Refresh(Seed().File(".skills/a", "a"));

        var result = home.PlanReset(".skills/a", Seed().File(".skills/a", "a"));

        AssertRefused(HomeResetRefusal.MaskedByAncestor, ".skills", result);
    }

    [Fact]
    public void Reset_IsRefused_WhereTheDirectoryToHoldItIsGone()
    {
        var home = new HomeScenario();
        home.Refresh(Seed().File(".a/x", "x").File(".a/y", "y"));
        home.Home.Remove(".a/x");
        home.Refresh(Seed().File(".a/x", "x").File(".a/y", "y"));
        home.Refresh(Seed());
        Assert.Null(home.Home.KindAt(".a"));

        var result = home.PlanReset(".a/x", Defaults().File(".a/x", "x"));
        var forgotten = home.Reset(".a/x", Seed());

        AssertRefused(HomeResetRefusal.ParentMissing, ".a/x", result);
        Assert.Equal([new ManagedEntryUpdate(".a/x", null)], forgotten.Updates);
    }

    // ---- interrupted refreshes and resets ----

    [Fact]
    public void AnInterruptedReset_RecoveredFromItsRecord_LeavesWhatItPutsBackUntracked_SoTheNextRefreshFinishesIt()
    {
        var home = new HomeScenario();
        FakeLayer Layer() => Seed().File(".d/x", "x").File(".d/y", "y");
        home.Refresh(Layer());
        home.Home.Remove(".d");
        home.Refresh(Layer());
        Assert.Equal(ManagedState.Deleted, StateOf(home, ".d"));
        var plan = Assert.IsType<HomeResetResult.Planned>(home.PlanReset(".d", Layer())).Plan;
        Assert.Equal(
            [
                (HomeActionKind.CreateDirectory, ".d"), (HomeActionKind.InstallFile, ".d/x"),
                (HomeActionKind.InstallFile, ".d/y"),
            ],
            Steps(plan));

        var done = home.Interrupt(plan, made: 1);

        Assert.Single(done);
        Assert.Equal(ManagedState.Following, StateOf(home, ".d"));
        Assert.Null(home.Entry(".d/x"));
        Assert.Null(home.Entry(".d/y"));
        var finished = home.Refresh(Layer());
        Assert.Equal([(HomeActionKind.InstallFile, ".d/x"), (HomeActionKind.InstallFile, ".d/y")], Steps(finished));
        Assert.Equal(("x", "y"), (home.Home.Read(".d/x"), home.Home.Read(".d/y")));
        Assert.Equal(ManagedState.Following, StateOf(home, ".d/x"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".d/y"));
    }

    [Fact]
    public void AnInterruptedRefresh_RecoveredFromItsRecord_KeepsItsUpdates_AndTheNextRefreshFinishesIt()
    {
        FakeLayer Layer() => Seed().File(".bashrc", "seed").File(".profile", "seed").File(".codex/AGENTS.md", "a");
        HomeScenario Home()
        {
            var home = new HomeScenario();
            home.Home.File(".bashrc", "seed").Put(".profile", ItemKind.Symlink);
            return home;
        }
        var home = Home();
        var plan = home.Plan(Layer());
        Assert.Equal([new HomeWarning(HomeWarningKind.NotARegularFile, ".profile") { Found = ObservedKind.Symlink }],
            plan.Warnings);

        home.Interrupt(plan, made: 1);

        Assert.Equal(ManagedState.Following, StateOf(home, ".bashrc"));
        Assert.Equal(ManagedState.Local, StateOf(home, ".profile"));
        Assert.Equal(ManagedState.Following, StateOf(home, ".codex"));
        Assert.Null(home.Entry(".codex/AGENTS.md"));
        var finished = home.Refresh(Layer());
        Assert.Equal([(HomeActionKind.InstallFile, ".codex/AGENTS.md")], Steps(finished));
        // The symlink was warned of once, as it became local.
        Assert.Empty(finished.Warnings);
        var uninterrupted = Home();
        uninterrupted.Refresh(Layer());
        Assert.Equal(uninterrupted.Manifest.Entries, home.Manifest.Entries);
        Assert.Equal(uninterrupted.Home.Paths, home.Home.Paths);
    }
}

namespace Pen.Tests;

/// <summary>
/// The sandbox home's repo tripwire: what it finds where, what it leaves alone (links, deeper dirs, other dirs, a
/// .git's contents), its cap, and the warning's wording. It only reads: every tree here is in the test's temp dir.
/// </summary>
public class HomeRepoScanTests
{
    private static string HomeIn(TempDir t) => t.Sub("home");

    private static void MakeBareLayout(string dir, bool headIsDir = false)
    {
        Directory.CreateDirectory(dir);
        if (headIsDir)
            Directory.CreateDirectory(Path.Combine(dir, "HEAD"));
        else
            File.WriteAllText(Path.Combine(dir, "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(dir, "objects"));
        Directory.CreateDirectory(Path.Combine(dir, "refs"));
    }

    [Fact]
    public void AMissingOrEmptyHome_IsClean()
    {
        using var t = new TempDir();

        Assert.True(HomeRepoScan.Scan(Path.Combine(t.Path, "missing")).IsClean);
        Assert.True(HomeRepoScan.Scan(HomeIn(t)).IsClean);
        Assert.Empty(HomeRepoScan.FormatWarnings(HomeIn(t), HomeRepoScan.Scan(HomeIn(t))));
    }

    [Fact]
    public void AHomeThatsASymlink_IsNotFollowed()
    {
        using var t = new TempDir();
        var real = t.Sub("real");
        Directory.CreateDirectory(Path.Combine(real, ".git"));
        var home = Path.Combine(t.Path, "home");
        File.CreateSymbolicLink(home, real);

        Assert.True(HomeRepoScan.Scan(home).IsClean);
    }

    [Fact]
    public void AGitOfAnyType_IsFound_AtTheHomeAndInEachScannedDir()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        Directory.CreateDirectory(Path.Combine(home, ".git"));
        File.WriteAllText(Path.Combine(t.Sub("home", ".claude", "x"), ".git"), "gitdir: /elsewhere\n");
        File.CreateSymbolicLink(Path.Combine(t.Sub("home", ".codex"), ".git"), "/nonexistent/pen-test");
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".config", "a", "b"), ".GIT"));
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".local", "share", "opencode", "p"), ".git"));
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".pi", "agent"), ".git"));

        var scan = HomeRepoScan.Scan(home);

        Assert.Equal(
            [
                Path.Combine(home, ".claude", "x", ".git"),
                Path.Combine(home, ".codex", ".git"),
                Path.Combine(home, ".config", "a", "b", ".GIT"),
                Path.Combine(home, ".git"),
                Path.Combine(home, ".local", "share", "opencode", "p", ".git"),
                Path.Combine(home, ".pi", "agent", ".git"),
            ],
            scan.Repos);
        Assert.Empty(scan.Unchecked);
        Assert.False(scan.Capped);
    }

    [Fact]
    public void ABareLayout_IsFound_AsRepoScanTakesIt()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        MakeBareLayout(home);
        MakeBareLayout(Path.Combine(home, ".claude", "bare"));
        var commondir = t.Sub("home", ".codex", "linked");
        File.WriteAllText(Path.Combine(commondir, "HEAD"), "0000000000000000000000000000000000000000\n");
        File.WriteAllText(Path.Combine(commondir, "commondir"), "..\n");
        MakeBareLayout(Path.Combine(home, ".config", "not-a-repo"), headIsDir: true);

        Assert.Equal(
            [home, Path.Combine(home, ".claude", "bare"), commondir],
            HomeRepoScan.Scan(home).Repos);
    }

    [Fact]
    public void ScannedDirsAreListedThreeLevelsDown_AndNoFurther()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".claude", "a", "b", "c"), ".git"));
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".claude", "a", "b", "c", "d"), ".git"));
        MakeBareLayout(Path.Combine(home, ".claude", "e", "f", "g"));
        MakeBareLayout(Path.Combine(home, ".claude", "e", "f", "g", "h"));

        Assert.Equal(
            [Path.Combine(home, ".claude", "a", "b", "c", ".git"), Path.Combine(home, ".claude", "e", "f", "g")],
            HomeRepoScan.Scan(home).Repos);
    }

    [Fact]
    public void DirsOutsideTheScannedOnes_AreOnlyLookedAtFromTheHome()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        Directory.CreateDirectory(Path.Combine(t.Sub("home", "go", "pkg", "mod", "m"), ".git"));
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".cargo", "git", "db", "x"), ".git"));
        Directory.CreateDirectory(Path.Combine(t.Sub("home", "project"), ".git"));
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".local", "share", "other"), ".git"));

        Assert.True(HomeRepoScan.Scan(home).IsClean);
    }

    [Fact]
    public void AGitsContents_AreNotEntered()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".claude", ".git", "modules", "x"), ".git"));
        MakeBareLayout(Path.Combine(home, ".claude", ".git", "worktrees", "w"));

        Assert.Equal([Path.Combine(home, ".claude", ".git")], HomeRepoScan.Scan(home).Repos);
    }

    [Fact]
    public void SymlinkedDirs_AreNeverFollowed()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        var outside = t.Sub("outside");
        Directory.CreateDirectory(Path.Combine(outside, ".git"));
        Directory.CreateDirectory(Path.Combine(t.Sub("outside", "x"), ".git"));
        MakeBareLayout(Path.Combine(outside, "bare"));
        // A scanned dir that's a link, one whose parent on the way is, and a link inside a scanned dir.
        File.CreateSymbolicLink(Path.Combine(home, ".claude"), outside);
        File.CreateSymbolicLink(Path.Combine(home, ".local"), outside);
        File.CreateSymbolicLink(Path.Combine(t.Sub("home", ".codex"), "link"), outside);
        File.CreateSymbolicLink(Path.Combine(t.Sub("home", ".pi"), "bare"), Path.Combine(outside, "bare"));

        Assert.True(HomeRepoScan.Scan(home).IsClean);
    }

    [Fact]
    public void TheScanStopsAtItsCap_AndSaysSo()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        for (var i = 0; i < 10; i++)
            Directory.CreateDirectory(Path.Combine(t.Sub("home", ".claude"), $"d{i}"));
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".pi", "x"), ".git"));

        var capped = HomeRepoScan.Scan(home, maxEntries: 5);
        var uncapped = HomeRepoScan.Scan(home, maxEntries: 100);

        Assert.True(capped.Capped);
        Assert.False(capped.IsClean);
        Assert.Contains(
            $"pen: warning: the sandbox home's repo check stopped after {HomeRepoScan.MaxEntries} entries, so it may "
                + "have missed some",
            HomeRepoScan.FormatWarnings(home, capped).Select(warning => warning.Format(MessageLevel.Warning)));
        Assert.False(uncapped.Capped);
        Assert.Equal([Path.Combine(home, ".pi", "x", ".git")], uncapped.Repos);
    }

    [Fact]
    public void TheWarning_NamesEachRepoFromTheHome_WithAgentChosenNamesEscaped()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".claude", "a\nb"), ".git"));
        Directory.CreateDirectory(Path.Combine(home, ".git"));

        var warning = Assert.Single(HomeRepoScan.FormatWarnings(home, HomeRepoScan.Scan(home)));

        Assert.Equal(
            $"""
            pen: warning: the sandbox home {home} has Git repos the agent may have made:
              .claude/a\nb/.git
              .git
              Host git, a Git-aware shell prompt or an IDE there would run code the agent chose: don't use them in the sandbox home.
              hint: Remove them from inside a session, or reset the home with pen clean.
            """,
            warning.Format(MessageLevel.Warning));
        Assert.DoesNotContain(warning.Details, line => line.Contains('\n', StringComparison.Ordinal));
    }

    [Fact]
    public void TheScan_ChangesNothing()
    {
        using var t = new TempDir();
        var home = HomeIn(t);
        Directory.CreateDirectory(Path.Combine(t.Sub("home", ".claude", "x"), ".git"));
        MakeBareLayout(Path.Combine(home, ".codex", "bare"));
        var before = Snapshot(t.Path);

        _ = HomeRepoScan.Scan(home);

        Assert.Equal(before, Snapshot(t.Path));
    }

    /// <summary>Lists every path under <paramref name="dir"/> with its mode and write time, links unfollowed.</summary>
    private static List<string> Snapshot(string dir) =>
        [.. new DirectoryInfo(dir)
            .EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Select(info => $"{info.FullName} {info.UnixFileMode} {info.LastWriteTimeUtc.Ticks}")
            .Order(StringComparer.Ordinal)];
}

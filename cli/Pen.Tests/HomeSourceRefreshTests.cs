using Pen.Homes;

namespace Pen.Tests;

/// <summary>
/// The seed and the selected personal files, staged as sessions stage them and refreshed into a real sandbox home:
/// the seed's exclusions never mask a personal selection or the home's own memory, and what staging couldn't read in
/// full is left as it was rather than filled from a lower layer or taken away.
/// </summary>
public class HomeSourceRefreshTests
{
    private sealed class Sources : IDisposable
    {
        private int _staged;

        public HomeDisk Disk { get; } = new();

        public HostEnv Host => Disk.Host;

        public string WriteSeed(string relative, string text) => Write(Path.Combine(Host.SeedDir, relative), text);

        public string WriteHome(string relative, string text) => Write(Path.Combine(Host.Home, relative), text);

        /// <summary>Stages the seed and <paramref name="inherit"/>'s selections, as a session would.</summary>
        public StagedLayer[] Stage(SeedLimits? limits, params string[] inherit)
        {
            var trees = SandboxTrees.Find(Host);
            var seed = new SeedStaging(Host, trees, limits ?? SeedLimits.Default).StageSeed(Next("seed"));
            var inherited = new SeedStaging(Host, trees, SeedLimits.Default)
                .StageInherited(StagingSetup.Select(inherit), Next("inherited"));
            return [seed.ReadLayer(), inherited.ReadLayer()];
        }

        public StagedLayer[] Stage(params string[] inherit) => Stage(null, inherit);

        public HomeUpdateResult Refresh(params string[] inherit) => Disk.Refresh(Stage(inherit));

        public void Dispose() => Disk.Dispose();

        private string Next(string name) => Path.Combine(Disk.Outside, $"{name}-{++_staged}");

        private static string Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
    }

    /// <summary>
    /// A home's own Claude memory survives the first refresh, which adopts the home, and later ones, whatever the seed
    /// holds under .claude/projects, and the refresh leaves the home's other paths alone.
    /// </summary>
    [Fact]
    public void TheHomesOwnMemory_SurvivesAdoptionAndRefreshes_WhateverTheSeedHolds()
    {
        using var s = new Sources();
        s.Disk.Write(".claude/projects/-work-repo/memory/MEMORY.md", "the sandbox's memory\n");
        s.Disk.Write(".bash_history", "ls\n");
        s.WriteSeed(".claude/projects/-work-repo/memory/MEMORY.md", "the seed's memory\n");
        s.WriteSeed(".claude/projects/-elsewhere/memory/MEMORY.md", "another repo's memory\n");
        s.WriteSeed(".claude/CLAUDE.md", "v1\n");

        s.Refresh();
        s.WriteSeed(".claude/CLAUDE.md", "v2\n");
        s.Refresh();

        Assert.Equal("v2\n", s.Disk.Read(".claude/CLAUDE.md"));
        Assert.Equal("the sandbox's memory\n", s.Disk.Read(".claude/projects/-work-repo/memory/MEMORY.md"));
        Assert.Null(s.Disk.Read(".claude/projects/-elsewhere/memory/MEMORY.md"));
        Assert.Equal("ls\n", s.Disk.Read(".bash_history"));
        Assert.DoesNotContain(s.Disk.Manifest.Entries, entry => entry.Path.StartsWith(".claude/projects",
            StringComparison.Ordinal));
    }

    /// <summary>
    /// The seed's .claude.json and .claude/projects are absent from it, not unknown, so a personal selection of them,
    /// directly or through .claude/, is installed under them.
    /// </summary>
    [Theory]
    [InlineData(".claude/projects/")]
    [InlineData(".claude/")]
    public void TheSeedsExclusions_NeverMaskAPersonalSelection(string selection)
    {
        using var s = new Sources();
        s.WriteSeed(".claude.json", "{\"mcpServers\": {\"seed\": {}}}");
        s.WriteSeed(".claude/projects/-work-repo/memory/MEMORY.md", "the seed's memory\n");
        s.WriteHome(".claude.json", "{\"oauthAccount\": {}, \"mcpServers\": {\"mine\": {}}}");
        s.WriteHome(".claude/projects/-work-repo/memory/MEMORY.md", "my memory\n");

        var result = s.Refresh(".claude.json", selection);

        Assert.True(result.Complete);
        Assert.Equal("{\"oauthAccount\": {}, \"mcpServers\": {\"mine\": {}}}", s.Disk.Read(".claude.json"));
        Assert.Equal("my memory\n", s.Disk.Read(".claude/projects/-work-repo/memory/MEMORY.md"));
        Assert.Equal(HomeLayer.Inherited, s.Disk.Entry(".claude.json")?.Layer);
    }

    /// <summary>
    /// A seed file that can't be read leaves the home's copy and its tracking as they were, never filled from the
    /// personal file below it, while its readable sibling updates.
    /// </summary>
    [Fact]
    public void ASeedFileThatCantBeRead_OverAPersonalFile_KeepsTheHomesCopy_AndSiblingsUpdate()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root reads any file");
        using var s = new Sources();
        s.WriteHome(".bashrc", "personal\n");
        var seedBashrc = s.WriteSeed(".bashrc", "seed v1\n");
        s.WriteSeed(".profile", "profile v1\n");
        s.Refresh(".bashrc");
        Assert.Equal("seed v1\n", s.Disk.Read(".bashrc"));
        var tracked = s.Disk.Entry(".bashrc");

        File.SetUnixFileMode(seedBashrc, UnixFileMode.None);
        s.WriteSeed(".profile", "profile v2\n");
        s.Refresh(".bashrc");

        Assert.Equal("seed v1\n", s.Disk.Read(".bashrc"));
        Assert.Equal(tracked, s.Disk.Entry(".bashrc"));
        Assert.Equal("profile v2\n", s.Disk.Read(".profile"));
    }

    /// <summary>
    /// A seed directory whose listing can't be read leaves its subtree unknown in the seed and below: a new personal
    /// child isn't installed and a tracked one a personal selection no longer supplies isn't taken away.
    /// </summary>
    [Fact]
    public void ASeedDirectoryThatCantBeListed_OverPersonalChildren_InstallsAndRemovesNothing()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root lists any directory");
        using var s = new Sources();
        s.WriteHome(".claude/skills/old/SKILL.md", "old\n");
        s.WriteSeed(".claude/CLAUDE.md", "notes v1\n");
        s.Refresh(".claude/skills/");
        Assert.Equal("old\n", s.Disk.Read(".claude/skills/old/SKILL.md"));

        Directory.Delete(Path.Combine(s.Host.Home, ".claude", "skills", "old"), recursive: true);
        s.WriteHome(".claude/skills/new/SKILL.md", "new\n");
        s.WriteSeed(".claude/skills/seeded/SKILL.md", "seeded\n");
        File.SetUnixFileMode(Path.Combine(s.Host.SeedDir, ".claude", "skills"), UnixFileMode.None);
        s.WriteSeed(".claude/CLAUDE.md", "notes v2\n");
        s.Refresh(".claude/skills/");

        Assert.Equal("old\n", s.Disk.Read(".claude/skills/old/SKILL.md"));
        Assert.Null(s.Disk.Read(".claude/skills/new/SKILL.md"));
        Assert.NotNull(s.Disk.Entry(".claude/skills/old/SKILL.md"));
        Assert.Equal("notes v2\n", s.Disk.Read(".claude/CLAUDE.md"));
    }

    /// <summary>What staging stopped before is left as it was, and what it staged first updates.</summary>
    [Fact]
    public void PastTheStagingLimits_TheRestIsLeftAsItWas_AndWhatWasStagedUpdates()
    {
        using var s = new Sources();
        s.WriteSeed("a", "a v1" + new string('.', 595));
        s.WriteSeed("b", "b v1" + new string('.', 595));
        s.WriteSeed("c", "c v1");
        s.Refresh();

        s.WriteSeed("a", "a v2" + new string('.', 595));
        s.WriteSeed("b", "b v2" + new string('.', 595));
        s.WriteSeed("c", "c v2");
        var result = s.Disk.Refresh(s.Stage(new SeedLimits(MaxBytes: 1000, MaxEntries: 100)));

        Assert.True(result.Complete);
        Assert.StartsWith("a v2", s.Disk.Read("a"));
        Assert.StartsWith("b v1", s.Disk.Read("b"));
        Assert.Equal("c v1", s.Disk.Read("c"));
        Assert.NotNull(s.Disk.Entry("b"));
        Assert.NotNull(s.Disk.Entry("c"));
    }

    /// <summary>A seed that's a dangling link takes nothing away; one that's gone withdraws its unchanged copies.
    /// </summary>
    [Fact]
    public void ADanglingSeedLink_TakesNothingAway_ButAMissingSeedDoes()
    {
        using var s = new Sources();
        s.WriteSeed(".gitconfig", "[user]\n");
        s.Refresh();
        Assert.Equal("[user]\n", s.Disk.Read(".gitconfig"));

        var moved = Path.Combine(s.Disk.Outside, "seed-moved");
        Directory.Move(s.Host.SeedDir, moved);
        File.CreateSymbolicLink(s.Host.SeedDir, Path.Combine(s.Disk.Outside, "nowhere"));
        s.Refresh();
        Assert.Equal("[user]\n", s.Disk.Read(".gitconfig"));

        File.Delete(s.Host.SeedDir);
        s.Refresh();
        Assert.Null(s.Disk.Read(".gitconfig"));
    }
}

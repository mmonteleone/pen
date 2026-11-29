using System.Diagnostics;

namespace Pen.Tests;

/// <summary>
/// A session stages the home seed into its own dir on the host: links are followed, except into a directory a
/// sandbox writes (or through a symlink in one) and into ~/.config/pen outside the seed; FIFOs are never opened;
/// sync-seed.sh's skip list and the .claude/projects filter apply by seed-relative path; loops end; it stops at its
/// limits; and the user execute bit is kept.
/// </summary>
/// <remarks>Every file, link and FIFO here is in the test's temp dir, and every link points inside it.</remarks>
public class SeedStagingTests
{
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;

    /// <summary>A temp dir with a host (HOME inside it), a seed, a project with a runtime dir, and a destination.</summary>
    private sealed class Setup : IDisposable
    {
        public Setup(string projectName = "repo")
        {
            Host = Temp.Host();
            Seed = Host.SeedDir;
            Directory.CreateDirectory(Seed);
            Project = Temp.Sub("work", projectName);
            RuntimeDir = Host.GetRuntimeDir("pen-repo-0123abcd");
            Directory.CreateDirectory(Path.Combine(RuntimeDir, "sessions"));
            ProjectRuntime.WriteProjectDir(RuntimeDir, Project);
            Destination = Path.Combine(Temp.Sub("session"), "seed");
        }

        public TempDir Temp { get; } = new();

        public HostEnv Host { get; }

        public string Seed { get; }

        public string Project { get; }

        public string RuntimeDir { get; }

        public string Destination { get; }

        /// <summary>Stages the seed for the project, or for a worktree of it if <paramref name="worktree"/> is given.</summary>
        public SeedStagingResult Stage(SeedLimits? limits = null, string? worktree = null) =>
            new SeedStaging(Host, SandboxTrees.Find(Host), limits ?? SeedLimits.Default, worktree ?? Project, Project)
                .Stage(Destination);

        public string Staged(string relative) => Path.Combine(Destination, relative);

        /// <summary>Writes a file below the temp dir, with any missing parents.</summary>
        public string Write(string relative, string text)
        {
            var path = Path.Combine(Temp.Path, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        /// <summary>Writes a file in the seed.</summary>
        public string WriteSeed(string relative, string text) =>
            Write(Path.GetRelativePath(Temp.Path, Path.Combine(Seed, relative)), text);

        /// <summary>Makes a symlink at <paramref name="link"/> (in the seed unless absolute) holding <paramref name="target"/>.</summary>
        public void Link(string link, string target)
        {
            var path = Path.IsPathRooted(link) ? link : Path.Combine(Seed, link);
            Assert.StartsWith(Temp.Path + "/", path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.CreateSymbolicLink(path, target);
        }

        public void Dispose() => Temp.Dispose();
    }

    [Fact]
    public void ALinkedDirectoryIsCopied_AsRealFilesAndDirectories()
    {
        using var s = new Setup();
        var skills = s.Temp.Sub("shared", "skills");
        s.Write("shared/skills/review/SKILL.md", "review\n");
        s.Link(".claude/skills", skills);

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Equal("review\n", File.ReadAllText(s.Staged(".claude/skills/review/SKILL.md")));
        Assert.False(PathChecks.IsLink(s.Staged(".claude/skills")));
        Assert.True(Directory.Exists(s.Staged(".claude/skills/review")));
        Assert.Equal(1, result.Files);
        Assert.Equal(7, result.Bytes);
    }

    [Fact]
    public void AMissingSeed_StagesAnEmptyDirectory_WithoutWarnings()
    {
        using var s = new Setup();
        Directory.Delete(s.Seed);

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
    }

    [Fact]
    public void LinksToCredentialFilesAreSkipped_AsAreTheSkipListsPathsInALinkedDirectory()
    {
        using var s = new Setup();
        var creds = s.Write("secrets/creds.json", "token");
        s.Link(".claude/.credentials.json", creds);
        s.Link(".pi/agent/auth.json", creds);
        s.Write("shared/codex/auth.json", "token");
        s.Write("shared/codex/config.toml", "model = \"x\"\n");
        s.Link(".codex", Path.Combine(s.Temp.Path, "shared", "codex"));
        s.WriteSeed(".local/share/opencode/auth.json", "token");
        s.WriteSeed(".docker/config.json", "{}");
        s.WriteSeed(".claude.json", "{\"mcpServers\": {}}");
        s.WriteSeed(".claude/CLAUDE.md", "notes\n");

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.False(File.Exists(s.Staged(".claude/.credentials.json")));
        Assert.False(File.Exists(s.Staged(".pi/agent/auth.json")));
        Assert.False(File.Exists(s.Staged(".codex/auth.json")));
        Assert.False(File.Exists(s.Staged(".local/share/opencode/auth.json")));
        Assert.False(Directory.Exists(s.Staged(".docker")));
        Assert.Equal("model = \"x\"\n", File.ReadAllText(s.Staged(".codex/config.toml")));
        Assert.Equal("{\"mcpServers\": {}}", File.ReadAllText(s.Staged(".claude.json")));
        Assert.Equal("notes\n", File.ReadAllText(s.Staged(".claude/CLAUDE.md")));
    }

    /// <summary>
    /// No .git is staged, whether a directory, a file or a link, in any case, in the seed or a linked directory; one
    /// warning names the first and counts the rest, and everything else is staged.
    /// </summary>
    [Fact]
    public void GitEntriesAreSkipped_AtAnyDepth_InAnyCase_AndOfAnyType_WithOneWarning()
    {
        using var s = new Setup();
        s.WriteSeed(".claude/agents/.git/config", "[remote \"origin\"]\n\turl = https://token@example.invalid/x\n");
        s.WriteSeed(".claude/agents/agent.md", "agent\n");
        s.WriteSeed("notes/.git", "gitdir: /elsewhere\n");
        s.WriteSeed("notes/a.md", "a\n");
        s.WriteSeed("upper/.GIT/HEAD", "ref: refs/heads/main\n");
        s.Write("shared/repo/HEAD", "ref: refs/heads/main\n");
        s.Link("tools/.git", Path.Combine(s.Temp.Path, "shared", "repo"));
        s.Write("shared/skills/.git/config", "[core]\n");
        s.Write("shared/skills/review/.git", "gitdir: /elsewhere\n");
        s.Write("shared/skills/review/SKILL.md", "review\n");
        s.Write("shared/skills/caps/.Git/HEAD", "ref: refs/heads/main\n");
        s.Link(".claude/skills", Path.Combine(s.Temp.Path, "shared", "skills"));

        var result = s.Stage();

        Assert.Equal(["skipping .claude/agents/.git and 6 more .git entries from the home seed: a repo's .git never " +
            "reaches a sandbox home"], result.Warnings);
        foreach (var skipped in new[] { ".claude/agents/.git", "notes/.git", "upper/.GIT", "tools/.git",
            ".claude/skills/.git", ".claude/skills/review/.git", ".claude/skills/caps/.Git" })
        {
            Assert.False(PathChecks.ExistsOrIsLink(s.Staged(skipped)), skipped);
        }
        Assert.Equal("agent\n", File.ReadAllText(s.Staged(".claude/agents/agent.md")));
        Assert.Equal("a\n", File.ReadAllText(s.Staged("notes/a.md")));
        Assert.Equal("review\n", File.ReadAllText(s.Staged(".claude/skills/review/SKILL.md")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Staged("upper")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Staged("tools")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Staged(".claude/skills/caps")));
        Assert.Equal(3, result.Files);
    }

    /// <summary>A lone .git is named without a count, and what's in it doesn't count towards the limits.</summary>
    [Fact]
    public void ALoneGitEntry_IsNamedAlone_AndItsContentsDontCountTowardsTheLimits()
    {
        using var s = new Setup();
        for (var i = 0; i < 30; i++)
            s.WriteSeed($".git/objects/{i}", new string('x', 100));
        s.WriteSeed("a.md", "a\n");

        var result = s.Stage(new SeedLimits(MaxBytes: 1000, MaxEntries: 2));

        Assert.Equal(["skipping .git from the home seed: a repo's .git never reaches a sandbox home"], result.Warnings);
        Assert.False(Directory.Exists(s.Staged(".git")));
        Assert.Equal("a\n", File.ReadAllText(s.Staged("a.md")));
    }

    /// <summary>
    /// The .git line comes before the capped warnings and outside the cap, so the count after them is only theirs.
    /// </summary>
    [Fact]
    public void TheGitLine_ComesBeforeTheCappedWarnings()
    {
        using var s = new Setup();
        s.WriteSeed(".git/HEAD", "ref: refs/heads/main\n");
        for (var i = 0; i < 22; i++)
            s.Link($"gone{i:00}", Path.Combine(s.Temp.Path, "nowhere", "file"));

        var result = s.Stage();

        Assert.Equal(22, result.Warnings.Count);
        Assert.Equal(
            "skipping .git from the home seed: a repo's .git never reaches a sandbox home", result.Warnings[0]);
        Assert.All(result.Warnings.Skip(1).Take(20), w => Assert.StartsWith("skipping gone", w));
        Assert.Equal("… and 2 more about the home seed", result.Warnings[^1]);
    }

    [Fact]
    public void OtherProjectsSlugsAreSkipped_AndANonAsciiProjectKeepsItsOwnSlug()
    {
        using var s = new Setup("café-日本");
        var slug = SeedStaging.ComputeClaudeSlug(s.Project);
        Assert.EndsWith("-work-caf----", slug);
        // What sync-seed.sh's byte-wise sed made of it: one dash per UTF-8 byte.
        var byteWise = string.Concat(System.Text.Encoding.UTF8.GetBytes(s.Project)
            .Select(b => char.IsAsciiLetterOrDigit((char)b) ? (char)b : '-'));
        Assert.NotEqual(slug, byteWise);
        s.Write($"shared/projects/{slug}/memory/MEMORY.md", "ours\n");
        s.Write($"shared/projects/{byteWise}/memory/MEMORY.md", "byte-wise\n");
        s.Write("shared/projects/-elsewhere/memory/MEMORY.md", "theirs\n");
        s.Link(".claude/projects", Path.Combine(s.Temp.Path, "shared", "projects"));

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Equal([slug], Directory.EnumerateDirectories(s.Staged(".claude/projects")).Select(Path.GetFileName));
        Assert.Equal("ours\n", File.ReadAllText(s.Staged($".claude/projects/{slug}/memory/MEMORY.md")));
    }

    [Fact]
    public void InALinkedWorktree_TheMainCheckoutsSlugIsKept_ForTheAutoMemoryItsWorktreesShare()
    {
        using var s = new Setup();
        var worktree = s.Temp.Sub("work", "repo-feature");
        var main = SeedStaging.ComputeClaudeSlug(s.Project);
        var own = SeedStaging.ComputeClaudeSlug(worktree);
        s.WriteSeed($".claude/projects/{main}/memory/MEMORY.md", "shared memory\n");
        s.WriteSeed($".claude/projects/{own}/session.jsonl", "{}\n");
        s.WriteSeed(".claude/projects/-elsewhere/memory/MEMORY.md", "theirs\n");

        var result = s.Stage(worktree: worktree);

        Assert.Empty(result.Warnings);
        Assert.Equal([main, own], Directory.EnumerateDirectories(s.Staged(".claude/projects")).Select(Path.GetFileName)
            .Order(StringComparer.Ordinal));
        Assert.Equal("shared memory\n", File.ReadAllText(s.Staged($".claude/projects/{main}/memory/MEMORY.md")));
        Assert.Equal("{}\n", File.ReadAllText(s.Staged($".claude/projects/{own}/session.jsonl")));
    }

    [Theory]
    [InlineData("/Users/me/proj", "-Users-me-proj")]
    [InlineData("a_b c@d+e.f~g'h(i)", "a-b-c-d-e-f-g-h-i-")]
    [InlineData("uni-café-日本-Ω", "uni-caf------")]
    [InlineData("emo-🚀x", "emo---x")]
    public void TheSlugIsClaudeCodes_OneDashPerUtf16CodeUnit(string dir, string slug) =>
        Assert.Equal(slug, SeedStaging.ComputeClaudeSlug(dir));

    [Fact]
    public void ALongSlugIsCutTo200_ThenAHashOfThePathInBase36()
    {
        // Claude Code 2.1.260 names this path's 264-character dir with 200 characters, "-" and "fy7046".
        var dir = "/private/tmp/tm6777/deep" + string.Concat(Enumerable.Range(0, 40).Select(i => $"/seg{i:00}"));
        Assert.Equal(264, dir.Length);

        var slug = SeedStaging.ComputeClaudeSlug(dir);

        Assert.Equal(dir.Replace('/', '-')[..200] + "-fy7046", slug);
    }

    [Fact]
    public void ASlugOfExactly200IsKeptWhole()
    {
        var dir = "/" + new string('a', 199);

        Assert.Equal("-" + new string('a', 199), SeedStaging.ComputeClaudeSlug(dir));
    }

    [Fact]
    public void AnNfdPathsSlug_IsItsNfcFormsSlug_OnMacOS()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Pen normalizes the path to form C only on macOS");
        Assert.Equal("-Users-me-caf-", SeedStaging.ComputeClaudeSlug("/Users/me/cafe\u0301"));
        Assert.Equal(SeedStaging.ComputeClaudeSlug("/Users/me/caf\u00e9"),
            SeedStaging.ComputeClaudeSlug("/Users/me/cafe\u0301"));
        // The hash of a long path is over its form C too.
        var nfd = "/Users/me/cafe\u0301" + string.Concat(Enumerable.Range(0, 40).Select(i => $"/seg{i:00}"));
        Assert.Equal(SeedStaging.ComputeClaudeSlug(nfd.Replace("e\u0301", "\u00e9")),
            SeedStaging.ComputeClaudeSlug(nfd));
    }

    [Fact]
    public void AnNfdProjectPath_KeepsTheMemoryClaudeCodeNamesFromItsNfcForm_OnMacOS()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Pen normalizes the path to form C only on macOS");
        using var s = new Setup("cafe\u0301");
        Assert.EndsWith("cafe\u0301", s.Project);
        var nfc = s.Project[..^2] + "\u00e9";
        var nfcSlug = string.Concat(nfc.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
        s.WriteSeed($".claude/projects/{nfcSlug}/memory/MEMORY.md", "ours\n");

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Equal("ours\n", File.ReadAllText(s.Staged($".claude/projects/{nfcSlug}/memory/MEMORY.md")));
    }

    [Fact]
    public void LoopsEnd_WithAWarningForEach()
    {
        using var s = new Setup();
        s.WriteSeed("a/file", "x");
        s.Link("a/up", "..");
        s.Link("self", "self");
        s.Link("ping", "pong");
        s.Link("pong", "ping");
        s.Write("shared/loop/file", "y");
        s.Link(Path.Combine(s.Temp.Path, "shared", "loop", "back"), Path.Combine(s.Temp.Path, "shared"));
        s.Link("loop", Path.Combine(s.Temp.Path, "shared", "loop"));

        var result = Within10s(() => s.Stage());

        Assert.Equal("x", File.ReadAllText(s.Staged("a/file")));
        Assert.Equal("y", File.ReadAllText(s.Staged("loop/file")));
        Assert.True(Directory.Exists(s.Staged("loop/back")));
        Assert.False(Path.Exists(s.Staged("loop/back/loop")));
        Assert.False(Path.Exists(s.Staged("a/up")));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping a/up from the home seed: it leads back", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping loop/back/loop from the home seed: it leads back", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping self from the home seed: it goes through more than 40 symlinks", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping ping from the home seed: it goes through more than 40", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping pong from the home seed: it goes through more than 40", StringComparison.Ordinal));
    }

    [Fact]
    public void ALinkIntoTheProject_IsRefused_WithAWarning()
    {
        using var s = new Setup();
        var notes = s.Write("work/repo/notes.md", "agent-written\n");
        s.Link("x.md", notes);
        s.Link("project", s.Project);
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("x.md")));
        Assert.False(Path.Exists(s.Staged("project")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping x.md from the home seed: it leads into ", StringComparison.Ordinal) && w.Contains("which a sandbox writes", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping project from the home seed: it leads into ", StringComparison.Ordinal));
    }

    [Fact]
    public void ALinkIntoAnotherRecordedSandboxDir_IsRefused()
    {
        using var s = new Setup();
        var worktree = s.Temp.Sub("work", "repo-feature");
        var other = s.Temp.Sub("elsewhere", "other-repo");
        var runtime = s.Host.GetRuntimeDir("pen-other-89abcdef");
        Directory.CreateDirectory(runtime);
        ProjectRuntime.RecordSandboxDirs(runtime, new Project(worktree, "pen-other-89abcdef", null, other),
            TimeProvider.System);
        s.Write("work/repo-feature/skill.md", "planted\n");
        s.Link("skill.md", Path.Combine(worktree, "skill.md"));

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("skill.md")));
        Assert.Single(result.Warnings, w => w.StartsWith("skipping skill.md from the home seed: it leads into ", StringComparison.Ordinal));
    }

    [Fact]
    public void LinksIntoTheStateAndCacheRoots_AreRefused()
    {
        using var s = new Setup();
        var home = s.Host.GetSandboxHomeDir("pen-repo-0123abcd");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(home, ".ssh", "id_ed25519")), "key");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(s.Host.NuGetCacheDir, "p", "x.nupkg")), "pkg");
        s.Link("key", Path.Combine(home, ".ssh", "id_ed25519"));
        s.Link("pkg", Path.Combine(s.Host.NuGetCacheDir, "p", "x.nupkg"));

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("key")));
        Assert.False(Path.Exists(s.Staged("pkg")));
        Assert.Equal(2, result.Warnings.Count);
    }

    [Fact]
    public void ALinkThroughASymlinkInsideASandboxDir_IsRefused_EvenWhenItsTargetIsOutside()
    {
        using var s = new Setup();
        var secret = s.Write("secrets/id_ed25519", "private key");
        // What a sandbox could do: swap a directory in its project for a link to a host directory.
        s.Link(Path.Combine(s.Project, "skills"), Path.GetDirectoryName(secret)!);
        s.Link("key", Path.Combine(s.Project, "skills", "id_ed25519"));
        s.Link("skills", Path.Combine(s.Project, "skills"));

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("key")));
        Assert.False(Path.Exists(s.Staged("skills")));
        Assert.Equal(2, result.Warnings.Count);
    }

    [Fact]
    public void InALinkedDirectory_ALinkIntoASandboxDir_AndASandboxDirItself_AreRefused_AndTheRestIsCopied()
    {
        using var s = new Setup();
        s.Write("work/repo/planted.md", "planted\n");
        s.Write("work/readme.md", "mine\n");
        s.Write("shared/skills/ok.md", "ok\n");
        s.Link(Path.Combine(s.Temp.Path, "shared", "skills", "planted.md"), Path.Combine(s.Project, "planted.md"));
        s.Link("skills", Path.Combine(s.Temp.Path, "shared", "skills"));
        // A link to a directory holding a project: the project itself is a real directory inside it.
        s.Link("work", Path.Combine(s.Temp.Path, "work"));

        var result = s.Stage();

        Assert.Equal("ok\n", File.ReadAllText(s.Staged("skills/ok.md")));
        Assert.False(Path.Exists(s.Staged("skills/planted.md")));
        Assert.Equal("mine\n", File.ReadAllText(s.Staged("work/readme.md")));
        Assert.False(Path.Exists(s.Staged("work/repo")));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping skills/planted.md from the home seed:", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w == "skipping work/repo from the home seed: it's a directory a sandbox writes");
    }

    [Fact]
    public void LinksIntoTheConfigDirOutsideTheSeed_AreRefused_AndLinksWithinTheSeedAreFollowed()
    {
        using var s = new Setup();
        File.WriteAllText(s.Host.UserConfigPath, "[env]\nGH_TOKEN = \"secret\"\n");
        s.WriteSeed(".claude/CLAUDE.md", "notes\n");
        s.Link(".codex/AGENTS.md", "../.claude/CLAUDE.md");
        s.Link("config.toml", "../config.toml");
        s.Link("config", "..");
        s.Link("absolute", s.Host.UserConfigPath);

        var result = s.Stage();

        Assert.Equal("notes\n", File.ReadAllText(s.Staged(".codex/AGENTS.md")));
        Assert.False(Path.Exists(s.Staged("config.toml")));
        Assert.False(Path.Exists(s.Staged("config")));
        Assert.False(Path.Exists(s.Staged("absolute")));
        Assert.Equal(3, result.Warnings.Count);
        Assert.All(result.Warnings, w => Assert.Contains("which holds your config", w, StringComparison.Ordinal));
    }

    [Fact]
    public void ALinkThroughASymlinkInTheConfigDir_IsRefused_EvenWhenItsTargetIsOutside()
    {
        using var s = new Setup();
        s.Write("shared/notes.md", "notes\n");
        s.Link(Path.Combine(s.Host.ConfigDir, "elsewhere"), Path.Combine(s.Temp.Path, "shared"));
        s.Link("notes.md", Path.Combine(s.Host.ConfigDir, "elsewhere", "notes.md"));
        s.Link("relative.md", "../elsewhere/notes.md");

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("notes.md")));
        Assert.False(Path.Exists(s.Staged("relative.md")));
        Assert.Equal(2, result.Warnings.Count);
        Assert.All(result.Warnings, w => Assert.Contains(", a symlink in ", w, StringComparison.Ordinal));
    }

    [Fact]
    public void ASeedThatsALink_IsFollowed()
    {
        using var s = new Setup();
        Directory.Delete(s.Seed);
        s.Write("dotfiles/pen-home/.gitconfig", "[user]\n");
        s.Link(s.Seed, Path.Combine(s.Temp.Path, "dotfiles", "pen-home"));

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Equal("[user]\n", File.ReadAllText(s.Staged(".gitconfig")));
    }

    [Theory]
    [InlineData(".", "it links into")]
    [InlineData("pen-home-elsewhere", "it links into")]
    [InlineData("../../.local/state/pen", "which a sandbox writes")]
    public void ASeedThatsALinkIntoTheConfigDirOrASandboxDir_IsntUsed(string target, string reason)
    {
        using var s = new Setup();
        File.WriteAllText(s.Host.UserConfigPath, "secret");
        Directory.CreateDirectory(Path.Combine(s.Host.ConfigDir, "pen-home-elsewhere"));
        Directory.Delete(s.Seed);
        s.Link(s.Seed, target);

        var result = s.Stage();

        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("the home seed ", warning);
        Assert.Contains(reason, warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", ".config/pen/config.toml")]
    [InlineData(".config", "pen/config.toml")]
    public void ASeedLinkedToADirHoldingTheConfigDir_DoesntFollowALinkIntoIt(string seedTarget, string linkTarget)
    {
        using var s = new Setup();
        File.WriteAllText(s.Host.UserConfigPath, "[env]\nGH_TOKEN = \"secret\"\n");
        Directory.Delete(s.Seed);
        s.Link(s.Seed, Path.Combine(s.Host.Home, seedTarget));
        // In the seed, as the seed is the dir its link leads to.
        s.Link(Path.Combine(s.Host.Home, seedTarget, "token.toml"), linkTarget);

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("token.toml")));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping token.toml from the home seed: it leads into ", StringComparison.Ordinal) && w.EndsWith("which holds your config", StringComparison.Ordinal));
    }

    [Fact]
    public void ASeedThatHoldsTheConfigDir_DoesntStageIt()
    {
        using var s = new Setup();
        File.WriteAllText(s.Host.UserConfigPath, "secret");
        s.Write("home/notes.md", "notes\n");
        Directory.Delete(s.Seed);
        s.Link(s.Seed, s.Host.Home);

        var result = s.Stage();

        Assert.Equal("notes\n", File.ReadAllText(s.Staged("notes.md")));
        Assert.False(Path.Exists(s.Staged(".config/pen")));
        Assert.False(Path.Exists(s.Staged(".local/state/pen")));
        Assert.Contains(result.Warnings, w => w.StartsWith("skipping .config/pen from the home seed: it's ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w == "skipping .local/state/pen from the home seed: it's a directory a sandbox writes");
    }

    [Fact]
    public void ADanglingLink_IsSkippedWithAWarning()
    {
        using var s = new Setup();
        s.Link("gone", Path.Combine(s.Temp.Path, "nowhere", "file"));

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("gone")));
        Assert.StartsWith("skipping gone from the home seed: ", Assert.Single(result.Warnings));
    }

    [Fact]
    public void FifosDontBlock_AndAreSkipped()
    {
        using var s = new Setup();
        MkFifo(Path.Combine(s.Seed, "pipe"));
        Directory.CreateDirectory(Path.Combine(s.Temp.Path, "shared"));
        MkFifo(Path.Combine(s.Temp.Path, "shared", "pipe"));
        s.Link("linked-pipe", Path.Combine(s.Temp.Path, "shared", "pipe"));
        s.WriteSeed("kept.md", "kept\n");

        var result = Within10s(() => s.Stage());

        Assert.False(Path.Exists(s.Staged("pipe")));
        Assert.False(Path.Exists(s.Staged("linked-pipe")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        Assert.Equal(2, result.Warnings.Count(w => w.Contains("isn't a regular file or a directory", StringComparison.Ordinal)));
    }

    [Fact]
    public void AnUnreadableRecord_MeansNoLinkIsFollowed()
    {
        using var s = new Setup();
        MkFifo(Path.Combine(s.RuntimeDir, ProjectRuntime.SandboxDirsFile));
        s.Write("shared/skill.md", "skill\n");
        s.Link("skill.md", Path.Combine(s.Temp.Path, "shared", "skill.md"));
        s.WriteSeed("kept.md", "kept\n");

        var result = Within10s(() => s.Stage());

        Assert.False(Path.Exists(s.Staged("skill.md")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        Assert.Contains("it's a symlink, and pen couldn't read", Assert.Single(result.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnreadableRecord_MeansASeedThatsALinkIsntUsed()
    {
        using var s = new Setup();
        MkFifo(Path.Combine(s.RuntimeDir, ProjectRuntime.SandboxDirsFile));
        Directory.Delete(s.Seed);
        s.Write("dotfiles/pen-home/.gitconfig", "[user]\n");
        s.Link(s.Seed, Path.Combine(s.Temp.Path, "dotfiles", "pen-home"));

        var result = Within10s(() => s.Stage());

        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("the home seed ", warning);
        Assert.Contains("isn't used: it's a symlink, and pen couldn't read", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void ARuntimeDirThatIsASymlink_MeansNoLinkIsFollowed_AndIsNamed()
    {
        using var s = new Setup();
        var other = s.Temp.Sub("work", "other");
        s.Write("work/other/planted.md", "planted\n");
        var elsewhere = s.Temp.Sub("elsewhere", "runtime");
        ProjectRuntime.WriteProjectDir(elsewhere, other);
        s.Link(s.Host.GetRuntimeDir("pen-other-4567cdef"), elsewhere);
        s.Link("k", Path.Combine(other, "planted.md"));
        s.WriteSeed("kept.md", "kept\n");

        var result = Within10s(() => s.Stage());

        Assert.False(Path.Exists(s.Staged("k")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("it's a symlink, and pen couldn't read", warning, StringComparison.Ordinal);
        Assert.Contains("pen-other-4567cdef", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnreadableRecord_MeansASeedReachedThroughALinkedConfigDirIsntUsed()
    {
        using var s = new Setup();
        MkFifo(Path.Combine(s.RuntimeDir, ProjectRuntime.SandboxDirsFile));
        s.Write("dotfiles/pen/home/.gitconfig", "[user]\n");
        Directory.Delete(s.Host.ConfigDir, recursive: true);
        s.Link(s.Host.ConfigDir, Path.Combine(s.Temp.Path, "dotfiles", "pen"));

        var result = Within10s(() => s.Stage());

        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("isn't used: it goes through a symlink, and pen couldn't read", warning,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ALinkedConfigDir_IsFollowedWhenEveryRecordIsRead()
    {
        using var s = new Setup();
        s.Write("dotfiles/pen/home/.gitconfig", "[user]\n");
        Directory.Delete(s.Host.ConfigDir, recursive: true);
        s.Link(s.Host.ConfigDir, Path.Combine(s.Temp.Path, "dotfiles", "pen"));

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Equal("[user]\n", File.ReadAllText(s.Staged(".gitconfig")));
    }

    [Fact]
    public void AListingCutOffBeforeTheFilters_Warns()
    {
        using var s = new Setup();
        for (var i = 0; i < 8; i++)
            s.WriteSeed($".claude/projects/-other{i}/notes.md", "x");
        s.WriteSeed($".claude/projects/{SeedStaging.ComputeClaudeSlug(s.Project)}/notes.md", "ours");

        var result = s.Stage(new SeedLimits(MaxBytes: 1000, MaxEntries: 4));

        Assert.Contains(result.Warnings, w => w.StartsWith("staged only part of .claude/projects: it lists more names",
            StringComparison.Ordinal));
    }

    [Fact]
    public void ARuntimeDirThatCantBeSearched_MeansNoLinkIsFollowed()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root searches any directory");
        using var s = new Setup();
        s.Write("work/repo/planted.md", "planted\n");
        s.Link("k", Path.Combine(s.Project, "planted.md"));
        s.WriteSeed("kept.md", "kept\n");
        SeedStagingResult result;
        File.SetUnixFileMode(s.RuntimeDir, UnixFileMode.None);
        try
        {
            result = Within10s(() => s.Stage());
        }
        finally
        {
            File.SetUnixFileMode(s.RuntimeDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.False(Path.Exists(s.Staged("k")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping k from the home seed: it's a symlink, and pen couldn't read ", warning);
        Assert.Contains(ProjectRuntime.ProjectDirFile, warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AStateRootThatCantBeListed_MeansNoLinkIsFollowed()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root lists any directory");
        using var s = new Setup();
        s.Write("shared/skill.md", "skill\n");
        s.Link("skill.md", Path.Combine(s.Temp.Path, "shared", "skill.md"));
        s.WriteSeed("kept.md", "kept\n");
        SeedStagingResult result;
        File.SetUnixFileMode(s.Host.StateRoot, UnixFileMode.None);
        try
        {
            result = Within10s(() => s.Stage());
        }
        finally
        {
            File.SetUnixFileMode(s.Host.StateRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.False(Path.Exists(s.Staged("skill.md")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping skill.md from the home seed: it's a symlink, and pen couldn't read ", warning);
        Assert.Contains(".local/state/pen,", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNameListing_GivesEveryNameButDotAndDotDot_UpToTheMost_WithoutFollowingLinks()
    {
        using var t = new TempDir();
        var dir = t.Sub("dir");
        File.WriteAllText(Path.Combine(dir, "file"), "x");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.CreateSymbolicLink(Path.Combine(dir, "dangling"), Path.Combine(t.Path, "nowhere"));
        File.CreateSymbolicLink(Path.Combine(dir, "to-sub"), Path.Combine(dir, "sub"));

        Assert.Equal(["dangling", "file", "sub", "to-sub"], Native.ListNames(dir, int.MaxValue)!.Order(StringComparer.Ordinal));
        Assert.Equal(2, Native.ListNames(dir, 2)!.Count);
        Assert.Empty(Native.ListNames(t.Sub("empty"), int.MaxValue)!);
        Assert.Null(Native.ListNames(Path.Combine(t.Path, "nowhere"), int.MaxValue));
        Assert.Null(Native.ListNames(Path.Combine(dir, "file"), int.MaxValue));
    }

    [Fact]
    public void ATreeDeeperThanTheCap_StopsAtTheCap_WithAWarning()
    {
        using var s = new Setup();
        var deepest = string.Join('/', Enumerable.Repeat("d", 130));
        s.WriteSeed(deepest + "/file", "x");
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        Assert.True(Directory.Exists(s.Staged(string.Join('/', Enumerable.Repeat("d", 127)))));
        Assert.False(Path.Exists(s.Staged(string.Join('/', Enumerable.Repeat("d", 128)))));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal($"skipping {string.Join('/', Enumerable.Repeat("d", 128))} from the home seed: " +
            "it's more than 128 directories deep", warning);
    }

    [Fact]
    public void StagingStopsPastTheEntryLimit_KeepingWhatsStaged()
    {
        using var s = new Setup();
        for (var i = 0; i < 10; i++)
            s.WriteSeed($"f{i}", "x");

        var result = s.Stage(new SeedLimits(MaxBytes: 1000, MaxEntries: 4));

        Assert.Equal(4, result.Files);
        Assert.Equal(4, Directory.EnumerateFileSystemEntries(s.Destination).Count());
        Assert.Equal("staged only part of the home seed: it has over 4 files and directories; link less into it",
            Assert.Single(result.Warnings));
    }

    [Fact]
    public void StagingStopsPastTheByteLimit_WithoutCopyingTheFileOverIt()
    {
        using var s = new Setup();
        s.WriteSeed("a", new string('x', 600));
        s.WriteSeed("b", new string('x', 600));
        s.WriteSeed("c", "x");

        var result = s.Stage(new SeedLimits(MaxBytes: 1000, MaxEntries: 100));

        Assert.True(File.Exists(s.Staged("a")));
        Assert.False(File.Exists(s.Staged("b")));
        Assert.False(File.Exists(s.Staged("c")));
        Assert.Equal(600, result.Bytes);
        Assert.StartsWith("staged only part of the home seed: it's over ", Assert.Single(result.Warnings));
    }

    [Fact]
    public void TheDefaultLimitsAre256MBAnd20000Entries()
    {
        Assert.Equal(256L * 1024 * 1024, SeedLimits.Default.MaxBytes);
        Assert.Equal(20_000, SeedLimits.Default.MaxEntries);
    }

    [Fact]
    public void ALargeSparseFileStopsStagingWithoutBeingRead()
    {
        using var s = new Setup();
        using (var file = File.Create(Path.Combine(s.Seed, "big")))
            file.SetLength(SeedLimits.Default.MaxBytes + 1);

        var result = s.Stage();

        Assert.False(File.Exists(s.Staged("big")));
        Assert.Equal(0, result.Bytes);
        Assert.StartsWith("staged only part of the home seed: it's over 256 MB", Assert.Single(result.Warnings));
    }

    [Fact]
    public void TheUserExecuteBitIsKept_AndEverythingIsReadable()
    {
        using var s = new Setup();
        var script = s.WriteSeed("bin/tool", "#!/bin/sh\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var plain = s.WriteSeed("bin/notes", "notes\n");
        File.SetUnixFileMode(plain, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetUnixFileMode(Path.Combine(s.Seed, "bin"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        s.Stage();

        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(s.Staged("bin/tool")) & Permissions);
        Assert.Equal((UnixFileMode)0b110_100_100, File.GetUnixFileMode(s.Staged("bin/notes")) & Permissions);
        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(s.Staged("bin")) & Permissions);
        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(s.Destination) & Permissions);
    }

    [Fact]
    public void TheRecord_GetsTheSessionsDirOnce_KeepingOthers()
    {
        using var t = new TempDir();
        var runtime = t.Sub("runtime");
        var record = Path.Combine(runtime, ProjectRuntime.SandboxDirsFile);
        File.WriteAllText(record, "/earlier/worktree\n");
        var main = t.Sub("repo");
        var project = new Project(main, "pen-repo-0123abcd", Path.Combine(main, ".git"), main);

        ProjectRuntime.RecordSandboxDirs(runtime, project, TimeProvider.System);
        ProjectRuntime.RecordSandboxDirs(runtime, project, TimeProvider.System);

        Assert.Equal(["/earlier/worktree", RecordLine(main)], File.ReadAllLines(record));
        Assert.Equal([record, record + ".lock"], Directory.EnumerateFileSystemEntries(runtime).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheRecord_GetsABareReposCommonDir_WhichIsOutsideTheWorktree()
    {
        using var t = new TempDir();
        var runtime = t.Sub("runtime");
        var bare = t.Sub("bare.git");
        var worktree = t.Sub("wt");

        ProjectRuntime.RecordSandboxDirs(runtime, new Project(worktree, "pen-wt-0123abcd", bare, worktree),
            TimeProvider.System);

        Assert.Equal([RecordLine(worktree), RecordLine(bare)],
            File.ReadAllLines(Path.Combine(runtime, ProjectRuntime.SandboxDirsFile)));
    }

    [Fact]
    public void TheRecord_GetsAWorktreesMainCheckout_AndADirAgainOnceItsReplaced()
    {
        using var t = new TempDir();
        var runtime = t.Sub("runtime");
        var main = t.Sub("repo");
        var worktree = t.Sub("wt");
        var project = new Project(worktree, "pen-repo-0123abcd", Path.Combine(main, ".git"), main);
        ProjectRuntime.RecordSandboxDirs(runtime, project, TimeProvider.System);
        var first = RecordLine(worktree);
        Directory.Move(worktree, Path.Combine(t.Path, "wt-moved"));
        Directory.CreateDirectory(worktree);

        ProjectRuntime.RecordSandboxDirs(runtime, project, TimeProvider.System);

        Assert.NotEqual(first, RecordLine(worktree));
        Assert.Equal([first, RecordLine(main), RecordLine(worktree)],
            File.ReadAllLines(Path.Combine(runtime, ProjectRuntime.SandboxDirsFile)));
    }

    [Theory]
    [InlineData("/a b/c", "/a b/c", false, 0UL, 0UL)]
    [InlineData("16777232 4521 /Users/me/repo dir", "/Users/me/repo dir", true, 16777232UL, 4521UL)]
    [InlineData("18446744073709551615 1 /x", "/x", true, ulong.MaxValue, 1UL)]
    public void ARecordLine_IsAPath_OrADeviceInodeAndPath(string line, string path, bool hasIdentity, ulong device,
        ulong inode)
    {
        var dir = ProjectRuntime.ParseRecordedDir(line);

        Assert.NotNull(dir);
        Assert.Equal(path, dir.Path);
        (ulong Device, ulong Inode)? identity = hasIdentity ? (device, inode) : null;
        Assert.Equal(identity, dir.Identity);
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("12 /x")]
    [InlineData("12 x /x")]
    [InlineData("-1 2 /x")]
    [InlineData("1 2 relative")]
    [InlineData("18446744073709551616 1 /x")]
    public void AMalformedRecordLine_IsNoDir(string line) => Assert.Null(ProjectRuntime.ParseRecordedDir(line));

    [Fact]
    public void TheTrees_AreEveryRecordedDir_EachMainCheckout_AndTheStateAndCacheRoots()
    {
        using var s = new Setup();
        var worktree = s.Temp.Sub("work", "wt");
        ProjectRuntime.RecordSandboxDirs(s.RuntimeDir, new Project(worktree, "pen-repo-0123abcd", null, s.Project),
            TimeProvider.System);

        var trees = SandboxTrees.Find(s.Host);

        Assert.True(trees.IsComplete);
        Assert.Equal([s.Host.StateRoot, s.Host.CacheRoot, s.Project, worktree], trees.Dirs);
        Assert.True(trees.Contains(Path.Combine(worktree, "not", "yet")));
        Assert.True(trees.Contains(s.Project));
        Assert.False(trees.Contains(s.Temp.Sub("work", "elsewhere")));
        Assert.False(trees.Contains(s.Seed));
    }

    [Fact]
    public void ARecordedDirThatsMoved_IsStillATree_AndLinksIntoItAreRefused()
    {
        using var s = new Setup();
        var worktree = s.Temp.Sub("work", "wt");
        s.Write("work/wt/skill.md", "planted\n");
        ProjectRuntime.RecordSandboxDirs(s.RuntimeDir, new Project(worktree, "pen-repo-0123abcd", null, s.Project),
            TimeProvider.System);
        var moved = Path.Combine(s.Temp.Path, "elsewhere", "wt");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(worktree, moved);
        s.Link("skill.md", Path.Combine(moved, "skill.md"));

        var result = s.Stage();

        Assert.True(SandboxTrees.Find(s.Host).Contains(moved));
        Assert.False(Path.Exists(s.Staged("skill.md")));
        Assert.StartsWith("skipping skill.md from the home seed: it leads into ", Assert.Single(result.Warnings));
    }

    [Fact]
    public void ASymlinkAtARecordedPath_IsntFollowed_AndTheDirItNamedIsStillATree()
    {
        using var s = new Setup();
        var nested = s.Temp.Sub("work", "outer", "nested");
        var shared = s.Temp.Sub("shared");
        ProjectRuntime.RecordSandboxDirs(s.RuntimeDir, new Project(nested, "pen-repo-0123abcd", null, s.Project),
            TimeProvider.System);
        var moved = Path.Combine(s.Temp.Path, "work", "nested-moved");
        Directory.Move(nested, moved);
        // What a sandbox in an enclosing repo could do: put a symlink at the recorded path.
        s.Link(nested, shared);

        var trees = SandboxTrees.Find(s.Host);

        Assert.False(trees.Contains(shared));
        Assert.True(trees.Contains(moved));
    }

    [Fact]
    public void ASymlinkOnTheWayToARecordedPath_IsntFollowed_AndTheDirItNamedIsStillATree()
    {
        using var s = new Setup();
        var nested = s.Temp.Sub("work", "outer", "nested");
        ProjectRuntime.RecordSandboxDirs(s.RuntimeDir, new Project(nested, "pen-repo-0123abcd", null, s.Project),
            TimeProvider.System);
        var moved = Path.Combine(s.Temp.Path, "work", "outer-moved");
        Directory.Move(Path.Combine(s.Temp.Path, "work", "outer"), moved);
        var shared = s.Temp.Sub("shared");
        var elsewhere = s.Temp.Sub("shared", "nested");
        // What a sandbox in an enclosing repo could do: put a symlink at a directory on the way to the recorded path.
        s.Link(Path.Combine(s.Temp.Path, "work", "outer"), shared);

        var trees = SandboxTrees.Find(s.Host);

        Assert.True(trees.IsComplete);
        Assert.False(trees.Contains(elsewhere));
        Assert.True(trees.Contains(Path.Combine(moved, "nested")));
    }

    [Fact]
    public void ARecordLineWithoutAnIdentity_MatchesByPath_AndAMalformedOneIsPassedOver()
    {
        using var s = new Setup();
        var worktree = s.Temp.Sub("work", "old");
        File.WriteAllText(Path.Combine(s.RuntimeDir, ProjectRuntime.SandboxDirsFile), $"{worktree}\ngarbage\n1 x /y\n");

        var trees = SandboxTrees.Find(s.Host);

        Assert.True(trees.IsComplete);
        Assert.Equal([s.Host.StateRoot, s.Host.CacheRoot, s.Project, worktree], trees.Dirs);
        Assert.True(trees.Contains(worktree));
    }

    /// <summary>The sandbox-dirs line for <paramref name="dir"/> as it is now.</summary>
    private static string RecordLine(string dir)
    {
        var status = Native.Stat(dir, follow: false);
        Assert.NotNull(status);
        return $"{status.Value.Device} {status.Value.Inode} {dir}";
    }

    private static void MkFifo(string path)
    {
        var r = Process.RunAndCaptureText(new ProcessStartInfo("mkfifo", [path]) { RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.Equal(0, r.ExitStatus.ExitCode);
    }

    /// <summary>Fails instead of hanging the suite if staging blocks (opening a FIFO, say, or following a loop).</summary>
    private static T Within10s<T>(Func<T> f)
    {
        var task = Task.Factory.StartNew(f, TaskCreationOptions.LongRunning);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "staging blocked or didn't end");
        return task.Result;
    }
}

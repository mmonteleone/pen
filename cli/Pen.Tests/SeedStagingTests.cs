using Pen.Homes;

namespace Pen.Tests;

/// <summary>
/// The home seed is staged into a directory of its own: links are followed, except into a directory a sandbox writes
/// (or through a symlink in one) and into ~/.config/pen outside the seed; FIFOs are never opened; what no sandbox
/// home inherits is absent, as are the seed's .claude.json and .claude/projects; loops end; it stops at its limits;
/// the user execute bit is kept; and what couldn't be staged in full is unknown in the layer, never absent.
/// </summary>
public class SeedStagingTests
{
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;

    [Fact]
    public void ALinkedDirectoryIsCopied_AsRealFilesAndDirectories()
    {
        using var s = new StagingSetup();
        var skills = s.Temp.Sub("shared", "skills");
        s.Write("shared/skills/review/SKILL.md", "review\n");
        s.Link(".claude/skills", skills);

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
        Assert.Equal(HomeLayer.Seed, result.Layer);
        Assert.False(result.SecretsCaution);
        Assert.Equal("review\n", File.ReadAllText(s.Staged(".claude/skills/review/SKILL.md")));
        Assert.False(PathChecks.IsLink(s.Staged(".claude/skills")));
        Assert.True(Directory.Exists(s.Staged(".claude/skills/review")));
        Assert.Equal(1, result.Files);
        Assert.Equal(7, result.Bytes);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal([".claude/skills/review/SKILL.md"], layer.Files.Keys);
        Assert.Empty(layer.Unknown);
    }

    [Fact]
    public void AMissingSeed_StagesAnEmptyLayer_WithoutWarnings()
    {
        using var s = new StagingSetup();
        Directory.Delete(s.Seed);

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        var layer = result.ReadLayer().Snapshot;
        Assert.Empty(layer.Files);
        Assert.Empty(layer.Unknown);
    }

    [Fact]
    public void AMissingConfigDir_IsAMissingSeed()
    {
        using var s = new StagingSetup();
        Directory.Delete(s.Host.ConfigDir, recursive: true);

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
    }

    /// <summary>A seed that's a dangling link isn't confirmed missing: the whole layer is unknown, never empty.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASeedThatsADanglingLink_OrIsReachedThroughOne_IsUnknownAsAWhole(bool linkedConfigDir)
    {
        using var s = new StagingSetup();
        Directory.Delete(s.Seed);
        if (linkedConfigDir)
        {
            Directory.Delete(s.Host.ConfigDir, recursive: true);
            s.Link(s.Host.ConfigDir, Path.Combine(s.Temp.Path, "nowhere"));
        }
        else
        {
            s.Link(s.Seed, Path.Combine(s.Temp.Path, "nowhere"));
        }

        var result = s.Stage();

        Assert.Equal(SourceProblem.UnsafeLink, Assert.Single(result.Problems, pair => pair.Key == HomePath.Root).Value);
        Assert.StartsWith("the home seed ", Assert.Single(result.Warnings));
        var layer = result.ReadLayer().Snapshot;
        Assert.True(layer.TryFindUnknown(".bashrc", out _, out var problem));
        Assert.Equal(SourceProblem.UnsafeLink, problem);
    }

    /// <summary>What no sandbox home inherits is absent from the seed, by path, in a linked directory too.</summary>
    [Fact]
    public void ExcludedPaths_AreAbsent_InTheSeedAndALinkedDirectory()
    {
        using var s = new StagingSetup();
        var creds = s.Write("secrets/creds.json", "token");
        s.Link(".claude/.credentials.json", creds);
        s.Link(".pi/agent/auth.json", creds);
        s.Write("shared/codex/auth.json", "token");
        s.Write("shared/codex/config.toml", "model = \"x\"\n");
        s.Link(".codex", Path.Combine(s.Temp.Path, "shared", "codex"));
        s.WriteSeed(".local/share/opencode/auth.json", "token");
        s.WriteSeed(".docker/config.json", "{}");
        s.WriteSeed(".ssh/config", "Host x\n");
        s.WriteSeed(".config/gh/hosts.yml", "token");
        s.WriteSeed(".config/other/settings.toml", "kept\n");
        s.WriteSeed(".netrc", "password");
        s.WriteSeed(".aws/credentials", "key");
        s.WriteSeed(".gnupg/secring.gpg", "key");
        s.WriteSeed(".SSH/id_ed25519", "key");
        s.WriteSeed(".claude/CLAUDE.md", "notes\n");

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal([".claude/CLAUDE.md", ".codex/config.toml", ".config/other/settings.toml"],
            layer.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(layer.Unknown);
    }

    /// <summary>
    /// A link in the seed to what's excluded in the home, or another name for it, is absent too, with a warning: the
    /// exclusions hold for what a path is, not only how it's spelled.
    /// </summary>
    [Fact]
    public void LinksAndHardLinksToExcludedPathsInTheHome_AreAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        var key = s.WriteHome(".ssh/id_ed25519", "private key");
        var netrc = s.WriteHome(".netrc", "password");
        var gh = s.WriteHome(".config/gh/hosts.yml", "token");
        s.Link("key", key);
        s.Link("ssh", Path.GetDirectoryName(key)!);
        s.Link("gh.yml", gh);
        File.CreateSymbolicLink(Path.Combine(s.Seed, "relative"), "../../../.netrc");
        StagingSetup.HardLink(netrc, Path.Combine(s.Seed, "netrc-copy"));
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        Assert.Empty(result.Problems);
        Assert.Equal(["kept.md"], result.ReadLayer().Snapshot.Files.Keys);
        Assert.Equal(5, result.Warnings.Count);
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping key from the home seed: it leads to ", StringComparison.Ordinal)
            && w.Contains("~/.ssh/ holds SSH keys", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping ssh from the home seed: it leads to ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping gh.yml from the home seed: ", StringComparison.Ordinal)
            && w.Contains("~/.config/gh/", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping relative from the home seed: ", StringComparison.Ordinal)
            && w.Contains("~/.netrc holds passwords", StringComparison.Ordinal));
        Assert.Contains("skipping netrc-copy from the home seed: it's ~/.netrc by another name, which holds passwords",
            result.Warnings);
    }

    /// <summary>On a file system that folds case, a link to ~/.SSH is a link to ~/.ssh.</summary>
    [Fact]
    public void ALinkToAnotherCaseOfAnExcludedPath_IsAbsent_WhereTheFileSystemFoldsCase()
    {
        using var s = new StagingSetup();
        Assert.SkipUnless(s.FoldsCase(), "the file system doesn't fold case");
        s.WriteHome(".ssh/id_ed25519", "private key");
        s.Link("key", Path.Combine(s.Host.Home, ".SSH", "id_ed25519"));
        s.Link("ssh", Path.Combine(s.Host.Home, ".Ssh"));

        var result = s.Stage();

        Assert.Empty(result.Problems);
        Assert.Empty(result.ReadLayer().Snapshot.Files);
        Assert.Equal(2, result.Warnings.Count);
        Assert.All(result.Warnings, w => Assert.Contains("~/.ssh/ holds SSH keys", w, StringComparison.Ordinal));
    }

    /// <summary>
    /// No .git is staged, whether a directory, a file or a link, in any case, in the seed or a linked directory; one
    /// warning names the first and counts the rest, and everything else is staged.
    /// </summary>
    [Fact]
    public void GitEntriesAreSkipped_AtAnyDepth_InAnyCase_AndOfAnyType_WithOneWarning()
    {
        using var s = new StagingSetup();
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
        Assert.Empty(result.Problems);
    }

    /// <summary>A link that leads into a repo's .git is absent too, whatever its own name.</summary>
    [Fact]
    public void ALinkIntoAGitDir_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        s.Write("shared/repo/.git/config", "[remote \"origin\"]\n\turl = https://token@example.invalid/x\n");
        s.Link("repo-config", Path.Combine(s.Temp.Path, "shared", "repo", ".git", "config"));

        var result = s.Stage();

        Assert.Empty(result.Problems);
        Assert.False(Path.Exists(s.Staged("repo-config")));
        Assert.StartsWith("skipping repo-config from the home seed: it leads to ", Assert.Single(result.Warnings));
    }

    /// <summary>A lone .git is named without a count, and what's in it doesn't count towards the limits.</summary>
    [Fact]
    public void ALoneGitEntry_IsNamedAlone_AndItsContentsDontCountTowardsTheLimits()
    {
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
        s.WriteSeed(".git/HEAD", "ref: refs/heads/main\n");
        for (var i = 0; i < 22; i++)
            s.Link($"gone{i:00}", Path.Combine(s.Temp.Path, "nowhere", "file"));

        var result = s.Stage();

        Assert.Equal(22, result.Warnings.Count);
        Assert.Equal(
            "skipping .git from the home seed: a repo's .git never reaches a sandbox home", result.Warnings[0]);
        Assert.All(result.Warnings.Skip(1).Take(20), w => Assert.StartsWith("skipping gone", w));
        Assert.Equal("… and 2 more about the home seed", result.Warnings[^1]);
        Assert.Equal(22, result.Problems.Count);
    }

    /// <summary>
    /// The seed's .claude.json is absent, so a lower layer shows through, with a warning that its MCP server map no
    /// longer applies.
    /// </summary>
    [Fact]
    public void TheSeedsClaudeJson_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        s.WriteSeed(".claude.json", "{\"mcpServers\": {}}");
        s.WriteSeed(".claude/CLAUDE.md", "notes\n");

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged(".claude.json")));
        Assert.Empty(result.Problems);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal([".claude/CLAUDE.md"], layer.Files.Keys);
        Assert.False(layer.TryFindUnknown(".claude.json", out _, out _));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("skipping .claude.json from the home seed: Pen no longer applies its MCP server map; to keep " +
            "those servers, copy them into the .claude.json in each sandbox home (pen home shows where)", warning);
    }

    /// <summary>
    /// The seed's .claude/projects is absent with a warning, as a directory, through a link, or below a linked .claude,
    /// and isn't even listed: one that can't be read warns of nothing else.
    /// </summary>
    [Theory]
    [InlineData("dir")]
    [InlineData("linked")]
    [InlineData("linked-parent")]
    public void TheSeedsClaudeProjects_IsAbsent_WithAWarning_BeforeItsListed(string shape)
    {
        using var s = new StagingSetup();
        var claude = shape == "linked-parent" ? s.Temp.Sub("shared", "claude") : Path.Combine(s.Seed, ".claude");
        if (shape == "linked-parent")
            s.Link(".claude", claude);
        var projects = shape == "linked" ? s.Temp.Sub("shared", "projects") : Path.Combine(claude, "projects");
        if (shape == "linked")
            s.Link(".claude/projects", projects);
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(projects, "-work-repo", "memory", "MEMORY.md")),
            "memory\n");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(claude, "CLAUDE.md")), "notes\n");
        File.SetUnixFileMode(projects, UnixFileMode.None);

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged(".claude/projects")));
        Assert.Empty(result.Problems);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal([".claude/CLAUDE.md"], layer.Files.Keys);
        Assert.False(layer.TryFindUnknown(".claude/projects/-work-repo/memory/MEMORY.md", out _, out _));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping .claude/projects from the home seed: copying it would share every project's " +
            "memory with every repo", warning);
    }

    [Fact]
    public void LoopsEnd_WithAWarningForEach_AndAreUnknown()
    {
        using var s = new StagingSetup();
        s.WriteSeed("a/file", "x");
        s.Link("a/up", "..");
        s.Link("self", "self");
        s.Link("ping", "pong");
        s.Link("pong", "ping");
        s.Write("shared/loop/file", "y");
        s.Link(Path.Combine(s.Temp.Path, "shared", "loop", "back"), Path.Combine(s.Temp.Path, "shared"));
        s.Link("loop", Path.Combine(s.Temp.Path, "shared", "loop"));

        var result = StagingSetup.Within10s(() => s.Stage());

        Assert.Equal("x", File.ReadAllText(s.Staged("a/file")));
        Assert.Equal("y", File.ReadAllText(s.Staged("loop/file")));
        Assert.True(Directory.Exists(s.Staged("loop/back")));
        Assert.False(Path.Exists(s.Staged("loop/back/loop")));
        Assert.False(Path.Exists(s.Staged("a/up")));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping a/up from the home seed: it leads back", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping loop/back/loop from the home seed: it leads back", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping self from the home seed: it goes through more than 40 symlinks",
                StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping ping from the home seed: it goes through more than 40", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping pong from the home seed: it goes through more than 40", StringComparison.Ordinal));
        foreach (var path in new[] { "a/up", "loop/back/loop", "self", "ping", "pong" })
            Assert.Equal(SourceProblem.UnsafeLink, result.Problems[path]);
    }

    [Fact]
    public void ALinkIntoTheProject_IsRefused_WithAWarning_AndIsUnknown()
    {
        using var s = new StagingSetup();
        var notes = s.Write("work/repo/notes.md", "agent-written\n");
        s.Link("x.md", notes);
        s.Link("project", s.Project);
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("x.md")));
        Assert.False(Path.Exists(s.Staged("project")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping x.md from the home seed: it leads into ", StringComparison.Ordinal)
            && w.Contains("which a sandbox writes", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping project from the home seed: it leads into ", StringComparison.Ordinal));
        Assert.Equal(SourceProblem.UnsafeLink, result.Problems["x.md"]);
        Assert.Equal(SourceProblem.UnsafeLink, result.Problems["project"]);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal(["kept.md"], layer.Files.Keys);
        Assert.True(layer.TryFindUnknown("x.md", out _, out _));
    }

    [Fact]
    public void ALinkIntoAnotherRecordedSandboxDir_IsRefused()
    {
        using var s = new StagingSetup();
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
        Assert.Single(result.Warnings, w =>
            w.StartsWith("skipping skill.md from the home seed: it leads into ", StringComparison.Ordinal));
    }

    [Fact]
    public void LinksIntoTheStateAndCacheRootsAndASandboxHome_AreRefused()
    {
        using var s = new StagingSetup();
        var home = s.Host.GetSandboxHomeDir("pen-repo-0123abcd");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(home, ".bashrc")), "agent-written");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(s.Host.NuGetCacheDir, "p", "x.nupkg")), "pkg");
        s.Link("bashrc", Path.Combine(home, ".bashrc"));
        s.Link("pkg", Path.Combine(s.Host.NuGetCacheDir, "p", "x.nupkg"));
        s.Link("state", s.Host.StateRoot);

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("bashrc")));
        Assert.False(Path.Exists(s.Staged("pkg")));
        Assert.False(Path.Exists(s.Staged("state")));
        Assert.Equal(3, result.Warnings.Count);
        Assert.Equal(3, result.Problems.Count);
    }

    [Fact]
    public void ALinkThroughASymlinkInsideASandboxDir_IsRefused_EvenWhenItsTargetIsOutside()
    {
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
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
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping skills/planted.md from the home seed:", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w == "skipping work/repo from the home seed: it's a directory a sandbox writes");
        Assert.Equal(SourceProblem.Unreadable, result.Problems["work/repo"]);
    }

    [Fact]
    public void LinksIntoTheConfigDirOutsideTheSeed_AreRefused_AndLinksWithinTheSeedAreFollowed()
    {
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
        Directory.Delete(s.Seed);
        s.Write("dotfiles/pen-home/.gitconfig", "[user]\n");
        s.Link(s.Seed, Path.Combine(s.Temp.Path, "dotfiles", "pen-home"));

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Equal("[user]\n", File.ReadAllText(s.Staged(".gitconfig")));
    }

    /// <summary>A seed that's a link to an excluded directory, or into one, is left out whole, with a warning, as a
    /// selection of it would be: nothing in it is staged, and the layer is empty rather than unknown.</summary>
    [Theory]
    [InlineData(".ssh", "id_ed25519", "~/.ssh/ holds SSH keys")]
    [InlineData(".aws", "credentials", "~/.aws/ holds AWS credentials")]
    [InlineData(".gnupg/private-keys-v1.d", "key", "~/.gnupg/ holds GnuPG keys")]
    public void ASeedThatsALinkToOrIntoAnExcludedDirectory_IsntUsed_AndIsAbsent(string dir, string file,
        string reason)
    {
        using var s = new StagingSetup();
        s.WriteHome($"{dir}/{file}", "secret");
        Directory.Delete(s.Seed);
        s.Link(s.Seed, Path.Combine(s.Host.Home, dir));

        var result = s.Stage();

        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        Assert.Empty(result.Problems);
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("the home seed ", warning);
        Assert.Contains($"{reason}, so Pen never copies it into a sandbox home", warning, StringComparison.Ordinal);
        Assert.Empty(result.ReadLayer().Snapshot.Unknown);
    }

    /// <summary>A seed reached through a linked config dir that leads to a directory without one is missing, not a
    /// broken link: nothing is unknown, and nothing warns.</summary>
    [Fact]
    public void ASeedMissingBelowALinkedConfigDir_IsAMissingSeed()
    {
        using var s = new StagingSetup();
        Directory.Delete(s.Host.ConfigDir, recursive: true);
        s.Write("dotfiles/pen/config.toml", "");
        s.Link(s.Host.ConfigDir, Path.Combine(s.Temp.Path, "dotfiles", "pen"));

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
        Assert.Empty(result.ReadLayer().Snapshot.Unknown);
    }

    /// <summary>A link in the seed into a directory inside an excluded one is absent, with a warning.</summary>
    [Fact]
    public void ALinkIntoADirectoryInsideAnExcludedOne_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        s.WriteHome(".gnupg/sub/key", "key");
        s.Link("gpg", Path.Combine(s.Host.Home, ".gnupg", "sub") + "/");
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        Assert.Empty(result.Problems);
        Assert.Equal(["kept.md"], result.ReadLayer().Snapshot.Files.Keys);
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping gpg from the home seed: it leads to ", warning);
        Assert.Contains("~/.gnupg/ holds GnuPG keys", warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// An excluded file in a directory a link leads to is left out by its path too, not only by what was there as
    /// staging began: one Codex replaces by a rename while the seed is staged isn't copied.
    /// </summary>
    [Fact]
    public void AnExcludedFileReplacedWhileStaging_InALinkedDirectory_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        var auth = s.WriteHome(".codex/auth.json", "old token");
        s.WriteHome(".codex/config.toml", "model = \"x\"\n");
        s.Link("cx", Path.GetDirectoryName(auth)!);
        s.WriteSeed("a.md", "a\n");

        var result = s.Stage(opened: relative =>
        {
            if (relative != "a.md")
                return;
            var replacement = s.WriteHome(".codex/auth.json.tmp", "new token");
            File.Move(replacement, auth, overwrite: true);
        });

        Assert.Empty(result.Problems);
        Assert.Equal(["a.md", "cx/config.toml"],
            result.ReadLayer().Snapshot.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("skipping cx/auth.json from the home seed: it's ~/.codex/auth.json by another name, which " +
            "holds Codex's login", Assert.Single(result.Warnings));
    }

    /// <summary>
    /// An excluded file replaced while staging runs is left out where the directory holding it is reached by another
    /// spelling: a seed link to where a stow-style ~/.codex link leads.
    /// </summary>
    [Fact]
    public void AnExcludedFileReplacedWhileStaging_ReachedWhereItsLinkedDirectoryLeads_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        var codex = Path.Combine(s.Host.Home, "dotfiles", "codex");
        var auth = s.WriteHome("dotfiles/codex/auth.json", "old token");
        s.WriteHome("dotfiles/codex/config.toml", "model = \"x\"\n");
        s.LinkHome(".codex", "dotfiles/codex");
        s.Link("cx", codex);
        s.WriteSeed("a.md", "a\n");

        var result = s.Stage(opened: relative => ReplaceOnce(relative, "a.md", auth, "new token"));

        Assert.Empty(result.Problems);
        Assert.Equal(["a.md", "cx/config.toml"],
            result.ReadLayer().Snapshot.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("skipping cx/auth.json from the home seed: it's ~/.codex/auth.json by another name, which " +
            "holds Codex's login", Assert.Single(result.Warnings));
    }

    /// <summary>
    /// An excluded file is left out by its real path where the directory holding it was made after staging began, so
    /// nothing recorded that directory: a seed link to ~/.codex, made while the seed is staged.
    /// </summary>
    [Fact]
    public void AnExcludedFileInADirectoryMadeWhileStaging_ReachedThroughALink_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        var codex = Path.Combine(s.Host.Home, ".codex");
        s.Link("cx", codex);
        s.WriteSeed("a.md", "a\n");

        var result = s.Stage(opened: relative =>
        {
            if (relative != "a.md")
                return;
            s.WriteHome(".codex/auth.json", "token");
            s.WriteHome(".codex/config.toml", "model = \"x\"\n");
        });

        Assert.Empty(result.Problems);
        Assert.Equal(["a.md", "cx/config.toml"],
            result.ReadLayer().Snapshot.Files.Keys.Order(StringComparer.Ordinal));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping cx/auth.json from the home seed: it's ", warning);
        Assert.EndsWith("~/.codex/auth.json holds Codex's login, so Pen never copies it into a sandbox home", warning);
    }

    /// <summary>
    /// A seed link to an excluded file replaced while staging runs is absent where it reaches the file by another
    /// spelling of the directory that holds it.
    /// </summary>
    [Fact]
    public void ALinkToAnExcludedFileReplacedWhileStaging_ByAnotherSpellingOfItsDirectory_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        var auth = s.WriteHome("dotfiles/codex/auth.json", "old token");
        s.LinkHome(".codex", "dotfiles/codex");
        s.Link("token", auth);
        s.WriteSeed("a.md", "a\n");

        var result = s.Stage(opened: relative => ReplaceOnce(relative, "a.md", auth, "new token"));

        Assert.Empty(result.Problems);
        Assert.Equal(["a.md"], result.ReadLayer().Snapshot.Files.Keys);
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping token from the home seed: it leads to ", warning);
        Assert.EndsWith("~/.codex/auth.json holds Codex's login, so Pen never copies it into a sandbox home", warning);
    }

    /// <summary>
    /// An excluded file replaced while staging runs is left out where a link reaches the home through macOS's
    /// firmlink spelling, /System/Volumes/Data, which only that volume layout has.
    /// </summary>
    [Fact]
    public void AnExcludedFileReplacedWhileStaging_ReachedThroughTheFirmlinkSpelling_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        var auth = s.WriteHome(".codex/auth.json", "old token");
        s.WriteHome(".codex/config.toml", "model = \"x\"\n");
        var codex = Path.GetDirectoryName(auth)!;
        var firmlinked = "/System/Volumes/Data" + codex;
        Assert.SkipUnless(OperatingSystem.IsMacOS() && Native.Stat(firmlinked, follow: true) is { } there
            && Native.Stat(codex, follow: true) is { } real && there.Device == real.Device && there.Inode == real.Inode,
            "the temp dir isn't reached through /System/Volumes/Data here");
        s.Link("cx", firmlinked);
        s.WriteSeed("a.md", "a\n");

        var result = s.Stage(opened: relative => ReplaceOnce(relative, "a.md", auth, "new token"));

        Assert.Empty(result.Problems);
        Assert.Equal(["a.md", "cx/config.toml"],
            result.ReadLayer().Snapshot.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("skipping cx/auth.json from the home seed: it's ~/.codex/auth.json by another name, which " +
            "holds Codex's login", Assert.Single(result.Warnings));
    }

    /// <summary>
    /// A seed link to where ~/.ssh links is absent: the directory there is what was at an excluded path, whatever
    /// it's named.
    /// </summary>
    [Fact]
    public void ALinkToWhereAnExcludedPathLinks_IsAbsent_WithAWarning()
    {
        using var s = new StagingSetup();
        s.WriteHome("dotfiles/ssh/id_ed25519", "private key");
        s.LinkHome(".ssh", "dotfiles/ssh");
        s.Link("keys", Path.Combine(s.Host.Home, "dotfiles", "ssh"));
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        Assert.Empty(result.Problems);
        Assert.Equal(["kept.md"], result.ReadLayer().Snapshot.Files.Keys);
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping keys from the home seed: it leads to ", warning);
        Assert.EndsWith("~/.ssh/ holds SSH keys, so Pen never copies it into a sandbox home", warning);
    }

    /// <summary>
    /// An entry no home path can name is left out with a warning that says why: a name that isn't UTF-8, or a path
    /// longer than a home path can be (which links into other directories can make while each real path stays short).
    /// </summary>
    [Theory]
    [InlineData("bad\uFFFDname", "bad\uFFFDname", "its name isn't valid UTF-8")]
    [InlineData("n", "long", "its path in the sandbox home is over 4,096 characters long")]
    [InlineData("n", "max", null)]
    public void AnEntryNoHomePathCanName_IsWarnedAboutWithItsReason(string name, string relative, string? reason)
    {
        relative = relative switch
        {
            "long" => new string('d', HomePath.MaxLength - 1) + "/n",
            "max" => new string('d', HomePath.MaxLength - 2) + "/n",
            _ => relative,
        };

        Assert.Equal(reason, SeedStaging.FindNameProblem(name, relative));
    }

    /// <summary>An instance stages one source: a second staging throws rather than reuse what the first found.
    /// </summary>
    [Fact]
    public void ASecondStagingWithOneInstance_Throws()
    {
        using var s = new StagingSetup();
        s.WriteSeed("a.md", "a\n");
        var staging = s.NewStaging();
        staging.StageSeed(s.NewDestination(HomeLayer.Seed));

        Assert.Throws<InvalidOperationException>(() => staging.StageSeed(s.NewDestination(HomeLayer.Seed)));
        Assert.Throws<InvalidOperationException>(() =>
            staging.StageInherited(StagingSetup.Select(".bashrc"), s.NewDestination(HomeLayer.Inherited)));
    }

    /// <summary>Replaces <paramref name="path"/> by a rename, once, as <paramref name="trigger"/> is opened.</summary>
    internal static void ReplaceOnce(string relative, string trigger, string path, string text)
    {
        if (relative != trigger)
            return;
        var replacement = path + ".tmp";
        File.WriteAllText(replacement, text);
        File.Move(replacement, path, overwrite: true);
    }

    /// <summary>A file written between its first look and the end of its copy is unknown, and isn't staged.</summary>
    [Fact]
    public void AFileWrittenWhileItsCopied_IsUnknown_AndIsntStaged()
    {
        using var s = new StagingSetup();
        var notes = s.WriteSeed("notes.md", "old\n");
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage(opened: relative =>
        {
            if (relative == "notes.md")
                File.AppendAllText(notes, "new\n");
        });

        Assert.False(Path.Exists(s.Staged("notes.md")));
        Assert.Equal(SourceProblem.ChangedDuringCopy, Assert.Single(result.Problems, p => p.Key == "notes.md").Value);
        Assert.Equal("skipping notes.md from the home seed: it changed while Pen was copying it",
            Assert.Single(result.Warnings));
        Assert.Equal(["kept.md"], result.ReadLayer().Snapshot.Files.Keys);
    }

    [Theory]
    [InlineData(".", "it links into")]
    [InlineData("pen-home-elsewhere", "it links into")]
    [InlineData("../../.local/state/pen", "which a sandbox writes")]
    [InlineData("/", "it leads to /")]
    public void ASeedThatsALinkIntoTheConfigDirOrASandboxDirOrToTheRoot_IsUnknownAsAWhole(string target,
        string reason)
    {
        using var s = new StagingSetup();
        File.WriteAllText(s.Host.UserConfigPath, "secret");
        Directory.CreateDirectory(Path.Combine(s.Host.ConfigDir, "pen-home-elsewhere"));
        Directory.Delete(s.Seed);
        s.Link(s.Seed, target);

        var result = s.Stage();

        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("the home seed ", warning);
        Assert.Contains(reason, warning, StringComparison.Ordinal);
        Assert.Equal(SourceProblem.UnsafeLink, result.Problems[HomePath.Root]);
    }

    [Theory]
    [InlineData("", ".config/pen/config.toml")]
    [InlineData(".config", "pen/config.toml")]
    public void ASeedLinkedToADirHoldingTheConfigDir_DoesntFollowALinkIntoIt(string seedTarget, string linkTarget)
    {
        using var s = new StagingSetup();
        File.WriteAllText(s.Host.UserConfigPath, "[env]\nGH_TOKEN = \"secret\"\n");
        Directory.Delete(s.Seed);
        s.Link(s.Seed, Path.Combine(s.Host.Home, seedTarget));
        // In the seed, as the seed is the dir its link leads to.
        s.Link(Path.Combine(s.Host.Home, seedTarget, "token.toml"), linkTarget);

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("token.toml")));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping token.toml from the home seed: it leads into ", StringComparison.Ordinal)
            && w.EndsWith("which holds your config", StringComparison.Ordinal));
    }

    [Fact]
    public void ASeedThatHoldsTheConfigDir_DoesntStageIt_NorPensStateOrTheHomesKeys()
    {
        using var s = new StagingSetup();
        File.WriteAllText(s.Host.UserConfigPath, "secret");
        s.WriteHome("notes.md", "notes\n");
        s.WriteHome(".ssh/id_ed25519", "private key");
        Directory.Delete(s.Seed);
        s.Link(s.Seed, s.Host.Home);

        var result = s.Stage();

        Assert.Equal("notes\n", File.ReadAllText(s.Staged("notes.md")));
        Assert.False(Path.Exists(s.Staged(".config/pen")));
        Assert.False(Path.Exists(s.Staged(".local/state/pen")));
        Assert.False(Path.Exists(s.Staged(".ssh")));
        Assert.Empty(result.Problems);
    }

    [Fact]
    public void ADanglingLink_IsSkippedWithAWarning_AndIsUnknown()
    {
        using var s = new StagingSetup();
        s.Link("gone", Path.Combine(s.Temp.Path, "nowhere", "file"));

        var result = s.Stage();

        Assert.False(Path.Exists(s.Staged("gone")));
        Assert.StartsWith("skipping gone from the home seed: ", Assert.Single(result.Warnings));
        Assert.Equal(SourceProblem.UnsafeLink, result.Problems["gone"]);
        Assert.True(result.ReadLayer().Snapshot.TryFindUnknown("gone", out _, out _));
    }

    [Fact]
    public void AFileThatCantBeRead_IsUnknown_AndItsSiblingsAreStaged()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root reads any file");
        using var s = new StagingSetup();
        File.SetUnixFileMode(s.WriteSeed("secret.md", "x"), UnixFileMode.None);
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        Assert.Equal(SourceProblem.Unreadable, result.Problems["secret.md"]);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal(["kept.md"], layer.Files.Keys);
        Assert.True(layer.TryFindUnknown("secret.md", out _, out var problem));
        Assert.Equal(SourceProblem.Unreadable, problem);
    }

    [Fact]
    public void ADirectoryThatCantBeListed_HasItsSubtreeUnknown()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root lists any directory");
        using var s = new StagingSetup();
        s.WriteSeed("skills/review/SKILL.md", "review\n");
        s.WriteSeed("kept.md", "kept\n");
        File.SetUnixFileMode(Path.Combine(s.Seed, "skills"), UnixFileMode.None);

        var result = s.Stage();

        Assert.Equal(SourceProblem.IncompleteListing, result.Problems["skills"]);
        var layer = result.ReadLayer().Snapshot;
        Assert.Contains("skills", layer.Directories);
        Assert.True(layer.TryFindUnknown("skills/review/SKILL.md", out var root, out var problem));
        Assert.Equal(("skills", SourceProblem.IncompleteListing), (root, problem));
        Assert.Equal(["kept.md"], layer.Files.Keys);
    }

    [Fact]
    public void FifosDontBlock_AndAreUnknown()
    {
        using var s = new StagingSetup();
        StagingSetup.MkFifo(Path.Combine(s.Seed, "pipe"));
        Directory.CreateDirectory(Path.Combine(s.Temp.Path, "shared"));
        StagingSetup.MkFifo(Path.Combine(s.Temp.Path, "shared", "pipe"));
        s.Link("linked-pipe", Path.Combine(s.Temp.Path, "shared", "pipe"));
        s.WriteSeed("kept.md", "kept\n");

        var result = StagingSetup.Within10s(() => s.Stage());

        Assert.False(Path.Exists(s.Staged("pipe")));
        Assert.False(Path.Exists(s.Staged("linked-pipe")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        Assert.Equal(2,
            result.Warnings.Count(w => w.Contains("isn't a regular file or a directory", StringComparison.Ordinal)));
        Assert.Equal(SourceProblem.Unreadable, result.Problems["pipe"]);
        Assert.Equal(SourceProblem.Unreadable, result.Problems["linked-pipe"]);
    }

    /// <summary>Two names that are one where a file system folds names are both unknown, never one for the other.
    /// </summary>
    [Fact]
    public void NamesThatFoldToOne_AreBothUnknown_WhereTheFileSystemKeepsThemApart()
    {
        using var s = new StagingSetup();
        Assert.SkipWhen(s.FoldsCase(), "the file system folds case, so it can't hold both names");
        s.WriteSeed("Notes.md", "upper\n");
        s.WriteSeed("notes.md", "lower\n");
        s.WriteSeed("stra\u00dfe.md", "sharp s\n");
        s.WriteSeed("strasse.md", "ss\n");
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        foreach (var name in new[] { "Notes.md", "notes.md", "stra\u00dfe.md", "strasse.md" })
            Assert.Equal(SourceProblem.Collision, result.Problems[name]);
        Assert.Equal(["kept.md"], result.ReadLayer().Snapshot.Files.Keys);
        Assert.Equal(4, result.Warnings.Count);
    }

    [Theory]
    [InlineData(new[] { "Notes.md", "notes.md", "kept.md" }, new[] { "Notes.md", "notes.md" })]
    [InlineData(new[] { "stra\u00dfe", "STRASSE", "other" }, new[] { "stra\u00dfe", "STRASSE" })]
    [InlineData(new[] { "\ufb01le", "FILE", "fil" }, new[] { "\ufb01le", "FILE" })]
    [InlineData(new[] { "a", "b", "c" }, new string[0])]
    public void FindCollisions_FoldsCaseAndFullFoldings(string[] names, string[] colliding) =>
        Assert.Equal(colliding.Order(StringComparer.Ordinal),
            SeedStaging.FindCollisions(names).Order(StringComparer.Ordinal));

    [Fact]
    public void FindCollisions_FoldsUnicodeNormalization_OnMacOS()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Pen normalizes names to form C only on macOS");
        Assert.Equal(["Cafe\u0301", "caf\u00e9"],
            SeedStaging.FindCollisions(["caf\u00e9", "Cafe\u0301", "cafe"]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnUnreadableRecord_MeansNoLinkIsFollowed()
    {
        using var s = new StagingSetup();
        StagingSetup.MkFifo(Path.Combine(s.RuntimeDir, ProjectRuntime.SandboxDirsFile));
        s.Write("shared/skill.md", "skill\n");
        s.Link("skill.md", Path.Combine(s.Temp.Path, "shared", "skill.md"));
        s.WriteSeed("kept.md", "kept\n");

        var result = StagingSetup.Within10s(() => s.Stage());

        Assert.False(Path.Exists(s.Staged("skill.md")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        Assert.Contains("it's a symlink, and Pen couldn't read", Assert.Single(result.Warnings),
            StringComparison.Ordinal);
        Assert.Equal(SourceProblem.UnsafeLink, result.Problems["skill.md"]);
    }

    [Fact]
    public void AnUnreadableRecord_MeansASeedThatsALinkIsntUsed()
    {
        using var s = new StagingSetup();
        StagingSetup.MkFifo(Path.Combine(s.RuntimeDir, ProjectRuntime.SandboxDirsFile));
        Directory.Delete(s.Seed);
        s.Write("dotfiles/pen-home/.gitconfig", "[user]\n");
        s.Link(s.Seed, Path.Combine(s.Temp.Path, "dotfiles", "pen-home"));

        var result = StagingSetup.Within10s(() => s.Stage());

        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("the home seed ", warning);
        Assert.Contains("isn't used: it's a symlink, and Pen couldn't read", warning, StringComparison.Ordinal);
        Assert.Equal(SourceProblem.UnsafeLink, result.Problems[HomePath.Root]);
    }

    [Fact]
    public void ARuntimeDirThatIsASymlink_MeansNoLinkIsFollowed_AndIsNamed()
    {
        using var s = new StagingSetup();
        var other = s.Temp.Sub("work", "other");
        s.Write("work/other/planted.md", "planted\n");
        var elsewhere = s.Temp.Sub("elsewhere", "runtime");
        ProjectRuntime.WriteProjectDir(elsewhere, other);
        s.Link(s.Host.GetRuntimeDir("pen-other-4567cdef"), elsewhere);
        s.Link("k", Path.Combine(other, "planted.md"));
        s.WriteSeed("kept.md", "kept\n");

        var result = StagingSetup.Within10s(() => s.Stage());

        Assert.False(Path.Exists(s.Staged("k")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("it's a symlink, and Pen couldn't read", warning, StringComparison.Ordinal);
        Assert.Contains("pen-other-4567cdef", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnreadableRecord_MeansASeedReachedThroughALinkedConfigDirIsntUsed()
    {
        using var s = new StagingSetup();
        StagingSetup.MkFifo(Path.Combine(s.RuntimeDir, ProjectRuntime.SandboxDirsFile));
        s.Write("dotfiles/pen/home/.gitconfig", "[user]\n");
        Directory.Delete(s.Host.ConfigDir, recursive: true);
        s.Link(s.Host.ConfigDir, Path.Combine(s.Temp.Path, "dotfiles", "pen"));

        var result = StagingSetup.Within10s(() => s.Stage());

        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("isn't used: it goes through a symlink, and Pen couldn't read", warning,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ALinkedConfigDir_IsFollowedWhenEveryRecordIsRead()
    {
        using var s = new StagingSetup();
        s.Write("dotfiles/pen/home/.gitconfig", "[user]\n");
        Directory.Delete(s.Host.ConfigDir, recursive: true);
        s.Link(s.Host.ConfigDir, Path.Combine(s.Temp.Path, "dotfiles", "pen"));

        var result = s.Stage();

        Assert.Empty(result.Warnings);
        Assert.Equal("[user]\n", File.ReadAllText(s.Staged(".gitconfig")));
    }

    [Fact]
    public void AListingCutOffBeforeTheFilters_Warns_AndHasItsSubtreeUnknown()
    {
        using var s = new StagingSetup();
        string[] excluded = [".git/HEAD", ".docker/config.json", ".ssh/config", ".gnupg/x", ".aws/x", ".netrc"];
        foreach (var name in excluded)
            s.WriteSeed(name, "x");
        s.WriteSeed(".claude/agents/a.md", "a\n");

        var result = s.Stage(new SeedLimits(MaxBytes: 1000, MaxEntries: 3));

        Assert.Contains(result.Warnings, w => w.StartsWith("staged only part of the home seed: it lists more names",
            StringComparison.Ordinal));
        Assert.Equal(SourceProblem.IncompleteListing, result.Problems[HomePath.Root]);
        Assert.True(result.ReadLayer().Snapshot.TryFindUnknown(".claude/agents/a.md", out _, out _));
    }

    [Fact]
    public void ARuntimeDirThatCantBeSearched_MeansNoLinkIsFollowed()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root searches any directory");
        using var s = new StagingSetup();
        s.Write("work/repo/planted.md", "planted\n");
        s.Link("k", Path.Combine(s.Project, "planted.md"));
        s.WriteSeed("kept.md", "kept\n");
        SeedStagingResult result;
        File.SetUnixFileMode(s.RuntimeDir, UnixFileMode.None);
        try
        {
            result = StagingSetup.Within10s(() => s.Stage());
        }
        finally
        {
            File.SetUnixFileMode(s.RuntimeDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.False(Path.Exists(s.Staged("k")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping k from the home seed: it's a symlink, and Pen couldn't read ", warning);
        Assert.Contains(ProjectRuntime.ProjectDirFile, warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AStateRootThatCantBeListed_MeansNoLinkIsFollowed()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root lists any directory");
        using var s = new StagingSetup();
        s.Write("shared/skill.md", "skill\n");
        s.Link("skill.md", Path.Combine(s.Temp.Path, "shared", "skill.md"));
        s.WriteSeed("kept.md", "kept\n");
        SeedStagingResult result;
        File.SetUnixFileMode(s.Host.StateRoot, UnixFileMode.None);
        try
        {
            result = StagingSetup.Within10s(() => s.Stage());
        }
        finally
        {
            File.SetUnixFileMode(s.Host.StateRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.False(Path.Exists(s.Staged("skill.md")));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("skipping skill.md from the home seed: it's a symlink, and Pen couldn't read ", warning);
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

        Assert.Equal(["dangling", "file", "sub", "to-sub"],
            Native.ListNames(dir, int.MaxValue)!.Order(StringComparer.Ordinal));
        Assert.Equal(2, Native.ListNames(dir, 2)!.Count);
        Assert.Empty(Native.ListNames(t.Sub("empty"), int.MaxValue)!);
        Assert.Null(Native.ListNames(Path.Combine(t.Path, "nowhere"), int.MaxValue));
        Assert.Null(Native.ListNames(Path.Combine(dir, "file"), int.MaxValue));
    }

    [Fact]
    public void ATreeDeeperThanTheCap_StopsAtTheCap_WithAWarning()
    {
        using var s = new StagingSetup();
        var deepest = string.Join('/', Enumerable.Repeat("d", 130));
        s.WriteSeed(deepest + "/file", "x");
        s.WriteSeed("kept.md", "kept\n");

        var result = s.Stage();

        var capped = string.Join('/', Enumerable.Repeat("d", 128));
        Assert.True(Directory.Exists(s.Staged(string.Join('/', Enumerable.Repeat("d", 127)))));
        Assert.False(Path.Exists(s.Staged(capped)));
        Assert.Equal("kept\n", File.ReadAllText(s.Staged("kept.md")));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal($"skipping {capped} from the home seed: it's more than 128 directories deep", warning);
        Assert.Equal(SourceProblem.StagingLimit, result.Problems[capped]);
    }

    /// <summary>
    /// What staging stopped before is unknown, and what it staged first stands; a directory whose listing was cut at
    /// the limit is unknown below it.
    /// </summary>
    [Fact]
    public void StagingStopsPastTheEntryLimit_KeepingWhatsStaged_AndTheRestIsUnknown()
    {
        using var s = new StagingSetup();
        for (var i = 0; i < 10; i++)
            s.WriteSeed($"a/f{i}", "x");
        s.WriteSeed("b.md", "x");
        s.WriteSeed("c.md", "x");

        var result = s.Stage(new SeedLimits(MaxBytes: 1000, MaxEntries: 6));

        Assert.Equal(5, result.Files);
        Assert.Equal(5, Directory.EnumerateFileSystemEntries(s.Staged("a")).Count());
        Assert.Equal("staged only part of the home seed: it has over 6 files and directories; link less into it",
            Assert.Single(result.Warnings));
        var layer = result.ReadLayer().Snapshot;
        Assert.All(layer.Files.Keys, path => Assert.StartsWith("a/", path));
        Assert.Equal(SourceProblem.IncompleteListing, layer.Unknown["a"]);
        Assert.Equal(SourceProblem.StagingLimit, layer.Unknown["b.md"]);
        Assert.Equal(SourceProblem.StagingLimit, layer.Unknown["c.md"]);
        Assert.True(layer.TryFindUnknown("a/f0", out var root, out _));
        Assert.Equal("a", root);
    }

    [Fact]
    public void StagingStopsPastTheByteLimit_WithoutCopyingTheFileOverIt()
    {
        using var s = new StagingSetup();
        s.WriteSeed("a", new string('x', 600));
        s.WriteSeed("b", new string('x', 600));
        s.WriteSeed("c", "x");

        var result = s.Stage(new SeedLimits(MaxBytes: 1000, MaxEntries: 100));

        Assert.True(File.Exists(s.Staged("a")));
        Assert.False(File.Exists(s.Staged("b")));
        Assert.False(File.Exists(s.Staged("c")));
        Assert.Equal(600, result.Bytes);
        Assert.StartsWith("staged only part of the home seed: it's over ", Assert.Single(result.Warnings));
        Assert.Equal(SourceProblem.StagingLimit, result.Problems["b"]);
        Assert.Equal(SourceProblem.StagingLimit, result.Problems["c"]);
        Assert.False(result.Problems.ContainsKey("a"));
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
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
        var script = s.WriteSeed("bin/tool", "#!/bin/sh\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var plain = s.WriteSeed("bin/notes", "notes\n");
        File.SetUnixFileMode(plain, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetUnixFileMode(Path.Combine(s.Seed, "bin"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = s.Stage();

        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(s.Staged("bin/tool")) & Permissions);
        Assert.Equal((UnixFileMode)0b110_100_100, File.GetUnixFileMode(s.Staged("bin/notes")) & Permissions);
        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(s.Staged("bin")) & Permissions);
        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(s.Destination) & Permissions);
        var layer = result.ReadLayer().Snapshot;
        Assert.True(layer.Files["bin/tool"].Executable);
        Assert.False(layer.Files["bin/notes"].Executable);
    }

    [Fact]
    public void StagingLeavesTheSeedAndWhatItLinksToUnchanged()
    {
        using var s = new StagingSetup();
        s.WriteSeed(".claude/CLAUDE.md", "notes\n");
        s.WriteSeed(".claude/projects/-work-repo/memory/MEMORY.md", "memory\n");
        s.WriteSeed(".claude.json", "{}");
        s.Write("shared/skills/review/SKILL.md", "review\n");
        s.Link(".claude/skills", Path.Combine(s.Temp.Path, "shared", "skills"));
        var shared = Path.Combine(s.Temp.Path, "shared");
        var seedBefore = StagingSetup.Fingerprint(s.Seed);
        var sharedBefore = StagingSetup.Fingerprint(shared);

        s.Stage();

        Assert.Equal(seedBefore, StagingSetup.Fingerprint(s.Seed));
        Assert.Equal(sharedBefore, StagingSetup.Fingerprint(shared));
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
        Assert.Equal([record, record + ".lock"],
            Directory.EnumerateFileSystemEntries(runtime).Order(StringComparer.Ordinal));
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
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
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
        using var s = new StagingSetup();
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
}

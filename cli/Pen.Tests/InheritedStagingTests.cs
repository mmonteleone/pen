using Pen.Homes;

namespace Pen.Tests;

/// <summary>
/// The paths <c>[home].inherit</c> selects are staged from the user's home at their own paths, by the seed's rules:
/// links are followed where the seed's are, on the way to a selection too, excluded paths stay out however they're
/// reached, every directory follows the same rules, and what can't be staged in full is unknown, never absent.
/// </summary>
public class InheritedStagingTests
{
    [Fact]
    public void SelectedFilesAndDirectories_AreCopiedAtTheirOwnPaths()
    {
        using var s = new StagingSetup();
        s.WriteHome(".codex/AGENTS.md", "codex notes\n");
        s.WriteHome(".codex/config.toml", "not selected\n");
        s.WriteHome(".claude/skills/review/SKILL.md", "review\n");
        s.WriteHome(".bashrc", "alias ll='ls -l'\n");

        var result = s.Inherit(".codex/AGENTS.md", ".claude/skills/", ".bashrc");

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
        Assert.Equal(HomeLayer.Inherited, result.Layer);
        Assert.True(result.SecretsCaution);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal([".bashrc", ".claude/skills/review/SKILL.md", ".codex/AGENTS.md"],
            layer.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("codex notes\n", File.ReadAllText(s.Staged(".codex/AGENTS.md")));
        Assert.Empty(layer.Unknown);
    }

    [Fact]
    public void NoSelections_StageAnEmptyLayer_WithoutTheCaution()
    {
        using var s = new StagingSetup();
        s.WriteHome(".bashrc", "x");

        var result = s.Inherit();

        Assert.Empty(result.Warnings);
        Assert.False(result.SecretsCaution);
        Assert.Empty(result.ReadLayer().Snapshot.Files);
    }

    /// <summary>A selection with nothing there, or a file where a directory on its way would be, is absent: no
    /// warning, nothing unknown and no directory made for it.</summary>
    [Fact]
    public void AMissingSelection_IsAbsent()
    {
        using var s = new StagingSetup();
        s.WriteHome(".bashrc", "x");

        var result = s.Inherit(".codex/AGENTS.md", ".pi/agent/skills/", ".bashrc/inside");

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        var layer = result.ReadLayer().Snapshot;
        Assert.Empty(layer.Unknown);
        Assert.Empty(layer.Directories);
    }

    /// <summary>A selection with nothing there, or a file where a directory on its way would be, below a link that
    /// leads to a directory, is absent too: the link isn't broken, and nothing warns.</summary>
    [Fact]
    public void AMissingSelectionBelowALinkToADirectory_IsAbsent()
    {
        using var s = new StagingSetup();
        s.WriteHome("dotfiles/claude/settings.json", "{}");
        s.LinkHome(".claude", "dotfiles/claude");

        var result = s.Inherit(".claude/skills/", ".claude/settings.json/inside");

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Destination));
        Assert.Empty(result.ReadLayer().Snapshot.Unknown);
    }

    /// <summary>A link on a selection's way whose target is missing, at its end or on its way, or is a file where the
    /// selection goes on, is broken: the selection is unknown, never absent.</summary>
    [Theory]
    [InlineData("missing-target")]
    [InlineData("missing-on-the-way")]
    [InlineData("file-target")]
    public void ASelectionThroughALinkThatDoesntLeadToADirectory_IsUnknown(string shape)
    {
        using var s = new StagingSetup();
        s.WriteHome("dotfiles/claude-file", "not a directory\n");
        s.LinkHome(".claude", shape switch
        {
            "missing-target" => "dotfiles/claude",
            "missing-on-the-way" => "dotfiles/gone/claude",
            _ => "dotfiles/claude-file",
        });

        var result = s.Inherit(".claude/skills/");

        var problem = Assert.Single(result.Problems);
        Assert.Equal((".claude/skills", SourceProblem.UnsafeLink), (problem.Key, problem.Value));
        Assert.StartsWith("skipping .claude/skills from your home: ", Assert.Single(result.Warnings));
        Assert.True(result.ReadLayer().Snapshot.TryFindUnknown(".claude/skills/x.md", out _, out _));
    }

    /// <summary>Dotfiles kept in a repo and linked into the home are followed, at the selection, on its way and
    /// inside it, but the repo's .git isn't staged.</summary>
    [Fact]
    public void PermittedDotfileLinks_AreFollowed_AtOnAndBelowASelection()
    {
        using var s = new StagingSetup();
        var dotfiles = Path.Combine(s.Host.Home, "dotfiles");
        s.WriteHome("dotfiles/.git/config", "[remote \"origin\"]\n\turl = https://token@example.invalid/x\n");
        s.WriteHome("dotfiles/bashrc", "bashrc\n");
        s.WriteHome("dotfiles/claude/skills/review/SKILL.md", "review\n");
        s.WriteHome("dotfiles/nvim/init.lua", "vim.o.number = true\n");
        s.WriteHome("dotfiles/claude/skills/.git", "gitdir: ../../.git/modules/skills\n");
        s.LinkHome(".bashrc", "dotfiles/bashrc");
        s.LinkHome(".claude", Path.Combine(dotfiles, "claude"));
        s.WriteHome(".config/git/ignore", ".DS_Store\n");
        s.LinkHome(".config/nvim", "../dotfiles/nvim");

        var result = s.Inherit(".bashrc", ".claude/skills/", ".config/");

        Assert.Empty(result.Problems);
        Assert.Equal(["skipping .claude/skills/.git from your home: a repo's .git never reaches a sandbox home"],
            result.Warnings);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal(
            [".bashrc", ".claude/skills/review/SKILL.md", ".config/git/ignore", ".config/nvim/init.lua"],
            layer.Files.Keys.Order(StringComparer.Ordinal));
        Assert.False(PathChecks.IsLink(s.Staged(".claude")));
        Assert.False(PathChecks.IsLink(s.Staged(".config/nvim")));
    }

    /// <summary>A link to /, into a project, Pen's state, a sandbox home, Pen's cache or Pen's config, at a selection
    /// or on its way, is refused: the selection is unknown, with a warning, and nothing of it is staged.</summary>
    [Theory]
    [InlineData("root")]
    [InlineData("project")]
    [InlineData("state")]
    [InlineData("sandbox-home")]
    [InlineData("cache")]
    [InlineData("config")]
    [InlineData("linked-ancestor")]
    [InlineData("dangling")]
    public void UnsafeTargets_AreUnknown_WithAWarning(string target)
    {
        using var s = new StagingSetup();
        var sandboxHome = s.Host.GetSandboxHomeDir("pen-repo-0123abcd");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(sandboxHome, "notes.md")), "agent-written\n");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(s.Project, ".claude", "skills", "x.md")), "planted\n");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(s.Host.CacheRoot, "x")), "cache\n");
        File.WriteAllText(s.Host.UserConfigPath, "[env]\nGH_TOKEN = \"secret\"\n");
        var selection = target == "linked-ancestor" ? ".claude/skills/" : "notes/";
        var (link, to) = target switch
        {
            "root" => ("notes", "/"),
            "project" => ("notes", s.Project),
            "state" => ("notes", s.Host.StateRoot),
            "sandbox-home" => ("notes", sandboxHome),
            "cache" => ("notes", s.Host.CacheRoot),
            "config" => ("notes", s.Host.ConfigDir),
            "linked-ancestor" => (".claude", Path.Combine(s.Project, ".claude")),
            _ => ("notes", Path.Combine(s.Temp.Path, "nowhere")),
        };
        s.LinkHome(link, to);

        var result = s.Inherit(selection, ".bashrc");

        var path = selection.TrimEnd('/');
        var problem = Assert.Single(result.Problems);
        Assert.Equal((path, SourceProblem.UnsafeLink), (problem.Key, problem.Value));
        Assert.StartsWith($"skipping {path} from your home: ", Assert.Single(result.Warnings));
        var layer = result.ReadLayer().Snapshot;
        Assert.Empty(layer.Files);
        Assert.True(layer.TryFindUnknown(path + "/x.md", out var root, out _));
        Assert.Equal(path, root);
    }

    /// <summary>A real directory inside a selection that's a project, or Pen's config, is refused too.</summary>
    [Fact]
    public void AProjectOrPensConfigInsideASelection_IsUnknown()
    {
        using var s = new StagingSetup();
        var project = s.Temp.Sub("home", "src", "repo");
        s.Write(Path.GetRelativePath(s.Temp.Path, Path.Combine(project, "notes.md")), "agent-written\n");
        var runtime = s.Host.GetRuntimeDir("pen-home-89abcdef");
        Directory.CreateDirectory(runtime);
        ProjectRuntime.WriteProjectDir(runtime, project);
        s.WriteHome("src/readme.md", "mine\n");

        var result = s.Inherit("src/");

        Assert.Equal(SourceProblem.Unreadable, Assert.Single(result.Problems, pair => pair.Key == "src/repo").Value);
        Assert.Equal(["src/readme.md"], result.ReadLayer().Snapshot.Files.Keys);
        Assert.Equal("skipping src/repo from your home: it's a directory a sandbox writes",
            Assert.Single(result.Warnings));
    }

    [Fact]
    public void ExcludedDescendants_StayOut_OfABroaderSelection()
    {
        using var s = new StagingSetup();
        File.WriteAllText(s.Host.UserConfigPath, "[env]\nGH_TOKEN = \"secret\"\n");
        s.WriteHome(".config/gh/hosts.yml", "token");
        s.WriteHome(".config/GH/other.yml", "token");
        s.WriteHome(".config/nvim/init.lua", "vim.o.number = true\n");
        s.WriteHome(".config/tool/.git/config", "[core]\n");
        s.WriteHome(".config/tool/settings.json", "{}\n");

        var result = s.Inherit(".config/");

        var layer = result.ReadLayer().Snapshot;
        Assert.Equal([".config/nvim/init.lua", ".config/tool/settings.json"],
            layer.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(layer.Unknown);
        Assert.False(Path.Exists(s.Staged(".config/pen")));
        Assert.False(Path.Exists(s.Staged(".config/gh")));
        Assert.Equal(["skipping .config/tool/.git from your home: a repo's .git never reaches a sandbox home"],
            result.Warnings);
    }

    /// <summary>
    /// A selection or an entry in one that resolves to an excluded path in the home, through a link or by another
    /// name, is refused with a warning and absent, so a lower layer shows through.
    /// </summary>
    [Fact]
    public void ResolvedTargetsThatAreExcluded_AreRefused_WithAWarning()
    {
        using var s = new StagingSetup();
        var key = s.WriteHome(".ssh/id_ed25519", "private key");
        var netrc = s.WriteHome(".netrc", "password");
        s.LinkHome("keys", ".ssh");
        s.LinkHome("netrc.txt", netrc);
        s.WriteHome(".config/nvim/init.lua", "x\n");
        s.LinkHome(".config/ssh", "../.ssh");
        s.LinkHome(".config/key", key);
        StagingSetup.HardLink(netrc, Path.Combine(s.Host.Home, ".config", "netrc"));

        var result = s.Inherit("keys/", "netrc.txt", ".config/");

        Assert.Empty(result.Problems);
        Assert.Equal([".config/nvim/init.lua"], result.ReadLayer().Snapshot.Files.Keys);
        Assert.Equal(5, result.Warnings.Count);
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping keys from your home: it leads to ", StringComparison.Ordinal)
            && w.EndsWith("~/.ssh/ holds SSH keys, so Pen never copies it into a sandbox home",
                StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping netrc.txt from your home: it leads to ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping .config/ssh from your home: it leads to ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w =>
            w.StartsWith("skipping .config/key from your home: it leads to ", StringComparison.Ordinal));
        Assert.Contains("skipping .config/netrc from your home: it's ~/.netrc by another name, which holds passwords",
            result.Warnings);
    }

    /// <summary>
    /// An excluded file replaced while staging runs is left out of a selected dotfiles dir that ~/.claude links into:
    /// dotfiles/claude/.credentials.json is ~/.claude/.credentials.json.
    /// </summary>
    [Fact]
    public void AnExcludedFileReplacedWhileStaging_InASelectionAnExcludedPathsParentLinksTo_IsAbsent()
    {
        using var s = new StagingSetup();
        var credentials = s.WriteHome("dotfiles/claude/.credentials.json", "old token");
        s.WriteHome("dotfiles/claude/settings.json", "{}");
        s.WriteHome("dotfiles/a.md", "a\n");
        s.LinkHome(".claude", "dotfiles/claude");

        var result = s.InheritWatching(relative =>
            SeedStagingTests.ReplaceOnce(relative, "dotfiles/a.md", credentials, "new token"), "dotfiles/");

        Assert.Empty(result.Problems);
        Assert.Equal(["dotfiles/a.md", "dotfiles/claude/settings.json"],
            result.ReadLayer().Snapshot.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("skipping dotfiles/claude/.credentials.json from your home: it's ~/.claude/.credentials.json " +
            "by another name, which holds Claude Code's login", Assert.Single(result.Warnings));
    }

    /// <summary>Selecting another case of an excluded path is refused by config; on a file system that folds case,
    /// a link to one is refused at staging.</summary>
    [Fact]
    public void AnotherCaseOfAnExcludedPath_IsRefused()
    {
        Assert.False(HomeSelection.TryParse(".SSH/", out _, out _));
        Assert.False(HomeSelection.TryParse(".Config/GH/hosts.yml", out _, out _));
        using var s = new StagingSetup();
        Assert.SkipUnless(s.FoldsCase(), "the file system doesn't fold case");
        s.WriteHome(".ssh/id_ed25519", "private key");
        s.LinkHome(".config/key", "../.SSH/id_ed25519");

        var result = s.Inherit(".config/");

        Assert.Empty(result.Problems);
        Assert.Empty(result.ReadLayer().Snapshot.Files);
        Assert.Contains("~/.ssh/ holds SSH keys", Assert.Single(result.Warnings), StringComparison.Ordinal);
    }

    /// <summary>A whole application directory and a tool Pen has never heard of follow the same rules: everything but
    /// what's excluded, through permitted links too, with nothing classified.</summary>
    [Fact]
    public void AWholeApplicationDirectory_AndAnUnfamiliarToolsDirectory_FollowTheSameRules()
    {
        using var s = new StagingSetup();
        s.WriteHome(".claude/CLAUDE.md", "notes\n");
        s.WriteHome(".claude/.credentials.json", "login");
        s.WriteHome(".claude/projects/-work-repo/memory/MEMORY.md", "memory\n");
        s.WriteHome(".claude/history.jsonl", "{}\n");
        s.WriteHome("dotfiles/skills/review/SKILL.md", "review\n");
        s.LinkHome(".claude/skills", "../dotfiles/skills");
        s.WriteHome(".frobnicator/config.yml", "level: 3\n");
        s.WriteHome(".frobnicator/auth.json", "frob token\n");
        s.WriteHome("dotfiles/frob-plugins/p.lua", "plugin\n");
        s.LinkHome(".frobnicator/plugins", "../dotfiles/frob-plugins");

        var result = s.Inherit(".claude/", ".frobnicator/");

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
        Assert.Equal(
        [
            ".claude/CLAUDE.md", ".claude/history.jsonl", ".claude/projects/-work-repo/memory/MEMORY.md",
            ".claude/skills/review/SKILL.md", ".frobnicator/auth.json", ".frobnicator/config.yml",
            ".frobnicator/plugins/p.lua",
        ], result.ReadLayer().Snapshot.Files.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>What the seed leaves out, a selection copies whole.</summary>
    [Fact]
    public void ASelectedClaudeJsonAndClaudeProjects_AreCopiedWhole()
    {
        using var s = new StagingSetup();
        const string claudeJson = "{\"oauthAccount\": {\"x\": 1}, \"mcpServers\": {\"a\": {}}, \"projects\": {}}";
        s.WriteHome(".claude.json", claudeJson);
        s.WriteHome(".claude/projects/-work-repo/memory/MEMORY.md", "memory\n");
        s.WriteHome(".claude/projects/-elsewhere/memory/MEMORY.md", "theirs\n");

        var result = s.Inherit(".claude.json", ".claude/projects/");

        Assert.Empty(result.Warnings);
        Assert.Equal(claudeJson, File.ReadAllText(s.Staged(".claude.json")));
        Assert.Equal(
            [
                ".claude.json",
                ".claude/projects/-elsewhere/memory/MEMORY.md",
                ".claude/projects/-work-repo/memory/MEMORY.md",
            ],
            result.ReadLayer().Snapshot.Files.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ASelectionWithATrailingSlashThatIsntADirectory_IsUnknown()
    {
        using var s = new StagingSetup();
        s.WriteHome(".bashrc", "x");

        var result = s.Inherit(".bashrc/");

        Assert.Equal(SourceProblem.Unreadable, result.Problems[".bashrc"]);
        Assert.Contains("isn't one", Assert.Single(result.Warnings), StringComparison.Ordinal);
    }

    /// <summary>Two selections through one directory spelled two ways would be one directory in a home that folds
    /// names: the second is unknown, never staged under the first's spelling.</summary>
    [Fact]
    public void SelectionsThroughOneDirectorySpelledTwoWays_LeaveTheSecondUnknown()
    {
        using var s = new StagingSetup();
        s.WriteHome(".codex/a.md", "a\n");
        s.WriteHome(".codex/b.md", "b\n");
        if (!s.FoldsCase())
            s.WriteHome(".Codex/a.md", "a\n");

        var result = s.Inherit(".Codex/a.md", ".codex/b.md");

        Assert.Equal(SourceProblem.Collision, Assert.Single(result.Problems).Value);
        Assert.Equal(".codex/b.md", Assert.Single(result.Problems).Key);
        var layer = result.ReadLayer().Snapshot;
        Assert.Equal([".Codex/a.md"], layer.Files.Keys);
        Assert.False(layer.Files.ContainsKey(".codex/b.md"));
    }

    [Fact]
    public void NamesThatFoldToOne_InASelectedDirectory_AreBothUnknown()
    {
        using var s = new StagingSetup();
        Assert.SkipWhen(s.FoldsCase(), "the file system folds case, so it can't hold both names");
        s.WriteHome("notes/Todo.md", "upper\n");
        s.WriteHome("notes/todo.md", "lower\n");
        s.WriteHome("notes/kept.md", "kept\n");

        var result = s.Inherit("notes/");

        Assert.Equal(SourceProblem.Collision, result.Problems["notes/Todo.md"]);
        Assert.Equal(SourceProblem.Collision, result.Problems["notes/todo.md"]);
        Assert.Equal(["notes/kept.md"], result.ReadLayer().Snapshot.Files.Keys);
    }

    /// <summary>Past the limits, the selection reached and every one after it are unknown; those before stand.
    /// </summary>
    [Fact]
    public void StagingLimits_LeaveLaterSelectionsUnknown()
    {
        using var s = new StagingSetup();
        s.WriteHome("a.md", new string('a', 600));
        s.WriteHome("b.md", new string('b', 600));
        s.WriteHome("c/d.md", "d");

        var result = s.Inherit(new SeedLimits(MaxBytes: 1000, MaxEntries: 100), "a.md", "b.md", "c/d.md");

        var layer = result.ReadLayer().Snapshot;
        Assert.Equal(["a.md"], layer.Files.Keys);
        Assert.Equal(SourceProblem.StagingLimit, layer.Unknown["b.md"]);
        Assert.Equal(SourceProblem.StagingLimit, layer.Unknown["c/d.md"]);
        Assert.StartsWith("staged only part of what [home].inherit selects: it's over ",
            Assert.Single(result.Warnings));
        Assert.EndsWith("; select less in [home].inherit", result.Warnings[0]);
    }

    [Fact]
    public void AnUnreadableRecord_MeansNoSelectionThroughALinkIsStaged()
    {
        using var s = new StagingSetup();
        StagingSetup.MkFifo(Path.Combine(s.RuntimeDir, ProjectRuntime.SandboxDirsFile));
        s.WriteHome("dotfiles/bashrc", "bashrc\n");
        s.LinkHome(".bashrc", "dotfiles/bashrc");
        s.WriteHome(".profile", "profile\n");

        var result = StagingSetup.Within10s(() => s.Inherit(".bashrc", ".profile"));

        Assert.Equal(SourceProblem.UnsafeLink, result.Problems[".bashrc"]);
        Assert.Equal([".profile"], result.ReadLayer().Snapshot.Files.Keys);
        Assert.Contains("it goes through a symlink, and Pen couldn't read", Assert.Single(result.Warnings),
            StringComparison.Ordinal);
    }

    [Fact]
    public void StagingLeavesTheHomeUnchanged()
    {
        using var s = new StagingSetup();
        s.WriteHome(".claude/CLAUDE.md", "notes\n");
        s.WriteHome(".claude/.credentials.json", "login");
        s.WriteHome("dotfiles/bashrc", "bashrc\n");
        s.LinkHome(".bashrc", "dotfiles/bashrc");
        File.SetUnixFileMode(s.WriteHome(".config/tool/run.sh", "#!/bin/sh\n"), (UnixFileMode)0b111_000_000);
        var before = StagingSetup.Fingerprint(s.Host.Home);

        s.Inherit(".claude/", ".bashrc", ".config/");

        Assert.Equal(before, StagingSetup.Fingerprint(s.Host.Home));
    }
}

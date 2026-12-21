using System.Text.RegularExpressions;

namespace Pen.IntegrationTests;

/// <summary>The sandbox home and its layers: what an existing home keeps when Pen first adopts it, what its sessions
/// get from Pen's defaults and the seed, what follows the seed at the next idle start and what stays as the sandbox
/// left it, what waits while a session is attached to, and how the agents behave with it.</summary>
/// <remarks>With tools = ["codegraph"] and its MCP entry in the seed, codegraph_explore from Claude after
/// codegraph init is a manual check (it needs a login).</remarks>
public sealed class HomeSeedTests(HomeSeedTests.Fixture fixture) : IClassFixture<HomeSeedTests.Fixture>
{
    private const string BlockedDomain =
        @"example\.com.*(block|allow|proxy|403)|(block|allow|proxy|403).*example\.com";

    [Fact(DisplayName = "an existing home's first session has Pen's default CLAUDE.md and AGENTS.md")]
    public void FirstSessionHasTheNotes() =>
        Assert.Multiple(() => AssertLine(fixture.First, "claude-note"), () => AssertLine(fixture.First, "codex-note"));

    [Fact(DisplayName = "...and no MCP servers for Claude (the seed's .claude.json isn't applied)")]
    public void NoMcpServersForClaude() => AssertLine(fixture.First, "mcp=none");

    [Fact(DisplayName = "...and the session warns that it's skipped")]
    public void TheSkippedClaudeJsonIsWarnedAbout() =>
        Assert.Contains("skipping .claude.json from the home seed: Pen no longer applies its MCP server map",
            fixture.First.Output, StringComparison.Ordinal);

    [Fact(DisplayName = "...or Codex")]
    public void NoMcpServersForCodex() => AssertLine(fixture.First, "codex-no-mcp");

    [Fact(DisplayName = "...Claude's default mode is bypassPermissions")]
    public void ClaudeBypassesPermissions() => AssertLine(fixture.First, "mode=bypassPermissions");

    [Fact(DisplayName = "...with Claude's own attribution defaults (none seeded)")]
    public void ClaudeHasItsOwnAttribution() => AssertLine(fixture.First, "attribution=null");

    [Fact(DisplayName = "...and Codex runs without approvals")]
    public void CodexRunsWithoutApprovals() => AssertLine(fixture.First, "codex-never");

    [Fact(DisplayName = "the seed's .claude/projects/ isn't copied: the home keeps its own memory and gets no other")]
    public void TheSeedsMemoryIsntCopied() =>
        Assert.Multiple(
            () => AssertLine(fixture.First, "memory=sandbox memory"),
            () => AssertLine(fixture.First, "elsewhere=absent"));

    [Fact(DisplayName = "...and the session warns that it's skipped")]
    public void TheSkippedMemoryIsWarnedAbout() =>
        Assert.Contains("skipping .claude/projects from the home seed: copying it would share every project's memory",
            fixture.First.Output, StringComparison.Ordinal);

    [Fact(DisplayName = "adopting the home keeps its logins and history")]
    public void AdoptionKeepsLoginsAndHistory() =>
        Assert.Multiple(
            () => AssertLine(fixture.First, "codex login"),
            () => AssertLine(fixture.First, "claude login"),
            () => AssertLine(fixture.First, "history=ls"));

    [Fact(DisplayName = "...a home file that matches the seed's follows it")]
    public void AMatchingFileIsAdopted() => AssertLine(fixture.First, "review=shared skill");

    [Fact(DisplayName = "...and one that differs stays the home's own")]
    public void ADifferingFileStaysLocal() => AssertLine(fixture.First, "lint=local lint");

    [Fact(DisplayName = "a seed symlink to a skills dir elsewhere reaches ~/.claude/skills as a copy, not a link")]
    public void LinkedSkillsAreACopy() => AssertLine(fixture.First, "skills=copied");

    [Fact(DisplayName = "...and sandbox edits to it don't reach the link's target")]
    public void SandboxEditsDontReachTheTarget() =>
        Assert.Equal("seed lint\n", fixture.SharedLintAfterFirst);

    [Fact(DisplayName = "...and the sandbox has no seed mount")]
    public void TheSandboxHasNoSeedMount() => AssertLine(fixture.First, "seed=absent");

    [Fact(DisplayName = "a seed symlink into a project isn't followed")]
    public void ALinkIntoAProjectIsntFollowed() => AssertLine(fixture.First, "planted=absent");

    [Fact(DisplayName = "...and the session warns about it")]
    public void ALinkIntoAProjectIsWarnedAbout() =>
        Assert.Contains("skipping .claude/planted.md from the home seed: it leads into", fixture.First.Output,
            StringComparison.Ordinal);

    [Fact(DisplayName = "a sandbox commit has the default identity's author")]
    public void CommitHasTheSeededAuthor() =>
        Assert.Equal($"{FakeHome.GitName} <{FakeHome.GitEmail}>", fixture.CommitAuthor);

    [Fact(DisplayName = "...and no co-author trailer")]
    public void CommitHasNoCoAuthor() =>
        Assert.DoesNotMatch(new Regex("co-authored-by", RegexOptions.IgnoreCase), fixture.CommitMessage);

    [Fact(DisplayName = "git status in the sandbox doesn't list .codegraph/")]
    public void GitStatusIgnoresCodegraph() => AssertLine(fixture.First, "status=[]");

    [Fact(DisplayName = "at the next idle start, a seed skill the home followed is updated")]
    public void AFollowedSkillIsUpdated() => AssertLine(fixture.Second, "review=shared skill v2");

    [Fact(DisplayName = "...while its locally changed sibling stays as the sandbox left it")]
    public void ALocallyChangedSkillStaysLocal() =>
        Assert.Multiple(
            () => AssertLine(fixture.Second, "lint=local lint"),
            () => AssertNoLine(fixture.Second, "seed lint v2"));

    [Fact(DisplayName = "...a default the sandbox edited stays as the sandbox left it, even with a future mtime")]
    public void AnEditedDefaultStaysLocal() => AssertLine(fixture.Second, "local edit");

    [Fact(DisplayName = "...and another project doesn't get the edit")]
    public void OtherProjectIsUnchanged() =>
        Assert.True(
            !fixture.OtherProject.Stdout.Contains("local edit", StringComparison.Ordinal),
            fixture.OtherProject.Describe());

    [Fact(DisplayName = "...settings Claude saved in the sandbox are kept whole")]
    public void ClaudeSettingsStayLocal() => AssertLine(fixture.Second, "theme=sandbox-theme mode=default");

    [Fact(DisplayName = "...and Codex's")]
    public void CodexSettingsStayLocal() => AssertLine(fixture.Second, "codex-local");

    [Fact(DisplayName = "...Claude's MCP servers and login are the sandbox's own")]
    public void McpServersAreTheSandboxsOwn() =>
        Assert.Multiple(
            () => AssertLine(fixture.Second, "mcp=[\"from-sandbox\"]"),
            () => AssertLine(fixture.Second, "login={\"integration\":true}"));

    [Fact(DisplayName = "...and logins, history, memory and the shared cache mount survive the refresh")]
    public void LoginsHistoryAndMemorySurvive() =>
        Assert.Multiple(
            () => AssertLine(fixture.Second, "codex login"),
            () => AssertLine(fixture.Second, "claude login"),
            () => AssertLine(fixture.Second, "history=ls"),
            () => AssertLine(fixture.Second, "memory=sandbox memory"),
            () => AssertLine(fixture.Second, "cache=kept"));

    [Fact(DisplayName = "...a file added to the seed reaches the home")]
    public void AddedFileReachesTheProject() => AssertLine(fixture.Second, "added later");

    [Fact(DisplayName = "pen home --explain names the default a session edited as the home's own")]
    public void ExplainNamesTheEditedDefault() =>
        Assert.True(Regex.IsMatch(fixture.Explain.CapturedStdout,
                @"\n  \.claude/CLAUDE\.md +changed in the home, kept until reset \(from Pen's defaults\)\n"),
            fixture.Explain.Describe());

    [Fact(DisplayName = "...shows no file's contents, and says the next start refreshes the home")]
    public void ExplainShowsNoContents() =>
        Assert.True(fixture.Explain.ExitCode == 0
                && !fixture.Explain.Output.Contains("local edit", StringComparison.Ordinal)
                && fixture.Explain.Output.Contains("the next session to start here refreshes the home",
                    StringComparison.Ordinal),
            fixture.Explain.Describe());

    [Fact(DisplayName = "pen home reset puts Pen's default back in place of the sandbox's edit")]
    public void ResetPutsTheDefaultBack() =>
        Assert.True(fixture.Reset.ExitCode == 0
                && fixture.Reset.Output.Contains(".claude/CLAUDE.md replaced with the one from Pen's defaults",
                    StringComparison.Ordinal),
            fixture.Reset.Describe());

    [Fact(DisplayName = "...and the next session sees the default, which it follows again")]
    public void TheNextSessionSeesTheDefault()
    {
        AssertLine(fixture.AfterReset, "edit=absent");
        AssertLine(fixture.AfterReset, "claude-note");
    }

    [Fact(DisplayName = "a seed change waits while a shell is attached to a session of the repo")]
    public void ARefreshWaitsWhileAttached() => AssertLine(fixture.WhileAttached, "deferred=absent");

    [Fact(DisplayName = "...and the next idle start, from another worktree, applies it")]
    public void TheNextIdleStartAppliesIt() => AssertLine(fixture.FromWorktree, "deferred=present");

    [Fact(DisplayName = "...keeping the sandbox's own memory")]
    public void TheWorktreesRefreshKeepsMemory() => AssertLine(fixture.FromWorktree, "memory=sandbox memory");

    [Fact(DisplayName = "claude starts in skip-permissions mode (wrote and committed without asking)")]
    public void ClaudeSkipsPermissions()
    {
        var claude = RequireClaude();

        Assert.True(claude.WroteFile, claude.Prompt.Describe());
    }

    [Fact(DisplayName = "...and its commit has the seeded author")]
    public void ClaudesCommitHasTheSeededAuthor() => Assert.Equal(FakeHome.GitName, RequireClaude().CommitAuthor);

    [Fact(DisplayName = "claude reports the blocked domain")]
    public void ClaudeReportsTheBlockedDomain() =>
        Assert.Matches(new Regex(BlockedDomain, RegexOptions.IgnoreCase), RequireClaude().BlockedFetch.Output);

    [Fact(DisplayName = "codex reports the blocked domain")]
    public void CodexReportsTheBlockedDomain()
    {
        IntegrationEnvironment.RequireCredential("OPENAI_API_KEY");
        Assert.NotNull(fixture.CodexBlockedFetch);

        Assert.Matches(new Regex(BlockedDomain, RegexOptions.IgnoreCase), fixture.CodexBlockedFetch.Output);
    }

    private static void AssertLine(CommandResult result, string line) =>
        Assert.True(result.OutputLines.Contains(line), $"no line \"{line}\"; {result.Describe()}");

    private static void AssertNoLine(CommandResult result, string line) =>
        Assert.True(
            result.OutputComplete && !result.OutputLines.Contains(line), $"a line \"{line}\"; {result.Describe()}");

    private ClaudeResult RequireClaude()
    {
        IntegrationEnvironment.RequireCredential("CLAUDE_CODE_OAUTH_TOKEN");
        Assert.NotNull(fixture.Claude);
        return fixture.Claude;
    }

    /// <summary>What Claude did with the seed's settings.</summary>
    /// <param name="Prompt">The session asked to write and commit a file.</param>
    /// <param name="WroteFile">Whether perm-check.txt was there afterwards.</param>
    /// <param name="CommitAuthor">The author name of the project's last commit afterwards.</param>
    /// <param name="BlockedFetch">The session asked to fetch example.com.</param>
    internal sealed record ClaudeResult(
        CommandResult Prompt, bool WroteFile, string CommitAuthor, CommandResult BlockedFetch);

    /// <summary>Gives the seeded project a home as an older Pen left it (no manifest), with logins, history, memory
    /// and copies of seed files, puts Claude memory and a .claude.json in the seed, which aren't copied, runs the first
    /// session that edits its files, then one after the seed changes, one while a shell is attached to a session and
    /// one from another worktree once it's gone, and, with credentials, Claude and Codex.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal IntegrationProject Seeded { get; private set; } = null!;

        internal CommandResult First { get; private set; } = null!;

        /// <summary>Gets the lint skill the seed links to, as the host has it once the first session edited its
        /// copy.</summary>
        internal string SharedLintAfterFirst { get; private set; } = null!;

        internal string CommitAuthor { get; private set; } = null!;

        internal string CommitMessage { get; private set; } = null!;

        internal CommandResult Second { get; private set; } = null!;

        internal CommandResult OtherProject { get; private set; } = null!;

        internal CommandResult Explain { get; private set; } = null!;

        internal CommandResult Reset { get; private set; } = null!;

        internal CommandResult AfterReset { get; private set; } = null!;

        internal CommandResult WhileAttached { get; private set; } = null!;

        internal CommandResult FromWorktree { get; private set; } = null!;

        /// <summary>Gets Claude's sessions, or null without CLAUDE_CODE_OAUTH_TOKEN.</summary>
        internal ClaudeResult? Claude { get; private set; }

        /// <summary>Gets Codex's blocked fetch, or null without OPENAI_API_KEY.</summary>
        internal CommandResult? CodexBlockedFetch { get; private set; }

        private string SharedSkills => Path.Combine(Scratch, "shared-skills");

        private string Slug => Regex.Replace(Seeded.Dir, "[^A-Za-z0-9]", "-");

        /// <summary>What each session prints of the home.</summary>
        private const string ShowHome = """
            echo "review=$(head -1 ~/.claude/skills/review/SKILL.md)"
            echo "lint=$(head -1 ~/.claude/skills/lint/SKILL.md)"
            cat ~/.codex/auth.json; echo; cat ~/.claude/.credentials.json; echo
            echo "history=$(head -1 ~/.bash_history)"
            echo "memory=$(cat ~/.claude/projects/*/memory/MEMORY.md)"
            [ -e ~/.claude/projects/-elsewhere ] || echo elsewhere=absent

            """;

        protected override void Prepare()
        {
            Seeded = CreateEmptyProject(".pen-integration-seed.");
            Seeded.RunGit("init", "-q");
            Seeded.RunGit(
                "-c", "user.name=x", "-c", "user.email=x@example.invalid", "-c", "commit.gpgsign=false",
                "commit", "-q", "--allow-empty", "-m", "init");
            Home.MakeToolFree();
            WriteSeedFile($".claude/projects/{Slug}/memory/MEMORY.md", "seeded memory\n");
            WriteSeedFile(".claude/projects/-elsewhere/memory/MEMORY.md", "not yours\n");
            WriteSeedFile(".claude.json", """{"mcpServers": {"seeded": {"type": "stdio", "command": "true"}}}""");
            LinkSkillsAndPlantALink();
            MakeAnOlderHome();

            RunFirstSession();
            ReplaceFile(Path.Combine(SharedSkills, "review", "SKILL.md"), "shared skill v2\n");
            ReplaceFile(Path.Combine(SharedSkills, "lint", "SKILL.md"), "seed lint v2\n");
            File.WriteAllText(Path.Combine(Home.SeedDir, ".added-later"), "added later\n");
            Second = RunSeeded(ShowHome + """
                cat ~/.added-later; tail -1 ~/.claude/CLAUDE.md; cat ~/.claude/skills/lint/SKILL.md
                echo "cache=$(cat "$NUGET_PACKAGES/.home-seed-marker")"
                echo "mcp=$(jq -c ".mcpServers | keys" ~/.claude.json)"; echo "login=$(jq -c .oauthAccount ~/.claude.json)"
                echo "theme=$(jq -r .theme ~/.claude/settings.json) mode=$(jq -r .permissions.defaultMode ~/.claude/settings.json)"
                grep -q "^approval_policy = \"on-request\"" ~/.codex/config.toml && grep -q "^model = \"sandbox-model\"" ~/.codex/config.toml && echo codex-local
                """).RequireSuccess();
            OtherProject = Cli.Run("run", "tail", "-1", "/home/agent/.claude/CLAUDE.md");
            ExplainAndReset();
            RunWhileAttached();
            RunSeeded("rm ~/.codex/auth.json ~/.claude/.credentials.json").RequireSuccess();

            Claude = RunClaude();
            CodexBlockedFetch = RunCodex();
        }

        /// <summary>Links the seed's .claude/skills to a dir outside every project, and .claude/planted.md to a file in
        /// the seeded project, which a sandbox writes.</summary>
        /// <remarks>The planted file is git-ignored, so the session's git status stays empty.</remarks>
        private void LinkSkillsAndPlantALink()
        {
            WriteFile(Path.Combine(SharedSkills, "review", "SKILL.md"), "shared skill\n");
            WriteFile(Path.Combine(SharedSkills, "lint", "SKILL.md"), "seed lint\n");
            Directory.CreateSymbolicLink(Path.Combine(Home.SeedDir, ".claude", "skills"), SharedSkills);
            var exclude = Path.Combine(Seeded.Dir, ".git", "info", "exclude");
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            File.AppendAllText(exclude, "/planted.md\n");
            var planted = Path.Combine(Seeded.Dir, "planted.md");
            File.WriteAllText(planted, "agent-written\n");
            File.CreateSymbolicLink(Path.Combine(Home.SeedDir, ".claude", "planted.md"), planted);
        }

        /// <summary>Makes the seeded project's home as an older Pen's sessions left it, with no manifest: logins,
        /// history and its own memory, a copy of the seed's review skill and a lint skill the sandbox changed.
        /// </summary>
        private void MakeAnOlderHome()
        {
            var home = Cli.WithWorkingDirectory(Seeded.Dir).Run("home").RequireSuccess().CapturedStdout;
            var runtime = Path.GetDirectoryName(home)!;
            const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(runtime, Private);
            Directory.CreateDirectory(home, Private);
            WriteFile(Path.Combine(home, ".codex", "auth.json"), "codex login");
            WriteFile(Path.Combine(home, ".claude", ".credentials.json"), "claude login");
            WriteFile(Path.Combine(home, ".bash_history"), "ls\n");
            WriteFile(Path.Combine(home, ".claude", "projects", Slug, "memory", "MEMORY.md"), "sandbox memory\n");
            WriteFile(Path.Combine(home, ".claude", "skills", "review", "SKILL.md"), "shared skill\n");
            WriteFile(Path.Combine(home, ".claude", "skills", "lint", "SKILL.md"), "local lint\n");
        }

        private void RunFirstSession()
        {
            First = RunSeeded(ShowHome + """
                grep -q "running in a pen sandbox" ~/.claude/CLAUDE.md && echo claude-note
                grep -q "running in a pen sandbox" ~/.codex/AGENTS.md && echo codex-note
                echo "mcp=$(jq -c ".mcpServers | keys" ~/.claude.json 2>/dev/null || echo none)"
                echo "mode=$(jq -r .permissions.defaultMode ~/.claude/settings.json)"
                echo "attribution=$(jq -c .attribution ~/.claude/settings.json)"
                grep -q "^approval_policy = \"never\"" ~/.codex/config.toml && echo codex-never
                grep -q "mcp_servers" ~/.codex/config.toml || echo codex-no-mcp
                [ -d ~/.claude/skills ] && [ ! -L ~/.claude/skills ] && echo skills=copied
                echo "sandbox edit" >>~/.claude/skills/lint/SKILL.md
                [ -e /etc/pen/seed ] || echo seed=absent
                [ -e ~/.claude/planted.md ] || echo planted=absent
                echo kept >"${NUGET_PACKAGES:?}/.home-seed-marker"
                git commit -q --allow-empty -m "sandbox commit" && echo committed
                mkdir -p .codegraph && touch .codegraph/db && echo "status=[$(git status --porcelain)]"
                echo "local edit" >>~/.claude/CLAUDE.md
                jq ".theme = \"sandbox-theme\" | .permissions.defaultMode = \"default\"" ~/.claude/settings.json >~/.claude/edit.json && mv ~/.claude/edit.json ~/.claude/settings.json
                sed -i "s/^approval_policy = .*/approval_policy = \"on-request\"/" ~/.codex/config.toml && echo "model = \"sandbox-model\"" >>~/.codex/config.toml
                touch -d "next year" ~/.claude/CLAUDE.md
                echo "{\"oauthAccount\": {\"integration\": true}, \"mcpServers\": {\"from-sandbox\": {\"command\": \"true\"}}}" >~/.claude.json
                """);
            if (First.ExitCode != 0)
                throw new InvalidOperationException($"the first seeded session failed: {First.Describe()}");
            SharedLintAfterFirst = File.ReadAllText(Path.Combine(SharedSkills, "lint", "SKILL.md"));
            CommitAuthor = Seeded.RunGit("log", "-1", "--format=%an <%ae>").TrimEnd('\n');
            CommitMessage = Seeded.RunGit("log", "-1", "--format=%B");
        }

        /// <summary>Explains the home once its sessions have ended, resets the default the first session edited, and
        /// starts a session that looks at it.</summary>
        private void ExplainAndReset()
        {
            var cli = Cli.WithWorkingDirectory(Seeded.Dir);
            Explain = cli.Run("home", "--explain");
            Reset = cli.Run("home", "reset", ".claude/CLAUDE.md");
            AfterReset = RunSeeded("""
                grep -q "local edit" ~/.claude/CLAUDE.md || echo edit=absent
                grep -q "running in a pen sandbox" ~/.claude/CLAUDE.md && echo claude-note
                """).RequireSuccess();
        }

        /// <summary>Runs a session whose Pen is then killed while a shell stays attached to it, so it runs on, and
        /// starts another session meanwhile after a seed change; then ends the attached shell and starts a session from
        /// a linked worktree of the repo, which shares its home.</summary>
        private void RunWhileAttached()
        {
            var cli = Cli.WithWorkingDirectory(Seeded.Dir);
            var key = Path.GetFileName(Path.GetDirectoryName(cli.Run("home").RequireSuccess().CapturedStdout)!);
            using var owner = BackgroundSession.Start(cli, key, "run", "sleep", "600");
            var attached = Track(cli.Start("attach", "sleep", "600"));
            var runtime = Home.GetRuntimeDir(key);
            var attachDir = Path.Combine(IntegrationProject.FindLastSession(runtime), "attach");
            var attachedInTime = Polling.WaitUntil(
                () => Directory.EnumerateFileSystemEntries(attachDir).Any(), TimeSpan.FromSeconds(60));
            if (!attachedInTime)
            {
                throw new InvalidOperationException($"pen attach didn't attach: {attached.OutputSoFar}");
            }
            owner.Pen.Signal("KILL");
            owner.Pen.WaitForExit();
            File.WriteAllText(Path.Combine(Home.SeedDir, ".deferred"), "deferred\n");

            WhileAttached = RunSeeded("[ -e ~/.deferred ] || echo deferred=absent").RequireSuccess();

            attached.Signal("TERM");
            attached.WaitForExit();
            var worktree = CreateEmptyProject(".pen-integration-seed-wt.");
            Directory.Delete(worktree.Dir);
            Seeded.RunGit("worktree", "add", "-q", "--detach", worktree.Dir);
            FromWorktree = Cli.WithWorkingDirectory(worktree.Dir).Run("run", "bash", "-c", """
                [ -e ~/.deferred ] && echo deferred=present; echo "memory=$(cat ~/.claude/projects/*/memory/MEMORY.md)"
                """).RequireSuccess();
        }

        private ClaudeResult? RunClaude()
        {
            if (IntegrationEnvironment.FindCredential("CLAUDE_CODE_OAUTH_TOKEN") is not { } token)
                return null;
            Home.WriteConfig("[env]", $"CLAUDE_CODE_OAUTH_TOKEN = \"{token}\"");
            var prompt = RunSeededWithTool("claude", "timeout", "300", "claude", "-p", """
                Create a file named perm-check.txt containing "ok", then commit it with git (message "perm check"). Reply "done".
                """);
            var wrote = File.Exists(Path.Combine(Seeded.Dir, "perm-check.txt"));
            var author = Seeded.RunGit("log", "-1", "--format=%an").TrimEnd('\n');
            var fetch = RunSeededWithTool(
                "claude", "timeout", "300", "claude", "-p", "Fetch https://example.com and show me its title.");
            return new ClaudeResult(prompt, wrote, author, fetch);
        }

        private CommandResult? RunCodex()
        {
            if (IntegrationEnvironment.FindCredential("OPENAI_API_KEY") is not { } key)
                return null;
            Home.WriteConfig("[env]", $"OPENAI_API_KEY = \"{key}\"");
            return RunSeededWithTool(
                "codex", "timeout", "300", "codex", "exec", "Fetch https://example.com and show me its title.");
        }

        private CommandResult RunSeeded(string script) =>
            Cli.WithWorkingDirectory(Seeded.Dir).Run("run", "bash", "-c", script);

        private CommandResult RunSeededWithTool(string tool, params string[] command) =>
            Cli.WithWorkingDirectory(Seeded.Dir).Run(["--tool", tool, "run", .. command]);

        private void WriteSeedFile(string relative, string text) =>
            WriteFile(Path.Combine(Home.SeedDir, relative), text);

        private static void WriteFile(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        /// <summary>Replaces a file by rename, as editors save.</summary>
        /// <remarks>On OrbStack, a host file rewritten in place can look unchanged to a new container for several
        /// seconds.</remarks>
        private static void ReplaceFile(string path, string text)
        {
            File.WriteAllText(path + ".new", text);
            File.Move(path + ".new", path, overwrite: true);
        }
    }
}

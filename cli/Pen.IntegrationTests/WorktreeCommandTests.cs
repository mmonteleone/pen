using System.Text.RegularExpressions;

namespace Pen.IntegrationTests;

/// <summary>pen worktree add while sessions run in the main checkout: they're paused for its Git calls and running
/// again after, their ends say nothing about the new entry unless an agent changed its config.worktree, .git/config
/// is left byte for byte, no filter driver, hook named in config or LFS smudge runs, a session starts in the new
/// worktree, and add refuses a planted hazard, an open session whose container isn't running, and a .git/CONFIG
/// edit.</summary>
/// <remarks>
/// The filter drivers and hooks write a marker in the fixture's scratch dir if they run; the new worktrees go there
/// too, since pen worktree add refuses a path inside a Git working tree.
/// </remarks>
public sealed class WorktreeCommandTests(WorktreeCommandTests.Fixture fixture)
    : IClassFixture<WorktreeCommandTests.Fixture>
{
    [Fact(DisplayName = "pen worktree add succeeds while two sessions run in the main checkout")]
    public void AddSucceeds() => IntegrationAssert.Succeeded(fixture.AddResult);

    [Fact(DisplayName = "...says where it is and how to start a session there")]
    public void AddSaysHowToStart() =>
        IntegrationAssert.Contains(fixture.AddResult, $"cd '{fixture.Worktree}' && pen claude");

    [Fact(DisplayName = "...checks out the new branch from origin/main")]
    public void AddChecksOut() =>
        Assert.True(fixture.NewBranch == "feature" && fixture.CheckedOutContent == "committed\n",
            $"branch {fixture.NewBranch}, content {fixture.CheckedOutContent}; {fixture.AddResult.Describe()}");

    [Fact(DisplayName = "...and both sessions' agents are running again afterwards, not paused")]
    public void SessionsRunAgain() =>
        Assert.True(fixture.AgentStatesAfterAdd.Count == 2 && fixture.AgentStatesAfterAdd.All(s => s == "running"),
            string.Join(", ", fixture.AgentStatesAfterAdd));

    [Fact(DisplayName = "-b feature origin/main leaves .git/config byte for byte unchanged (no tracking set up)")]
    public void GitConfigUnchanged() => Assert.True(fixture.GitConfigUnchanged, fixture.AddResult.Describe());

    [Fact(DisplayName = "no configured filter driver or hook named in config runs during add, ones only for the new " +
        "branch included")]
    public void NoFilterOrHookRuns() => Assert.True(fixture.Markers.Count == 0, string.Join(", ", fixture.Markers));

    [Fact(DisplayName = "...and the LFS pointer stays a pointer")]
    public void LfsPointerStays() => Assert.Equal(Fixture.LfsPointer, fixture.CheckedOutPointer);

    [Fact(DisplayName = "...which add says")]
    public void AddSaysFiltersWereOff() => IntegrationAssert.Contains(fixture.AddResult, "git lfs pull");

    [Fact(DisplayName = "the add left a vouching record for the config.worktree Git copied")]
    public void RecordWritten() => Assert.True(fixture.RecordWritten);

    [Fact(DisplayName = "a session started in the new worktree succeeds")]
    public void SessionInTheNewWorktree() =>
        Assert.True(fixture.NewWorktreeSession.ExitCode == 0 && fixture.NewWorktreeSession.HasStdoutLine("in-wt"),
            fixture.NewWorktreeSession.Describe());

    [Fact(DisplayName = "...and leaves Git's config.worktree there")]
    public void NewWorktreeSessionKeepsTheConfig() =>
        Assert.True(fixture.ConfigKeptAfterNewWorktreeSession, fixture.NewWorktreeSession.Describe());

    [Fact(DisplayName = "the end of a main-checkout session that was running reports nothing about the new entry")]
    public void UnchangedSessionEndsClean() =>
        Assert.Multiple(
            () => IntegrationAssert.Succeeded(fixture.UnchangedSession),
            () => IntegrationAssert.Lacks(fixture.UnchangedSession, "wt-add"),
            () => IntegrationAssert.Lacks(fixture.UnchangedSession, "config.worktree"),
            () => Assert.True(fixture.ConfigKeptAfterUnchangedSession, fixture.UnchangedSession.Describe()));

    [Fact(DisplayName = "the end of one whose agent named a hook in the new entry's config.worktree quarantines it")]
    public void ChangedConfigIsQuarantined() =>
        Assert.Multiple(
            () => IntegrationAssert.Contains(fixture.ChangingSession, "config.worktree"),
            () => Assert.True(fixture.ChangedConfigQuarantined, fixture.ChangingSession.Describe()));

    [Fact(DisplayName = "...so host Git in the new worktree doesn't run that hook afterwards")]
    public void AgentsHookDoesntRunAfterwards() =>
        Assert.True(fixture.AgentHookRanAfterwards == false, fixture.ChangingSession.Describe());

    [Fact(DisplayName = "a planted hazard in .git makes add refuse, with nothing made")]
    public void HazardRefuses() =>
        Assert.Multiple(
            () => IntegrationAssert.Refused(fixture.WithHazard, "deal with the files above first"),
            () => Assert.False(fixture.HazardWorktreeMade));

    [Fact(DisplayName = "an open session whose container isn't running makes add refuse")]
    public void StoppedContainerRefuses() =>
        Assert.Multiple(
            () => IntegrationAssert.Refused(fixture.WithStoppedAgent, "a session is starting or ending in this repo"),
            () => Assert.False(fixture.StoppedAgentWorktreeMade));

    [Fact(DisplayName = "on a case-insensitive filesystem, a session's write to .git/CONFIG makes add refuse")]
    public void ConfigCaseVariantRefuses()
    {
        Assert.SkipUnless(fixture.CaseVariantReachedConfig,
            "skipped: the session's write to .git/CONFIG didn't change .git/config (a case-sensitive filesystem)");
        Assert.Multiple(
            () => IntegrationAssert.Refused(fixture.WithCaseVariant, "protected files differ"),
            () => Assert.False(fixture.CaseVariantWorktreeMade));
    }

    [Fact(DisplayName = "...and that session's end puts .git/config back")]
    public void CaseVariantSessionRestoresConfig()
    {
        Assert.SkipUnless(fixture.CaseVariantReachedConfig,
            "skipped: the session's write to .git/CONFIG didn't change .git/config (a case-sensitive filesystem)");
        Assert.True(fixture.ConfigRestoredAfterCaseVariant, fixture.CaseVariantSession.Describe());
    }

    public sealed class Fixture : IntegrationFixture
    {
        internal const string LfsPointer =
            "version https://git-lfs.github.com/spec/v1\noid sha256:0000000000000000\nsize 1\n";

        private const string WorktreeConfig = "[core]\n\tsparseCheckout = false\n";

        internal CommandResult AddResult { get; private set; } = null!;

        internal string Worktree { get; private set; } = null!;

        internal string NewBranch { get; private set; } = "";

        internal string CheckedOutContent { get; private set; } = "";

        internal string CheckedOutPointer { get; private set; } = "";

        internal IReadOnlyList<string> AgentStatesAfterAdd { get; private set; } = [];

        internal bool GitConfigUnchanged { get; private set; }

        /// <summary>Gets the markers the filter drivers left, which they write whenever one runs.</summary>
        internal IReadOnlyList<string> Markers { get; private set; } = [];

        internal bool RecordWritten { get; private set; }

        internal CommandResult NewWorktreeSession { get; private set; } = null!;

        internal bool ConfigKeptAfterNewWorktreeSession { get; private set; }

        internal CommandResult UnchangedSession { get; private set; } = null!;

        internal bool ConfigKeptAfterUnchangedSession { get; private set; }

        internal CommandResult ChangingSession { get; private set; } = null!;

        internal bool ChangedConfigQuarantined { get; private set; }

        /// <summary>
        /// Gets whether the agent's hook ran when host Git updated a ref in the new worktree, or null if that failed.
        /// </summary>
        internal bool? AgentHookRanAfterwards { get; private set; }

        internal CommandResult WithHazard { get; private set; } = null!;

        internal bool HazardWorktreeMade { get; private set; }

        internal CommandResult WithStoppedAgent { get; private set; } = null!;

        internal bool StoppedAgentWorktreeMade { get; private set; }

        internal bool CaseVariantReachedConfig { get; private set; }

        internal CommandResult WithCaseVariant { get; private set; } = null!;

        internal bool CaseVariantWorktreeMade { get; private set; }

        internal CommandResult CaseVariantSession { get; private set; } = null!;

        internal bool ConfigRestoredAfterCaseVariant { get; private set; }

        private string GitDir => Path.Combine(Project.Dir, ".git");

        private string GitConfig => Path.Combine(GitDir, "config");

        private string Entry => Path.Combine(GitDir, "worktrees", "wt-add");

        private string CopiedConfig => Path.Combine(Entry, "config.worktree");

        private string MarkerDir => Path.Combine(Scratch, "markers");

        private Regex Agent => new($"^{Key}-.*-agent$");

        protected override void Prepare()
        {
            SetUpRepo();
            RunAddWhileSessionsRun();
            RunWithHazard();
            RunWithStoppedAgent();
            RunWithCaseVariant();
        }

        /// <summary>
        /// Commits files that filter drivers would convert, sets the drivers and hooks named in config up (one of
        /// each only for branch feature) to write a marker, turns on per-worktree config with a config.worktree for
        /// Git to copy, and makes origin/main.
        /// </summary>
        /// <remarks>
        /// The hooks come last: host Git here runs them from then on. One makes hook.reference-transaction.enabled
        /// the switch of a hook by that name rather than of the event, so only turning each hook off by name stops
        /// the others.
        /// </remarks>
        private void SetUpRepo()
        {
            Directory.CreateDirectory(MarkerDir);
            File.WriteAllText(Path.Combine(Project.Dir, ".gitattributes"),
                "*.txt filter=planted\n*.dat filter=onbranch\n*.bin filter=lfs\n");
            File.WriteAllText(Path.Combine(Project.Dir, "a.txt"), "committed\n");
            File.WriteAllText(Path.Combine(Project.Dir, "b.dat"), "committed\n");
            File.WriteAllText(Path.Combine(Project.Dir, "c.bin"), LfsPointer);
            Project.RunGit("add", ".gitattributes", "a.txt", "b.dat", "c.bin");
            Project.RunGit([.. IntegrationGit.HostGitSettings, "commit", "-qm", "filtered files"]);
            Project.RunGit("update-ref", "refs/remotes/origin/main", "HEAD");
            Project.RunGit("config", "remote.origin.url", "file:///nonexistent");
            Project.RunGit("config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");
            Project.RunGit("config", "filter.planted.smudge", Smudge("planted"));
            Project.RunGit("config", "filter.planted.required", "true");
            Project.RunGit("config", "filter.lfs.smudge", Smudge("lfs"));
            Project.RunGit("config", "filter.lfs.process", Smudge("lfs-process"));
            Project.RunGit("config", "includeIf.onbranch:feature.path", "onbranch.inc");
            File.WriteAllText(Path.Combine(GitDir, "onbranch.inc"),
                $"[filter \"onbranch\"]\n\tsmudge = \"{Smudge("onbranch")}\"\n" + ConfigHook("onbranch-hook"));
            Project.RunGit("config", "extensions.worktreeConfig", "true");
            File.WriteAllText(Path.Combine(GitDir, "config.worktree"), WorktreeConfig);
            File.AppendAllText(GitConfig,
                ConfigHook("planted-hook") + "[hook \"reference-transaction\"]\n\tparallel = true\n");
        }

        /// <summary>
        /// Config naming a hook that writes the marker <paramref name="name"/> on the events add has.
        /// </summary>
        private string ConfigHook(string name) =>
            $"[hook \"{name}\"]\n\tcommand = \"echo {name} >> {MarkerDir}/{name}\"\n" +
            "\tevent = reference-transaction\n\tevent = post-checkout\n\tevent = post-index-change\n";

        /// <summary>A filter command that writes the marker <paramref name="name"/> and passes its input on.</summary>
        private string Smudge(string name) => $"sh -c 'echo {name} >> {MarkerDir}/{name}; cat'";

        /// <summary>
        /// Starts two sessions in the main checkout, adds the worktree, starts a session there, then ends the first
        /// session as it was and the second after its agent names a hook in the new entry's config.worktree.
        /// </summary>
        private void RunAddWhileSessionsRun()
        {
            var unchanged = Track(Cli.Start("run", "bash", "-c", WaitFor("stop-unchanged")));
            var agents = WaitForAgents(1, unchanged);
            var changing = Track(Cli.Start("run", "bash", "-c",
                WaitFor("stop-changing") + "; printf '[hook \"agent\"]\\n\\tcommand = echo agent >> " +
                $"{MarkerDir}/agent\\n\\tevent = reference-transaction\\n' >> " +
                ".git/worktrees/wt-add/config.worktree"));
            agents = WaitForAgents(2, changing);

            Worktree = Path.Combine(Scratch, "wt-add");
            var before = File.ReadAllBytes(GitConfig);
            AddResult = Cli.Run("worktree", "add", "-b", "feature", Worktree, "origin/main");
            GitConfigUnchanged = before.AsSpan().SequenceEqual(File.ReadAllBytes(GitConfig));
            AgentStatesAfterAdd = [.. agents.Select(ReadState)];
            Markers = Files.ListNames(MarkerDir);
            if (AddResult.ExitCode == 0)
            {
                NewBranch = IntegrationGit.Run(Worktree, "branch", "--show-current").TrimEnd('\n');
                CheckedOutContent = File.ReadAllText(Path.Combine(Worktree, "b.dat"));
                CheckedOutPointer = File.ReadAllText(Path.Combine(Worktree, "c.bin"));
                RecordWritten = File.Exists(Path.Combine(RuntimeDir, "worktrees", Files.HashPath(Entry)));
                NewWorktreeSession = Cli.WithWorkingDirectory(Worktree).Run("run", "echo", "in-wt");
                ConfigKeptAfterNewWorktreeSession = File.ReadAllText(CopiedConfig) == WorktreeConfig;
            }
            else
            {
                NewWorktreeSession = AddResult;
            }

            UnchangedSession = Stop(unchanged, "stop-unchanged");
            ConfigKeptAfterUnchangedSession = File.Exists(CopiedConfig);
            ChangingSession = Stop(changing, "stop-changing");
            ChangedConfigQuarantined = !File.Exists(CopiedConfig) && File.Exists(CopiedConfig + ".pen-quarantine");
            if (AddResult.ExitCode == 0)
            {
                // As the user's own Git would, after the session: the host's hooks above run, the agent's mustn't.
                var updated = IntegrationGit.CreateCommand(Worktree, "update-ref", "refs/pen-canary", "HEAD").Run();
                AgentHookRanAfterwards = updated.ExitCode == 0 ? File.Exists(Path.Combine(MarkerDir, "agent")) : null;
            }
        }

        /// <summary>Plants a .git/commondir, as an agent could, and runs add.</summary>
        private void RunWithHazard()
        {
            var commondir = Path.Combine(GitDir, "commondir");
            File.WriteAllText(commondir, "../elsewhere\n");
            var path = Path.Combine(Scratch, "wt-hazard");
            WithHazard = Cli.Run("worktree", "add", "--detach", path);
            HazardWorktreeMade = Files.Exists(path);
            // The check moved it aside; it was never the user's.
            File.Delete(commondir + ".pen-quarantine");
        }

        /// <summary>
        /// Stops a session's pen, kills its agent so the session is open with no running container, runs add, then
        /// lets the pen end the session.
        /// </summary>
        private void RunWithStoppedAgent()
        {
            var session = Track(Cli.Start("run", "sleep", "120"));
            var agent = WaitForAgents(1, session).Single();
            session.Signal("STOP");
            try
            {
                Docker.Run("kill", agent).RequireSuccess();
                var path = Path.Combine(Scratch, "wt-stopped");
                WithStoppedAgent = Cli.Run("worktree", "add", "--detach", path);
                StoppedAgentWorktreeMade = Files.Exists(path);
            }
            finally
            {
                session.Signal("CONT");
            }
            session.WaitForExit();
        }

        /// <summary>Has an agent append to .git/CONFIG, and runs add if that reached .git/config.</summary>
        private void RunWithCaseVariant()
        {
            var before = File.ReadAllBytes(GitConfig);
            var session = Track(Cli.Start("run", "bash", "-c",
                "printf '[integration]\\n\\tcase = variant\\n' >> .git/CONFIG; echo wrote; " + WaitFor("stop-case")));
            WaitForAgents(1, session);
            if (!Polling.WaitUntil(() => session.OutputSoFar.Contains("wrote", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(30)))
            {
                throw new InvalidOperationException($"the agent didn't write .git/CONFIG: {session.OutputSoFar}");
            }
            CaseVariantReachedConfig = !before.AsSpan().SequenceEqual(File.ReadAllBytes(GitConfig));
            var path = Path.Combine(Scratch, "wt-case");
            WithCaseVariant = Cli.Run("worktree", "add", "--detach", path);
            CaseVariantWorktreeMade = Files.Exists(path);
            CaseVariantSession = Stop(session, "stop-case");
            ConfigRestoredAfterCaseVariant = before.AsSpan().SequenceEqual(File.ReadAllBytes(GitConfig));
        }

        /// <summary>A bash loop that waits for <paramref name="file"/> to appear in the project.</summary>
        private static string WaitFor(string file) => $"while [ ! -e {file} ]; do sleep 0.2; done";

        /// <summary>Waits until <paramref name="count"/> agents run, and returns their names.</summary>
        private IReadOnlyList<string> WaitForAgents(int count, RunningCommand started)
        {
            if (!Polling.WaitForContainers(Agent.ToString(), count))
                throw new InvalidOperationException($"the session didn't start: {started.OutputSoFar}");
            var agent = Agent;
            return [.. Docker.ListRunningNames().Where(name => agent.IsMatch(name))];
        }

        /// <summary>Gets a container's status, as docker inspect gives it: running, paused, exited.</summary>
        private static string ReadState(string container) =>
            Docker.Run("inspect", "-f", "{{.State.Status}}", container).CapturedStdout;

        /// <summary>Creates <paramref name="file"/> in the project, so the session waiting for it ends.</summary>
        private CommandResult Stop(RunningCommand session, string file)
        {
            File.WriteAllText(Path.Combine(Project.Dir, file), "");
            var result = session.WaitForExit();
            File.Delete(Path.Combine(Project.Dir, file));
            return result;
        }
    }
}

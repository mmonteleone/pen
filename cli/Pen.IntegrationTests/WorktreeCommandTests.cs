using System.Globalization;
using System.Text.RegularExpressions;
using Pen.TestSupport;

namespace Pen.IntegrationTests;

/// <summary>pen worktree add while sessions run in the main checkout: sessions without Docker-in-Docker aren't paused
/// (the git filter refuses their agents' hazards as they're made), their ends say nothing about the new entry (the
/// filter refuses an agent's change to its config.worktree), .git/config is left byte for byte, no filter driver, hook
/// named in config or LFS smudge runs, and a session starts in the new worktree. A --docker session is paused, agent
/// and dind, for add's Git calls, which refuse a hazard planted in .git while it runs, and refuse when its container
/// isn't running. A .git/CONFIG edit doesn't reach .git/config. Then pen worktree remove: it refuses while a session
/// runs in the worktree, removes one while a session runs in the main checkout (which it doesn't pause, and whose end
/// says nothing about the removed entry) with no filter driver or hook running, and its Docker-in-Docker volume and
/// approvals with it, leaves nothing with --force when an agent made a directory there unwritable, keeps another
/// worktree's prunable entry, and refuses a worktree with another inside it.</summary>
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

    [Fact(DisplayName = "...without pausing either session, as neither has Docker-in-Docker")]
    public void AddPausesNeitherSession() => Assert.Empty(fixture.PausedDuringAdd);

    [Fact(DisplayName = "...and both sessions' agents are running afterwards")]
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

    [Fact(DisplayName = "an agent naming a hook in the new entry's config.worktree is refused, leaving Git's there")]
    public void ChangedConfigIsRefused() =>
        Assert.True(fixture.ChangedConfigKept, fixture.ChangingSession.Describe());

    [Fact(DisplayName = "...so host Git in the new worktree doesn't run that hook afterwards")]
    public void AgentsHookDoesntRunAfterwards()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        Assert.True(fixture.AgentHookRanAfterwards == false, fixture.ChangingSession.Describe());
    }

    [Fact(DisplayName = "with a --docker session running, a hazard planted in .git makes add refuse, with nothing " +
        "made")]
    public void HazardRefuses() =>
        Assert.Multiple(
            () => IntegrationAssert.Refused(fixture.WithHazard, "deal with the files above first"),
            () => Assert.False(fixture.HazardWorktreeMade));

    [Fact(DisplayName = "...having paused that session's agent and dind for its checks")]
    public void AddPausesTheDockerSession() =>
        Assert.True(fixture.PausedDuringHazard.Contains(fixture.DockerAgent)
                && fixture.PausedDuringHazard.Any(name => name.EndsWith("-dind", StringComparison.Ordinal)),
            $"paused: {string.Join(", ", fixture.PausedDuringHazard)}; {fixture.WithHazard.Describe()}");

    [Fact(DisplayName = "...which runs again afterwards, and ends without a Git warning")]
    public void DockerSessionRunsAgainAndEndsClean() =>
        Assert.Multiple(
            () => Assert.Equal("running", fixture.DockerAgentStateAfterAdd),
            () => IntegrationAssert.Succeeded(fixture.DockerSession),
            () => IntegrationAssert.LacksGitWarning(fixture.DockerSession));

    [Fact(DisplayName = "an open --docker session whose container isn't running makes add refuse")]
    public void StoppedContainerRefuses() =>
        Assert.Multiple(
            () => IntegrationAssert.Refused(fixture.WithStoppedAgent, "a session is starting or ending in this repo"),
            () => Assert.False(fixture.StoppedAgentWorktreeMade));

    [Fact(DisplayName = "a session's write to .git/CONFIG doesn't reach .git/config")]
    public void ConfigCaseVariantDoesntReachConfig() => Assert.False(fixture.CaseVariantReachedConfig);

    [Fact(DisplayName = "pen worktree remove refuses while a session runs in that worktree, and leaves it")]
    public void RemoveRefusesWhileASessionRunsThere() =>
        Assert.Multiple(
            () => IntegrationAssert.Refused(fixture.RemoveWhileBusy, "while a session is running in it"),
            () => Assert.True(fixture.BusyWorktreeKept));

    [Fact(DisplayName = "pen worktree remove removes a worktree and its entry while a session runs in the main " +
        "checkout")]
    public void RemoveSucceeds() =>
        Assert.Multiple(
            () => IntegrationAssert.Succeeded(fixture.RemoveResult),
            () => Assert.True(fixture.RemovedWorktreeGone && fixture.RemovedEntryGone,
                fixture.RemoveResult.Describe()));

    [Fact(DisplayName = "...without pausing that session, which has no Docker-in-Docker")]
    public void RemovePausesNoSession() => Assert.Empty(fixture.PausedDuringRemove);

    [Fact(DisplayName = "...and that session's agent is running afterwards")]
    public void SessionRunsAgainAfterRemove() => Assert.Equal("running", fixture.AgentStateAfterRemove);

    [Fact(DisplayName = "...with no configured filter driver or hook named in config running in Git's check of " +
        "the worktree")]
    public void NoFilterOrHookRunsInRemove() =>
        Assert.True(fixture.MarkersFromRemove.Count == 0, string.Join(", ", fixture.MarkersFromRemove));

    [Fact(DisplayName = "...and removes the worktree's Docker-in-Docker volume and approvals, saying so of the volume")]
    public void RemoveTakesTheVolumeAndApprovals() =>
        Assert.Multiple(
            () => Assert.True(fixture.DindVolumeGone, fixture.RemoveResult.Describe()),
            () => Assert.True(fixture.ApprovalsGone),
            () => IntegrationAssert.Contains(fixture.RemoveResult, "removed its Docker-in-Docker volume"));

    [Fact(DisplayName = "...and the end of that session, whose filter served the removed entry read-only, says " +
        "nothing about it")]
    public void SessionEndAfterRemoveIsClean() =>
        Assert.Multiple(
            () => IntegrationAssert.Succeeded(fixture.SessionEndAfterRemove),
            () => IntegrationAssert.LacksGitWarning(fixture.SessionEndAfterRemove),
            () => IntegrationAssert.Lacks(fixture.SessionEndAfterRemove, "pen-quarantine"),
            () => IntegrationAssert.Lacks(fixture.SessionEndAfterRemove, "wt-rm"));

    [Fact(DisplayName = "pen worktree remove --force with an unwritable directory in the worktree leaves nothing " +
        "behind")]
    public void ForceLeavesNothing() =>
        Assert.Multiple(
            () => IntegrationAssert.Succeeded(fixture.ForceResult),
            () => Assert.True(fixture.ForceLeftNothing, fixture.ForceResult.Describe()));

    [Fact(DisplayName = "...and another worktree's prunable entry survives it")]
    public void PrunableEntrySurvives() => Assert.True(fixture.PrunableEntrySurvived, fixture.ForceResult.Describe());

    [Fact(DisplayName = "pen worktree remove refuses a worktree with another worktree inside it, even with --force")]
    public void NestedWorktreeRefuses() =>
        Assert.Multiple(
            () => IntegrationAssert.Refused(fixture.NestedResult, "is inside it"),
            () => Assert.True(fixture.NestedKept));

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

        /// <summary>Gets the containers Docker paused while pen worktree add ran beside the two sessions.</summary>
        internal IReadOnlyList<string> PausedDuringAdd { get; private set; } = [];

        internal bool GitConfigUnchanged { get; private set; }

        /// <summary>Gets the markers the filter drivers left, which they write whenever one runs.</summary>
        internal IReadOnlyList<string> Markers { get; private set; } = [];

        internal bool RecordWritten { get; private set; }

        internal CommandResult NewWorktreeSession { get; private set; } = null!;

        internal bool ConfigKeptAfterNewWorktreeSession { get; private set; }

        internal CommandResult UnchangedSession { get; private set; } = null!;

        internal bool ConfigKeptAfterUnchangedSession { get; private set; }

        internal CommandResult ChangingSession { get; private set; } = null!;

        /// <summary>Gets whether the new entry's config.worktree was still what Git copied, and nothing quarantined,
        /// after the session whose agent tried to name a hook in it.</summary>
        internal bool ChangedConfigKept { get; private set; }

        /// <summary>
        /// Gets whether the agent's hook ran when host Git updated a ref in the new worktree, or null if that failed.
        /// </summary>
        internal bool? AgentHookRanAfterwards { get; private set; }

        internal CommandResult WithHazard { get; private set; } = null!;

        internal bool HazardWorktreeMade { get; private set; }

        /// <summary>Gets the --docker session's agent container.</summary>
        internal string DockerAgent { get; private set; } = "";

        /// <summary>Gets the containers Docker paused while that add ran.</summary>
        internal IReadOnlyList<string> PausedDuringHazard { get; private set; } = [];

        internal string DockerAgentStateAfterAdd { get; private set; } = "";

        internal CommandResult DockerSession { get; private set; } = null!;

        internal CommandResult WithStoppedAgent { get; private set; } = null!;

        internal bool StoppedAgentWorktreeMade { get; private set; }

        internal bool CaseVariantReachedConfig { get; private set; }

        internal CommandResult RemoveWhileBusy { get; private set; } = null!;

        internal bool BusyWorktreeKept { get; private set; }

        internal CommandResult RemoveResult { get; private set; } = null!;

        internal bool RemovedWorktreeGone { get; private set; }

        internal bool RemovedEntryGone { get; private set; }

        internal string AgentStateAfterRemove { get; private set; } = "";

        /// <summary>Gets the containers Docker paused while that remove ran.</summary>
        internal IReadOnlyList<string> PausedDuringRemove { get; private set; } = [];

        /// <summary>Gets the markers that appeared during the remove, which filter drivers and hooks write.</summary>
        internal IReadOnlyList<string> MarkersFromRemove { get; private set; } = [];

        internal bool DindVolumeGone { get; private set; }

        internal bool ApprovalsGone { get; private set; }

        internal CommandResult SessionEndAfterRemove { get; private set; } = null!;

        internal CommandResult ForceResult { get; private set; } = null!;

        internal bool ForceLeftNothing { get; private set; }

        internal bool PrunableEntrySurvived { get; private set; }

        internal CommandResult NestedResult { get; private set; } = null!;

        internal bool NestedKept { get; private set; }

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
            RunRemoveWhileSessionsRun();
            RunRemoveWithForce();
            RunRemoveOfANestedWorktree();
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
            Project.RunGit("add", ".gitattributes", "a.txt", "b.dat");
            // Staged as is: a machine with git-lfs installed would turn the pointer into one for the pointer's text.
            var pointerBlob = Project.RunGit("hash-object", "-w", "--no-filters", "c.bin").Trim();
            Project.RunGit("update-index", "--add", "--cacheinfo", $"100644,{pointerBlob},c.bin");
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
            var started = DateTimeOffset.UtcNow;
            AddResult = Cli.Run("worktree", "add", "-b", "feature", Worktree, "origin/main");
            PausedDuringAdd = ListPaused(started);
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
            ChangedConfigKept = File.Exists(CopiedConfig) && File.ReadAllText(CopiedConfig) == WorktreeConfig
                && !File.Exists(CopiedConfig + ".pen-quarantine");
            if (AddResult.ExitCode == 0)
            {
                // As the user's own Git would, after the session: the host's hooks above run, the agent's mustn't.
                var updated = IntegrationGit.CreateCommand(Worktree, "update-ref", "refs/pen-canary", "HEAD").Run();
                AgentHookRanAfterwards = updated.ExitCode == 0 ? File.Exists(Path.Combine(MarkerDir, "agent")) : null;
            }
        }

        /// <summary>
        /// With a --docker session running, plants a .git/commondir, as a container in its Docker-in-Docker could
        /// through a non-recursive bind, and runs add; then ends the session.
        /// </summary>
        private void RunWithHazard()
        {
            var session = Track(Cli.Start("--docker", "run", "bash", "-c", WaitFor("stop-docker")));
            DockerAgent = WaitForAgents(1, session).Single();
            var commondir = Path.Combine(GitDir, "commondir");
            File.WriteAllText(commondir, "../elsewhere\n");
            var path = Path.Combine(Scratch, "wt-hazard");
            var started = DateTimeOffset.UtcNow;
            WithHazard = Cli.Run("worktree", "add", "--detach", path);
            PausedDuringHazard = ListPaused(started);
            HazardWorktreeMade = Files.Exists(path);
            DockerAgentStateAfterAdd = ReadState(DockerAgent);
            // The check moved it aside; it was never the user's.
            File.Delete(commondir + ".pen-quarantine");
            DockerSession = Stop(session, "stop-docker");
        }

        /// <summary>
        /// Stops a --docker session's pen, kills its agent so the session is open with no running container, runs add,
        /// then lets the pen end the session.
        /// </summary>
        private void RunWithStoppedAgent()
        {
            var session = Track(Cli.Start("--docker", "run", "sleep", "120"));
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

        /// <summary>Has an agent append to .git/CONFIG, and notes whether that reached .git/config.</summary>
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
            Stop(session, "stop-case");
        }

        /// <summary>
        /// Makes two worktrees with pen worktree add, then with a session in the main checkout (which mounts both
        /// entries read-only) and one in the first worktree, has remove refuse the first; ends that session, removes
        /// the second, whose Docker-in-Docker volume and approvals are there to go too, and ends the main checkout's.
        /// </summary>
        private void RunRemoveWhileSessionsRun()
        {
            var busy = Path.Combine(Scratch, "wt-busy");
            var removed = Path.Combine(Scratch, "wt-rm");
            Cli.Run("worktree", "add", "--detach", busy).RequireSuccess();
            Cli.Run("worktree", "add", "--detach", removed).RequireSuccess();
            var volume = $"{Key}_dind-{Files.HashPath(removed)}";
            Docker.Run("volume", "create", volume).RequireSuccess();
            var approvals = Path.Combine(RuntimeDir, $"trust-{Files.HashPath(removed)}");
            File.WriteAllText(approvals, $"pen-trust 1\ndir {removed}\ndocker\n");

            var main = Track(Cli.Start("run", "bash", "-c", WaitFor("stop-main")));
            var agent = WaitForAgents(1, main).Single();
            var inBusy = Track(Cli.WithWorkingDirectory(busy).Start("run", "bash", "-c", WaitFor("stop-busy")));
            WaitForAgents(2, inBusy);
            RemoveWhileBusy = Cli.Run("worktree", "remove", "--force", busy);
            BusyWorktreeKept = Files.Exists(Path.Combine(busy, "a.txt"));
            File.WriteAllText(Path.Combine(busy, "stop-busy"), "");
            inBusy.WaitForExit();

            var markersBefore = Files.ListNames(MarkerDir);
            var started = DateTimeOffset.UtcNow;
            RemoveResult = Cli.Run("worktree", "remove", removed);
            PausedDuringRemove = ListPaused(started);
            MarkersFromRemove = [.. Files.ListNames(MarkerDir).Except(markersBefore, StringComparer.Ordinal)];
            AgentStateAfterRemove = ReadState(agent);
            RemovedWorktreeGone = !Files.Exists(removed);
            RemovedEntryGone = !Files.Exists(Path.Combine(GitDir, "worktrees", "wt-rm"));
            DindVolumeGone = !Docker.ReadLines("volume", "ls", "-q", "--filter", $"name={volume}").Contains(volume);
            ApprovalsGone = !Files.Exists(approvals);
            SessionEndAfterRemove = Stop(main, "stop-main");
        }

        /// <summary>
        /// Makes a worktree with a directory an agent could have made unwritable in it, and another whose directory
        /// is then moved away, and removes the first with --force.
        /// </summary>
        private void RunRemoveWithForce()
        {
            var forced = Path.Combine(Scratch, "wt-force");
            var gone = Path.Combine(Scratch, "wt-gone");
            Cli.Run("worktree", "add", "--detach", forced).RequireSuccess();
            Cli.Run("worktree", "add", "--detach", gone).RequireSuccess();
            Directory.Move(gone, Path.Combine(Scratch, "wt-gone-moved"));
            var locked = Path.Combine(forced, "locked");
            Directory.CreateDirectory(Path.Combine(locked, "deeper"));
            File.WriteAllText(Path.Combine(locked, "deeper", "file"), "agent's\n");
            File.WriteAllText(Path.Combine(locked, "file"), "agent's\n");
            File.SetUnixFileMode(Path.Combine(locked, "deeper"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            ForceResult = Cli.Run("worktree", "remove", "--force", forced);
            ForceLeftNothing = !Files.Exists(forced);
            PrunableEntrySurvived = Files.IsDirectory(Path.Combine(GitDir, "worktrees", "wt-gone"));
        }

        /// <summary>
        /// Makes a worktree inside another with host Git, as pen worktree add won't, and removes the outer one.
        /// </summary>
        /// <remarks>
        /// The inner one isn't checked out: the repo's stand-in LFS process filter doesn't speak Git's filter
        /// protocol, so a checkout through it fails on Linux, and the test only needs the entry and its .git file.
        /// </remarks>
        private void RunRemoveOfANestedWorktree()
        {
            var outer = Path.Combine(Scratch, "wt-outer");
            var inner = Path.Combine(outer, "inner");
            Cli.Run("worktree", "add", "--detach", outer).RequireSuccess();
            IntegrationGit.RunHostGit(Project.Dir, "worktree", "add", "--no-checkout", "--detach", inner);

            NestedResult = Cli.Run("worktree", "remove", "--force", outer);
            NestedKept = Files.Exists(Path.Combine(outer, "a.txt")) && Files.Exists(Path.Combine(inner, ".git"));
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

        /// <summary>Lists this project's containers Docker paused from <paramref name="since"/> until now.</summary>
        private IReadOnlyList<string> ListPaused(DateTimeOffset since)
        {
            var from = (since.ToUnixTimeSeconds() - 1).ToString(CultureInfo.InvariantCulture);
            var until = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1).ToString(CultureInfo.InvariantCulture);
            return [.. Docker.ReadLines("events", "--since", from, "--until", until, "--filter", "type=container",
                    "--filter", "event=pause", "--format", "{{.Actor.Attributes.name}}")
                .Where(name => name.StartsWith(Key + "-", StringComparison.Ordinal))];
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

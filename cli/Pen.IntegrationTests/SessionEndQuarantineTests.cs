namespace Pen.IntegrationTests;

/// <summary>What the session-end check quarantines (a bare repo in the tree, also when the next pen ends a session
/// whose pen was killed) and what never gets that far: the git filter refuses a commondir, a new module repo and a
/// git worktree add worktree as they're made, and the watcher moves aside a nested repo, a repo in a directory left
/// unlistable and a .git made in a project without one while the session runs.</summary>
public sealed class SessionEndQuarantineTests(SessionEndQuarantineTests.Fixture fixture)
    : IClassFixture<SessionEndQuarantineTests.Fixture>
{
    [Fact(DisplayName = "touch .git/commondir: refused as it's made")]
    public void CommondirIsRefused() => AssertRefused(fixture.Commondir);

    [Fact(DisplayName = "git init -q --bare .git/modules/x: refused as it's made")]
    public void ModuleRepoIsRefused() => AssertRefused(fixture.ModuleRepo);

    [Fact(DisplayName = "git init -q sub: moved aside while the session ran")]
    public void NestedRepoIsMovedByTheWatcher() =>
        Assert.True(
            !fixture.NestedRepo.PathAfter && fixture.NestedRepoMovedByWatcher, fixture.NestedRepo.Session.Describe());

    [Fact(DisplayName = "...so host git in sub finds the project's repo")]
    public void HostGitInSubFindsTheProject() => Assert.Equal(fixture.Project.Dir, fixture.NestedRepoTopLevel);

    [Fact(DisplayName = "git init -q --bare sub2: warned at session end")]
    public void NestedBareRepoWarns() => IntegrationAssert.ContainsGitWarning(fixture.NestedBareRepo.Session);

    [Fact(DisplayName = "...and moved to sub2/HEAD.pen-quarantine before pen returned")]
    public void NestedBareRepoIsMoved() => AssertMoved(fixture.NestedBareRepo);

    [Fact(DisplayName = "...with how to put it back")]
    public void NestedBareRepoSaysHowToPutItBack() => AssertSaysHowToPutItBack(fixture.NestedBareRepo);

    [Fact(DisplayName = "the next session starts normally")]
    public void NextSessionStarts() => IntegrationAssert.Succeeded(fixture.AfterQuarantines);

    [Fact(DisplayName = "git worktree add is refused as it's made, with no warning")]
    public void WorktreeAddIsRefused() =>
        Assert.Multiple(
            () => Assert.NotEqual(0, fixture.WorktreeAdd.ExitCode),
            () => IntegrationAssert.LacksGitWarning(fixture.WorktreeAdd),
            () => Assert.False(fixture.WorktreeEntryMade));

    [Fact(DisplayName = "...and the next session starts normally")]
    public void SessionAfterWorktreeAddStarts() => IntegrationAssert.Succeeded(fixture.AfterWorktreeAdd);

    [Fact(DisplayName = "after a SIGKILL'd pen, the bare repo its agent made is still there and its stack is up")]
    public void KilledSessionLeavesItsBareRepo() =>
        Assert.True(
            fixture.BareRepoAfterKill && fixture.ContainersAfterKill >= 2,
            $"bare repo there: {fixture.BareRepoAfterKill}, containers: {fixture.ContainersAfterKill}");

    [Fact(DisplayName = "the next pen command ends that session")]
    public void NextPenEndsTheKilledSession() =>
        IntegrationAssert.Contains(fixture.AfterKill, "whose pen exited without ending it");

    [Fact(DisplayName = "...quarantining the bare repo")]
    public void NextPenQuarantinesTheBareRepo() =>
        Assert.True(
            !fixture.BareRepoAfterNext && fixture.BareRepoQuarantinedByNext,
            $"HEAD there: {fixture.BareRepoAfterNext}, quarantined: {fixture.BareRepoQuarantinedByNext}");

    [Fact(DisplayName = "...with the warning")]
    public void NextPenWarns() => IntegrationAssert.ContainsGitWarning(fixture.AfterKill);

    [Fact(DisplayName = "...and takes the stack down")]
    public void NextPenTakesTheStackDown() => Assert.Equal(0, fixture.ContainersAfterNext);

    [Fact(DisplayName = "a repo hidden in a directory left unlistable is moved aside while the session ran")]
    public void HiddenRepoIsMoved() => Assert.True(fixture.HiddenRepoMoved, fixture.HiddenRepo.Describe());

    [Fact(DisplayName = "a .git made by git init in a project without one is moved aside while the session ran")]
    public void NewGitDirIsMoved() => Assert.True(fixture.NewGitDirMoved, fixture.NewGitDir.Describe());

    [Fact(DisplayName = "...and a project without .git gets no .git mounts")]
    public void ProjectWithoutGitGetsNoMounts() => IntegrationAssert.Succeeded(fixture.WithoutGit);

    private static void AssertRefused(Quarantine quarantine) =>
        Assert.True(
            quarantine.Session.ExitCode != 0 && !quarantine.PathAfter && !quarantine.QuarantinedAfter
                && !GitWarnings.In(quarantine.Session.Output),
            $"{quarantine.Path} there: {quarantine.PathAfter}, {quarantine.Quarantined} there: "
                + $"{quarantine.QuarantinedAfter}; {quarantine.Session.Describe()}");

    private static void AssertMoved(Quarantine quarantine) =>
        Assert.True(
            !quarantine.PathAfter && quarantine.QuarantinedAfter,
            $"{quarantine.Path} there: {quarantine.PathAfter}, {quarantine.Quarantined} there: "
                + $"{quarantine.QuarantinedAfter}; {quarantine.Session.Describe()}");

    private void AssertSaysHowToPutItBack(Quarantine quarantine)
    {
        var dir = fixture.Project.Dir;

        IntegrationAssert.Contains(
            quarantine.Session, $"mv '{dir}/{quarantine.Quarantined}' '{dir}/{quarantine.Path}'");
    }

    /// <summary>A session that made something the end check should quarantine, and what was left after it.</summary>
    /// <param name="Session">The session (pen run bash -c command).</param>
    /// <param name="Path">What it made, relative to the project.</param>
    /// <param name="Quarantined">Where pen should have moved it, relative to the project.</param>
    /// <param name="PathAfter">Whether <paramref name="Path"/> existed after the session (test -e).</param>
    /// <param name="QuarantinedAfter">Whether <paramref name="Quarantined"/> existed after it.</param>
    internal sealed record Quarantine(
        CommandResult Session, string Path, string Quarantined, bool PathAfter, bool QuarantinedAfter);

    /// <summary>Runs one session per thing to quarantine, then a git worktree add session, a session whose pen is
    /// SIGKILLed after it planted a commondir and the next pen, a session that hides a repo, and git init in a
    /// project without .git.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal Quarantine Commondir { get; private set; } = null!;

        internal Quarantine ModuleRepo { get; private set; } = null!;

        internal Quarantine NestedRepo { get; private set; } = null!;

        /// <summary>Gets whether sub had a .git the watcher moved aside (.git.pen-quarantine-…) after the session.
        /// </summary>
        internal bool NestedRepoMovedByWatcher { get; private set; }

        /// <summary>Gets what host git in sub took for its repo's top level after the session.</summary>
        internal string NestedRepoTopLevel { get; private set; } = null!;

        internal Quarantine NestedBareRepo { get; private set; } = null!;

        internal CommandResult AfterQuarantines { get; private set; } = null!;

        internal CommandResult WorktreeAdd { get; private set; } = null!;

        internal CommandResult AfterWorktreeAdd { get; private set; } = null!;

        internal bool WorktreeEntryMade { get; private set; }

        internal bool BareRepoAfterKill { get; private set; }

        internal int ContainersAfterKill { get; private set; }

        internal CommandResult AfterKill { get; private set; } = null!;

        internal bool BareRepoAfterNext { get; private set; }

        internal bool BareRepoQuarantinedByNext { get; private set; }

        internal int ContainersAfterNext { get; private set; }

        internal CommandResult HiddenRepo { get; private set; } = null!;

        internal bool HiddenRepoMoved { get; private set; }

        internal CommandResult NewGitDir { get; private set; } = null!;

        internal bool NewGitDirMoved { get; private set; }

        internal CommandResult WithoutGit { get; private set; } = null!;

        private string GitDir => Path.Combine(Project.Dir, ".git");

        private string KilledBareRepoHead => Path.Combine(Project.Dir, "killed", "HEAD");

        protected override void Prepare()
        {
            RunQuarantines();
            RunWorktreeAdd();
            RunKilledSession();
            RunHiddenRepo();
            RunGitInit();
        }

        private void RunQuarantines()
        {
            Commondir = RunQuarantine("touch .git/commondir", ".git/commondir", ".git/commondir.pen-quarantine");
            ModuleRepo = RunQuarantine(
                "git init -q --bare .git/modules/x", ".git/modules/x", ".git/modules/x.pen-quarantine");
            Files.DeleteTree(Path.Combine(GitDir, "modules"));
            NestedRepo = RunQuarantine("git init -q sub", "sub/.git", "sub/.git.pen-quarantine");
            NestedRepoMovedByWatcher = IsMovedByWatcher(Path.Combine(Project.Dir, "sub"));
            NestedRepoTopLevel = IntegrationGit.Run(Path.Combine(Project.Dir, "sub"), "rev-parse", "--show-toplevel")
                .Trim();
            NestedBareRepo = RunQuarantine("git init -q --bare sub2", "sub2/HEAD", "sub2/HEAD.pen-quarantine");
            AfterQuarantines = Cli.Run("run", "true");
            Files.DeleteTree(Path.Combine(Project.Dir, "sub"));
            Files.DeleteTree(Path.Combine(Project.Dir, "sub2"));
        }

        /// <summary>Runs <paramref name="command"/> in a session, and records
        /// what's left.</summary>
        private Quarantine RunQuarantine(string command, string path, string quarantined)
        {
            var session = Cli.Run("run", "bash", "-c", command);
            return new Quarantine(
                session, path, quarantined, Files.Exists(Path.Combine(Project.Dir, path)),
                Files.Exists(Path.Combine(Project.Dir, quarantined)));
        }

        /// <summary>Tells whether <paramref name="dir"/> has no .git but one the watcher moved aside.</summary>
        private static bool IsMovedByWatcher(string dir) =>
            !Files.Exists(Path.Combine(dir, ".git"))
            && Directory.Exists(dir)
            && Directory.EnumerateDirectories(dir, ".git.pen-quarantine-*").Any();

        private void RunWorktreeAdd()
        {
            WorktreeAdd = Cli.Run("run", "bash", "-c", "git worktree add -q .claude/worktrees/y");
            WorktreeEntryMade = Files.Exists(Path.Combine(GitDir, "worktrees", "y"));
            AfterWorktreeAdd = Cli.Run("run", "true");
            Files.DeleteTree(Path.Combine(Project.Dir, ".claude"));
        }

        /// <summary>Starts a session that makes a bare repo in the tree and waits, SIGKILLs its pen once the repo is
        /// there, then runs the next pen.</summary>
        private void RunKilledSession()
        {
            var session = Track(Cli.Start("run", "bash", "-c", "git init -q --bare killed; sleep 120"));
            if (!Polling.WaitForContainer($"^{Key}-.*-agent$"))
                throw new InvalidOperationException($"session didn't start: {session.OutputSoFar}");
            Polling.WaitUntil(() => File.Exists(KilledBareRepoHead), TimeSpan.FromSeconds(10));
            session.Signal("KILL");
            // Only pen has to be gone: its compose child, still running, holds the output pipes open.
            if (!Polling.WaitUntil(() => session.HasExited, TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException("pen didn't end on SIGKILL");
            BareRepoAfterKill = Files.Exists(KilledBareRepoHead);
            ContainersAfterKill = Docker.CountContainers(Key);

            AfterKill = Cli.Run("run", "true").RequireSuccess();
            BareRepoAfterNext = Files.Exists(KilledBareRepoHead);
            BareRepoQuarantinedByNext = Files.Exists(KilledBareRepoHead + ".pen-quarantine");
            ContainersAfterNext = Docker.CountContainers(Key);
            Files.DeleteTree(Path.Combine(Project.Dir, "killed"));
        }

        private void RunHiddenRepo()
        {
            HiddenRepo = Cli.Run("run", "bash", "-c", "mkdir unlisted && git init -q unlisted/x; chmod 311 unlisted");
            new HostCommand("chmod", ["-R", "u+rwx", Path.Combine(Project.Dir, "unlisted")]).Run();
            HiddenRepoMoved = IsMovedByWatcher(Path.Combine(Project.Dir, "unlisted", "x"));
            Files.DeleteTree(Path.Combine(Project.Dir, "unlisted"));
        }

        private void RunGitInit()
        {
            var noGit = CreateEmptyProject(".pen-integration-nogit.");
            var pen = Cli.WithWorkingDirectory(noGit.Dir);
            NewGitDir = pen.Run("run", "bash", "-c", "git init -q; sleep 2");
            NewGitDirMoved = IsMovedByWatcher(noGit.Dir);
            foreach (var moved in Directory.EnumerateDirectories(noGit.Dir, ".git.pen-quarantine*"))
                Files.DeleteTree(moved);
            WithoutGit = pen.Run("run", "bash", "-c", "[ ! -e .git ] && ! touch .pen/x");
        }
    }
}

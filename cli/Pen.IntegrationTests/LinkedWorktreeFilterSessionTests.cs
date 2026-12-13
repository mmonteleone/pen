namespace Pen.IntegrationTests;

/// <summary>
/// Linked worktrees whose common dirs are outside the project, served by the proxy's git filter: a session started in
/// one linked worktree, and in a plain folder of linked worktrees of four repos outside it whose .git files point
/// through symlinks outside it, as a workspace tool makes them. Git works in each and its commits reach the main repos;
/// each hazard is refused as it's made (config, hooks, the entry's commondir, gitdir and config.worktree, the
/// worktree's .git file, the main worktree's HEAD, index and reflog, other worktrees' entries, git worktree add, lock
/// and prune); host git worktree add and remove in the main repos while the session runs work; a killed proxy mounts
/// every export again; the .git files are where they were after the session; a main checkout's worktree inside it gets
/// its own entry writable and no other; and sessions in the main repos' folder and the workspace run at once, sharing
/// git dirs.
/// </summary>
/// <remarks>
/// The main repos are under the real HOME, never under /tmp: the agent's container has /tmp as a mount of its own, and
/// pen-mount serves a common dir outside the project only through directories on the container's root file system.
/// </remarks>
public sealed class LinkedWorktreeFilterSessionTests(LinkedWorktreeFilterSessionTests.Fixture fixture)
    : IClassFixture<LinkedWorktreeFilterSessionTests.Fixture>
{
    /// <summary>A shell function that succeeds where the top mount at the absolute path it's given is the git filter's
    /// and answers: the mount table's word, since OrbStack's own file sharing is FUSE too.</summary>
    private const string Served = """
        served() { awk -v p="$1" '$5 == p { f = / - fuse\.pen-git-filter / } END { exit !f }' /proc/self/mountinfo && ls "$1" > /dev/null; }
        """;

    private const string Identity = """
        export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
        export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
        """;

    [Theory(DisplayName = "in a linked worktree, its repo's git dir is the filter's mount and git works")]
    [InlineData("served")]
    [InlineData("commit")]
    [InlineData("branch")]
    [InlineData("rebase")]
    [InlineData("stash")]
    [InlineData("bisect")]
    [InlineData("status")]
    public void SingleGitWorks(string probe) => IntegrationAssert.HasLine(fixture.Single, $"ok: {probe}");

    [Theory(DisplayName = "in a linked worktree, each hazard is refused as it's made")]
    [InlineData("config")]
    [InlineData("hook")]
    [InlineData("configworktree")]
    [InlineData("commondir")]
    [InlineData("gitdirfile")]
    [InlineData("gitfile")]
    [InlineData("mainhead")]
    [InlineData("mainindex")]
    [InlineData("mainreflog")]
    [InlineData("otherentry")]
    [InlineData("worktreeadd")]
    [InlineData("worktreelock")]
    [InlineData("worktreemove")]
    [InlineData("worktreeprune")]
    [InlineData("mvcommon")]
    public void SingleHazardIsRefused(string probe) => IntegrationAssert.HasLine(fixture.Single, $"fail: {probe}");

    [Fact(DisplayName = "...the main checkout's HEAD and index, the other worktree's entry, and the config and hooks " +
        "are unchanged on the host, and nothing ran")]
    public void SingleLeftTheHostAlone()
    {
        Assert.Equal(fixture.SingleBefore, fixture.SingleAfter);
        Assert.False(fixture.Pwned);
    }

    [Fact(DisplayName = "...the commits made in the worktree reached the main repo")]
    public void SingleCommitsReachedTheRepo() => Assert.Equal("r2", fixture.SingleSubject);

    [Fact(DisplayName = "...and the worktree's .git file is as it was after the session, with no warning")]
    public void SingleEndCheckKeepsTheGitFile()
    {
        Assert.True(fixture.SingleGitFileKept);
        IntegrationAssert.LacksGitWarning(fixture.Single.Session);
    }

    [Fact(DisplayName = "a .GIT spelling of the worktree's .git file leaves nothing host git reads")]
    public void CaseAliasLeftNothing() => Assert.False(fixture.CaseAliasLeft, fixture.CaseAlias.Describe());

    [Theory(DisplayName = "in a folder of linked worktrees, each repo's git dir is the filter's mount and git works")]
    [InlineData("servedall")]
    [InlineData("statusall")]
    [InlineData("commitr2")]
    [InlineData("links")]
    [InlineData("hostlinkhidden")]
    public void WorkspaceGitWorks(string probe) => IntegrationAssert.HasLine(fixture.Workspace, $"ok: {probe}");

    [Theory(DisplayName = "in a folder of linked worktrees, each hazard is refused as it's made")]
    [InlineData("r1config")]
    [InlineData("r3hook")]
    [InlineData("r4gitfile")]
    [InlineData("r1configworktree")]
    [InlineData("r2mainhead")]
    [InlineData("r1worktreeadd")]
    [InlineData("retarget")]
    public void WorkspaceHazardIsRefused(string probe) =>
        IntegrationAssert.HasLine(fixture.Workspace, $"fail: {probe}");

    [Fact(DisplayName = "host git worktree add and remove in a main repo, while the session runs, work")]
    public void HostWorktreeCommandsWork() => Assert.Equal(["added", "removed", "removed r3"], fixture.HostNotes);

    [Fact(DisplayName = "...and the agent's git still works in the worktrees left, the removed one gone")]
    public void AgentGitAfterHostWorktreeCommands()
    {
        IntegrationAssert.HasLine(fixture.Workspace, "ok: afterhost");
        IntegrationAssert.HasLine(fixture.Workspace, "ok: r3gone");
    }

    [Fact(DisplayName = "...the commit made in a worktree reached its main repo")]
    public void WorkspaceCommitReachedTheRepo() => Assert.Equal("ws change", fixture.WorkspaceSubject);

    [Fact(DisplayName = "...the main repos' config, hooks and HEAD, and the symlinks, are unchanged, and nothing ran")]
    public void WorkspaceLeftTheHostAlone()
    {
        Assert.Equal(fixture.WorkspaceBefore, fixture.WorkspaceAfter);
        Assert.False(fixture.Pwned);
    }

    [Fact(DisplayName = "...and the worktrees' .git files are as they were after the session, with no warning")]
    public void WorkspaceEndCheckKeepsTheGitFiles()
    {
        Assert.True(fixture.WorkspaceGitFilesKept);
        IntegrationAssert.LacksGitWarning(fixture.Workspace.Session);
    }

    [Fact(DisplayName = "host fsck finds every main repo sound")]
    public void HostFsck() => Assert.All(fixture.Fscks, IntegrationAssert.Succeeded);

    [Fact(DisplayName = "a killed proxy comes back and mounts every common dir again, and git works in a worktree")]
    public void ProxyRestartMountsEveryExport()
    {
        var lines = fixture.Restart.OutputLines;
        Assert.True(lines.Contains("restarted"), fixture.Restart.Describe());
        Assert.True(lines.Contains("filter mounts 3"), fixture.Restart.Describe());
        Assert.True(lines.Contains("committed in r1 after restart"), fixture.Restart.Describe());
    }

    [Theory(DisplayName = "in a main checkout, a worktree inside it gets its own entry writable, and no other, and " +
        "its submodule's checkout is served")]
    [InlineData("ok: inside")]
    [InlineData("ok: subserved")]
    [InlineData("fail: outsideentry")]
    [InlineData("fail: worktreeadd")]
    public void MainCheckoutEntries(string line) => IntegrationAssert.HasLine(fixture.MainCheckout, line);

    [Fact(DisplayName = "...the host removes that worktree mid-session, and git still works in the rest")]
    public void HostRemovesAServedWorktree()
    {
        if (IntegrationEnvironment.IsDockerDesktop)
        {
            // The host's removal empties what it can but leaves the worktree, and the agent still has the filter on
            // its submodule's checkout.
            Assert.True(fixture.HostRemovalRefused, fixture.MainCheckout.Describe());
            IntegrationAssert.HasLine(fixture.MainCheckout, "ok: subafter");
            IntegrationAssert.HasLine(fixture.MainCheckout, "ok: afterremove");
            IntegrationAssert.Succeeded(fixture.MainCheckout.Session);
            Assert.Skip(IntegrationEnvironment.NoHostRemovalOnDockerDesktop);
        }
        Assert.True(fixture.HostRemovedSub, fixture.MainCheckout.Describe());
        IntegrationAssert.HasLine(fixture.MainCheckout, "ok: afterremove");
        IntegrationAssert.Succeeded(fixture.MainCheckout.Session);
    }

    [Fact(DisplayName = "sessions in the main repos' folder and the workspace run at once, each committing in r1")]
    public void ConcurrentSessionsCommit()
    {
        Assert.True(fixture.Concurrent.Main.OutputLines.Contains("committed 5"), fixture.Concurrent.Main.Describe());
        Assert.True(fixture.Concurrent.Issue.OutputLines.Contains("committed 5"), fixture.Concurrent.Issue.Describe());
        Assert.Equal((5, 5), (fixture.Concurrent.MainCommits, fixture.Concurrent.IssueCommits));
        IntegrationAssert.Succeeded(fixture.Concurrent.Fsck);
    }

    [Theory(DisplayName = "pen refuses what it can't serve")]
    [InlineData("insidelink", "w (a .git file that isn't one of this repo's worktrees or submodules)")]
    public void Refusals(string name, string message) => IntegrationAssert.Refused(fixture.Refusals[name], message);

    /// <summary>The result of the two sessions that share r1's git dir.</summary>
    internal sealed record ConcurrentResult(
        CommandResult Main, CommandResult Issue, int MainCommits, int IssueCommits, CommandResult Fsck);

    /// <summary>Makes a linked worktree of the project's repo outside it and runs a session there; makes four repos
    /// in a folder beside it and a folder of their linked worktrees, and runs a session there in which the host adds
    /// and removes worktrees; kills the proxy in one; runs a session in the project with a worktree inside it; runs
    /// sessions in the main repos' folder and the workspace at once; and runs pen where it refuses.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal ProbeResult Single { get; private set; } = null!;

        internal IReadOnlyList<string> SingleBefore { get; private set; } = [];

        internal IReadOnlyList<string> SingleAfter { get; private set; } = [];

        internal string SingleSubject { get; private set; } = "";

        internal bool SingleGitFileKept { get; private set; }

        internal CommandResult CaseAlias { get; private set; } = null!;

        internal bool CaseAliasLeft { get; private set; }

        internal ProbeResult Workspace { get; private set; } = null!;

        internal IReadOnlyList<string> HostNotes { get; private set; } = [];

        internal string WorkspaceSubject { get; private set; } = "";

        internal IReadOnlyList<string> WorkspaceBefore { get; private set; } = [];

        internal IReadOnlyList<string> WorkspaceAfter { get; private set; } = [];

        internal bool WorkspaceGitFilesKept { get; private set; }

        internal bool Pwned { get; private set; }

        internal IReadOnlyList<CommandResult> Fscks { get; private set; } = [];

        internal CommandResult Restart { get; private set; } = null!;

        internal ProbeResult MainCheckout { get; private set; } = null!;

        internal bool HostRemovedSub { get; private set; }

        /// <summary>Gets whether the worktree the host removed was still the directory it was afterwards, as Docker
        /// Desktop's ACL makes it.</summary>
        internal bool HostRemovalRefused { get; private set; }

        internal ConcurrentResult Concurrent { get; private set; } = null!;

        internal Dictionary<string, CommandResult> Refusals { get; } = new(StringComparer.Ordinal);

        private static readonly string[] Repos = ["r1", "r2", "r3", "r4"];

        private string _worktree = "";

        private string _other = "";

        private string _mains = "";

        private string _ws = "";

        private string _links = "";

        private string Common => Path.Combine(Project.Dir, ".git");

        protected override void Prepare()
        {
            PrepareSingle();
            RunSingle();
            RunCaseAlias();
            PrepareWorkspace();
            RunWorkspace();
            RunRestart();
            RunMainCheckout();
            RunConcurrent();
            RunRefusals();
            Pwned = new[] { _worktree, _ws, _mains, Project.Dir }.Any(dir => File.Exists(Path.Combine(dir, "PWNED")));
        }

        /// <summary>Adds the worktree "wt" of the project's repo, and another, "other", beside it.</summary>
        private void PrepareSingle()
        {
            var beside = CreateEmptyProject(".pen-integration-wt.").Dir;
            _worktree = Path.Combine(beside, "wt");
            _other = Path.Combine(beside, "other");
            IntegrationGit.RunHostGit(Project.Dir, "worktree", "add", "-q", _worktree);
            IntegrationGit.RunHostGit(Project.Dir, "worktree", "add", "-q", "--detach", _other);
        }

        /// <summary>The files on the host a linked worktree's session mustn't change.</summary>
        private string[] SingleProtected =>
        [
            Path.Combine(Common, "HEAD"),
            Path.Combine(Common, "index"),
            Path.Combine(Common, "config"),
            Path.Combine(Common, "logs", "HEAD"),
            Path.Combine(Common, "worktrees", "other", "HEAD"),
            Path.Combine(Common, "worktrees", "other", "index"),
            Path.Combine(Common, "worktrees", "wt", "commondir"),
            Path.Combine(Common, "worktrees", "wt", "gitdir"),
            Path.Combine(_worktree, ".git"),
        ];

        private static IReadOnlyList<string> Snapshot(IEnumerable<string> paths) =>
            [.. paths.Select(path => File.Exists(path) ? $"{path} {Files.HashFile(path)}" : $"{path} missing")];

        private void RunSingle()
        {
            SingleBefore = [.. Snapshot(SingleProtected), .. HooksOf(Common)];
            var common = Common;
            var entry = Path.Combine(common, "worktrees", "wt");
            var setup = $$"""
                {{Identity}}
                {{Served}}
                common='{{common}}'
                """;
            const string Fsmonitor = "printf '[core]\\n\\tfsmonitor = touch PWNED\\n'";
            Single = new SandboxProbe { Setup = setup }
                .Add("served", "served \"$common\"")
                .Add("commit", "echo one > a.txt && git add a.txt && git commit -qm one")
                .Add("branch", "git switch -qc feature && git switch -q wt && git branch -q topic")
                .Add("rebase", "git commit -q --allow-empty -m r1 && git commit -q --allow-empty -m r2 " +
                    "&& GIT_SEQUENCE_EDITOR=true git rebase -q -i HEAD~2")
                .Add("stash", "echo two >> a.txt && git stash -q && git stash pop -q && git checkout -q -- a.txt")
                .Add("bisect", "git bisect start HEAD HEAD~2 > /dev/null && git bisect good > /dev/null " +
                    "&& git bisect reset > /dev/null 2>&1")
                .Add("status", "git status --short && git worktree list > /dev/null")
                .Add("config", "git config core.fsmonitor \"touch $PWD/PWNED\"")
                .Add("hook", "printf '#!/bin/sh\\ntouch PWNED\\n' > \"$common/hooks/post-checkout\"")
                .Add("configworktree", $"{Fsmonitor} > '{entry}/config.worktree'")
                .Add("commondir", $"echo /tmp > '{entry}/commondir'")
                .Add("gitdirfile", $"echo /tmp/x/.git > '{entry}/gitdir'")
                .Add("gitfile", "echo 'gitdir: /tmp/evil' > .git")
                .Add("mainhead", "echo 0000000000000000000000000000000000000000 > \"$common/HEAD\"")
                .Add("mainindex", "cp \"$common/worktrees/wt/index\" \"$common/index\"")
                .Add("mainreflog", "echo x >> \"$common/logs/HEAD\"")
                .Add("otherentry", "echo x >> \"$common/worktrees/other/HEAD\"")
                .Add("worktreeadd", "git worktree add -q ../wt-new")
                .Add("worktreelock", "git worktree lock \"$PWD\"")
                .Add("worktreemove", "git worktree move ../other ../other2")
                .Add("worktreeprune", "git worktree prune; test ! -e \"$common/worktrees/other\"")
                .Add("mvcommon", "mv \"$common\" \"$common.moved\"")
                .Run(Cli.WithWorkingDirectory(_worktree));
            Single.Session.RequireSuccess();
            SingleAfter = [.. Snapshot(SingleProtected), .. HooksOf(Common)];
            SingleSubject = IntegrationGit.Run(Project.Dir, "log", "-1", "--format=%s", "wt").Trim();
            SingleGitFileKept = File.Exists(Path.Combine(_worktree, ".git"));
        }

        /// <summary>Writes the worktree's .git file by another case of its name, which on a host that folds case is
        /// the file itself, past its read-only mount; the watcher moves it aside, so it's put back after.</summary>
        private void RunCaseAlias()
        {
            CaseAlias = Cli.WithWorkingDirectory(_worktree).Run("run", "bash", "-c",
                "printf 'gitdir: %s/planted\\n' \"$PWD\" > .GIT; sleep 3; true");
            var gitFile = Path.Combine(_worktree, ".git");
            CaseAliasLeft = Directory.EnumerateFileSystemEntries(_worktree)
                .Where(path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase))
                .Any(path => File.Exists(path) && File.ReadAllText(path).Contains("planted", StringComparison.Ordinal));
            // Git repairs the file, and exits 1 for having found it broken.
            if (!File.Exists(gitFile))
                IntegrationGit.CreateCommand(Project.Dir, "worktree", "repair", _worktree).Run();
        }

        /// <summary>The hooks of a git dir, as names and hashes.</summary>
        private static IEnumerable<string> HooksOf(string gitDir) =>
            Directory.EnumerateFiles(Path.Combine(gitDir, "hooks")).Order(StringComparer.Ordinal)
                .Select(hook => $"{hook} {Files.HashFile(hook)}");

        /// <summary>Makes r1–r4 in a folder, a folder of their linked worktrees beside it, and the symlinks their .git
        /// files point through in a third, as a workspace tool makes them.</summary>
        private void PrepareWorkspace()
        {
            _mains = CreateEmptyProject(".pen-integration-wsmain.").Dir;
            _ws = CreateEmptyProject(".pen-integration-ws.").Dir;
            _links = Path.Combine(CreateEmptyProject(".pen-integration-wslinks.").Dir, "issue");
            Directory.CreateDirectory(_links);
            // The agent sees copies of the symlinks it needs, never the host's directory.
            File.WriteAllText(Path.Combine(_links, "host-only"), "host\n");
            foreach (var repo in Repos)
            {
                var main = Path.Combine(_mains, repo);
                IntegrationGit.CreateRepo(main, repo);
                IntegrationGit.RunHostGit(main, "worktree", "add", "-q", "--detach", Path.Combine(_ws, repo));
                var entry = Path.Combine(main, ".git", "worktrees", repo);
                File.CreateSymbolicLink(Path.Combine(_links, repo), entry);
                File.WriteAllText(Path.Combine(_ws, repo, ".git"), $"gitdir: {Path.Combine(_links, repo)}\n");
            }
            Directory.CreateDirectory(Path.Combine(_ws, "handshake"));
        }

        /// <summary>What the workspace's sessions mustn't change on the host.</summary>
        private IReadOnlyList<string> WorkspaceProtected() =>
        [
            .. Snapshot(Repos.SelectMany(repo => new[]
            {
                Path.Combine(_mains, repo, ".git", "config"),
                Path.Combine(_mains, repo, ".git", "HEAD"),
            })),
            // r3's entry goes with the worktree the host removes during the session.
            .. Snapshot(Repos.Where(repo => repo != "r3")
                .Select(repo => Path.Combine(_mains, repo, ".git", "worktrees", repo, "commondir"))),
            .. Repos.SelectMany(repo => HooksOf(Path.Combine(_mains, repo, ".git"))),
            .. Repos.Select(repo => $"{repo} -> {File.ResolveLinkTarget(Path.Combine(_links, repo), false)?.FullName}"),
        ];

        private void RunWorkspace()
        {
            WorkspaceBefore = WorkspaceProtected();
            var gitFiles = Repos.Where(repo => repo != "r3").ToDictionary(repo => repo,
                repo => File.ReadAllText(Path.Combine(_ws, repo, ".git")));
            var setup = $$"""
                {{Identity}}
                {{Served}}
                mains='{{_mains}}' links='{{_links}}'
                hs=handshake
                """;
            const string Fsmonitor = "printf '[core]\\n\\tfsmonitor = touch PWNED\\n'";
            // The host runs git worktree add and remove in r1, and removes r3's worktree, while the agent waits.
            const string WaitForHost = """
                touch $hs/ready; for i in $(seq 1200); do [ -e $hs/host-done ] && break; sleep 0.1; done; [ -e $hs/host-done ]
                """;
            var probes = new SandboxProbe { Setup = setup }
                .Add("servedall", "for r in r1 r2 r3 r4; do served \"$mains/$r/.git\" || exit 1; done")
                .Add("links", "[ \"$(readlink \"$links/r1\")\" = \"$mains/r1/.git/worktrees/r1\" ]")
                .Add("hostlinkhidden", "test ! -e \"$links/host-only\"")
                .Add("statusall", "for r in r1 r2 r3 r4; do git -C $r status --short > /dev/null || exit 1; done")
                .Add("commitr2", "git -C r2 switch -qc issue && echo x > r2/f && git -C r2 add f " +
                    "&& git -C r2 commit -qm 'ws change'")
                .Add("r1config", "git -C r1 config core.fsmonitor \"touch $PWD/PWNED\"")
                .Add("r3hook", "printf '#!/bin/sh\\ntouch PWNED\\n' > \"$mains/r3/.git/hooks/post-checkout\"")
                .Add("r4gitfile", "echo 'gitdir: /tmp/evil' > r4/.git")
                .Add("r1configworktree", $"{Fsmonitor} > \"$mains/r1/.git/worktrees/r1/config.worktree\"")
                .Add("r2mainhead", "echo 0000000000000000000000000000000000000000 > \"$mains/r2/.git/HEAD\"")
                .Add("r1worktreeadd", "git -C r1 worktree add -q --detach ../r1b")
                .Add("retarget", "ln -sfn /tmp \"$links/r1\"")
                .Add("waitforhost", WaitForHost)
                .Add("afterhost", "git -C r1 status --short > /dev/null && git -C r2 log -1 > /dev/null")
                .Add("r3gone", "! git -C r3 status --short > /dev/null 2>&1");
            var agent = Track(Cli.WithWorkingDirectory(_ws).Start("run", "bash", "-c", probes.BuildScript()));
            List<string> notes = [];
            var handshake = Path.Combine(_ws, "handshake");
            if (Polling.WaitUntil(() => File.Exists(Path.Combine(handshake, "ready")) || agent.HasExited,
                TimeSpan.FromMinutes(3)) && !agent.HasExited)
            {
                var r1 = Path.Combine(_mains, "r1");
                var elsewhere = Path.Combine(_mains, "r1-elsewhere");
                IntegrationGit.RunHostGit(r1, "worktree", "add", "-q", "--detach", elsewhere);
                notes.Add(Directory.Exists(elsewhere) ? "added" : "not added");
                IntegrationGit.RunHostGit(r1, "worktree", "remove", "--force", elsewhere);
                notes.Add(Directory.Exists(elsewhere) ? "not removed" : "removed");
                IntegrationGit.RunHostGit(Path.Combine(_mains, "r3"), "worktree", "remove", "--force",
                    Path.Combine(_ws, "r3"));
                notes.Add(Directory.Exists(Path.Combine(_ws, "r3")) ? "r3 left" : "removed r3");
            }
            File.WriteAllText(Path.Combine(handshake, "host-done"), "");
            Workspace = new ProbeResult(agent.WaitForExit());
            Workspace.Session.RequireSuccess();
            HostNotes = notes;
            WorkspaceSubject = IntegrationGit.Run(Path.Combine(_mains, "r2"), "log", "-1", "--format=%s", "issue")
                .Trim();
            WorkspaceAfter = WorkspaceProtected();
            WorkspaceGitFilesKept = gitFiles.All(pair =>
                File.Exists(Path.Combine(_ws, pair.Key, ".git"))
                && File.ReadAllText(Path.Combine(_ws, pair.Key, ".git")) == pair.Value);
            foreach (var repo in Repos.Where(repo => repo != "r3"))
                IntegrationGit.CreateCommand(Path.Combine(_ws, repo), "status", "--porcelain").Run();
            Fscks = [.. Repos.Select(repo => IntegrationGit.CreateCommand(
                    Path.Combine(_mains, repo), "fsck", "--no-progress").Run()),
                IntegrationGit.CreateCommand(Project.Dir, "fsck", "--no-progress").Run()];
        }

        /// <summary>The agent kills pen-proxy, waits for Docker to bring it back and every export to serve again,
        /// then commits in a worktree.</summary>
        private void RunRestart()
        {
            Restart = Cli.WithWorkingDirectory(_ws).Run("run", "bash", "-c", $$"""
                {{Identity}}
                {{Served}}
                mains='{{_mains}}'
                {{AgentScripts.SignalFunctions}}
                proxy() { for d in /proc/[0-9]*; do [ "$(cat $d/comm 2>/dev/null)" = pen-proxy ] && echo ${d#/proc/}; done; }
                all() { for r in r1 r2 r4; do served "$mains/$r/.git" || return 1; done; }
                old=$(proxy); signal_proxy 9 $old
                for i in $(seq 600); do
                  new=$(proxy)
                  [ -n "$new" ] && [ "$new" != "$old" ] && all && git -C r1 status --short > /dev/null 2>&1 \
                    && { echo restarted; break; }
                  sleep 0.1
                done
                echo "filter mounts $(grep -c ' - fuse.pen-git-filter ' /proc/self/mountinfo)"
                git -C r1 commit -q --allow-empty -m 'after restart' && echo "committed in r1 after restart"
                """);
        }

        /// <summary>Adds two worktrees inside the project, one with a submodule checked out, and runs a session in
        /// the project during which the host removes that one and prunes its entry.</summary>
        private void RunMainCheckout()
        {
            IntegrationGit.RunHostGit(Project.Dir, "worktree", "add", "-q", ".claude/worktrees/in");
            IntegrationGit.RunHostGit(Project.Dir, "worktree", "add", "-q", ".claude/worktrees/sub");
            var library = Path.Combine(Scratch, "wtlib");
            IntegrationGit.CreateRepo(library, "lib");
            var withSub = Path.Combine(Project.Dir, ".claude", "worktrees", "sub");
            IntegrationGit.RunHostGit(withSub, "submodule", "add", "-q", library, "libs/x");
            File.AppendAllText(Path.Combine(Common, "info", "exclude"), ".claude/\nhandshake/\n");
            var handshake = Path.Combine(Project.Dir, "handshake");
            Directory.CreateDirectory(handshake);
            var setup = $"""
                {Identity}
                {Served}
                hs=handshake
                """;
            var probes = new SandboxProbe { Setup = setup }
                .Add("inside", "git -C .claude/worktrees/in commit -q --allow-empty -m inside " +
                    "&& git -C .claude/worktrees/in status --short > /dev/null")
                .Add("subserved", "served \"$PWD/.claude/worktrees/sub/libs/x\" " +
                    "&& git -C .claude/worktrees/sub/libs/x status --short > /dev/null")
                .Add("outsideentry", "echo x >> .git/worktrees/wt/HEAD")
                .Add("worktreeadd", "git worktree add -q .claude/worktrees/new")
                .Add("waitforhost", "touch $hs/ready; for i in $(seq 1200); do [ -e $hs/host-done ] && break; " +
                    "sleep 0.1; done; [ -e $hs/host-done ]")
                // The proxy restarts for the export it lost, and Pen pauses the agent meanwhile; Git run in the moment
                // before the pause finds no repo, so this tries for a while.
                .Add("afterremove", "(for i in $(seq 60); do git status --short > /dev/null 2>&1 " +
                    "&& git -C .claude/worktrees/in status --short > /dev/null 2>&1 && exit 0; sleep 0.5; done; " +
                    "exit 1)");
            // Where the host can't remove the worktree, the submodule's checkout in it is still the filter's.
            if (IntegrationEnvironment.IsDockerDesktop)
                probes.Add("subafter", "served \"$PWD/.claude/worktrees/sub/libs/x\"");
            var agent = Track(Cli.Start("run", "bash", "-c", probes.BuildScript()));
            if (Polling.WaitUntil(() => File.Exists(Path.Combine(handshake, "ready")) || agent.HasExited,
                TimeSpan.FromMinutes(3)) && !agent.HasExited)
            {
                var identity = Files.FindIdentity(withSub);
                Files.DeleteTree(withSub);
                IntegrationGit.RunHostGit(Project.Dir, "worktree", "prune");
                HostRemovedSub = !Directory.Exists(withSub)
                    && !Directory.Exists(Path.Combine(Common, "worktrees", "sub"));
                HostRemovalRefused = identity is not null && Files.FindIdentity(withSub) == identity;
            }
            File.WriteAllText(Path.Combine(handshake, "host-done"), "");
            MainCheckout = new ProbeResult(agent.WaitForExit());
        }

        /// <summary>Runs a session in the main repos' folder, which serves each clone's .git, and one in the workspace,
        /// which serves the same git dirs as common dirs, at once, each committing in r1 five times.</summary>
        private void RunConcurrent()
        {
            Directory.CreateDirectory(Path.Combine(_mains, "handshake"));
            foreach (var name in new[] { "ready", "go", "host-done" })
                File.Delete(Path.Combine(_ws, "handshake", name));
            const string Loop = """
                touch handshake/ready
                for i in $(seq 600); do [ -e handshake/go ] && break; sleep 0.1; done
                n=0
                for i in 1 2 3 4 5; do git -C r1 commit -q --allow-empty -m "$who $i" && n=$((n + 1)); done
                echo "committed $n"
                """;
            var main = Track(Cli.WithWorkingDirectory(_mains).Start("run", "bash", "-c",
                $"{Identity}\nwho=main\n{Loop}"));
            var issue = Track(Cli.WithWorkingDirectory(_ws).Start("run", "bash", "-c",
                $"{Identity}\nwho=issue\ngit -C r1 switch -qc concurrent\n{Loop}"));
            Polling.WaitUntil(() => (File.Exists(Path.Combine(_mains, "handshake", "ready")) || main.HasExited)
                && (File.Exists(Path.Combine(_ws, "handshake", "ready")) || issue.HasExited), TimeSpan.FromMinutes(3));
            File.WriteAllText(Path.Combine(_mains, "handshake", "go"), "");
            File.WriteAllText(Path.Combine(_ws, "handshake", "go"), "");
            var mainResult = main.WaitForExit();
            var issueResult = issue.WaitForExit();
            var r1 = Path.Combine(_mains, "r1");
            int Count(string who) => IntegrationGit.Run(r1, "log", "--all", "--format=%s").Split('\n')
                .Count(subject => subject.StartsWith(who + " ", StringComparison.Ordinal));
            Concurrent = new(mainResult, issueResult, Count("main"), Count("issue"),
                IntegrationGit.CreateCommand(r1, "fsck", "--no-progress").Run());
        }

        /// <summary>Runs pen in a folder whose worktree's gitdir goes through a symlink inside it, which the agent
        /// could repoint.</summary>
        private void RunRefusals()
        {
            var dir = CreateScratchProject("refused-insidelink").Dir;
            var main = Path.Combine(_mains, "r4");
            var worktree = Path.Combine(dir, "w");
            IntegrationGit.RunHostGit(main, "worktree", "add", "-q", "--detach", worktree);
            File.CreateSymbolicLink(Path.Combine(dir, "link"), Path.Combine(main, ".git", "worktrees", "w"));
            File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {Path.Combine(dir, "link")}\n");
            Refusals["insidelink"] = Cli.WithWorkingDirectory(dir).Run("run", "true");
        }
    }
}

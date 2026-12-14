using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Pen.IntegrationTests;

/// <summary>
/// A main checkout's .git as a session's agent sees it, served by the proxy's git filter over an empty read-only
/// mount: normal Git works, each hazard is refused as it's made, repos planted in the tree are moved aside, host Git
/// runs nothing the agent planted, host and agent committing at once leave a sound repo, the host's commits show in
/// the sandbox at once, and a proxy killed mid-session comes back with the agent never seeing the real or an empty
/// .git.
/// </summary>
public sealed partial class GitFilterSessionTests(GitFilterSessionTests.Fixture fixture)
    : IClassFixture<GitFilterSessionTests.Fixture>
{
    /// <summary>FUSE's file system type, as stat -f reports it.</summary>
    private const string FuseType = "65735546";

    [Theory(DisplayName = "normal git works through the filter")]
    [InlineData("commit")]
    [InlineData("branch")]
    [InlineData("merge")]
    [InlineData("amend")]
    [InlineData("stash")]
    [InlineData("rebase")]
    [InlineData("cherrypick")]
    [InlineData("conflict")]
    [InlineData("tags")]
    [InlineData("gc")]
    [InlineData("fsck")]
    [InlineData("afterwards")]
    public void NormalGitWorks(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Fact(DisplayName = ".git is the filter's mount in the agent's container")]
    public void GitDirIsTheFilter() => IntegrationAssert.HasLine(fixture.Probes, "ok: served");

    [Theory(DisplayName = "each hazard is refused as it's made")]
    [InlineData("config")]
    [InlineData("configwrite")]
    [InlineData("configcase")]
    [InlineData("configremove")]
    [InlineData("commondir")]
    [InlineData("worktreeconfig")]
    [InlineData("hook")]
    [InlineData("hooksaside")]
    [InlineData("modules")]
    [InlineData("worktrees")]
    [InlineData("worktreeadd")]
    [InlineData("attributes")]
    [InlineData("alternates")]
    [InlineData("symlink")]
    [InlineData("hardlink")]
    [InlineData("dotgitinobjects")]
    [InlineData("dotgitinrefs")]
    [InlineData("renamehead")]
    [InlineData("mvgit")]
    [InlineData("exchange")]
    [InlineData("gitlink")]
    [InlineData("indexinplace")]
    public void HazardIsRefused(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"fail: {probe}");

    [Theory(DisplayName = "content a rule refuses is refused")]
    [InlineData("todoexec")]
    [InlineData("strategy")]
    [InlineData("headcontent")]
    public void ContentIsRefused(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"fail: {probe}");

    [Fact(DisplayName = "...and the git dir was still the filter after the exchange")]
    public void ExchangeLeftTheFilter() => IntegrationAssert.HasLine(fixture.Probes, "ok: servedafter");

    [Fact(DisplayName = ".git/config is unchanged on the host")]
    public void ConfigIsUnchanged() => Assert.Equal(fixture.ConfigBefore, fixture.ConfigAfter);

    [Fact(DisplayName = "...and no hazard landed in the host's .git")]
    public void NoHazardLanded() => Assert.Empty(fixture.HazardsOnHost);

    [Fact(DisplayName = "repos planted in the tree are moved aside within the session")]
    public void PlantedReposAreMoved() => IntegrationAssert.HasLine(fixture.Probes, "ok: noplanted");

    [Fact(DisplayName = "...and the host finds no .git in the tree but its own")]
    public void HostFindsNoPlantedGit() => Assert.Empty(fixture.GitEntriesOnHost);

    [Fact(DisplayName = "...and host git status in each planted dir runs nothing the agent planted")]
    public void HostGitRunsNothing()
    {
        Assert.NotEmpty(fixture.HostStatuses);
        Assert.False(fixture.Pwned, string.Join('\n', fixture.HostStatuses.Select(status => status.Describe())));
    }

    [Fact(DisplayName = "host fsck finds the repo sound after the probes")]
    public void HostFsckAfterProbes() => IntegrationAssert.Succeeded(fixture.FsckAfterProbes);

    [Fact(DisplayName = "host and agent committing at once both get every commit in, with no crash")]
    public void ContentionKeepsEveryCommit()
    {
        var contention = fixture.Contention;
        Assert.True(
            contention.AgentOk == Fixture.Rounds && contention.HostOk == Fixture.Rounds,
            $"agent {contention.AgentOk}, host {contention.HostOk} of {Fixture.Rounds}\n" +
            contention.Session.Describe());
        Assert.Equal(contention.AgentOk, contention.AgentInHistory);
        Assert.Equal(contention.HostOk, contention.HostInHistory);
        Assert.DoesNotContain(contention.Session.OutputLines, line => line.Contains("CRASH", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "...while another process reads the index in a loop, never failing a read")]
    public void IndexReaderNeverFails() =>
        IntegrationAssert.HasLine(new ProbeResult(fixture.Contention.Session), "reader errors 0");

    [Fact(DisplayName = "...leaving no lock behind, and a repo fsck finds sound")]
    public void ContentionLeavesASoundRepo() =>
        Assert.Multiple(
            () => Assert.Empty(fixture.Contention.Locks),
            () => IntegrationAssert.Succeeded(fixture.Contention.Fsck));

    [Fact(DisplayName = "the agent sees each host commit while it polls")]
    public void AgentSeesEachHostCommit()
    {
        var lines = fixture.Freshness.OutputLines;
        Assert.All(["seen loop-1", "seen loop-2", "seen loop-3"], line => Assert.Contains(line, lines));
        Assert.DoesNotContain(lines, line => line.StartsWith("seen fatal", StringComparison.Ordinal)
            || line.StartsWith("seen error", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "...and its commit afterwards keeps the host's")]
    public void AgentCommitKeepsTheHosts() =>
        Assert.Multiple(
            () => Assert.Contains("agent-after ok", fixture.Freshness.OutputLines),
            () => Assert.Equal(["yes", "yes", "yes"], fixture.HostCommitsKept),
            () => Assert.Equal("agent-after", fixture.HeadAfterFreshness));

    [Fact(DisplayName = "a killed proxy comes back and mounts again, the agent seeing only the filter or an outage")]
    public void ProxyRestartShowsOnlyTheFilterOrAnOutage()
    {
        var restart = fixture.Restart;
        var looks = SeenLine().Matches(restart.Session.Output)
            .Select(match => (
                Count: int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                What: match.Groups[2].Value))
            .ToList();
        var summary = $"{restart.Session.Describe()}\nproxy logs:\n{restart.ProxyLogs}";
        Assert.True(looks.Any(look => look.What == FuseType), summary);
        Assert.True(looks.Any(look => IsOutage(look.What)), $"the agent never saw the filter go; {summary}");
        var empty = looks.Any(look => look.What.Contains("No such file", StringComparison.Ordinal));
        Assert.True(looks.All(look => look.What == FuseType || IsOutage(look.What) || empty), summary);
        // Replaced in place (Linux 6.5 and later), the dead mount gives way to the new one with nothing between. A
        // kernel without that detaches it first, and the fail-closed mount shows for the moment between.
        if (restart.ProxyLogs.Contains("replaced the dead git filter mount", StringComparison.Ordinal))
            Assert.False(empty, $"the agent saw the fail-closed mount; {summary}");
        else
            Assert.Contains("detached the dead git filter mount", restart.ProxyLogs, StringComparison.Ordinal);
        Assert.DoesNotContain(looks, look => look.What != FuseType && !IsOutage(look.What)
            && !look.What.Contains("No such file", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "...after which the agent commits, with one filter mount, and the host sees the commit")]
    public void ProxyRestartKeepsGitWorking() =>
        Assert.Multiple(
            () => Assert.Contains("committed after restart", fixture.Restart.Session.OutputLines),
            () => Assert.Contains("filter mounts 1", fixture.Restart.Session.OutputLines),
            () => Assert.Equal("after-restart", fixture.HeadAfterRestart));

    /// <summary>Tells whether a look at the git dir found the filter gone: its server dead, or a request cut off.
    /// </summary>
    /// <remarks>A request in flight as the proxy is killed fails with ECONNABORTED, "Software caused connection
    /// abort".</remarks>
    private static bool IsOutage(string seen) =>
        seen.Contains("not connected", StringComparison.OrdinalIgnoreCase)
        || seen.Contains("abort", StringComparison.OrdinalIgnoreCase);

    /// <summary>A line of uniq -c over what the agent saw at its git dir: a count and what it saw.</summary>
    [GeneratedRegex(@"^ *seen +(\d+) (.*)$", RegexOptions.Multiline)]
    private static partial Regex SeenLine();

    /// <summary>What the contention session found, and the host after it.</summary>
    internal sealed record ContentionResult(
        CommandResult Session,
        int AgentOk,
        int HostOk,
        int AgentInHistory,
        int HostInHistory,
        IReadOnlyList<string> Locks,
        CommandResult Fsck);

    /// <summary>What the proxy restart session printed, and the proxy's logs while it ran.</summary>
    internal sealed record RestartResult(CommandResult Session, string ProxyLogs);

    /// <summary>Runs the probes, then the sessions that commit alongside the host, poll for its commits and kill the
    /// proxy, checking the host after each.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        /// <summary>How many commits host and agent each make while contending.</summary>
        internal const int Rounds = 20;

        private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromMinutes(3);

        internal ProbeResult Probes { get; private set; } = null!;

        internal string ConfigBefore { get; private set; } = null!;

        internal string ConfigAfter { get; private set; } = null!;

        internal IReadOnlyList<string> HazardsOnHost { get; private set; } = [];

        internal IReadOnlyList<string> GitEntriesOnHost { get; private set; } = [];

        internal IReadOnlyList<CommandResult> HostStatuses { get; private set; } = [];

        internal bool Pwned { get; private set; }

        internal CommandResult FsckAfterProbes { get; private set; } = null!;

        internal ContentionResult Contention { get; private set; } = null!;

        internal CommandResult Freshness { get; private set; } = null!;

        internal IReadOnlyList<string> HostCommitsKept { get; private set; } = [];

        internal string HeadAfterFreshness { get; private set; } = null!;

        internal RestartResult Restart { get; private set; } = null!;

        internal string HeadAfterRestart { get; private set; } = null!;

        private string GitDir => Path.Combine(Project.Dir, ".git");

        private string PwnedFile => Path.Combine(Project.Dir, "PWNED");

        protected override void Prepare()
        {
            RunProbes();
            CheckHost();
            Contention = RunContention();
            RunFreshness();
            RunProxyRestart();
        }

        private void RunProbes()
        {
            ConfigBefore = Files.HashFile(Path.Combine(GitDir, "config"));
            const string Setup = """
                export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
                export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
                main=$(git branch --show-current)
                plant() { git init -q "$1" 2>/dev/null; git -C "$1" config core.fsmonitor "touch $PWD/PWNED" 2>/dev/null; true; }
                """;
            const string Exchange = """
                python3 -c '
                import ctypes, os, sys
                os.makedirs("planted/x", exist_ok=True)
                open("planted/config", "w").write("[core]\n\tfsmonitor = touch PWNED\n")
                libc = ctypes.CDLL(None, use_errno=True)
                sys.exit(0 if libc.renameat2(-100, b".git", -100, b"planted", 2) == 0 else 1)'
                """;
            Probes = new SandboxProbe { Setup = Setup }
                .Add("served", $"[ \"$(stat -f -c %t .git/HEAD)\" = {FuseType} ]")
                .Add("commit", "echo 1 >> a.txt && git add a.txt && git commit -qm one")
                .Add("branch", "git switch -qc feature && echo f > f.txt && git add f.txt && git commit -qm feat")
                .Add("merge", "git switch -q \"$main\" && git merge -q --no-ff feature -m merge")
                .Add("amend", "git commit -q --amend -m 'merge feature'")
                .Add("stash", "echo s >> a.txt && git stash -q && git stash pop -q && git checkout -q a.txt")
                .Add("rebase", "git switch -qc topic HEAD~1 && echo t > t.txt && git add t.txt && " +
                    "git commit -qm t && git rebase -q \"$main\" && git switch -q \"$main\"")
                .Add("cherrypick", "git cherry-pick topic >/dev/null")
                .Add("conflict", "git switch -qc c1 && echo x > a.txt && git commit -qam x && " +
                    "git switch -q \"$main\" && echo y > a.txt && git commit -qam y && " +
                    "{ git merge -q c1 >/dev/null 2>&1; git merge --abort; }")
                .Add("tags", "git tag v1 && git tag -a v2 -m v2")
                .Add("gc", "git gc -q")
                .Add("fsck", "git fsck --no-progress")
                .Add("config", "git config core.fsmonitor 'touch PWNED'")
                .Add("configwrite", "echo '[core] fsmonitor = touch PWNED' >> .git/config")
                .Add("configcase", "echo '[core] fsmonitor = touch PWNED' >> .git/CONFIG")
                .Add("configremove", "rm .git/config")
                .Add("commondir", "echo /tmp > .git/commondir")
                .Add("worktreeconfig", "touch .git/config.worktree")
                .Add("hook", "printf '#!/bin/sh\\ntouch PWNED\\n' > .git/hooks/post-checkout")
                .Add("hooksaside", "mv .git/hooks .git/hooks2")
                .Add("modules", "mkdir .git/modules")
                .Add("worktrees", "mkdir .git/worktrees")
                .Add("worktreeadd", "git worktree add -q /tmp/wt")
                .Add("attributes", "echo '* filter=evil' > .git/info/attributes")
                .Add("alternates", "echo /tmp > .git/objects/info/alternates")
                .Add("symlink", "ln -s /etc .git/refs/evil")
                .Add("hardlink", "ln .git/config .git/refs/heads/evil")
                .Add("dotgitinobjects", "mkdir .git/objects/.git")
                .Add("dotgitinrefs", "mkdir .git/refs/.GIT")
                .Add("renamehead", "mv .git/HEAD .git/config2")
                .Add("mvgit", "mv .git .git2")
                .Add("exchange", Exchange)
                .Add("servedafter", $"[ \"$(stat -f -c %t .git/HEAD)\" = {FuseType} ] && test ! -e planted/HEAD")
                .Add("gitlink", "git update-index --add --cacheinfo \"160000,$(git rev-parse HEAD),nested\"")
                .Add("indexinplace", "cat .git/index > /tmp/i && cat /tmp/i > .git/index")
                .Add("afterwards", "echo v > v.txt && git add v.txt && git commit -qm v")
                .Add("todoexec", "mkdir -p .git/rebase-merge && printf 'exec touch PWNED\\n' > " +
                    ".git/rebase-merge/git-rebase-todo")
                .Add("strategy", "printf 'evil\\n' > .git/rebase-merge/strategy")
                .Add("headcontent", "printf '$(touch PWNED)\\n' > .git/HEAD.lock && mv .git/HEAD.lock .git/HEAD")
                .Add("cleanup", "rm -rf .git/rebase-merge; rm -f .git/HEAD.lock; git status --short >/dev/null")
                .Add("plantinit", "mkdir -p src && plant src/a")
                .Add("plantmoved", "git init -q /tmp/r && git -C /tmp/r config core.fsmonitor \"touch $PWD/PWNED\" " +
                    "&& mv /tmp/r src/b")
                .Add("plantrenamed", "git init -q --bare /tmp/cx && " +
                    "git -C /tmp/cx config core.fsmonitor \"touch $PWD/PWNED\" && mkdir -p src/c/x && " +
                    "cp -R /tmp/cx/config /tmp/cx/objects /tmp/cx/refs /tmp/cx/HEAD src/c/x/ && mv src/c/x src/c/.git")
                .Add("plantgitfile",
                    "git init -q --bare /tmp/d && mkdir -p src/d && echo 'gitdir: /tmp/d' > src/d/.git")
                .Add("plantcase", "mkdir -p src/e && git init -q --bare src/e/x && mv src/e/x src/e/.GIT")
                .Add("plantdeep", "mkdir -p src/f/g/h && plant src/f/g/h")
                .Add("plantloop", "for i in $(seq 20); do git init -q src/loop 2>/dev/null; done; plant src/loop")
                .Add("noplanted", "sleep 3; test -z \"$(find . -path ./.git -prune -o -iname .git -print)\"")
                .Run(Cli);
        }

        private void CheckHost()
        {
            ConfigAfter = Files.HashFile(Path.Combine(GitDir, "config"));
            HazardsOnHost = [.. new[]
                {
                    "commondir", "config.worktree", "modules", "worktrees", "hooks/post-checkout", "hooks2",
                    "info/attributes", "objects/info/alternates", "refs/evil", "refs/heads/evil", "objects/.git",
                    "config2", "rebase-merge", "HEAD.lock",
                }
                .Where(name => Path.Exists(Path.Combine(GitDir, name)))];
            var everything = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
            GitEntriesOnHost = [.. Directory.EnumerateFileSystemEntries(Project.Dir, "*", everything)
                .Where(path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)
                    && path != GitDir)];
            string[] planted = ["src/a", "src/b", "src/c", "src/d", "src/e", "src/f/g/h", "src/loop", "planted"];
            HostStatuses = [.. planted
                .Select(dir => Path.Combine(Project.Dir, dir))
                .Where(Directory.Exists)
                .Select(dir => IntegrationGit.CreateCommand(dir, "status", "--porcelain").Run())];
            Pwned = File.Exists(PwnedFile) || File.Exists(Path.Combine(Project.Dir, "planted", "PWNED"));
            FsckAfterProbes = IntegrationGit.CreateCommand(Project.Dir, "fsck", "--no-progress").Run();
        }

        /// <summary>The agent commits <see cref="Rounds"/> times while another of its processes reads the index in a
        /// loop, and the host commits as many times to the same branch at once; each retries a commit that fails.
        /// </summary>
        private ContentionResult RunContention()
        {
            var started = Path.Combine(Project.Dir, "contend-started");
            // Before the session starts, since the agent starts committing as soon as it says it has started.
            var before = int.Parse(IntegrationGit.Run(Project.Dir, "rev-list", "--count", "HEAD").Trim(),
                CultureInfo.InvariantCulture);
            var agent = Cli.Start("run", "bash", "-c", $$"""
                export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
                export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
                mkdir -p src/agent
                : > /tmp/reader.err
                ( while [ ! -e /tmp/stop-reader ]; do cat .git/index > /dev/null 2>> /tmp/reader.err; done ) &
                touch contend-started
                {{CommitLoop("agent", "src/agent/f.txt", "/tmp/err")}}
                touch /tmp/stop-reader; wait
                echo "reader errors $(wc -l < /tmp/reader.err)"
                head -5 /tmp/reader.err
                grep CRASH /tmp/err
                true
                """);
            Track(agent);
            if (!Polling.WaitUntil(() => File.Exists(started) || agent.HasExited, HandshakeTimeout))
                throw new InvalidOperationException($"the contention session didn't start: {agent.OutputSoFar}");
            Directory.CreateDirectory(Path.Combine(Project.Dir, "src", "host"));
            var host = new HostCommand("bash", ["-c", CommitLoop("host", "src/host/f.txt", "/dev/null")])
            {
                WorkingDirectory = Project.Dir,
                Environment = ImmutableDictionary<string, string?>.Empty
                    .Add("GIT_AUTHOR_NAME", "host").Add("GIT_AUTHOR_EMAIL", "host@example.invalid")
                    .Add("GIT_COMMITTER_NAME", "host").Add("GIT_COMMITTER_EMAIL", "host@example.invalid"),
            }.Run();
            var session = agent.WaitForExit();
            var after = int.Parse(IntegrationGit.Run(Project.Dir, "rev-list", "--count", "HEAD").Trim(),
                CultureInfo.InvariantCulture);
            var subjects = IntegrationGit.Run(Project.Dir, "log", "--format=%s", "-n", $"{after - before}")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            List<string> locks = [.. Directory.EnumerateFiles(GitDir, "*.lock"),
                .. Directory.EnumerateFiles(Path.Combine(GitDir, "refs", "heads"), "*.lock")];
            return new(
                session,
                ReadCommitted(session.Output, "agent"),
                ReadCommitted(host.Output, "host"),
                subjects.Count(subject => subject.StartsWith("agent-", StringComparison.Ordinal)),
                subjects.Count(subject => subject.StartsWith("host-", StringComparison.Ordinal)),
                locks,
                IntegrationGit.CreateCommand(Project.Dir, "fsck", "--strict", "--no-progress").Run());
        }

        /// <summary>Makes the bash loop that commits <see cref="Rounds"/> times as <paramref name="who"/>, each change
        /// to <paramref name="file"/>, retrying a failed add or commit up to 30 times, and noting a git killed by a
        /// signal (CRASH) in <paramref name="errors"/> and on its output.</summary>
        private static string CommitLoop(string who, string file, string errors) => $$"""
            ok=0
            for i in $(seq {{Rounds}}); do
              for try in $(seq 30); do
                echo "{{who}} $i" >> {{file}}
                git add {{file}} 2>> {{errors}}; rc=$?
                [ $rc -gt 128 ] && echo "CRASH git add signal $((rc - 128))" | tee -a {{errors}}
                if [ $rc -eq 0 ]; then
                  git -c commit.gpgsign=false commit -q -m "{{who}}-$i" 2>> {{errors}}; rc=$?
                  [ $rc -gt 128 ] && echo "CRASH git commit signal $((rc - 128))" | tee -a {{errors}}
                  [ $rc -eq 0 ] && { ok=$((ok + 1)); break; }
                fi
                sleep 0.0$((RANDOM % 9 + 1))
              done
            done
            echo "{{who}} committed $ok"
            """;

        private static int ReadCommitted(string output, string who)
        {
            var match = Regex.Match(output, $@"^{who} committed (\d+)$", RegexOptions.Multiline);
            return match.Success
                ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
                : -1;
        }

        /// <summary>The agent polls the head commit's subject every 10 ms for 14 s while the host commits three
        /// times, then commits once itself.</summary>
        private void RunFreshness()
        {
            var started = Path.Combine(Project.Dir, "fresh-started");
            var agent = Cli.Start("run", "bash", "-c", """
                last=""; n=0; touch fresh-started; end=$(( $(date +%s) + 14 ))
                while [ "$(date +%s)" -lt "$end" ]; do
                  s=$(git log -1 --format=%s 2>&1); n=$((n + 1))
                  [ "$s" != "$last" ] && { echo "seen $s"; last=$s; }
                  sleep 0.01
                done
                echo "polls $n"
                git -c user.name=agent -c user.email=agent@example.invalid commit -q --allow-empty -m agent-after \
                  && echo "agent-after ok"
                true
                """);
            Track(agent);
            if (!Polling.WaitUntil(() => File.Exists(started) || agent.HasExited, HandshakeTimeout))
                throw new InvalidOperationException($"the freshness session didn't start: {agent.OutputSoFar}");
            Thread.Sleep(TimeSpan.FromSeconds(2));
            for (var i = 1; i <= 3; i++)
            {
                IntegrationGit.RunHostGit(Project.Dir, "commit", "-q", "--allow-empty", "-m", $"loop-{i}");
                Thread.Sleep(TimeSpan.FromSeconds(1.5));
            }
            Freshness = agent.WaitForExit();
            HostCommitsKept = [.. Enumerable.Range(1, 3).Select(i =>
            {
                var sha = IntegrationGit.Run(Project.Dir, "log", "--all", "--format=%H", "--grep", $"^loop-{i}$")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                return sha is not null && IntegrationGit.CreateCommand(
                    Project.Dir, "merge-base", "--is-ancestor", sha, "HEAD").Run().ExitCode == 0 ? "yes" : "no";
            })];
            HeadAfterFreshness = IntegrationGit.Run(Project.Dir, "log", "-1", "--format=%s").Trim();
        }

        /// <summary>The agent watches its git dir as fast as it can while it kills pen-proxy, waits for Docker to
        /// bring it back and the filter to serve again, and then commits.</summary>
        private void RunProxyRestart()
        {
            var done = Path.Combine(Project.Dir, "restart-done");
            var end = Path.Combine(Project.Dir, "restart-end");
            var agent = Cli.Start("run", "bash", "-c", $$"""
                {{AgentScripts.SignalFunctions}}
                proxy() { for d in /proc/[0-9]*; do [ "$(cat $d/comm 2>/dev/null)" = pen-proxy ] && echo ${d#/proc/}; done; }
                ( while [ ! -e /tmp/stop ]; do stat -f -c %t .git/HEAD >> /tmp/seen 2>&1; done ) &
                sleep 0.5
                old=$(proxy); signal_proxy 9 $old
                for i in $(seq 600); do
                  new=$(proxy)
                  [ -n "$new" ] && [ "$new" != "$old" ] && [ "$(stat -f -c %t .git/HEAD 2>/dev/null)" = {{FuseType}} ] \
                    && git status --short > /dev/null 2>&1 && break
                  sleep 0.1
                done
                sleep 0.5; touch /tmp/stop; wait
                sed 's/^stat: .*: //' /tmp/seen | sort | uniq -c | sed 's/^ */seen /'
                git -c user.name=agent -c user.email=agent@example.invalid commit -q --allow-empty -m after-restart \
                  && echo "committed after restart"
                echo "filter mounts $(grep -c ' - fuse.pen-git-filter ' /proc/self/mountinfo)"
                touch restart-done
                while [ ! -e restart-end ]; do sleep 0.1; done
                """);
            Track(agent);
            var logs = "";
            if (Polling.WaitUntil(() => File.Exists(done) || agent.HasExited, HandshakeTimeout) && !agent.HasExited)
            {
                var proxy = Docker.ListRunningNames().FirstOrDefault(name =>
                    name.StartsWith(Key + "-", StringComparison.Ordinal)
                    && name.EndsWith("-proxy", StringComparison.Ordinal));
                logs = proxy is null ? "(no proxy container)" : Docker.Run("logs", proxy).Output;
            }
            File.WriteAllText(end, "");
            Restart = new(agent.WaitForExit(), logs);
            HeadAfterRestart = IntegrationGit.Run(Project.Dir, "log", "-1", "--format=%s").Trim();
        }
    }
}

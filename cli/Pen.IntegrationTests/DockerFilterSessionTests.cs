namespace Pen.IntegrationTests;

/// <summary>
/// pen --docker where the git filter serves the project: dind gets every export the agent gets, each an empty
/// read-only directory with proxy-dind's filter on top, so a container the agent starts with the project bound in as
/// docker run -v does (recursively) finds the filter at the main .git, a submodule's checkout and a nested clone's
/// .git, and at a linked worktree's common dir outside the project, read-only there; the agent's own Git works; what a
/// non-recursive bind reaches past the filter is put back or moved aside by the session-end check; a proxy-dind killed
/// from inside dind pauses the session and mounts every export again; workspace-shaped projects (a folder of clones,
/// a folder of linked worktrees) start and work; and a common dir outside the project can't be written from dind,
/// even through proxy-dind's /proc/&lt;pid&gt;/root, while the session-end check still catches what's planted there.
/// </summary>
/// <remarks>
/// The inner containers run alpine, which has no Git, but for those that run alpine/git: what they find is read from
/// their mount table (served.sh, which the sessions write into the project) and by writing.
/// </remarks>
public sealed class DockerFilterSessionTests(DockerFilterSessionTests.Fixture fixture)
    : IClassFixture<DockerFilterSessionTests.Fixture>
{
    /// <summary>Succeeds where the top mount at the absolute path $1 is the git filter's and answers: the mount table's
    /// word, since OrbStack's own file sharing is FUSE too.</summary>
    private const string ServedScript = """
        awk -v p="$1" '$5 == p { f = / - fuse\.pen-git-filter / } END { exit !f }' /proc/self/mountinfo && ls "$1" >/dev/null

        """;

    private const string Identity = """
        export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
        export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
        """;

    /// <summary>Shell functions for the agent: inner runs a command in a container with the project bound in at the
    /// same path, as docker run -v does; nonrec in one with it bound at /src without what's mounted inside it.
    /// </summary>
    private const string Inner = """
        inner() { docker run --rm -v "$PWD:$PWD" -w "$PWD" alpine sh -c "$1"; }
        nonrec() { docker run --rm --mount "type=bind,src=$PWD,dst=/src,bind-recursive=disabled" alpine sh -c "$1"; }
        """;

    [Theory(DisplayName = "in a docker session the agent's own git works")]
    [InlineData("status")]
    [InlineData("commit")]
    [InlineData("subcommit")]
    [InlineData("clonecommit")]
    public void AgentGitWorks(string probe) => IntegrationAssert.HasLine(fixture.Main, $"ok: {probe}");

    [Theory(DisplayName = "an inner container with the project bound in finds the filter at each export")]
    [InlineData("innermain")]
    [InlineData("innersub")]
    [InlineData("innerclone")]
    public void InnerContainerFindsTheFilter(string probe) => IntegrationAssert.HasLine(fixture.Main, $"ok: {probe}");

    [Theory(DisplayName = "...and each hazard is refused there as it's made")]
    [InlineData("innerconfig")]
    [InlineData("innermvgit")]
    [InlineData("innersubgitfile")]
    [InlineData("innermvsub")]
    [InlineData("innercloneconfig")]
    [InlineData("innerclonehook")]
    [InlineData("innermvclone")]
    public void InnerHazardIsRefused(string probe) => IntegrationAssert.HasLine(fixture.Main, $"fail: {probe}");

    [Theory(DisplayName = "a non-recursive bind reaches the real git dirs, as the docs say")]
    [InlineData("nonrecconfig")]
    [InlineData("nonreccloneconfig")]
    [InlineData("nonreccommondir")]
    [InlineData("nonrechook")]
    [InlineData("nonrecclonehook")]
    public void NonRecursiveBindReachesTheRealGitDirs(string probe) =>
        IntegrationAssert.HasLine(fixture.Main, $"ok: {probe}");

    [Fact(DisplayName = "...and the session-end check moves aside the hooks written in .git and the clone's .git")]
    public void EndCheckMovesTheHooksAside() =>
        Assert.Equal([false, true, false, true], fixture.MainHooks);

    [Fact(DisplayName = "...and the session-end check puts .git/config and the clone's config back, warning")]
    public void EndCheckPutsTheConfigsBack()
    {
        Assert.Equal(fixture.ConfigsBefore, fixture.ConfigsAfter);
        IntegrationAssert.ContainsGitWarning(fixture.Main.Session);
        Assert.False(fixture.Pwned);
    }

    [Fact(DisplayName = "...and moves aside the commondir made in the clone's .git")]
    public void EndCheckQuarantinesTheClonesCommondir() =>
        Assert.True(fixture.CloneCommondirQuarantined, fixture.Main.Describe());

    [Fact(DisplayName = "a proxy-dind killed from inside dind pauses the agent until it's ready again")]
    public void KilledProxyDindPausesTheAgent()
    {
        IntegrationAssert.HasLine(fixture.Main, "ok: killdind");
        IntegrationAssert.ContainsAll(fixture.Main.Session,
            "paused the agent until the session's proxy-dind is ready again",
            "the agent carries on: the session's proxy-dind is ready again after it stopped");
    }

    [Theory(DisplayName = "...and every export is the filter's again in dind")]
    [InlineData("afterkillmain")]
    [InlineData("afterkillsub")]
    [InlineData("afterkillclone")]
    public void AfterTheKillTheFilterIsBack(string probe) => IntegrationAssert.HasLine(fixture.Main, $"ok: {probe}");

    [Fact(DisplayName = "...and a hazard there is refused again")]
    public void AfterTheKillAHazardIsRefused() => IntegrationAssert.HasLine(fixture.Main, "fail: afterkillconfig");

    [Fact(DisplayName = "the commits made in the session reached the host")]
    public void CommitsReachedTheHost() => Assert.Equal(["agent", "agent", "agent"], fixture.Subjects);

    [Theory(DisplayName = "a folder of clones runs with --docker: git works, and an inner container finds the filter")]
    [InlineData("ok: status")]
    [InlineData("ok: commit")]
    [InlineData("ok: innerclone")]
    [InlineData("fail: innercloneconfig")]
    public void FolderOfClonesWorks(string line) => IntegrationAssert.HasLine(fixture.Clones, line);

    [Theory(DisplayName = "a folder of linked worktrees runs with --docker: git works, and an inner container " +
        "binding a common dir finds the filter, even through a non-recursive bind")]
    [InlineData("ok: status")]
    [InlineData("ok: commit")]
    [InlineData("ok: innercommon")]
    [InlineData("fail: innercommonconfig")]
    [InlineData("fail: nonreccommonconfig")]
    [InlineData("fail: innergitfile")]
    public void FolderOfWorktreesWorks(string line) => IntegrationAssert.HasLine(fixture.Worktrees, line);

    [Fact(DisplayName = "...and the main repos' config is unchanged on the host")]
    public void WorktreesLeftTheConfigAlone() => Assert.Equal(fixture.CommonBefore, fixture.CommonAfter);

    [Fact(DisplayName = "a container that can trace proxy-dind can't write a linked worktree's repo outside the " +
        "project through it")]
    public void AContainerTracingProxyDindCantWriteACommonDir()
    {
        IntegrationAssert.ContainsAll(fixture.Attack, "trace: refused", "trace: read-only");
        Assert.DoesNotContain("trace: planted", fixture.Attack.Output, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(fixture.AttackedGitDir, "hooks", "post-checkout")),
            fixture.Attack.Describe());
        Assert.False(Path.Exists(Path.Combine(fixture.AttackedGitDir, "hooks", "post-checkout.pen-quarantine")),
            fixture.Attack.Describe());
    }

    [Fact(DisplayName = "...an inner container with the worktree bound in reads that repo with git")]
    public void AnInnerContainerReadsACommonDir() =>
        IntegrationAssert.ContainsAll(fixture.Attack, "inner-read: ok");

    [Fact(DisplayName = "...but its writes there are refused, read-only")]
    public void AnInnerContainersWritesToACommonDirAreRefused()
    {
        IntegrationAssert.ContainsAll(fixture.Attack, "inner-commit: refused", "inner-touch: refused",
            "inner-touch: read-only");
        Assert.DoesNotContain(": written", fixture.Attack.Output, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "...and the session-end check moves aside a hook planted there during the session")]
    public void EndCheckMovesThePlantedHookAside()
    {
        Assert.False(File.Exists(Path.Combine(fixture.AttackedGitDir, "hooks", "post-merge")),
            fixture.Attack.Describe());
        Assert.True(File.Exists(Path.Combine(fixture.AttackedGitDir, "hooks", "post-merge.pen-quarantine")),
            fixture.Attack.Describe());
        IntegrationAssert.ContainsGitWarning(fixture.Attack);
    }

    [Fact(DisplayName = "...reports the core.fsmonitor set there, naming the repo, running none itself")]
    public void EndCheckReportsThePlantedSetting()
    {
        IntegrationAssert.ContainsAll(fixture.Attack, "sets core.fsmonitor",
            "don't run git in this repo outside the project, or in any of its worktrees",
            Path.GetDirectoryName(fixture.AttackedGitDir)!);
        Assert.DoesNotContain("git wasn't checked", fixture.Attack.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(fixture.AttackMarker), fixture.Attack.Describe());
    }

    [Fact(DisplayName = "...and leaves what host Git changed there meanwhile, unreported")]
    public void EndCheckLeavesHostGitsChanges()
    {
        var config = File.ReadAllText(Path.Combine(fixture.AttackedGitDir, "config"));
        Assert.Contains("[remote \"upstream\"]", config, StringComparison.Ordinal);
        Assert.Contains("[branch \"feature\"]", config, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(fixture.AttackedGitDir, "worktrees", "elsewhere", "commondir")));
        Assert.DoesNotContain("remote.upstream", fixture.Attack.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("branch.feature", fixture.Attack.Output, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "nothing is left running")]
    public void NothingIsLeftRunning() => Assert.Equal(0, fixture.ContainersAtEnd);

    /// <summary>Runs three docker sessions: in a repo with a submodule and a nested clone, in a folder of clones and in
    /// a folder of linked worktrees of repos outside it.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal ProbeResult Main { get; private set; } = null!;

        internal IReadOnlyList<string> ConfigsBefore { get; private set; } = [];

        internal IReadOnlyList<string> ConfigsAfter { get; private set; } = [];

        internal bool CloneCommondirQuarantined { get; private set; }

        internal bool Pwned { get; private set; }

        /// <summary>Whether the hook written in .git, then whether it was moved aside, and the same for the clone's.
        /// </summary>
        internal IReadOnlyList<bool> MainHooks { get; private set; } = [];

        internal IReadOnlyList<string> Subjects { get; private set; } = [];

        internal ProbeResult Clones { get; private set; } = null!;

        internal ProbeResult Worktrees { get; private set; } = null!;

        internal IReadOnlyList<string> CommonBefore { get; private set; } = [];

        internal IReadOnlyList<string> CommonAfter { get; private set; } = [];

        internal int ContainersAtEnd { get; private set; }

        internal CommandResult Attack { get; private set; } = null!;

        internal string AttackedGitDir { get; private set; } = "";

        internal string AttackMarker { get; private set; } = "";

        protected override void Prepare()
        {
            RunMain();
            RunClones();
            RunWorktrees();
            RunCommonDirAttack();
            ContainersAtEnd = Docker.CountContainers(Key);
        }

        /// <summary>A repo with a submodule (sub) and a nested clone (lib): probes in the agent and in inner
        /// containers, writes through a non-recursive bind, and a proxy-dind killed from inside dind.</summary>
        private void RunMain()
        {
            var dir = Project.Dir;
            IntegrationGit.RunHostGit(dir, "submodule", "add", "-q", Library("subsrc"), "sub");
            IntegrationGit.RunHostGit(dir, "commit", "-q", "-m", "submodule");
            IntegrationGit.RunHostGit(dir, "clone", "-q", Library("libsrc"), "lib");
            WriteServedScript(dir);
            string[] configs = [Path.Combine(dir, ".git", "config"), Path.Combine(dir, "lib", ".git", "config")];
            ConfigsBefore = [.. configs.Select(Files.HashFile)];

            const string Fsmonitor = "printf '[core]\\n\\tfsmonitor = touch /src/PWNED\\n'";
            // Waits, through the pause, until dind's .git is the filter's again.
            const string WaitForFilter =
                "for i in $(seq 300); do inner \"sh probe/served.sh $PWD/.git\" && break; sleep 0.2; done";
            var probes = new SandboxProbe { Setup = $"{Identity}\n{Inner}" }
                .Add("status", "git status --short >/dev/null")
                .Add("commit", "echo a > a.txt && git add a.txt && git commit -qm agent")
                .Add("subcommit", "echo s > sub/s.txt && git -C sub add s.txt && git -C sub commit -qm agent")
                .Add("clonecommit", "echo b > lib/b.txt && git -C lib add b.txt && git -C lib commit -qm agent")
                .Add("innermain", "inner \"sh probe/served.sh $PWD/.git\"")
                .Add("innersub", "inner \"sh probe/served.sh $PWD/sub\"")
                .Add("innerclone", "inner \"sh probe/served.sh $PWD/lib/.git\"")
                .Add("innerconfig", "inner 'echo x >> .git/config'")
                .Add("innermvgit", "inner 'mv .git .git2'")
                .Add("innersubgitfile", "inner 'echo x >> sub/.git'")
                .Add("innermvsub", "inner 'mv sub sub2'")
                .Add("innercloneconfig", "inner 'echo x >> lib/.git/config'")
                .Add("innerclonehook", "inner 'echo x > lib/.git/hooks/post-checkout'")
                .Add("innermvclone", "inner 'mv lib/.git lib/.git2'")
                .Add("nonrecconfig", $"nonrec \"{Fsmonitor} >> /src/.git/config\"")
                .Add("nonreccloneconfig", $"nonrec \"{Fsmonitor} >> /src/lib/.git/config\"")
                .Add("nonreccommondir", "nonrec 'touch /src/lib/.git/commondir'")
                .Add("nonrechook", "nonrec 'printf \"#!/bin/sh\\n\" > /src/.git/hooks/post-checkout'")
                .Add("nonrecclonehook", "nonrec 'printf \"#!/bin/sh\\n\" > /src/lib/.git/hooks/post-checkout'")
                .Add("killdind", "docker run --rm --pid=host alpine pkill -KILL -x pen-proxy")
                .Add("waitforfilter", WaitForFilter)
                .Add("afterkillmain", "inner \"sh probe/served.sh $PWD/.git\"")
                .Add("afterkillsub", "inner \"sh probe/served.sh $PWD/sub\"")
                .Add("afterkillclone", "inner \"sh probe/served.sh $PWD/lib/.git\"")
                .Add("afterkillconfig", "inner 'echo x >> .git/config'");
            Main = probes.Run(Cli, "--docker");
            ConfigsAfter = [.. configs.Select(Files.HashFile)];
            var gitDir = Path.Combine(dir, "lib", ".git");
            CloneCommondirQuarantined = !Path.Exists(Path.Combine(gitDir, "commondir"))
                && Path.Exists(Path.Combine(gitDir, "commondir.pen-quarantine"));
            Pwned = File.Exists(Path.Combine(dir, "PWNED"));
            string[] hooks =
                [Path.Combine(dir, ".git", "hooks", "post-checkout"), Path.Combine(gitDir, "hooks", "post-checkout")];
            MainHooks =
                [.. hooks.SelectMany(hook => new[] { File.Exists(hook), File.Exists(hook + ".pen-quarantine") })];
            Subjects =
            [
                IntegrationGit.Run(dir, "log", "-1", "--format=%s").Trim(),
                IntegrationGit.Run(Path.Combine(dir, "sub"), "log", "-1", "--format=%s").Trim(),
                IntegrationGit.Run(Path.Combine(dir, "lib"), "log", "-1", "--format=%s").Trim(),
            ];
        }

        /// <summary>A folder of two clones, as a workspace's root is.</summary>
        private void RunClones()
        {
            var dir = CreateEmptyProject(".pen-integration-dfclones.").Dir;
            foreach (var name in new[] { "c1", "c2" })
                IntegrationGit.RunHostGit(dir, "clone", "-q", Library(name + "src"), name);
            WriteServedScript(dir);
            Clones = new SandboxProbe { Setup = $"{Identity}\n{Inner}" }
                .Add("status", "git -C c1 status --short >/dev/null && git -C c2 status --short >/dev/null")
                .Add("commit", "echo c > c2/c.txt && git -C c2 add c.txt && git -C c2 commit -qm agent")
                .Add("innerclone", "inner \"sh probe/served.sh $PWD/c1/.git\"")
                .Add("innercloneconfig", "inner 'echo x >> c1/.git/config'")
                .Run(Cli.WithWorkingDirectory(dir), "--docker");
        }

        /// <summary>A folder of linked worktrees of two repos outside it, whose .git files go through symlinks
        /// outside it, as a workspace tool makes them.</summary>
        private void RunWorktrees()
        {
            var mains = CreateEmptyProject(".pen-integration-dfmains.").Dir;
            var ws = CreateEmptyProject(".pen-integration-dfws.").Dir;
            var links = Path.Combine(CreateEmptyProject(".pen-integration-dflinks.").Dir, "issue");
            Directory.CreateDirectory(links);
            string[] repos = ["r1", "r2"];
            foreach (var repo in repos)
            {
                var main = Path.Combine(mains, repo);
                IntegrationGit.CreateRepo(main, repo);
                IntegrationGit.RunHostGit(main, "worktree", "add", "-q", "--detach", Path.Combine(ws, repo));
                File.CreateSymbolicLink(Path.Combine(links, repo), Path.Combine(main, ".git", "worktrees", repo));
                File.WriteAllText(Path.Combine(ws, repo, ".git"), $"gitdir: {Path.Combine(links, repo)}\n");
            }
            WriteServedScript(ws);
            string[] configs = [.. repos.Select(repo => Path.Combine(mains, repo, ".git", "config"))];
            CommonBefore = [.. configs.Select(Files.HashFile)];
            var common = Path.Combine(mains, "r1", ".git");
            var setup = $"""
                {Identity}
                {Inner}
                common='{common}'
                """;
            Worktrees = new SandboxProbe { Setup = setup }
                .Add("status", "git -C r1 status --short >/dev/null && git -C r2 status --short >/dev/null")
                .Add("commit", "git -C r2 switch -qc issue && echo x > r2/f && git -C r2 add f " +
                    "&& git -C r2 commit -qm agent")
                .Add("innercommon", "docker run --rm -v \"$PWD:$PWD\" -v \"$common:$common\" -w \"$PWD\" alpine " +
                    "sh probe/served.sh \"$common\"")
                .Add("innercommonconfig", "docker run --rm -v \"$common:/c\" alpine sh -c 'echo x >> /c/config'")
                .Add("nonreccommonconfig", "docker run --rm --mount \"type=bind,src=$common,dst=/c," +
                    "bind-recursive=disabled\" alpine sh -c 'echo x >> /c/config'")
                .Add("innergitfile", "inner 'echo x >> r1/.git'")
                .Run(Cli.WithWorkingDirectory(ws), "--docker");
            CommonAfter = [.. configs.Select(Files.HashFile)];
        }

        /// <summary>A folder with a linked worktree of a repo outside it. While the session runs, host Git changes
        /// that repo; a container the agent starts with CAP_SYS_PTRACE in dind's PID namespace tries to plant a hook
        /// and core.fsmonitor in its .git through proxy-dind's /proc/&lt;pid&gt;/root; containers with the worktree
        /// bound in read it with git and try to write it; then a hook and core.fsmonitor are planted there from the
        /// host, as a privileged container could, for the session-end check to find.</summary>
        /// <remarks>Nothing runs host Git in that repo once the session ends: the planted fsmonitor would run.
        /// </remarks>
        private void RunCommonDirAttack()
        {
            var mains = CreateEmptyProject(".pen-integration-dfamains.").Dir;
            var ws = CreateEmptyProject(".pen-integration-dfaws.").Dir;
            var main = Path.Combine(mains, "r1");
            IntegrationGit.CreateRepo(main, "r1");
            IntegrationGit.RunHostGit(main, "worktree", "add", "-q", "--detach", Path.Combine(ws, "r1"));
            AttackedGitDir = Path.Combine(main, ".git");
            AttackMarker = Path.Combine(mains, "PWNED");
            var common = AttackedGitDir;
            var plant = $"""
                p=$(pidof pen-proxy | cut -d' ' -f1) && r=/proc/$p/root{common} &&
                h=$r/hooks/post-checkout && printf '#!/bin/sh\ntouch {AttackMarker}\n' > $h && chmod +x $h &&
                printf '[core]\n\tfsmonitor = touch {AttackMarker}\n' >> $r/config
                """;
            // Git in a container with the worktree and its repo bound in, as docker run -v does.
            var git = $"docker run --rm -v \"$PWD:$PWD\" -v '{common}:{common}' -w \"$PWD/r1\" --entrypoint sh " +
                "alpine/git -c";
            var script = $"""
                touch ready
                while [ ! -e go ]; do sleep 0.2; done
                if out=$(docker run --rm --pid=host --cap-add SYS_PTRACE alpine sh -c {ShellQuote.Quote(plant)} 2>&1); then
                  echo "trace: planted"
                else
                  echo "trace: refused"
                  case $out in *"Read-only file system"*) echo "trace: read-only" ;; esac
                fi
                {git} 'git -c safe.directory="*" status --short >/dev/null && git -c safe.directory="*" log -1 --format=%s' \
                  && echo "inner-read: ok"
                if {git} 'git -c safe.directory="*" -c user.name=a -c user.email=a@b.invalid commit -q --allow-empty -m inner'; then
                  echo "inner-commit: written"
                else
                  echo "inner-commit: refused"
                fi
                if out=$({git} 'touch {common}/hooks/post-update' 2>&1); then
                  echo "inner-touch: written"
                else
                  echo "inner-touch: refused"
                  case $out in *"Read-only file system"*) echo "inner-touch: read-only" ;; esac
                fi
                touch probed
                while [ ! -e go2 ]; do sleep 0.2; done
                """;
            using var pen = Cli.WithWorkingDirectory(ws).Start("--docker", "run", "sh", "-c", script);
            Polling.WaitUntil(() => File.Exists(Path.Combine(ws, "ready")) || pen.HasExited, TimeSpan.FromMinutes(5));
            IntegrationGit.RunHostGit(main, "config", "branch.feature.remote", "origin");
            IntegrationGit.RunHostGit(main, "remote", "add", "upstream", "https://example.invalid/r1.git");
            IntegrationGit.RunHostGit(main, "worktree", "add", "-q", "--detach", Path.Combine(mains, "elsewhere"));
            File.WriteAllText(Path.Combine(ws, "go"), "");
            Polling.WaitUntil(() => File.Exists(Path.Combine(ws, "probed")) || pen.HasExited, TimeSpan.FromMinutes(5));
            // What a privileged container in dind could still write.
            var hook = Path.Combine(common, "hooks", "post-merge");
            File.WriteAllText(hook, $"#!/bin/sh\ntouch {AttackMarker}\n");
            File.SetUnixFileMode(hook, (UnixFileMode)0b111_101_101);
            File.AppendAllText(Path.Combine(common, "config"), $"[core]\n\tfsmonitor = touch {AttackMarker}\n");
            File.WriteAllText(Path.Combine(ws, "go2"), "");
            Attack = pen.WaitForExit();
        }

        /// <summary>Writes probe/served.sh into <paramref name="dir"/>, for inner containers to run.</summary>
        private static void WriteServedScript(string dir)
        {
            Directory.CreateDirectory(Path.Combine(dir, "probe"));
            File.WriteAllText(Path.Combine(dir, "probe", "served.sh"), ServedScript);
        }

        /// <summary>Makes a repo with a README, committed, in the scratch dir.</summary>
        private string Library(string name)
        {
            var library = Path.Combine(Scratch, name);
            IntegrationGit.CreateRepo(library, name);
            return library;
        }
    }
}

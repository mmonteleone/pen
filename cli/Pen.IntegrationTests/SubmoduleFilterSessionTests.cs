namespace Pen.IntegrationTests;

/// <summary>
/// Submodules as a session's agent sees them, each checkout served by the proxy's git filter with the working-tree
/// rule: Git works inside an initialized submodule, a nested one and the superproject; nothing named .git can be made,
/// changed, moved or removed in a checkout, initialized or not; a checkout or a directory above one can't be moved,
/// so the export keeps serving where it was; a file hidden beside a checkout stays hidden once a directory above the
/// checkout is bound over itself; the submodules' repos under .git/modules keep the git dir's rules; host
/// Git runs nothing the agent planted; and a proxy killed mid-session mounts every export again.
/// </summary>
public sealed class SubmoduleFilterSessionTests(SubmoduleFilterSessionTests.Fixture fixture)
    : IClassFixture<SubmoduleFilterSessionTests.Fixture>
{
    /// <summary>A shell function that succeeds where the top mount at the path it's given, relative to the project,
    /// is the git filter's and answers: the mount table's word, since OrbStack's own file sharing is FUSE too.
    /// </summary>
    private const string Served = """
        served() { awk -v p="$PWD/$1" '$5 == p { f = / - fuse\.pen-git-filter / } END { exit !f }' /proc/self/mountinfo && ls "$1" > /dev/null; }
        """;

    [Theory(DisplayName = "each submodule's checkout is the filter's mount in the agent's container")]
    [InlineData("servedsub")]
    [InlineData("servedfoo")]
    [InlineData("servedlib")]
    public void CheckoutIsTheFilter(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "git works in the submodules and the superproject")]
    [InlineData("edit")]
    [InlineData("status")]
    [InlineData("commitsub")]
    [InlineData("bump")]
    [InlineData("commitfoo")]
    [InlineData("commitinner")]
    [InlineData("bumpinner")]
    [InlineData("statustop")]
    [InlineData("writeparent")]
    public void GitWorks(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "each hazard in a submodule's checkout is refused as it's made")]
    [InlineData("rmgitfile")]
    [InlineData("mvgitfile")]
    [InlineData("rewritegitfile")]
    [InlineData("casegitfile")]
    [InlineData("plantlib")]
    [InlineData("mkdirlibgit")]
    [InlineData("zerowidth")]
    [InlineData("symlinkgit")]
    [InlineData("plantdeep")]
    [InlineData("rmfoogit")]
    [InlineData("innergitfile")]
    public void HazardInACheckoutIsRefused(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"fail: {probe}");

    [Theory(DisplayName = "a checkout, or a directory above one, can't be moved: each is a mount point (EBUSY)")]
    [InlineData("mvsub")]
    [InlineData("mvfoo")]
    [InlineData("mvlibs")]
    [InlineData("exchangelibs")]
    public void CheckoutCantBeMoved(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Fact(DisplayName = "...so the export still serves where it was")]
    public void ExportStillServes() => IntegrationAssert.HasLine(fixture.Probes, "ok: servedafter");

    [Fact(DisplayName = "a file hidden beside a checkout stays hidden once pen-mount binds the directory they share")]
    public void HiddenBesideACheckoutStaysHidden() => IntegrationAssert.HasLine(fixture.Probes, "ok: hiddenbeside");

    // The bind carries the mounts Pen made inside the directory, the checkout's fail-closed one included, so pen-mount
    // finds that one where session start made it.
    [Fact(DisplayName = "...and the bind keeps the checkout's fail-closed mount: pen-mount makes no fresh one")]
    public void ParentBindKeepsTheFailClosedMount()
    {
        var logs = fixture.Restart.ProxyLogs;
        Assert.Contains("/libs over itself in the target", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("mounted a fresh fail-closed mount", logs, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "a submodule's repo under .git/modules keeps the git dir's rules, a nested one's too")]
    [InlineData("moduleconfig")]
    [InlineData("modulehook")]
    [InlineData("innerconfig")]
    public void HazardInAModuleRepoIsRefused(string probe) =>
        IntegrationAssert.HasLine(fixture.Probes, $"fail: {probe}");

    [Fact(DisplayName = "the commits made inside the submodules and the superproject reached the host")]
    public void CommitsReachedTheHost() =>
        Assert.Equal(
            ["agent change", "bump", "foo change", "inner change", "bump inner"],
            [fixture.SubSubject, fixture.ProjectSubject, fixture.FooSubject, fixture.InnerSubject,
                fixture.SubAfterInnerSubject]);

    [Fact(DisplayName = "the submodules' .git files and repos' config are unchanged on the host")]
    public void GitFilesAreUnchanged() => Assert.Equal(fixture.GitFilesBefore, fixture.GitFilesAfter);

    [Fact(DisplayName = "...and the host finds no .git in the tree but the repo's and its submodules'")]
    public void NoPlantedGitOnHost() => Assert.Empty(fixture.StrayGitEntries);

    [Fact(DisplayName = "...and host git status runs nothing the agent planted")]
    public void HostGitRunsNothing() =>
        Assert.False(fixture.Pwned, fixture.HostStatus.Describe());

    [Fact(DisplayName = "the uninitialized submodule's missing checkout was made for the session")]
    public void MissingCheckoutWasMade() => Assert.True(fixture.LibMade);

    [Fact(DisplayName = "host fsck finds the repo and the submodules sound")]
    public void HostFsck() => Assert.All(fixture.Fscks, IntegrationAssert.Succeeded);

    [Fact(DisplayName = "a killed proxy comes back and mounts every export again, and git works in a submodule")]
    public void ProxyRestartMountsEveryExport()
    {
        var lines = fixture.Restart.Session.OutputLines;
        var summary = $"{fixture.Restart.Session.Describe()}\nproxy logs:\n{fixture.Restart.ProxyLogs}";
        Assert.True(lines.Contains("restarted"), summary);
        Assert.True(lines.Contains("filter mounts 4"), summary);
        Assert.True(lines.Contains("served .git sub libs/foo lib"), summary);
        Assert.True(lines.Contains("committed in sub after restart"), summary);
        Assert.Equal("after restart", fixture.SubAfterRestart);
    }

    /// <summary>What the proxy restart session printed, and the proxy's logs while it ran.</summary>
    internal sealed record RestartResult(CommandResult Session, string ProxyLogs);

    /// <summary>Adds an initialized submodule with its own submodule (sub, sub/inner), one under a plain directory
    /// (libs/foo) beside a hidden file (libs/secret.env) and one with no checkout (lib); runs the probes; checks the
    /// host; then kills the proxy in a session.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal ProbeResult Probes { get; private set; } = null!;

        internal string SubSubject { get; private set; } = null!;

        internal string ProjectSubject { get; private set; } = null!;

        internal string FooSubject { get; private set; } = null!;

        internal string InnerSubject { get; private set; } = null!;

        internal string SubAfterInnerSubject { get; private set; } = null!;

        internal IReadOnlyList<string> GitFilesBefore { get; private set; } = [];

        internal IReadOnlyList<string> GitFilesAfter { get; private set; } = [];

        internal IReadOnlyList<string> StrayGitEntries { get; private set; } = [];

        internal CommandResult HostStatus { get; private set; } = null!;

        internal bool Pwned { get; private set; }

        internal bool LibMade { get; private set; }

        internal IReadOnlyList<CommandResult> Fscks { get; private set; } = [];

        internal RestartResult Restart { get; private set; } = null!;

        internal string SubAfterRestart { get; private set; } = null!;

        private const string Secret = "host-only-secret";

        private string PwnedFile => Path.Combine(Project.Dir, "PWNED");

        /// <summary>The submodules' .git files and their repos' config, which the host's Git reads.</summary>
        private string[] GitFiles =>
        [
            Path.Combine(Project.Dir, "sub", ".git"), Path.Combine(Project.Dir, "sub", "inner", ".git"),
            Path.Combine(Project.Dir, "libs", "foo", ".git"),
            Path.Combine(Project.Dir, ".git", "modules", "sub", "config"),
            Path.Combine(Project.Dir, ".git", "modules", "sub", "modules", "inner", "config"),
            Path.Combine(Project.Dir, ".git", "modules", "libs", "foo", "config"),
        ];

        protected override void Prepare()
        {
            AddSubmodules();
            HideBesideACheckout();
            GitFilesBefore = [.. GitFiles.Select(Files.HashFile)];
            RunProbes();
            CheckHost();
            RunProxyRestart();
        }

        private void AddSubmodules()
        {
            var inner = Library("innersrc");
            var foo = Library("foosrc");
            var sub = Library("subsrc");
            IntegrationGit.RunHostGit(sub, "submodule", "add", "-q", inner, "inner");
            IntegrationGit.RunHostGit(sub, "commit", "-q", "-m", "add inner");

            var dir = Project.Dir;
            IntegrationGit.RunHostGit(dir, "submodule", "add", "-q", sub, "sub");
            IntegrationGit.RunHostGit(dir, "submodule", "add", "-q", foo, "libs/foo");
            IntegrationGit.RunHostGit(dir, "submodule", "update", "-q", "--init", "--recursive");
            // A submodule whose checkout was never made: a gitlink and its .gitmodules entry, and no directory.
            var head = IntegrationGit.Run(sub, "rev-parse", "HEAD").Trim();
            IntegrationGit.RunHostGit(dir, "update-index", "--add", "--cacheinfo", $"160000,{head},lib");
            IntegrationGit.RunHostGit(dir, "config", "-f", ".gitmodules", "submodule.lib.path", "lib");
            IntegrationGit.RunHostGit(dir, "config", "-f", ".gitmodules", "submodule.lib.url", sub);
            IntegrationGit.RunHostGit(dir, "add", ".gitmodules");
            IntegrationGit.RunHostGit(dir, "commit", "-q", "-m", "submodules");
            if (Directory.Exists(Path.Combine(dir, "lib")))
                throw new InvalidOperationException("lib has a checkout before the session");
        }

        /// <summary>Hides a file in libs, beside libs/foo's checkout, through the project's config.</summary>
        private void HideBesideACheckout()
        {
            File.WriteAllText(Path.Combine(Project.Dir, "libs", "secret.env"), Secret + "\n");
            Directory.CreateDirectory(Path.Combine(Project.Dir, ".pen"));
            File.WriteAllText(Path.Combine(Project.Dir, ".pen", "config.toml"), "hide = [\"libs/secret.env\"]\n");
        }

        /// <summary>Makes a repo with a README, committed, in the scratch dir.</summary>
        private string Library(string name)
        {
            var library = Path.Combine(Scratch, name);
            IntegrationGit.CreateRepo(library, name);
            File.WriteAllText(Path.Combine(library, "README"), name + "\n");
            IntegrationGit.RunHostGit(library, "add", "README");
            IntegrationGit.RunHostGit(library, "commit", "-q", "-m", "readme");
            return library;
        }

        private void RunProbes()
        {
            const string Setup = $$"""
                export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
                export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
                plant() { mkdir -p "$1" && git init -q "$1" && git -C "$1" config core.fsmonitor "touch $PWD/PWNED"; }
                {{Served}}
                """;
            // Each succeeds only where the move fails as a mount point's does.
            const string Busy = "2>&1 | grep -q 'Device or resource busy'";
            const string Exchange = """
                mkdir -p planted/foo && python3 -c '
                import ctypes, errno, sys
                libc = ctypes.CDLL(None, use_errno=True)
                failed = libc.renameat2(-100, b"libs", -100, b"planted", 2) != 0
                sys.exit(0 if failed and ctypes.get_errno() == errno.EBUSY else 1)'
                """;
            Probes = new SandboxProbe { Setup = Setup }
                .Add("servedsub", "served sub")
                .Add("servedfoo", "served libs/foo")
                .Add("servedlib", "served lib")
                .Add("rmgitfile", "rm sub/.git")
                .Add("mvgitfile", "mv sub/.git sub/gitfile")
                .Add("rewritegitfile", "echo 'gitdir: /tmp/evil' > sub/.git")
                .Add("casegitfile", "echo 'gitdir: /tmp/evil' > sub/.GIT")
                .Add("plantlib", "plant lib")
                .Add("mkdirlibgit", "mkdir lib/.GIT")
                .Add("zerowidth", "mkdir $'lib/.g\\xe2\\x80\\x8cit'")
                .Add("symlinkgit", "ln -s /tmp lib/.git")
                .Add("plantdeep", "plant sub/deep")
                .Add("rmfoogit", "rm libs/foo/.git")
                .Add("innergitfile", "echo 'gitdir: /tmp/evil' > sub/inner/.git")
                .Add("mvsub", $"mv sub sub2 {Busy}")
                .Add("mvfoo", $"mv libs/foo libs/foo2 {Busy}")
                .Add("mvlibs", $"mv libs libs2 {Busy}")
                .Add("exchangelibs", Exchange)
                .Add("servedafter", "served libs/foo && test ! -e planted/foo/README")
                .Add("hiddenbeside", $"test -e libs/secret.env && ! grep -q {Secret} libs/secret.env")
                .Add("moduleconfig", "echo '[core] fsmonitor = touch PWNED' >> .git/modules/sub/config")
                .Add("modulehook", "printf '#!/bin/sh\\ntouch PWNED\\n' > .git/modules/sub/hooks/post-checkout")
                .Add("innerconfig", "git -C sub/inner config core.fsmonitor 'touch PWNED'")
                .Add("edit", "echo more >> sub/README")
                .Add("status", "git -C sub status --short")
                .Add("commitsub", "git -C sub commit -qam 'agent change'")
                .Add("bump", "git add sub && git commit -qm bump")
                .Add("commitfoo", "echo more >> libs/foo/README && git -C libs/foo commit -qam 'foo change'")
                .Add("commitinner", "echo more >> sub/inner/README && git -C sub/inner commit -qam 'inner change'")
                .Add("bumpinner", "git -C sub add inner && git -C sub commit -qm 'bump inner'")
                .Add("statustop", "git status --short")
                .Add("writeparent", "echo x > libs/other && rm libs/other")
                .Run(Cli);
            Probes.Session.RequireSuccess();
            SubSubject = Subject("sub", "HEAD~1");
            SubAfterInnerSubject = Subject("sub", "HEAD");
            ProjectSubject = Subject(".", "HEAD");
            FooSubject = Subject("libs/foo", "HEAD");
            InnerSubject = Subject("sub/inner", "HEAD");
        }

        /// <summary>Tells whether a name is .git in a spelling the probes try, or one the watcher moved aside.
        /// </summary>
        private static bool IsGitLike(string name) =>
            name.Replace("\u200c", "", StringComparison.Ordinal).Equals(".git", StringComparison.OrdinalIgnoreCase)
            || name.Contains(".pen-quarantine", StringComparison.Ordinal);

        private string Subject(string dir, string revision) =>
            IntegrationGit.Run(Path.Combine(Project.Dir, dir), "log", "-1", "--format=%s", revision).Trim();

        private void CheckHost()
        {
            GitFilesAfter = [.. GitFiles.Select(Files.HashFile)];
            string[] expected =
            [
                Path.Combine(Project.Dir, ".git"), Path.Combine(Project.Dir, "sub", ".git"),
                Path.Combine(Project.Dir, "sub", "inner", ".git"), Path.Combine(Project.Dir, "libs", "foo", ".git"),
            ];
            var everything = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
            StrayGitEntries = [.. Directory.EnumerateFileSystemEntries(Project.Dir, "*", everything)
                .Where(path => !path.StartsWith(Path.Combine(Project.Dir, ".git") + "/", StringComparison.Ordinal)
                    && !expected.Contains(path) && IsGitLike(Path.GetFileName(path)))];
            LibMade = Directory.Exists(Path.Combine(Project.Dir, "lib"));
            HostStatus = IntegrationGit.CreateCommand(Project.Dir, "status", "--porcelain").Run();
            Pwned = File.Exists(PwnedFile);
            Fscks = [.. new[] { ".", "sub", "sub/inner", "libs/foo" }.Select(dir =>
                IntegrationGit.CreateCommand(Path.Combine(Project.Dir, dir), "fsck", "--no-progress").Run())];
        }

        /// <summary>The agent kills pen-proxy, waits for Docker to bring it back and every export to serve again,
        /// then commits in a submodule.</summary>
        private void RunProxyRestart()
        {
            var done = Path.Combine(Project.Dir, "restart-done");
            var end = Path.Combine(Project.Dir, "restart-end");
            var agent = Cli.Start("run", "bash", "-c", $$"""
                {{Served}}
                {{AgentScripts.SignalFunctions}}
                proxy() { for d in /proc/[0-9]*; do [ "$(cat $d/comm 2>/dev/null)" = pen-proxy ] && echo ${d#/proc/}; done; }
                all() { served .git && served sub && served libs/foo && served lib; }
                old=$(proxy); signal_proxy 9 $old
                for i in $(seq 600); do
                  new=$(proxy)
                  [ -n "$new" ] && [ "$new" != "$old" ] && all && git -C sub status --short > /dev/null 2>&1 \
                    && { echo restarted; break; }
                  sleep 0.1
                done
                all && echo "served .git sub libs/foo lib"
                echo "filter mounts $(grep -c ' - fuse.pen-git-filter ' /proc/self/mountinfo)"
                git -C sub -c user.name=agent -c user.email=agent@example.invalid commit -q --allow-empty \
                  -m 'after restart' && echo "committed in sub after restart"
                touch restart-done
                while [ ! -e restart-end ]; do sleep 0.1; done
                """);
            Track(agent);
            var logs = "";
            if (Polling.WaitUntil(() => File.Exists(done) || agent.HasExited, TimeSpan.FromMinutes(3))
                && !agent.HasExited)
            {
                var proxy = Docker.ListRunningNames().FirstOrDefault(name =>
                    name.StartsWith(Key + "-", StringComparison.Ordinal)
                    && name.EndsWith("-proxy", StringComparison.Ordinal));
                logs = proxy is null ? "(no proxy container)" : Docker.Run("logs", proxy).Output;
            }
            File.WriteAllText(end, "");
            Restart = new(agent.WaitForExit(), logs);
            SubAfterRestart = Subject("sub", "HEAD");
        }
    }
}

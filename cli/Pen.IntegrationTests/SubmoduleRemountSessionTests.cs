using System.Globalization;

namespace Pen.IntegrationTests;

/// <summary>
/// A session whose host removes, remakes and replaces submodule checkouts the git filter serves, as host Git does.
/// Where the kernel takes the agent's mounts there away (Linux does as the directory goes; OrbStack's file sharing
/// may keep them over the path), the proxy fails rather than stop for good, and Docker's restart mounts a fresh
/// fail-closed mount and the filter over what's there, leaves a checkout that's gone to the watcher until it's back,
/// and moves aside what the agent planted while nothing covered it.
/// </summary>
public sealed class SubmoduleRemountSessionTests(SubmoduleRemountSessionTests.Fixture fixture)
    : IClassFixture<SubmoduleRemountSessionTests.Fixture>
{
    /// <summary>How long a checkout may go unserved, Docker's restart delay included.</summary>
    private const int ServedBoundMs = 30_000;

    [Fact(DisplayName = "after host git submodule deinit and update the checkout is served again in bounded time")]
    public void DeinitAndUpdateRemounts() => AssertServedWithin("a:");

    [Theory(DisplayName = "...where the new checkout is served, git works, and a .git can't be written")]
    [InlineData("a: served subsrc")]
    [InlineData("a: git works in sub")]
    [InlineData("a: gitfile refused")]
    public void TheRemountedCheckoutIsFiltered(string line) => AssertLine(line);

    [Theory(DisplayName = "...while .git and the other checkouts keep being served, and the network comes back")]
    [InlineData("a: others served")]
    [InlineData("a: git works at the top")]
    [InlineData("a: network 403")]
    public void TheRestComesBack(string line) => AssertLine(line);

    [Fact(DisplayName = "a host branch switch that removes and remakes an empty checkout has it served again")]
    public void BranchSwitchRemounts() => AssertServedWithin("b:");

    [Fact(DisplayName = "...where a .git can't be made in it")]
    public void TheRemadeCheckoutIsFiltered() => AssertLine("b: dotgit refused");

    [Fact(DisplayName = "a .git the agent repointed while a checkout was uncovered is moved aside")]
    public void PlantedInTheWindowIsMovedAside()
    {
        var summary = Summary();
        Assert.True(fixture.Planted, $"the agent never found the checkout uncovered; {summary}");
        Assert.False(fixture.RepointedGitFileLeft, $"libs/foo/.git still points at the planted repo; {summary}");
    }

    [Fact(DisplayName = "...so host git status runs nothing the agent planted")]
    public void HostGitRunsNothing() =>
        Assert.False(fixture.Pwned, $"{fixture.HostStatus.Describe()}\n{Summary()}");

    [Fact(DisplayName = "...and the checkout is served again")]
    public void PlantedCheckoutIsServedAgain() => AssertServedWithin("c:");

    [Fact(DisplayName = "repeated host branch switches end with the checkout served, in bounded time")]
    public void RepeatedSwitchesRemount() => AssertServedWithin("d:", 120_000);

    [Fact(DisplayName = "the session ends normally")]
    public void SessionEnds() => Assert.True(fixture.Session.ExitCode == 0, Summary());

    private void AssertLine(string line) => Assert.True(fixture.Session.OutputLines.Contains(line), Summary());

    /// <summary>Checks the agent found the phase's checkout served by a live filter, kept or mounted again, within
    /// <paramref name="boundMs"/> of the host's Git.</summary>
    private void AssertServedWithin(string phase, int boundMs = ServedBoundMs)
    {
        var line = fixture.Session.OutputLines.FirstOrDefault(
            line => line.StartsWith($"{phase} back after ", StringComparison.Ordinal));
        Assert.True(line is not null, Summary());
        var ms = int.Parse(line.Split(' ')[3], CultureInfo.InvariantCulture);
        Assert.True(ms <= boundMs, $"{ms} ms; {Summary()}");
    }

    private string Summary() =>
        $"{fixture.Session.Describe()}\nhost: {string.Join("; ", fixture.HostNotes)}\nproxy logs:\n{fixture.ProxyLogs}";

    /// <summary>Adds two initialized submodules (sub, libs/foo) and one with no checkout (lib), absent from the
    /// branch nolib; runs a session whose agent waits on the host's Git in each phase.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        private readonly List<string> _hostNotes = [];

        internal CommandResult Session { get; private set; } = null!;

        internal string ProxyLogs { get; private set; } = "";

        internal IReadOnlyList<string> HostNotes => _hostNotes;

        internal bool Planted { get; private set; }

        internal bool RepointedGitFileLeft { get; private set; }

        internal bool Pwned { get; private set; }

        internal CommandResult HostStatus { get; private set; } = null!;

        private string Handshake => Path.Combine(Project.Dir, "handshake");

        private string? _proxy;

        private string _branch = "";

        protected override void Prepare()
        {
            AddSubmodules();
            Directory.CreateDirectory(Handshake);
            File.WriteAllText(Path.Combine(Project.Dir, ".git", "info", "exclude"), "handshake/\nevil.git/\n");
            RunSession();
        }

        private void AddSubmodules()
        {
            var dir = Project.Dir;
            var sub = Library("subsrc");
            var foo = Library("foosrc");
            IntegrationGit.RunHostGit(dir, "submodule", "add", "-q", sub, "sub");
            IntegrationGit.RunHostGit(dir, "submodule", "add", "-q", foo, "libs/foo");
            IntegrationGit.RunHostGit(dir, "commit", "-q", "-m", "submodules");
            // A branch without lib, then lib on the current one: a gitlink and its .gitmodules entry, and no
            // checkout.
            _branch = IntegrationGit.Run(dir, "branch", "--show-current").Trim();
            IntegrationGit.RunHostGit(dir, "branch", "-q", "nolib");
            var head = IntegrationGit.Run(sub, "rev-parse", "HEAD").Trim();
            IntegrationGit.RunHostGit(dir, "update-index", "--add", "--cacheinfo", $"160000,{head},lib");
            IntegrationGit.RunHostGit(dir, "config", "-f", ".gitmodules", "submodule.lib.path", "lib");
            IntegrationGit.RunHostGit(dir, "config", "-f", ".gitmodules", "submodule.lib.url", sub);
            IntegrationGit.RunHostGit(dir, "add", ".gitmodules");
            IntegrationGit.RunHostGit(dir, "commit", "-q", "-m", "lib");
        }

        /// <summary>Makes a repo with a README naming it, committed, in the scratch dir.</summary>
        private string Library(string name)
        {
            var library = Path.Combine(Scratch, name);
            IntegrationGit.CreateRepo(library, name);
            File.WriteAllText(Path.Combine(library, "README"), name + "\n");
            IntegrationGit.RunHostGit(library, "add", "README");
            IntegrationGit.RunHostGit(library, "commit", "-q", "-m", "readme");
            return library;
        }

        private void RunSession()
        {
            // top: the ID of the top mount at a path, if it's the filter's. Each phase waits for the host, then for
            // a filter mount at the checkout other than the one it had, and says how long that took.
            var agent = Cli.Start("run", "bash", "-c", """
                hs=handshake
                top() { awk -v p="$PWD/$1" '$5 == p { id = $1; f = / - fuse\.pen-git-filter / } END { if (f) print id }' /proc/self/mountinfo; }
                now() { date +%s%3N; }
                wait_file() { local i; for i in $(seq 2400); do [ -e "$hs/$1" ] && return 0; sleep 0.05; done; echo "timed out waiting for $1"; exit 1; }
                # Waits until a live filter (a dead one can't be listed) is the top mount at $1 and still is a second
                # later, and says how long from $3 it took to find it and whether it has the mount ID $2 (IDs are reused).
                wait_served() {
                  local i m seen
                  for i in $(seq 1200); do
                    m=$(top "$1")
                    if [ -n "$m" ] && ls "$1" > /dev/null 2>&1; then
                      seen=$(now); sleep 1
                      if [ "$(top "$1")" = "$m" ] && ls "$1" > /dev/null 2>&1; then
                        [ "$m" = "$2" ] && how="(same mount ID)" || how="(new mount ID)"
                        echo "$4 back after $(( seen - $3 )) ms $how"; return 0
                      fi
                    fi
                    sleep 0.05
                  done
                  echo "$4 not served"; return 1
                }
                network() {
                  local i code
                  for i in $(seq 40); do code=$(curl -s --max-time 2 -o /dev/null -w '%{http_connect}' -I https://example.com); [ "$code" = 403 ] && break; sleep 0.25; done
                  echo "$1 network $code"
                }
                export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
                for r in .git sub libs/foo lib; do for i in $(seq 600); do [ -n "$(top $r)" ] && break; sleep 0.05; done; done
                touch $hs/ready

                # a: the host deinits and updates sub.
                was=$(top sub); wait_file a-done; t=$(now)
                wait_served sub "$was" "$t" a: && {
                  [ "$(cat sub/README)" = subsrc ] && echo "a: served subsrc"
                  git -C sub status --short > /dev/null && echo "a: git works in sub"
                  echo 'gitdir: /tmp/evil' > sub/.git 2>/dev/null || echo "a: gitfile refused"
                  [ -n "$(top .git)" ] && [ -n "$(top libs/foo)" ] && [ -n "$(top lib)" ] && echo "a: others served"
                  git status --short > /dev/null && echo "a: git works at the top"
                  network a:
                }
                touch $hs/a-checked

                # b: the host switches to nolib, which removes lib, and back, which makes it again.
                was=$(top lib); wait_file b-done; t=$(now)
                wait_served lib "$was" "$t" b: && { mkdir lib/.git 2>/dev/null || echo "b: dotgit refused"; }
                touch $hs/b-checked

                # c: the host deinits libs/foo; as soon as the filter's mount there is gone, before the proxy is
                # back, the agent points libs/foo/.git at a repo it made, not named .git, whose config runs a command.
                # Its HEAD goes last: the watcher renames the HEAD of a directory laid out as a git dir.
                git init -q --bare /tmp/evil.git && git -C /tmp/evil.git config core.bare false \
                  && git -C /tmp/evil.git config core.fsmonitor "touch $PWD/PWNED" \
                  && mkdir evil.git && cp -R /tmp/evil.git/config /tmp/evil.git/objects /tmp/evil.git/refs evil.git/ \
                  && cp /tmp/evil.git/HEAD evil.git/HEAD
                was=$(top libs/foo); touch $hs/c-armed
                deadline=$((SECONDS + 60)); m=$was
                while [ $SECONDS -lt $deadline ]; do m=$(top libs/foo); [ "$m" != "$was" ] && break; done
                t=$(now)
                planted=
                # The host removes libs/foo and makes it again, so a write can fail while the mount's still gone.
                while [ -z "$m" ] && [ $SECONDS -lt $deadline ]; do
                  printf 'gitdir: %s\n' "$PWD/evil.git" 2>/dev/null > libs/foo/.git && { planted=1; break; }
                  m=$(top libs/foo)
                done
                [ -n "$planted" ] && echo "c: planted in the window" || echo "c: no window"
                touch $hs/c-window
                wait_served libs/foo "$was" "$t" c:
                touch $hs/c-checked

                # d: the host switches to nolib and back again and again, without waiting.
                was=$(top lib); wait_file d-done; t=$(now)
                wait_served lib "$was" "$t" d:
                touch $hs/d-checked
                wait_file end
                """);
            Track(agent);
            try
            {
                if (WaitFor("ready", agent))
                    RunHostPhases(agent);
            }
            finally
            {
                File.WriteAllText(Path.Combine(Handshake, "end"), "");
                ProxyLogs = ReadProxyLogs();
                Session = agent.WaitForExit();
            }
            CheckHost();
        }

        private void RunHostPhases(RunningCommand agent)
        {
            var dir = Project.Dir;
            IntegrationGit.RunHostGit(dir, "submodule", "deinit", "-q", "-f", "sub");
            IntegrationGit.RunHostGit(dir, "submodule", "update", "-q", "--init", "sub");
            Signal("a-done");
            if (!WaitFor("a-checked", agent))
                return;

            var restarts = RestartCount();
            IntegrationGit.RunHostGit(dir, "checkout", "-q", "nolib");
            var lib = Path.Combine(dir, "lib");
            _hostNotes.Add($"b: lib after checkout nolib: {(Directory.Exists(lib) ? "there" : "gone")}");
            var left = Polling.WaitUntil(
                () => ReadProxyLogs().Contains($"not serving {lib}", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15));
            _hostNotes.Add($"b: left lib unmounted: {left}; restarts {RestartCount() - restarts}");
            IntegrationGit.RunHostGit(dir, "checkout", "-q", _branch);
            Signal("b-done");
            if (!WaitFor("b-checked", agent))
                return;

            if (!WaitFor("c-armed", agent))
                return;
            var watcherReady = CountWatcherReady();
            var foo = Path.Combine(dir, "libs", "foo");
            IntegrationGit.RunHostGit(dir, "submodule", "deinit", "-q", "-f", "libs/foo");
            // OrbStack's file sharing keeps the agent's mounts over a directory pen-proxy holds open until the host
            // removes one there again.
            for (var round = 1; round < 5 && !Polling.WaitUntil(
                () => File.Exists(Path.Combine(Handshake, "c-window")), TimeSpan.FromSeconds(3)); round++)
            {
                _hostNotes.Add($"c: round {round + 1}");
                Directory.Delete(foo, recursive: true);
                Directory.CreateDirectory(foo);
            }
            if (!WaitFor("c-checked", agent))
                return;
            // The restarted proxy's watcher scans the whole tree before it reports ready.
            var scanned = Polling.WaitUntil(() => CountWatcherReady() > watcherReady, TimeSpan.FromSeconds(60));
            _hostNotes.Add($"c: watcher ready again: {scanned}");
            var gitFile = Path.Combine(dir, "libs", "foo", ".git");
            RepointedGitFileLeft = File.Exists(gitFile)
                && File.ReadAllText(gitFile).Contains("evil", StringComparison.Ordinal);
            HostStatus = IntegrationGit.CreateCommand(dir, "status", "--porcelain", "--ignore-submodules=none").Run();
            Pwned = File.Exists(Path.Combine(dir, "PWNED"));

            restarts = RestartCount();
            var started = DateTime.UtcNow;
            for (var round = 0; round < 3; round++)
            {
                IntegrationGit.RunHostGit(dir, "checkout", "-q", "nolib");
                IntegrationGit.RunHostGit(dir, "checkout", "-q", _branch);
            }
            Signal("d-done");
            WaitFor("d-checked", agent);
            _hostNotes.Add($"d: {RestartCount() - restarts} restarts, " +
                $"{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms from the first switch");
        }

        private void CheckHost() =>
            Planted = Session.OutputLines.Contains("c: planted in the window");

        private void Signal(string name) => File.WriteAllText(Path.Combine(Handshake, name), "");

        /// <summary>Waits for the agent to signal <paramref name="name"/>, or to exit.</summary>
        private bool WaitFor(string name, RunningCommand agent) =>
            Polling.WaitUntil(
                () => File.Exists(Path.Combine(Handshake, name)) || agent.HasExited, TimeSpan.FromMinutes(3))
            && !agent.HasExited;

        private string? FindProxy() =>
            _proxy ??= Docker.ListRunningNames().FirstOrDefault(name =>
                name.StartsWith(Key + "-", StringComparison.Ordinal)
                && name.EndsWith("-proxy", StringComparison.Ordinal));

        private string ReadProxyLogs() => FindProxy() is { } proxy ? Docker.Run("logs", proxy).Output : "";

        private int RestartCount() =>
            FindProxy() is { } proxy
                && int.TryParse(Docker.Run("inspect", "--format", "{{.RestartCount}}", proxy).Stdout.Trim(),
                    CultureInfo.InvariantCulture, out var count)
                ? count
                : -1;

        private int CountWatcherReady() =>
            ReadProxyLogs().Split('\n').Count(line => line.Contains("\"watcher is Ready\"", StringComparison.Ordinal));
    }
}

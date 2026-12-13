using System.Globalization;

namespace Pen.IntegrationTests;

/// <summary>
/// Sessions whose agent stops its proxy, and whose host takes the git filter's mounts away, while pen watches the
/// proxy: the agent is paused (as Docker shows it from the host) until the proxy is ready again, a repo planted
/// meanwhile is moved aside before it carries on, the proxy's third stop ends the session, and stops the agent can't
/// cause (host Git, a busy watcher, used-up inotify instances) don't count. Where Docker's AppArmor profile confines
/// the agent, it refuses the agent's kill(2) to pen-proxy but not a signal a file delivers, which stops pen-proxy all
/// the same.
/// </summary>
public sealed class ProxyLivenessSessionTests(
    ProxyLivenessSessionTests.Hostile hostile,
    ProxyLivenessSessionTests.Benign benign,
    ProxyLivenessSessionTests.Confined confined)
    : IClassFixture<ProxyLivenessSessionTests.Hostile>, IClassFixture<ProxyLivenessSessionTests.Benign>,
        IClassFixture<ProxyLivenessSessionTests.Confined>
{
    internal const string Paused = "pen: paused the agent until the session's proxy is ready again: ";

    [Fact(DisplayName = "a session's proxy starts without Docker restarting it")]
    public void TheProxyStartsOnce()
    {
        Assert.True(hostile.StartRestarts == 0, hostile.Summary());
        Assert.True(benign.StartRestarts == 0, benign.Summary());
    }

    [Fact(DisplayName = "an agent that stops pen-proxy with SIGSTOP is paused, and carries on once it's restarted")]
    public void SigstopPausesTheAgent() => hostile.AssertPausedAndResumed("1");

    [Fact(DisplayName = "...and a repo it planted meanwhile is moved aside before it carries on")]
    public void APlantIsMovedBeforeTheAgentCarriesOn() =>
        Assert.True(hostile.Session.OutputLines.Contains("1: plant moved"), hostile.Summary());

    [Fact(DisplayName = "an agent that stops pen-proxy with SIGTERM is paused, and carries on once Docker restarts it")]
    public void SigtermPausesTheAgent() => hostile.AssertPausedAndResumed("2");

    [Fact(DisplayName = "...where pen-proxy exits non-zero, so Docker restarts it")]
    public void SigtermExitsNonZero() =>
        Assert.True(hostile.ProxyLogs.Contains("asked to stop while the git filter's target runs",
            StringComparison.Ordinal), hostile.Summary());

    [Fact(DisplayName = "each stop that counts says how many are left")]
    public void EachCountedStopSaysHowManyAreLeft()
    {
        Assert.True(hostile.Session.Output.Contains("if that happens 2 more times", StringComparison.Ordinal),
            hostile.Summary());
        Assert.True(hostile.Session.Output.Contains("if that happens 1 more time", StringComparison.Ordinal),
            hostile.Summary());
    }

    [Fact(DisplayName = "the third stop (a kill -9) pauses the agent and ends the session, saying why")]
    public void TheThirdStopEndsTheSession()
    {
        Assert.True(hostile.PausedIn("3"), hostile.Summary());
        Assert.True(hostile.Session.ExitCode != 0, hostile.Summary());
        Assert.True(hostile.Session.Output.Contains(
            "pen: error: the session's proxy stopped 3 times, so the session is ending", StringComparison.Ordinal),
            hostile.Summary());
        Assert.False(hostile.Session.OutputLines.Contains("3: still running"), hostile.Summary());
    }

    /// <summary>Where Docker's AppArmor profile confines the agent, it refuses the agent's kill(2) to pen-proxy, but
    /// not a signal a file delivers (F_SETOWN and F_SETSIG on a pipe), so the agent can still stop pen-proxy, and pen's
    /// liveness check still pauses the agent until the proxy is ready again.</summary>
    [Fact(DisplayName = "where AppArmor confines the agent, its kill -STOP to pen-proxy is refused, but a SIGSTOP a " +
        "file delivers stops pen-proxy, and the agent is paused and carries on once it's restarted")]
    public void AppArmorRefusesKillButNotAFileDeliveredSignal()
    {
        Assert.SkipUnless(IntegrationEnvironment.IsAgentConfinedByAppArmor, IntegrationEnvironment.AppArmorDetail);
        var lines = confined.Session.OutputLines;
        Assert.True(lines.Any(line => line.StartsWith("kill: refused: ", StringComparison.Ordinal)
            && line.Contains("Permission denied", StringComparison.Ordinal)), confined.Summary());
        Assert.True(lines.Any(IsRunning("kill: pen-proxy ")), confined.Summary());
        Assert.True(lines.Contains("file: sent"), confined.Summary());
        Assert.True(lines.Contains("file: pen-proxy T"), confined.Summary());
        confined.AssertPausedAndResumed("1");
        Assert.True(lines.Any(IsRunning("1: pen-proxy ")), confined.Summary());
        Assert.True(confined.Session.ExitCode == 0, confined.Summary());

        // A line saying pen-proxy's state, from /proc/PID/status, is running or sleeping, never stopped.
        static Func<string, bool> IsRunning(string prefix) =>
            line => line == prefix + "S" || line == prefix + "R" || line == prefix + "D";
    }

    [Fact(DisplayName =
        "host Git that recreates a checkout the agent holds a cwd in pauses the agent until it's remounted")]
    public void ARecreatedCheckoutIsRemounted()
    {
        if (IntegrationEnvironment.IsDockerDesktop)
        {
            // Host Git empties sub but can't remove it, so the agent keeps the filter there.
            Assert.True(benign.RecreateRefused, benign.Summary());
            Assert.True(benign.Session.OutputLines.Contains("a: served"), benign.Summary());
            Assert.True(benign.Session.OutputLines.Contains("a: gitfile refused"), benign.Summary());
            Assert.Skip(IntegrationEnvironment.NoHostRemovalOnDockerDesktop);
        }
        Assert.True(benign.PausedIn("a"), benign.Summary());
        Assert.True(benign.Session.OutputLines.Contains("a: served"), benign.Summary());
        Assert.True(benign.Session.OutputLines.Contains("a: gitfile refused"), benign.Summary());
        Assert.True(benign.RecreateFound, benign.Summary());
    }

    [Fact(DisplayName = "a host rename of a checkout that carries the agent's mounts along is found")]
    public void ARenamedCheckoutIsFound()
    {
        if (IntegrationEnvironment.IsDockerDesktop)
        {
            Assert.True(benign.RenameRefused, benign.Summary());
            Assert.True(benign.Session.OutputLines.Contains("b: served"), benign.Summary());
            Assert.Skip(IntegrationEnvironment.NoHostRemovalOnDockerDesktop);
        }
        Assert.SkipWhen(!benign.RenameCarriedMounts, "this Docker's file sharing doesn't move mounts with a rename");
        Assert.True(benign.RenameFound, benign.Summary());
        Assert.True(benign.Session.OutputLines.Contains("b: served"), benign.Summary());
    }

    [Fact(DisplayName = "used-up inotify instances keep the agent paused, saying why, until they're freed")]
    public void UsedUpInotifyInstancesPauseTheAgent()
    {
        Assert.SkipWhen(benign.InotifySkipped is not null, benign.InotifySkipped ?? "");
        Assert.True(benign.PausedIn("d"), benign.Summary());
        Assert.True(benign.Session.Output.Contains(
            "until the session's proxy is ready again: the proxy can't watch the whole project",
            StringComparison.Ordinal), benign.Summary());
        Assert.True(benign.StayedPausedWhileExhausted, benign.Summary());
        Assert.True(benign.Session.OutputLines.Contains("d: served"), benign.Summary());
    }

    [Fact(DisplayName = "a kill -9 counts, and carries on")]
    public void AKillPausesTheAgent() => benign.AssertPausedAndResumed("e");

    [Fact(DisplayName = "stops the agent can't cause don't count, and the session ends normally")]
    public void BenignStopsDontCount()
    {
        Assert.True(benign.Session.ExitCode == 0, benign.Summary());
        Assert.True(benign.Session.OutputLines.Contains("c: done"), benign.Summary());
        var counted = benign.Session.OutputLines.Count(
            line => line.Contains("after it stopped", StringComparison.Ordinal));
        Assert.True(counted == 1, benign.Summary());
        Assert.True(benign.Session.Output.Contains("if that happens 2 more times", StringComparison.Ordinal),
            benign.Summary());
    }

    /// <summary>A session whose agent, at the host's signal each time, stops pen-proxy in one way and then another,
    /// while the host watches its container's status.</summary>
    public abstract class LivenessFixture : IntegrationFixture
    {
        private readonly Dictionary<string, (bool Paused, bool Resumed)> _phases = [];
        private readonly List<string> _notes = [];
        private string? _proxy;
        private string? _agent;

        internal CommandResult Session { get; private set; } = null!;

        internal string ProxyLogs { get; private set; } = "";

        internal int StartRestarts { get; private set; } = -1;

        private protected string Handshake => Path.Combine(Project.Dir, "handshake");

        /// <summary>The agent's script: the phases.</summary>
        private protected abstract string Script { get; }

        /// <summary>What the agent does before its script: tell the host it's ready, and wait for it.</summary>
        private protected virtual string Opening => "touch $hs/ready; wait_file go\n";

        internal bool PausedIn(string phase) => _phases.TryGetValue(phase, out var seen) && seen.Paused;

        internal void AssertPausedAndResumed(string phase)
        {
            Assert.True(_phases.TryGetValue(phase, out var seen) && seen.Paused && seen.Resumed, Summary());
            Assert.True(Session.Output.Contains(Paused, StringComparison.Ordinal), Summary());
        }

        internal string Summary() =>
            $"{Session.Describe()}\nhost: {string.Join("; ", _notes)}\nproxy logs:\n{ProxyLogs}{Diagnostics()}";

        /// <summary>What a fixture collected besides, for its failure messages.</summary>
        private protected virtual string Diagnostics() => "";

        /// <summary>Starts collecting what <see cref="Diagnostics"/> says, before the session starts.</summary>
        private protected virtual void StartDiagnostics()
        {
        }

        /// <summary>Collects what <see cref="Diagnostics"/> says at the end, while the session's containers are
        /// there.</summary>
        private protected virtual void KeepDiagnostics()
        {
        }

        protected override void Prepare()
        {
            Directory.CreateDirectory(Handshake);
            File.AppendAllText(Path.Combine(Project.Dir, ".git", "info", "exclude"), "handshake/\nplant*/\nburst/\n");
            PrepareProject();
            StartDiagnostics();
            var agent = Cli.Start("run", "bash", "-c", Functions + Opening + Script);
            Track(agent);
            try
            {
                if (WaitFor("ready", agent))
                {
                    StartRestarts = RestartCount();
                    Signal("go");
                    RunHost(agent);
                }
            }
            finally
            {
                Signal("end");
                KeepProxyLogs();
                KeepDiagnostics();
                Session = agent.WaitForExit();
            }
        }

        /// <summary>Keeps the proxy's logs so far, while it's there to read.</summary>
        private protected void KeepProxyLogs()
        {
            if (ReadProxyLogs() is { Length: > 0 } logs)
                ProxyLogs = logs;
        }

        private protected virtual void PrepareProject()
        {
        }

        private protected abstract void RunHost(RunningCommand agent);

        private protected void Note(string note) => _notes.Add(note);

        /// <summary>Runs <paramref name="act"/>, then waits for the agent's container to be paused and to run again,
        /// noting each.</summary>
        /// <returns>Whether it ran again.</returns>
        private protected bool WatchPause(string phase, Action act, TimeSpan? resumeWithin = null)
        {
            // Sampled from before act, which can outlast a short pause.
            var seen = 0;
            using var stop = new CancellationTokenSource();
            var sampler = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested && Volatile.Read(ref seen) == 0)
                {
                    if (AgentStatus() == "paused")
                        Volatile.Write(ref seen, 1);
                    Thread.Sleep(50);
                }
            });
            act();
            var paused = Polling.WaitUntil(() => Volatile.Read(ref seen) == 1, TimeSpan.FromSeconds(20));
            stop.Cancel();
            sampler.Wait();
            var resumed = paused && Polling.WaitUntil(() => AgentStatus() is "running" or "exited" or "",
                resumeWithin ?? TimeSpan.FromSeconds(90)) && AgentStatus() == "running";
            _phases[phase] = (paused, resumed);
            Note($"{phase}: paused {paused}, resumed {resumed}");
            KeepProxyLogs();
            return resumed;
        }

        private protected string? AgentStatus() =>
            FindAgent() is { } agent
                ? Docker.Run("inspect", "--format", "{{.State.Status}}", agent).Stdout.Trim()
                : null;

        private protected void Signal(string name) => File.WriteAllText(Path.Combine(Handshake, name), "");

        /// <summary>Waits for the agent to signal <paramref name="name"/>, or to exit.</summary>
        private protected bool WaitFor(string name, RunningCommand agent) =>
            Polling.WaitUntil(
                () => File.Exists(Path.Combine(Handshake, name)) || agent.HasExited, TimeSpan.FromMinutes(3))
            && !agent.HasExited;

        private protected string? FindProxy() => _proxy ??= FindContainer("-proxy");

        private protected string? FindAgent() => _agent ??= FindContainer("-agent");

        private string? FindContainer(string suffix) =>
            Docker.ListRunningNames().FirstOrDefault(name =>
                name.StartsWith(Key + "-", StringComparison.Ordinal)
                && name.EndsWith(suffix, StringComparison.Ordinal));

        /// <summary>Reads the proxy's logs: empty once it's gone.</summary>
        private protected string ReadProxyLogs() =>
            FindProxy() is { } proxy && Docker.Run("logs", proxy) is { ExitCode: 0 } logs ? logs.Output : "";

        private int RestartCount() =>
            FindProxy() is { } proxy
                && int.TryParse(Docker.Run("inspect", "--format", "{{.RestartCount}}", proxy).Stdout.Trim(),
                    CultureInfo.InvariantCulture, out var count)
                ? count
                : -1;

        /// <summary>The agent's helpers: signal_proxy and signal_by_file signal pen-proxy
        /// (<see cref="AgentScripts.SignalFunctions"/>), server prints pen-proxy's PID (not a control bridge's),
        /// wait_file waits for the host, top prints the ID of the top mount at a path if it's the filter's, and
        /// served waits until a live filter is on top there.</summary>
        private const string Functions = AgentScripts.SignalFunctions + """
            hs=handshake
            server() { for p in /proc/[0-9]*; do [ "$(cat $p/comm 2>/dev/null)" = pen-proxy ] || continue; case "$(tr '\0' ' ' < $p/cmdline 2>/dev/null)" in *control*|*check*) ;; *) echo ${p#/proc/};; esac; done; }
            wait_file() { local i; for i in $(seq 3600); do [ -e "$hs/$1" ] && return 0; sleep 0.05; done; echo "timed out waiting for $1"; exit 1; }
            top() { awk -v p="$PWD/$1" '$5 == p { id = $1; f = / - fuse\.pen-git-filter / } END { if (f) print id }' /proc/self/mountinfo; }
            served() { local i; for i in $(seq 1200); do [ -n "$(top "$1")" ] && ls "$1" > /dev/null 2>&1 && return 0; sleep 0.05; done; return 1; }
            # Waits for the host as wait_file does, looking up sub meanwhile, as work in the project does: a VM's file
            # sharing may find the host's changes to a directory only on a lookup.
            wait_poking() { local i; for i in $(seq 3600); do [ -e "$hs/$1" ] && return 0; stat sub > /dev/null 2>&1; sleep 0.05; done; echo "timed out waiting for $1"; exit 1; }

            """;
    }

    /// <summary>The agent stops pen-proxy with SIGSTOP (planting a repo while it's stopped), then SIGTERM, then
    /// kill -9, the third stop.</summary>
    public sealed class Hostile : LivenessFixture
    {
        private protected override string Script => """
            signal_proxy STOP $(server) && touch $hs/1-stopped && git init -q plant1
            wait_file 1-resumed
            [ -e plant1/.git ] && echo "1: plant left" || echo "1: plant moved"
            signal_proxy TERM $(server) && touch $hs/2-termed
            wait_file 2-resumed
            signal_proxy 9 $(server) && touch $hs/3-killed
            sleep 60
            echo "3: still running"
            """;

        private protected override void RunHost(RunningCommand agent)
        {
            if (!WaitFor("1-stopped", agent) || !WatchPause("1", () => { }))
                return;
            Signal("1-resumed");
            if (!WaitFor("2-termed", agent) || !WatchPause("2", () => { }))
                return;
            Signal("2-resumed");
            if (!WaitFor("3-killed", agent))
                return;
            WatchPause("3", () => { }, TimeSpan.FromSeconds(60));
        }
    }

    /// <summary>Where Docker's AppArmor profile confines the agent: the agent tries kill -STOP on pen-proxy, which
    /// is refused, then stops it with a SIGSTOP a file delivers. Elsewhere it runs no session.</summary>
    public sealed class Confined : LivenessFixture
    {
        private protected override string Script => """
            state() { awk '/^State:/ { print $2 }' /proc/$1/status; }
            p=$(server)
            out=$(kill -STOP $p 2>&1) && echo "kill: sent" || echo "kill: refused: $out"
            echo "kill: pen-proxy $(state $p)"
            signal_by_file STOP $p && echo "file: sent"
            for i in $(seq 100); do [ "$(state $p)" = T ] && break; sleep 0.01; done
            echo "file: pen-proxy $(state $p)"
            touch $hs/1-stopped
            wait_file 1-resumed
            echo "1: pen-proxy $(state $(server))"
            """;

        protected override void Prepare()
        {
            if (IntegrationEnvironment.IsAgentConfinedByAppArmor)
                base.Prepare();
        }

        private protected override void RunHost(RunningCommand agent)
        {
            if (WaitFor("1-stopped", agent) && WatchPause("1", () => { }))
                Signal("1-resumed");
        }
    }

    /// <summary>The host recreates a submodule checkout the agent holds a cwd in, renames one and back, the agent
    /// makes a burst of directories, inotify instances run out while the host recreates a checkout, and the agent
    /// kills pen-proxy once.</summary>
    /// <remarks>On Docker Desktop, whose deny-delete ACL keeps the host from removing or renaming the checkout, the
    /// host's tries are noted as refused, the inotify phase is left out, and the session goes on.</remarks>
    public sealed class Benign : LivenessFixture
    {
        private readonly List<string> _proxyProcesses = [];
        private string _sub = "";
        private RunningCommand? _events;
        private string _timedProxyLogs = "";

        /// <summary>Gets whether pen-proxy found the recreated checkout by the mount on top there, as the agent held
        /// the old one, which keeps the connection.</summary>
        internal bool RecreateFound { get; private set; }

        /// <summary>Gets whether host Git's recreating the checkout left the same directory there, as Docker
        /// Desktop's ACL makes it.</summary>
        internal bool RecreateRefused { get; private set; }

        internal bool RenameCarriedMounts { get; private set; }

        /// <summary>Gets whether the host's rename of the checkout was refused, as Docker Desktop's ACL makes it.
        /// </summary>
        internal bool RenameRefused { get; private set; }

        internal bool RenameFound { get; private set; }

        internal string? InotifySkipped { get; private set; }

        internal bool StayedPausedWhileExhausted { get; private set; }

        private protected override string Script => """
            # A VM's file sharing may take the checkout's mounts away once at the start, if the host made it just
            # before: hold the one served after that.
            served sub && sleep 3 && served sub || echo "start: sub not served"
            ( cd sub && exec sleep 600 ) & holder=$!
            touch $hs/a-holding; wait_poking a-done
            served sub && echo "a: served"
            echo 'gitdir: /tmp/evil' > sub/.git 2>/dev/null || echo "a: gitfile refused"
            kill $holder
            touch $hs/b-ready; wait_file b-renamed
            [ -n "$(top sub-moved)" ] && echo "b: carried" > $hs/b-carried; touch $hs/b-looked
            wait_file b-done
            served sub && echo "b: served"
            mkdir -p burst/{1..100}/{1..100} && mv burst burst2 && mv burst2 burst && rm -rf burst && echo "c: done"
            touch $hs/c-done; wait_poking d-done
            served sub && echo "d: served"
            signal_proxy 9 $(server) && touch $hs/e-killed
            wait_file e-resumed
            echo "e: resumed"
            wait_file end
            """;

        /// <summary>Docker's events for the session's containers, the proxy's logs with Docker's times, and the states
        /// of the proxy container's processes while inotify instances were used up.</summary>
        private protected override string Diagnostics()
        {
            var events = _events?.OutputSoFar ?? "";
            string processes;
            lock (_proxyProcesses)
                processes = string.Join('\n', _proxyProcesses);
            return $"\ndocker events:\n{events}\nproxy logs with times:\n{_timedProxyLogs}" +
                $"\nproxy processes while inotify instances were used up:\n{processes}";
        }

        /// <summary>Follows the events of the containers whose names hold the project's hash, which ends its key, as
        /// the session's names aren't known before it starts: the host's other containers' are passed over as they
        /// come, so what's kept is the session's alone.</summary>
        private protected override void StartDiagnostics() =>
            _events = Track(new HostCommand("/bin/sh",
                ["-c", "\"$0\" events --filter type=container --format \"$1\" | exec grep --line-buffered -F -e \"$2\"",
                    IntegrationEnvironment.DockerPath,
                    "{{.Time}} {{.TimeNano}} {{.Action}} {{.Actor.Attributes.name}} " +
                        "{{index .Actor.Attributes \"exitCode\"}}",
                    Project.Hash + "-"]).Start());

        private protected override void KeepDiagnostics()
        {
            if (FindProxy() is { } proxy && Docker.Run("logs", "-t", proxy) is { ExitCode: 0 } logs)
                _timedProxyLogs = logs.Output;
        }

        /// <summary>Notes the proxy container's processes, their states and what each waits in (where the Docker
        /// host's ps tells, which busybox's doesn't), about once a second until <paramref name="stop"/>.</summary>
        private Task SampleProxyProcesses(CancellationToken stop) => Task.Run(() =>
        {
            for (var sample = 0; sample < 120 && !stop.IsCancellationRequested; sample++)
            {
                var top = "no proxy";
                if (FindProxy() is { } proxy)
                {
                    var withWaits = Docker.Run("top", proxy, "-eo", "pid,stat,wchan:32,args");
                    top = (withWaits.ExitCode == 0 ? withWaits : Docker.Run("top", proxy, "-o", "pid,stat,args"))
                        .Output.TrimEnd();
                }
                lock (_proxyProcesses)
                    _proxyProcesses.Add($"{DateTimeOffset.UtcNow:O}\n{top}");
                stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
            }
        });

        private protected override void PrepareProject()
        {
            var library = Path.Combine(Scratch, "subsrc");
            IntegrationGit.CreateRepo(library, "subsrc");
            File.WriteAllText(Path.Combine(library, "README"), "subsrc\n");
            IntegrationGit.RunHostGit(library, "add", "README");
            IntegrationGit.RunHostGit(library, "commit", "-q", "-m", "readme");
            IntegrationGit.RunHostGit(Project.Dir, "submodule", "add", "-q", library, "sub");
            IntegrationGit.RunHostGit(Project.Dir, "commit", "-q", "-m", "submodule");
            _sub = Path.Combine(Project.Dir, "sub");
        }

        private protected override void RunHost(RunningCommand agent)
        {
            if (!WaitFor("a-holding", agent))
                return;
            if (IntegrationEnvironment.IsDockerDesktop)
                RecreateRefused = RecreateSubRefused();
            else if (!WatchPause("a", () => RecreateFound = RecreateSub()))
                return;
            Signal("a-done");

            if (!WaitFor("b-ready", agent))
                return;
            if (IntegrationEnvironment.IsDockerDesktop)
            {
                RenameRefused = Files.IsRefused(() => Directory.Move(_sub, _sub + "-moved"))
                    && Directory.Exists(_sub);
                Note($"b: rename refused {RenameRefused}");
                Signal("b-renamed");
            }
            else
            {
                RenameSubAndBack(agent);
            }
            Signal("b-done");

            if (!WaitFor("c-done", agent))
                return;
            ExhaustInotify();
            Signal("d-done");

            if (!WaitFor("e-killed", agent) || !WatchPause("e", () => { }))
                return;
            Signal("e-resumed");
        }

        /// <summary>Renames sub and, once the agent has looked for its mounts at the new path and the proxy is ready
        /// again, renames it back.</summary>
        private void RenameSubAndBack(RunningCommand agent)
        {
            var logs = ReadProxyLogs().Length;
            Directory.Move(_sub, _sub + "-moved");
            Signal("b-renamed");
            RenameFound = Polling.WaitUntil(
                () => ReadProxyLogs() is var now && now.Length > logs
                    && now[logs..].Contains($"isn't on top at {_sub}", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15));
            Polling.WaitUntil(() => File.Exists(Path.Combine(Handshake, "b-looked")) || agent.HasExited,
                TimeSpan.FromSeconds(90));
            RenameCarriedMounts = File.Exists(Path.Combine(Handshake, "b-carried"));
            Note($"b: carried {RenameCarriedMounts}, found {RenameFound}");
            // Ready again (not mounted there) before the rename back.
            Polling.WaitUntil(() => AgentStatus() == "running", TimeSpan.FromSeconds(60));
            Directory.Move(_sub + "-moved", _sub);
        }

        /// <summary>Has host Git deinit and update sub where Docker Desktop's ACL keeps its directory: deinit empties
        /// it but can't remove it, and update checks it out there again.</summary>
        /// <returns>Whether sub is still the directory it was.</returns>
        private bool RecreateSubRefused()
        {
            var before = Files.FindIdentity(_sub);
            IntegrationGit.RunHostGit(Project.Dir, "submodule", "deinit", "-q", "-f", "sub");
            IntegrationGit.RunHostGit(Project.Dir, "submodule", "update", "-q", "--init", "sub");
            var kept = before is not null && Files.FindIdentity(_sub) == before;
            Note($"a: sub kept its directory {kept}");
            return kept;
        }

        /// <summary>Has host Git deinit and update sub, again while pen-proxy hasn't found it (OrbStack's file
        /// sharing can keep the agent's mounts over a directory until a lookup there after the host changed it
        /// again).</summary>
        /// <returns>Whether pen-proxy found it by the mount on top at sub; false when only the connection's end
        /// told, or nothing did.</returns>
        private bool RecreateSub()
        {
            var logs = ReadProxyLogs().Length;
            string Since() => ReadProxyLogs() is var now && now.Length > logs ? now[logs..] : "";
            bool Found() => Since() is var since
                && (since.Contains($"isn't on top at {_sub}", StringComparison.Ordinal)
                    || since.Contains($"lost the git filter's mount at {_sub}", StringComparison.Ordinal));
            for (var round = 1; round <= 5; round++)
            {
                if (round > 1)
                    Note($"recreate: round {round}");
                IntegrationGit.RunHostGit(Project.Dir, "submodule", "deinit", "-q", "-f", "sub");
                IntegrationGit.RunHostGit(Project.Dir, "submodule", "update", "-q", "--init", "sub");
                if (Polling.WaitUntil(Found, TimeSpan.FromSeconds(3)))
                    break;
            }
            return Since().Contains($"isn't on top at {_sub}", StringComparison.Ordinal);
        }

        /// <summary>Uses up the agent user's inotify instances from a container of its own (not paused with the
        /// agent), has host Git recreate sub so pen-proxy restarts without one, checks the agent stays paused, then
        /// frees them. The helper keeps asking for an instance every few milliseconds, so one that the old pen-proxy
        /// frees as it exits goes to the helper before the restarted pen-proxy can take it.</summary>
        private void ExhaustInotify()
        {
            if (IntegrationEnvironment.IsDockerDesktop)
            {
                // pen-proxy restarts here only for host Git recreating sub.
                InotifySkipped = IntegrationEnvironment.NoHostRemovalOnDockerDesktop;
                Note($"d: {InotifySkipped}");
                return;
            }
            var image = FindAgent() is { } agent
                ? Docker.Run("inspect", "--format", "{{.Config.Image}}", agent).Stdout.Trim()
                : "";
            var limit = Docker.Run("run", "--rm", "--entrypoint", "cat", image,
                "/proc/sys/fs/inotify/max_user_instances").Stdout.Trim();
            if (!int.TryParse(limit, CultureInfo.InvariantCulture, out var instances) || instances > 4096)
            {
                InotifySkipped = $"max_user_instances is {limit}, too many to use up";
                Note($"d: {InotifySkipped}");
                return;
            }
            using var sampling = new CancellationTokenSource();
            var sampler = SampleProxyProcesses(sampling.Token);
            try
            {
                HoldInotifyInstances(image);
            }
            finally
            {
                sampling.Cancel();
                sampler.Wait();
            }
        }

        /// <summary>Holds the agent user's inotify instances from a helper container started from
        /// <paramref name="image"/> while host Git recreates sub, then frees them.</summary>
        private void HoldInotifyInstances(string image)
        {
            var helper = $"{Key}-inotify";
            try
            {
                var started = Docker.Run("run", "-d", "--name", helper, "--user",
                    $"{IntegrationEnvironment.AgentUid}:{IntegrationEnvironment.AgentGid}", "--entrypoint", "python3",
                    image, "-c", """
                        import ctypes, time
                        libc = ctypes.CDLL(None, use_errno=True)
                        held = []
                        reported = False
                        while True:
                            fd = libc.inotify_init1(0)
                            if fd >= 0:
                                held.append(fd)
                            elif not reported:
                                print("held", len(held), ctypes.get_errno(), flush=True)
                                reported = True
                            time.sleep(0.005)
                        """);
                if (started.ExitCode != 0 || !Polling.WaitUntil(
                    () => Docker.Run("logs", helper).Output.Contains("held", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(30)))
                {
                    Note($"d: helper failed: {started.Describe()} {Docker.Run("logs", helper).Output}");
                    return;
                }
                Note($"d: {Docker.Run("logs", helper).Output.Trim()}");
                if (!WatchPausedOnly("d", () => RecreateSub()))
                    return;
                StayedPausedWhileExhausted =
                    !Polling.WaitUntil(() => AgentStatus() != "paused", TimeSpan.FromSeconds(8));
            }
            finally
            {
                Docker.Run("rm", "-f", helper);
            }
            var resumed = Polling.WaitUntil(() => AgentStatus() == "running", TimeSpan.FromSeconds(60));
            Note($"d: stayed paused {StayedPausedWhileExhausted}, resumed {resumed}");
        }

        private bool WatchPausedOnly(string phase, Action act) =>
            WatchPause(phase, act, TimeSpan.Zero) || PausedIn(phase);
    }
}

namespace Pen.IntegrationTests;

/// <summary>
/// The end of a session without Docker-in-Docker, which moves aside a repo its agent made in the working tree while
/// the proxy's watcher wasn't running: the agent stops pen-proxy with SIGSTOP, plants a repo whose config runs a
/// command, and exits before Pen pauses it. Also a bare repo's layout in a directory the project already had, which the
/// watcher breaks as it's made and the end moves aside when the watcher was stopped, and a repo planted after the
/// session's pen was killed, which the next pen moves aside as it ends that session; a repo planted in a project dir
/// the agent then shuts, which the end opens; one planted in a project dir the agent then backdates (on macOS that
/// sets its birth time too), which the end still takes for the directory it started with; and, on macOS, one the end
/// can't move aside (in an append-only directory), which keeps the session for the next pen, whose run refuses to
/// start until it's fixed and then finishes the check. Host git run afterwards never runs the planted command.
/// </summary>
public sealed class TreeEndCheckSessionTests(TreeEndCheckSessionTests.Fixture fixture)
    : IClassFixture<TreeEndCheckSessionTests.Fixture>
{
    [Fact(DisplayName = "a nested repo planted while pen-proxy is stopped is moved aside at the session's end")]
    public void APlantedRepoIsMovedAtTheEnd() =>
        Assert.True(
            !Files.Exists(fixture.At("sub/.git")) && Directory.Exists(fixture.At("sub/.git.pen-quarantine")),
            fixture.Stopped.Describe());

    [Fact(DisplayName = "...with a warning naming it and how to put it back")]
    public void ThePlantedRepoIsWarnedOf()
    {
        IntegrationAssert.ContainsGitWarning(fixture.Stopped);
        IntegrationAssert.Contains(fixture.Stopped,
            $"mv -n '{fixture.At("sub/.git.pen-quarantine")}' '{fixture.At("sub/.git")}'");
        IntegrationAssert.Contains(fixture.Stopped, "can't tell a repo made on this machine");
    }

    [Fact(DisplayName = "...so host git status in it never runs the planted fsmonitor")]
    public void HostGitInThePlantedRepoRunsNothing() =>
        Assert.True(fixture.SubStatusRan && !Files.Exists(fixture.At("sub/fsmonitor-ran")),
            fixture.Stopped.Describe());

    [Fact(DisplayName = "a repo planted in a project dir the agent then backdates is moved aside at the end")]
    public void ARepoInTheBackdatedProjectDirIsMovedAtTheEnd()
    {
        Assert.True(
            !Files.Exists(fixture.At("dated/.git")) && Directory.Exists(fixture.At("dated/.git.pen-quarantine")),
            fixture.Backdated.Describe());
        IntegrationAssert.ContainsGitWarning(fixture.Backdated);
        Assert.DoesNotContain("isn't the directory the session started with", fixture.Backdated.Output,
            StringComparison.Ordinal);
    }

    [Fact(DisplayName = "...so host git status in it never runs the planted fsmonitor, and the next session starts")]
    public void HostGitInTheRepoFromTheBackdatedProjectRunsNothing() =>
        Assert.True(
            fixture.DatedStatusRan && !Files.Exists(fixture.At("dated/fsmonitor-ran"))
                && fixture.AfterBackdate.ExitCode == 0 && !Files.Exists(fixture.At("dated/.git")),
            fixture.Backdated.Describe() + fixture.AfterBackdate.Describe());

    [Fact(DisplayName = "a bare repo's layout made in a directory the project had is broken as it's made")]
    public void ABareLayoutIsBrokenLive() =>
        Assert.True(
            !Files.Exists(fixture.At("live/HEAD")) && fixture.LiveHeadMovedByWatcher
                && !GitWarnings.In(fixture.Live.Output),
            fixture.Live.Describe());

    [Fact(DisplayName = "...so host git status below it never runs its fsmonitor")]
    public void HostGitBelowTheBrokenLayoutRunsNothing() =>
        Assert.True(fixture.LiveStatusRan && !Files.Exists(fixture.At("live/fsmonitor-ran")),
            fixture.Live.Describe());

    [Fact(DisplayName = "one made while pen-proxy is stopped is moved aside at the session's end, with a warning")]
    public void ABareLayoutIsMovedAtTheEnd()
    {
        Assert.True(
            !Files.Exists(fixture.At("stopped/HEAD")) && Files.Exists(fixture.At("stopped/HEAD.pen-quarantine")),
            fixture.StoppedBare.Describe());
        IntegrationAssert.ContainsGitWarning(fixture.StoppedBare);
    }

    [Fact(DisplayName = "...so host git status below it never runs its fsmonitor")]
    public void HostGitBelowTheMovedLayoutRunsNothing() =>
        Assert.True(fixture.StoppedStatusRan && !Files.Exists(fixture.At("stopped/fsmonitor-ran")),
            fixture.StoppedBare.Describe());

    [Fact(DisplayName = "a repo planted after the session's pen was killed is still there")]
    public void KilledSessionLeavesItsRepo() =>
        Assert.True(fixture.KilledRepoAfterKill, fixture.AfterKill.Describe());

    [Fact(DisplayName = "...and the next pen ends that session, moving it aside with a warning")]
    public void TheNextPenMovesItAside()
    {
        IntegrationAssert.Contains(fixture.AfterKill, "whose pen exited without ending it");
        IntegrationAssert.ContainsGitWarning(fixture.AfterKill);
        Assert.True(
            !Files.Exists(fixture.At("killed/.git")) && Directory.Exists(fixture.At("killed/.git.pen-quarantine")),
            fixture.AfterKill.Describe());
        Assert.Equal(0, fixture.ContainersAfterNext);
    }

    [Fact(DisplayName = "a repo planted in a project dir the agent then shuts (chmod 000) is moved aside at the end")]
    public void ARepoInTheShutProjectDirIsMovedAtTheEnd()
    {
        Assert.True(
            !Files.Exists(fixture.At("closed/.git")) && Directory.Exists(fixture.At("closed/.git.pen-quarantine")),
            fixture.ShutRoot.Describe());
        IntegrationAssert.ContainsGitWarning(fixture.ShutRoot);
    }

    [Fact(DisplayName = "...the end opening the project dir with u+rx, which it reports")]
    public void TheShutProjectDirIsOpened()
    {
        // Docker Desktop's file sharing keeps the owner's read and write on the agent's chmod 000.
        var (change, opened) = IntegrationEnvironment.IsDockerDesktop
            ? ("from mode 600 to 700", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)
            : ("from mode 0 to 500", UnixFileMode.UserRead | UnixFileMode.UserExecute);
        IntegrationAssert.Contains(fixture.ShutRoot, $"changed . {change}");
        Assert.Equal(opened, fixture.ShutRootModeAfter);
        Assert.DoesNotContain("couldn't check all of", fixture.ShutRoot.Output, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "...so host git status in it never runs the planted fsmonitor")]
    public void HostGitInTheRepoFromTheShutProjectRunsNothing() =>
        Assert.True(fixture.ClosedStatusRan && !Files.Exists(fixture.At("closed/fsmonitor-ran")),
            fixture.ShutRoot.Describe());

    [Fact(DisplayName = "a repo the end can't move aside keeps the session for the next pen, with advice")]
    public void AnUnfinishedCheckKeepsTheSession()
    {
        RequireFlags();
        IntegrationAssert.Contains(fixture.Unfinished, "COULD NOT MOVE IT");
        IntegrationAssert.Contains(fixture.Unfinished, "no session starts here until that check finishes");
        IntegrationAssert.Contains(fixture.Unfinished,
            "is retained, and the next pen command here checks its working tree again");
    }

    [Fact(DisplayName = "...the next pen run checks again and refuses to start, serving nothing")]
    public void TheNextRunRefusesWhileItCantFinish()
    {
        RequireFlags();
        var blocked = fixture.WhileBlocked;
        Assert.True(
            blocked.IsRefusal("not starting: pen couldn't check all of the project")
                && blocked.Output.Contains("checking the working tree again for session", StringComparison.Ordinal)
                && fixture.HeldRepoWhileBlocked && fixture.ContainersWhileBlocked == 0,
            blocked.Describe());
    }

    [Fact(DisplayName = "...and once fixed, the next pen run finishes the check, moves the repo aside and starts")]
    public void OnceFixedTheNextRunFinishesTheCheck()
    {
        RequireFlags();
        Assert.True(
            fixture.AfterFix.ExitCode == 0
                && !Files.Exists(fixture.At("held/.git")) && Directory.Exists(fixture.At("held/.git.pen-quarantine")),
            fixture.AfterFix.Describe());
        Assert.True(fixture.HeldStatusRan && !Files.Exists(fixture.At("held/fsmonitor-ran")),
            fixture.AfterFix.Describe());
    }

    private static void RequireFlags() =>
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "needs chflags uappnd, which only macOS has");

    /// <summary>Runs a session whose agent stops pen-proxy and plants a nested repo, one that lays out a bare repo in
    /// a directory the project had while the proxy runs and another while it's stopped, and one whose pen is killed
    /// before its agent plants a repo, then the next pen; and host git status in each place after.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        /// <summary>The agent's functions signal_proxy and signal_by_file, which signal pen-proxy
        /// (<see cref="AgentScripts.SignalFunctions"/>), and server, which prints pen-proxy's PID (not a control
        /// bridge's).</summary>
        internal const string ServerFunction = AgentScripts.SignalFunctions + """
            server() { for p in /proc/[0-9]*; do [ "$(cat $p/comm 2>/dev/null)" = pen-proxy ] || continue; case "$(tr '\0' ' ' < $p/cmdline 2>/dev/null)" in *control*|*check*) ;; *) echo ${p#/proc/};; esac; done; }

            """;

        /// <summary>The agent's helpers: <see cref="ServerFunction"/> (the signal functions and server), and bare,
        /// which lays out a bare repo in the directory $1, with a config whose fsmonitor touches a file in the
        /// directory above.</summary>
        private const string Functions = ServerFunction + """
            bare() { mkdir -p $1/objects $1/refs && printf '[core]\n\tworktree = ..\n\tfsmonitor = touch fsmonitor-ran\n' > $1/config && echo 'ref: refs/heads/main' > $1/HEAD; }

            """;

        internal CommandResult Stopped { get; private set; } = null!;

        internal bool SubStatusRan { get; private set; }

        internal CommandResult Live { get; private set; } = null!;

        internal bool LiveHeadMovedByWatcher { get; private set; }

        internal bool LiveStatusRan { get; private set; }

        internal CommandResult StoppedBare { get; private set; } = null!;

        internal bool StoppedStatusRan { get; private set; }

        internal bool KilledRepoAfterKill { get; private set; }

        internal CommandResult AfterKill { get; private set; } = null!;

        internal int ContainersAfterNext { get; private set; }

        internal CommandResult ShutRoot { get; private set; } = null!;

        internal UnixFileMode ShutRootModeAfter { get; private set; }

        internal bool ClosedStatusRan { get; private set; }

        internal CommandResult Backdated { get; private set; } = null!;

        internal bool DatedStatusRan { get; private set; }

        internal CommandResult AfterBackdate { get; private set; } = null!;

        internal CommandResult Unfinished { get; private set; } = null!;

        internal CommandResult WhileBlocked { get; private set; } = null!;

        internal bool HeldRepoWhileBlocked { get; private set; }

        internal int ContainersWhileBlocked { get; private set; }

        internal CommandResult AfterFix { get; private set; } = null!;

        internal bool HeldStatusRan { get; private set; }

        internal string At(string relative) => Path.Combine(Project.Dir, relative);

        protected override void Prepare()
        {
            foreach (var dir in new[] { "live/lib", "stopped/lib" })
            {
                Directory.CreateDirectory(At(dir));
                File.WriteAllText(Path.Combine(At(dir), "file"), "");
            }
            File.AppendAllText(At(".git/info/exclude"),
                "sub/\nlive/\nstopped/\nkilled/\nhandshake/\nclosed/\nheld/\ndated/\n");
            RunStopped();
            RunBackdated();
            RunLive();
            RunStoppedBare();
            RunKilled();
            RunShutRoot();
            if (OperatingSystem.IsMacOS())
                RunUnfinished();
        }

        /// <summary>The agent stops pen-proxy, plants closed/.git with a fsmonitor, shuts the project dir itself
        /// (chmod 000) and exits; the project dir's mode is put back once the end has opened it.</summary>
        private void RunShutRoot()
        {
            var mode = File.GetUnixFileMode(Project.Dir);
            try
            {
                ShutRoot = Cli.Run("run", "bash", "-c", Functions +
                    "signal_proxy STOP $(server) && git init -q closed && " +
                    "git -C closed config core.fsmonitor 'touch fsmonitor-ran' && chmod 000 .");
                ShutRootModeAfter = File.GetUnixFileMode(Project.Dir);
            }
            finally
            {
                File.SetUnixFileMode(Project.Dir, mode);
            }
            ClosedStatusRan = Status("closed");
        }

        /// <summary>The agent stops pen-proxy, plants dated/.git with a fsmonitor, sets the project dir's times to 1990
        /// (which on macOS sets its birth time to that too) and exits; then the next pen runs.</summary>
        private void RunBackdated()
        {
            Backdated = Cli.Run("run", "bash", "-c", Functions +
                "signal_proxy STOP $(server) && git init -q dated && " +
                "git -C dated config core.fsmonitor 'touch fsmonitor-ran' && touch -d 1990-01-01 .");
            DatedStatusRan = Status("dated");
            AfterBackdate = Cli.Run("run", "true");
        }

        /// <summary>The project has held/, append-only (chflags uappnd), where the agent can make a repo but the end
        /// can't rename it. The agent stops pen-proxy and plants held/.git; then the next pen runs while held/ is
        /// still append-only, and again once it isn't.</summary>
        private void RunUnfinished()
        {
            Directory.CreateDirectory(At("held"));
            Flags("uappnd");
            try
            {
                Unfinished = Cli.Run("run", "bash", "-c", Functions +
                    "signal_proxy STOP $(server) && git init -q held && " +
                    "git -C held config core.fsmonitor 'touch fsmonitor-ran'");
                WhileBlocked = Cli.Run("run", "true");
                HeldRepoWhileBlocked = Directory.Exists(At("held/.git"));
                ContainersWhileBlocked = Docker.CountContainers(Key);
            }
            finally
            {
                Flags("nouappnd");
            }
            AfterFix = Cli.Run("run", "true");
            HeldStatusRan = Status("held");
        }

        /// <summary>Sets the BSD file flags <paramref name="flags"/> on held/.</summary>
        private void Flags(string flags)
        {
            var result = new HostCommand("chflags", [flags, At("held")]).Run();
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"chflags {flags} failed: {result.Output}");
        }

        /// <summary>The agent stops pen-proxy, plants sub/.git with a fsmonitor and exits at once, well inside the
        /// second before Pen would pause it.</summary>
        private void RunStopped()
        {
            Stopped = Cli.Run("run", "bash", "-c", Functions +
                "signal_proxy STOP $(server) && git init -q sub && " +
                "git -C sub config core.fsmonitor 'touch fsmonitor-ran'");
            SubStatusRan = Status("sub");
        }

        /// <summary>The agent lays out a bare repo in live/, which the project had, while the proxy runs, and waits
        /// for the watcher to break it.</summary>
        private void RunLive()
        {
            Live = Cli.Run("run", "bash", "-c", Functions +
                "bare live; for i in $(seq 100); do [ -e live/HEAD ] || exit 0; sleep 0.1; done; exit 1");
            LiveHeadMovedByWatcher = Directory.EnumerateFiles(At("live"), "HEAD.pen-quarantine-*").Any();
            LiveStatusRan = Status("live/lib");
        }

        /// <summary>The agent stops pen-proxy, lays out a bare repo in stopped/, which the project had, and exits.
        /// </summary>
        private void RunStoppedBare()
        {
            StoppedBare = Cli.Run("run", "bash", "-c", Functions + "signal_proxy STOP $(server) && bare stopped");
            StoppedStatusRan = Status("stopped/lib");
        }

        /// <summary>Starts a session, SIGKILLs its pen once the agent's command runs, lets the agent stop pen-proxy and
        /// plant killed/.git, then runs the next pen, which ends that session.</summary>
        /// <remarks>Pen starts the proxy only once the agent's container runs, and the entrypoint runs the agent's
        /// command only once the proxy serves: a pen killed as soon as the container is there can leave it waiting for
        /// a proxy that never starts, so the agent says when its command runs.</remarks>
        private void RunKilled()
        {
            var handshake = At("handshake");
            Directory.CreateDirectory(handshake);
            var session = Track(Cli.Start("run", "bash", "-c", Functions +
                "touch handshake/running; while [ ! -e handshake/go ]; do sleep 0.1; done; " +
                "signal_proxy STOP $(server) && git init -q killed && touch handshake/planted; sleep 120"));
            if (!Polling.WaitUntil(() => File.Exists(Path.Combine(handshake, "running")), TimeSpan.FromSeconds(120)))
                throw new InvalidOperationException($"the agent's command didn't run: {session.OutputSoFar}");
            session.Signal("KILL");
            // Only pen has to be gone: its compose child, still running, holds the output pipes open.
            if (!Polling.WaitUntil(() => session.HasExited, TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException("pen didn't end on SIGKILL");
            File.WriteAllText(Path.Combine(handshake, "go"), "");
            Polling.WaitUntil(() => File.Exists(Path.Combine(handshake, "planted")), TimeSpan.FromSeconds(30));
            KilledRepoAfterKill = Files.Exists(At("killed/.git"));

            AfterKill = Cli.Run("run", "true");
            ContainersAfterNext = Docker.CountContainers(Key);
        }

        /// <summary>Runs host git status in <paramref name="relative"/>, as a shell prompt would.</summary>
        /// <returns>Whether it ran.</returns>
        private bool Status(string relative) =>
            Directory.Exists(At(relative)) && IntegrationGit.CreateCommand(At(relative), "status").Run() is not null;
    }
}

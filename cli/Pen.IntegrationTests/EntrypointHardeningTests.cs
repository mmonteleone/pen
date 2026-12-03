using System.Text.RegularExpressions;

namespace Pen.IntegrationTests;

/// <summary>Who the agent runs as and what it can't do: capabilities, limits, mounts and the sandbox home. Each
/// probe runs as the session's agent and as a process attached to a running session (pen-entrypoint --attach,
/// through docker exec -u 0, as pen attach runs it).</summary>
public sealed class EntrypointHardeningTests(EntrypointHardeningTests.Fixture fixture)
    : IClassFixture<EntrypointHardeningTests.Fixture>
{
    private static uint AgentUid => IntegrationEnvironment.AgentUid;

    private static uint AgentGid => IntegrationEnvironment.AgentGid;

    /// <summary>Gets the ways a probe runs: as the agent the session starts, and attached to a running
    /// session.</summary>
    public static TheoryData<string> Paths { get; } = new(Start, Attach);

    private const string Start = "start";

    private const string Attach = "attach";

    [Theory(DisplayName = "runs as the host user (inside: the agent's UID and GID)")]
    [MemberData(nameof(Paths))]
    public void RunsAsTheHostUser(string through) =>
        AssertLine(through, $"id={AgentUid}:{AgentGid}", $"runs as the host user (inside: {AgentUid}:{AgentGid})");

    [Theory(DisplayName = "no supplementary groups: id -G is the agent's GID alone")]
    [MemberData(nameof(Paths))]
    public void HasNoSupplementaryGroups(string through) => AssertLine(through, $"groups={AgentGid}");

    [Theory(DisplayName = "without SHELLOPTS, BASHOPTS or _ in its env, and with SHLVL=0, when the user's [env] sets "
        + "none of them")]
    [MemberData(nameof(Paths))]
    public void StartsWithoutShellOptions(string through) => AssertLine(through, "started_with SHLVL=0");

    [Theory(DisplayName = "the agent user, HOME=/home/agent")]
    [MemberData(nameof(Paths))]
    public void UserAndHome(string through) =>
        AssertLine(
            through,
            $"user={IntegrationEnvironment.AgentUser} home=/home/agent",
            $"user {IntegrationEnvironment.AgentUser}, HOME=/home/agent");

    [Theory(DisplayName = "CapInh empty")]
    [MemberData(nameof(Paths))]
    public void NoInheritableCapabilities(string through) => AssertLine(through, "CapInh:\t0000000000000000");

    [Theory(DisplayName = "CapPrm empty")]
    [MemberData(nameof(Paths))]
    public void NoPermittedCapabilities(string through) => AssertLine(through, "CapPrm:\t0000000000000000");

    [Theory(DisplayName = "CapEff empty")]
    [MemberData(nameof(Paths))]
    public void NoEffectiveCapabilities(string through) => AssertLine(through, "CapEff:\t0000000000000000");

    [Theory(DisplayName = "CapBnd empty")]
    [MemberData(nameof(Paths))]
    public void NoBoundingCapabilities(string through) => AssertLine(through, "CapBnd:\t0000000000000000");

    [Theory(DisplayName = "CapAmb empty")]
    [MemberData(nameof(Paths))]
    public void NoAmbientCapabilities(string through) => AssertLine(through, "CapAmb:\t0000000000000000");

    [Theory(DisplayName = "no_new_privs set")]
    [MemberData(nameof(Paths))]
    public void NoNewPrivsIsSet(string through) => AssertLine(through, "NoNewPrivs:\t1");

    [Theory(DisplayName = "capsh: empty bounding set")]
    [MemberData(nameof(Paths))]
    public void CapshShowsAnEmptyBoundingSet(string through) => AssertLine(through, "Bounding set =");

    [Theory(DisplayName = "no sudo")]
    [MemberData(nameof(Paths))]
    public void HasNoSudo(string through) => AssertLine(through, "sudo=absent");

    [Theory(DisplayName = "PID 1 is tini, running as the agent's UID")]
    [MemberData(nameof(Paths))]
    public void PidOneIsTini(string through) => AssertLine(through, $"pid1=tini pid1uid={AgentUid}");

    [Theory(DisplayName = "the image's files can't be changed (/usr/local)")]
    [MemberData(nameof(Paths))]
    public void ImageFilesAreProtected(string through) => AssertLine(through, "rootfs=protected");

    [Theory(DisplayName = "USER and LOGNAME name the agent's account")]
    [MemberData(nameof(Paths))]
    public void UserVariablesNameTheAccount(string through) => AssertLine(through, "env_user=agent/agent");

    [Theory(DisplayName = "rootless: securebits noroot set and locked")]
    [MemberData(nameof(Paths))]
    public void RootlessSecurebitsAreLocked(string through)
    {
        Assert.SkipUnless(IntegrationEnvironment.IsRootless, "rootful Docker: the agent isn't container root");

        // noroot, no_setuid_fixup, both locked, keep_caps_locked
        Assert.Matches(
            new Regex("^Securebits: [0-7]+/0x2f/", RegexOptions.Multiline), GetProbe(through).CapturedStdout);
    }

    [Theory(DisplayName = "rootless: IS_SANDBOX=1 (Claude's skip-permissions as root)")]
    [MemberData(nameof(Paths))]
    public void RootlessSetsIsSandbox(string through)
    {
        Assert.SkipUnless(IntegrationEnvironment.IsRootless, "rootful Docker: the agent isn't container root");

        AssertLine(through, "is_sandbox=1");
    }

    [Theory(DisplayName = "pids_limit applied")]
    [MemberData(nameof(Paths))]
    public void PidsLimitIsApplied(string through) => AssertLine(through, "pids.max=4096");

    [Theory(DisplayName = "no core dumps (soft and hard limit 0)")]
    [MemberData(nameof(Paths))]
    public void NoCoreDumps(string through) => AssertLine(through, "core=0/0");

    [Theory(DisplayName = "new sandbox home owned by the agent (inside: the host user's UID and GID as the agent's)")]
    [MemberData(nameof(Paths))]
    public void SandboxHomeIsTheAgents(string through) => AssertLine(through, $"home_owner={AgentUid}:{AgentGid}");

    [Fact(DisplayName = "...and on the host by the host user, as is a file the agent wrote in it")]
    public void SandboxHomeIsTheHostUsers() =>
        Assert.True(
            fixture.SandboxHomeOwner == IntegrationEnvironment.HostUid
                && fixture.WrittenInHomeOwner == IntegrationEnvironment.HostUid,
            $"home owner {fixture.SandboxHomeOwner?.ToString() ?? "(none)"}, "
                + $"file owner {fixture.WrittenInHomeOwner?.ToString() ?? "(no file)"}, "
                + $"host user {IntegrationEnvironment.HostUid}");

    [Theory(DisplayName = "the shared NuGet cache is owned by the agent")]
    [MemberData(nameof(Paths))]
    public void NuGetCacheIsTheAgents(string through) => AssertLine(through, $"nuget_owner={AgentUid}:{AgentGid}");

    [Theory(DisplayName = "no docker.sock")]
    [MemberData(nameof(Paths))]
    public void HasNoDockerSocket(string through) => AssertLine(through, "docker.sock=absent");

    [Theory(DisplayName = "/tmp is exec")]
    [MemberData(nameof(Paths))]
    public void TmpIsExec(string through) => AssertLine(through, "tmp-exec-ok");

    [Theory(DisplayName = "...and so is /var/tmp")]
    [MemberData(nameof(Paths))]
    public void VarTmpIsExec(string through) => AssertLine(through, "var-tmp-exec-ok");

    [Theory(DisplayName = "/tmp and /var/tmp are tmpfs")]
    [MemberData(nameof(Paths))]
    public void TempDirsAreTmpfs(string through) => AssertLine(through, "tmp_fs=tmpfs var_tmp_fs=tmpfs");

    [Theory(DisplayName = "/run/pen is a tmpfs of its own, noexec and nosuid")]
    [MemberData(nameof(Paths))]
    public void RunPenIsANoexecTmpfs(string through)
    {
        var probe = GetProbe(through);
        Assert.True(probe.HasLineStartingWith("run_pen=tmpfs rw,nosuid,nodev,noexec,"), probe.Describe());
    }

    [Theory(DisplayName = "...where root owns attach/ and the agent state/ (0711)")]
    [MemberData(nameof(Paths))]
    public void RunPenDirsHaveTheirOwners(string through) =>
        AssertLine(through, $"run_pen_dirs=0:755 0:755 {AgentUid}:711 ");

    [Theory(DisplayName = "working dir is the project path")]
    [MemberData(nameof(Paths))]
    public void WorkingDirIsTheProject(string through) => AssertLine(through, $"pwd={fixture.Project.Dir}");

    [Theory(DisplayName = "git status: no dubious-ownership error")]
    [MemberData(nameof(Paths))]
    public void GitStatusWorks(string through) => AssertLine(through, "git-status-ok");

    [Theory(DisplayName = "file created inside is owned by the host user")]
    [MemberData(nameof(Paths))]
    public void CreatedFileIsTheHostUsers(string through)
    {
        var owner = through == Start ? fixture.CreatedInsideOwner : fixture.CreatedByAttachedOwner;
        Assert.True(
            owner == IntegrationEnvironment.HostUid,
            $"owner {owner?.ToString() ?? "(no file)"}, host user {IntegrationEnvironment.HostUid}");
    }

    [Theory(DisplayName = "a repo with commit.gpgsign=true still has signing off")]
    [MemberData(nameof(Paths))]
    public void SigningStaysOff(string through) => AssertLine(through, "gpgsign_effective=false");

    [Fact(DisplayName = "under the host's home root only the project and NuGet paths exist")]
    public void OnlyTheProjectAndNuGetPathsAreUnderTheHomeRoot()
    {
        var project = fixture.Project.Dir;
        var nuget = IntegrationEnvironment.NuGetPackages;
        List<string> stray = [];
        foreach (var path in fixture.HomeRootListing.StdoutLines)
        {
            if (path.Length == 0 || (project + "/").StartsWith(path + "/", StringComparison.Ordinal)
                || (nuget + "/").StartsWith(path + "/", StringComparison.Ordinal))
            {
                continue;
            }
            if (path != "/home/agent" && path != project && path != nuget)
                stray.Add(path);
        }

        Assert.True(
            stray.Count == 0,
            $"under {fixture.HomeRoot} only the project and NuGet paths exist (stray: {string.Join(' ', stray)})");
    }

    [Fact(DisplayName = "sandbox home persists across sessions")]
    public void SandboxHomePersists() => Assert.Equal("hi", fixture.Persisted);

    [Theory(DisplayName = "a PATH and BASH_ENV in the user's [env], naming what the agent wrote, run nothing with "
        + "capabilities (as root)")]
    [MemberData(nameof(Paths))]
    public void TheUsersEnvRunsNothingAsRoot(string through)
    {
        var result = GetPlanted(through);
        var withCapabilities = GetPlantedLines(result)
            .Where(line => !line.EndsWith($"CapEff={NoCapabilities}", StringComparison.Ordinal))
            .ToList();
        Assert.True(
            result.OutputComplete && withCapabilities.Count == 0,
            $"with capabilities: {string.Join("; ", withCapabilities)}; {result.Describe()}");
    }

    [Theory(DisplayName = "...though the agent runs them")]
    [MemberData(nameof(Paths))]
    public void TheAgentRunsWhatItsEnvNames(string through)
    {
        var result = GetPlanted(through);
        var lines = GetPlantedLines(result);
        var missing = new[] { "path", "bash_env" }
            .Where(kind => !lines.Contains($"planted {kind} CapEff={NoCapabilities}", StringComparer.Ordinal))
            .ToList();
        Assert.True(missing.Count == 0, $"never ran: {string.Join(' ', missing)}; {result.Describe()}");
    }

    [Theory(DisplayName = "...and sees the user's values")]
    [MemberData(nameof(Paths))]
    public void TheAgentSeesTheUsersEnv(string through)
    {
        var result = GetPlanted(through);
        var expected = fixture.PlantedEnv[through];
        Assert.True(result.HasStdoutLine(expected), $"no line \"{expected}\"; {result.Describe()}");
    }

    [Theory(DisplayName = "...with SHLVL and _ as the image's shell leaves them, and SHELLOPTS and BASHOPTS as a "
        + "bash without -p passes them on: the user's options with the entrypoint's errexit, nounset and pipefail")]
    [MemberData(nameof(Paths))]
    public void TheAgentStartsWithTheImagesShellLevelAndOptions(string through)
    {
        var result = GetPlanted(through);
        var bashOptions = result.StdoutLines
            .FirstOrDefault(line => line.StartsWith("plain_bash_gives ", StringComparison.Ordinal))
            ?["plain_bash_gives ".Length..];
        var expected = $"started_with {bashOptions} "
            + "SHELLOPTS=braceexpand:errexit:hashall:interactive-comments:noclobber:nounset:pipefail SHLVL=0";
        Assert.True(
            bashOptions?.Contains(":extglob:", StringComparison.Ordinal) == true && result.HasStdoutLine(expected),
            $"no line \"{expected}\"; {result.Describe()}");
    }

    [Theory(DisplayName = "...so its bash has the user's noclobber and extglob, but not privileged")]
    [MemberData(nameof(Paths))]
    public void TheAgentsBashHasTheUsersOptions(string through)
    {
        var result = GetPlanted(through);
        Assert.True(
            result.HasStdoutLine("options noclobber=on extglob=on privileged=off"), result.Describe());
    }

    /// <remarks>Only proves its claim where root without capabilities can traverse the bind-mounted home, as on
    /// macOS with OrbStack; a Linux rootful host with a 0700 home stops it there whether or not it reads the zone.
    /// The attach variant can't fail, since the attach's root phase converts no times.</remarks>
    [Theory(DisplayName = "...and a TZ naming a FIFO the agent made doesn't hold the start or an attach: root never "
        + "reads it")]
    [MemberData(nameof(Paths))]
    public void RootNeverReadsTheUsersTimeZone(string through)
    {
        var result = GetPlanted(through);
        Assert.True(result.ExitCode == 0 && result.HasStdoutLine("zone=fifo"), result.Describe());
    }

    [Fact(DisplayName = "...but a SHELLOPTS value with a newline is one invalid name, as at a start: xtrace stays "
        + "off and noclobber on, and a BASHOPTS naming extdebug leaves it off")]
    public void ANewlineInShellOptionsAndExtdebugInBashOptionsActAsAtAStart()
    {
        var result = fixture.PlantedOddOptions;
        Assert.True(
            result.HasStdoutLine("odd_options xtrace=off noclobber=on extdebug=off"), result.Describe());
    }

    private const string NoCapabilities = "0000000000000000";

    private CommandResult GetProbe(string through) => through == Start ? fixture.Hardening : fixture.Attached;

    private CommandResult GetPlanted(string through) => through == Start ? fixture.PlantedStart : fixture.PlantedAttach;

    /// <summary>Gets the lines what was planted printed: "planted KIND CapEff=HEX", one per process that ran
    /// it.</summary>
    private static List<string> GetPlantedLines(CommandResult result) =>
        [.. result.OutputLines.Where(line => line.StartsWith("planted ", StringComparison.Ordinal))];

    private void AssertLine(string through, string line) => AssertLine(through, line, $"no line \"{line}\"");

    private void AssertLine(string through, string line, string message)
    {
        var probe = GetProbe(through);
        Assert.True(probe.HasStdoutLine(line), $"{message}; {probe.Describe()}");
    }

    /// <summary>Runs the hardening probe with commit.gpgsign set in the repo as a session's agent and attached to
    /// a running session, then lists the host's home root from the sandbox and writes and reads a file in the
    /// sandbox home, in sessions of their own; last, names what the agent planted in the user's [env] for a
    /// session's start and for an attach.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        /// <summary>What the agent is and can do, one fact per line.</summary>
        private const string Probe = """
            echo "id=$(id -u):$(id -g)"
            echo "groups=$(id -G)"
            echo "user=$(id -un) home=$HOME"
            echo "env_user=$USER/$LOGNAME"
            echo "started_with" $(tr '\0' '\n' </proc/$$/environ | grep -E '^(SHELLOPTS|BASHOPTS|SHLVL|_)=' | sort)
            grep -E "^(CapInh|CapPrm|CapEff|CapBnd|CapAmb|NoNewPrivs):" /proc/self/status
            capsh --print | grep -E "^Bounding set"
            command -v sudo >/dev/null && echo "sudo=present" || echo "sudo=absent"
            echo "pid1=$(cat /proc/1/comm) pid1uid=$(stat -c %u /proc/1)"
            echo "pids.max=$(cat /sys/fs/cgroup/pids.max 2>/dev/null)"
            echo "core=$(ulimit -c)/$(ulimit -Hc)"
            capsh --print | grep -E "^Securebits:"
            touch /usr/local/bin/x 2>/dev/null && echo "rootfs=writable" || echo "rootfs=protected"
            echo "is_sandbox=${IS_SANDBOX:-}"
            echo "home_owner=$(stat -c %u:%g /home/agent)"
            echo "nuget_owner=$(stat -c %u:%g "$NUGET_PACKAGES")"
            test -e /var/run/docker.sock && echo "docker.sock=present" || echo "docker.sock=absent"
            printf "#!/bin/sh\necho tmp-exec-ok\n" >/tmp/x.sh && chmod +x /tmp/x.sh && /tmp/x.sh
            printf "#!/bin/sh\necho var-tmp-exec-ok\n" >/var/tmp/x.sh && chmod +x /var/tmp/x.sh && /var/tmp/x.sh
            echo "tmp_fs=$(stat -f -c %T /tmp) var_tmp_fs=$(stat -f -c %T /var/tmp)"
            echo "run_pen=$(awk '$2 == "/run/pen" { print $3, $4 }' /proc/mounts)"
            echo "run_pen_dirs=$(stat -c %u:%a /run/pen /run/pen/attach /run/pen/state | tr '\n' ' ')"
            cd "$PROJECT_DIR" && echo "pwd=$PWD"
            git status >/dev/null 2>/tmp/gs.err && echo git-status-ok || cat /tmp/gs.err
            touch "$PROJECT_DIR/created-inside"
            echo "gpgsign_effective=$(git config commit.gpgsign)"
            """;

        /// <summary>Plants, in ~/planted: bin/, a link to a wrapper for every program on the image's PATH, and benv,
        /// for BASH_ENV. Each prints "planted KIND CapEff=HEX" to stderr as it runs, with the capabilities it runs
        /// with. And zone, for TZ, a FIFO, so anything that reads it waits for a writer that never comes. Then prints
        /// the image's PATH.</summary>
        private const string Plant = """
            set -e
            planted=$HOME/planted
            rm -rf "$planted"
            mkdir -p "$planted/bin"
            cat >"$planted/benv" <<'EOF'
            while read -r key value; do [ "$key" = CapEff: ] && echo "planted bash_env CapEff=$value" >&2; done </proc/self/status
            EOF
            cat >"$planted/wrapper" <<'EOF'
            #!/bin/sh
            while read -r key value; do [ "$key" = CapEff: ] && echo "planted path CapEff=$value" >&2; done </proc/self/status
            real=$(PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin; command -v -- "${0##*/}")
            exec "$real" "$@"
            EOF
            chmod 755 "$planted/wrapper"
            mkfifo "$planted/zone"
            IFS=: read -r -a dirs <<<"$PATH"
            for dir in "${dirs[@]}"; do
              for file in "$dir"/*; do
                if [ -f "$file" ] && [ -x "$file" ] && [ ! -e "$planted/bin/${file##*/}" ]; then
                  ln -s ../wrapper "$planted/bin/${file##*/}"
                fi
              done
            done
            echo "image_path=$PATH"
            """;

        /// <summary>Runs a program from PATH, then prints the env the agent sees; the SHELLOPTS, BASHOPTS, SHLVL and
        /// _ it was started with, and the BASHOPTS a plain bash passes on for extglob; the options its bash has; and
        /// what the zone it names is.</summary>
        private const string ReportEnv = """
            id -u >/dev/null
            echo "user_env PATH=$PATH BASH_ENV=$BASH_ENV TZ=$TZ"
            echo "started_with" $(tr '\0' '\n' </proc/$$/environ | grep -E '^(SHELLOPTS|BASHOPTS|SHLVL|_)=' | sort)
            echo "plain_bash_gives BASHOPTS=$(/usr/bin/env -i BASHOPTS=extglob /bin/bash -c 'printf %s "$BASHOPTS"')"
            on() { if "$@"; then echo on; else echo off; fi; }
            echo "options noclobber=$(on test -o noclobber) extglob=$(on shopt -q extglob)" \
              "privileged=$(on test -o privileged)"
            test -p "${TZ#:}" && echo zone=fifo
            """;

        /// <summary>Gets the session that printed what the agent is and can do, one fact per line.</summary>
        internal CommandResult Hardening { get; private set; } = null!;

        /// <summary>Gets what a process attached to a running session printed of the same.</summary>
        internal CommandResult Attached { get; private set; } = null!;

        /// <summary>Gets the owner on the host of a file the attached process created in the project, or null if
        /// there's none.</summary>
        internal uint? CreatedByAttachedOwner { get; private set; }

        /// <summary>Gets the owner on the host of a file the agent created in the project, or null if
        /// there's none.</summary>
        internal uint? CreatedInsideOwner { get; private set; }

        /// <summary>Gets the host's home root, e.g. /Users.</summary>
        internal string HomeRoot { get; private set; } = null!;

        /// <summary>Gets the session that listed everything under the home root but the project, NuGet and
        /// /home/agent.</summary>
        internal CommandResult HomeRootListing { get; private set; } = null!;

        /// <summary>Gets what a second session read from the file a first one wrote in $HOME, as $(…) captures
        /// both sessions' stdout.</summary>
        internal string Persisted { get; private set; } = null!;

        /// <summary>Gets the owner on the host of the sandbox home, or null if it's missing.</summary>
        internal uint? SandboxHomeOwner { get; private set; }

        /// <summary>Gets the owner on the host of the file the first of those sessions wrote in $HOME.</summary>
        internal uint? WrittenInHomeOwner { get; private set; }

        /// <summary>Gets the session started with the user's [env] naming what the agent planted.</summary>
        internal CommandResult PlantedStart { get; private set; } = null!;

        /// <summary>Gets the attach to a session started with the same.</summary>
        internal CommandResult PlantedAttach { get; private set; } = null!;

        /// <summary>Gets the session started with a SHELLOPTS holding a newline and a BASHOPTS naming
        /// extdebug.</summary>
        internal CommandResult PlantedOddOptions { get; private set; } = null!;

        /// <summary>Gets the line the agent printed of its env in each, by path, with the user's values.</summary>
        internal Dictionary<string, string> PlantedEnv { get; } = [];

        protected override void Prepare()
        {
            var createdInside = Path.Combine(Project.Dir, "created-inside");
            Project.RunGit("config", "commit.gpgsign", "true");
            Hardening = Cli.Run("run", "bash", "-c", Probe);
            CreatedInsideOwner = Files.GetOwnerUid(createdInside);
            File.Delete(createdInside);
            Attached = RunAttached();
            CreatedByAttachedOwner = Files.GetOwnerUid(createdInside);
            File.Delete(createdInside);
            Project.RunGit("config", "--unset", "commit.gpgsign");

            // Only the project path and the NuGet path exist under the host's home root (/Users on the Mac,
            // /home on Linux, where /home/agent is the sandbox's own). This session runs with the real HOME, so a
            // path of it mounted at its host path would land under the home root too. The sandbox home is in the
            // real HOME's ~/.local/state/pen, but mounted at /home/agent.
            HomeRoot = "/" + IntegrationEnvironment.RealHome.Split('/')[1];
            HomeRootListing = PenCli.CreateForRealHome(Project.Dir).Run("run", "bash", "-c", $$"""
                find {{HomeRoot}} \( -path /home/agent -o -path "$PROJECT_DIR" -o -path "$NUGET_PACKAGES" \) -prune -o -print
                """);

            var write = Cli.Run("run", "bash", "-c", """echo hi >"$HOME/.persist" """);
            var read = Cli.Run("run", "bash", "-c", """cat "$HOME/.persist" """);
            Persisted = (write.Stdout + read.Stdout).TrimEnd('\n');
            var sandboxHome = Path.Combine(RuntimeDir, "home");
            SandboxHomeOwner = Files.GetOwnerUid(sandboxHome);
            WrittenInHomeOwner = Files.GetOwnerUid(Path.Combine(sandboxHome, ".persist"));

            // Last, since it leaves [env] set.
            RunWithPlantedEnv();
        }

        /// <summary>Has the agent plant files in its home, then starts a session with the user's [env] naming them,
        /// and attaches to another with it naming copies the agent made in /tmp.</summary>
        /// <remarks>The attach's copies are in /tmp since root, without CAP_DAC_OVERRIDE, can reach them there on
        /// every host, but not in a 0700 sandbox home where Docker keeps the host's permissions.</remarks>
        private void RunWithPlantedEnv()
        {
            var plant = Cli.Run("run", "bash", "-c", Plant).RequireSuccess();
            var imagePath = plant.StdoutLines.Single(line => line.StartsWith("image_path=", StringComparison.Ordinal))
                ["image_path=".Length..];

            // A root phase that read the zone FIFO would wait forever: the timeout ends the start, and the
            // attach's docker exec has one of its own.
            PlantedEnv[Start] = SetPlantedEnv("/home/agent/planted", imagePath);
            PlantedStart = (Cli with { Timeout = TimeSpan.FromMinutes(2) }).Run("run", "bash", "-c", ReportEnv);

            PlantedEnv[Attach] = SetPlantedEnv("/tmp/planted", imagePath);
            using var session = BackgroundSession.Start(Cli, Key, "run", "sh", "-c", """
                cp -R "$HOME/planted" /tmp/planted.tmp && mv /tmp/planted.tmp /tmp/planted
                until [ -e /tmp/probe-done ]; do sleep 0.1; done
                """);
            session.RunAsAgent("sh", "-c", "until [ -e /tmp/planted/benv ]; do sleep 0.1; done");
            PlantedAttach = session.RunEntrypoint("--attach", "planted", "--", "bash", "-c", ReportEnv);
            session.RunAsAgent("touch", "/tmp/probe-done");
            session.WaitForExit();

            Home.WriteConfig(
                "[env]",
                "SHELLOPTS = \"xtrace\\nfoo:noclobber\"",
                "BASHOPTS = \"extdebug\"");
            PlantedOddOptions = Cli.Run("run", "bash", "-c", """
                on() { if "$@"; then echo on; else echo off; fi; }
                echo "odd_options xtrace=$(on test -o xtrace) noclobber=$(on test -o noclobber)" \
                  "extdebug=$(on shopt -q extdebug)"
                """);
        }

        /// <summary>Sets PATH, BASH_ENV and TZ in the user's [env] to what was planted in <paramref name="dir"/>,
        /// with SHELLOPTS and BASHOPTS each naming an option.</summary>
        /// <returns>The line <see cref="ReportEnv"/> prints with them.</returns>
        private string SetPlantedEnv(string dir, string imagePath)
        {
            var path = $"{dir}/bin:{imagePath}";
            Home.WriteConfig(
                "[env]",
                $"PATH = \"{path}\"",
                $"BASH_ENV = \"{dir}/benv\"",
                $"TZ = \":{dir}/zone\"",
                "SHELLOPTS = \"noclobber\"",
                "BASHOPTS = \"extglob\"");
            return $"user_env PATH={path} BASH_ENV={dir}/benv TZ=:{dir}/zone";
        }

        /// <summary>Runs the probe attached to a session whose agent waits until it's done.</summary>
        private CommandResult RunAttached()
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "bash", "-c",
                "until [ -e /tmp/probe-done ]; do sleep 0.1; done");
            var attached = session.RunEntrypoint("--attach", "hardening", "--", "bash", "-c", Probe);
            session.RunAsAgent("touch", "/tmp/probe-done");
            session.WaitForExit();
            return attached;
        }
    }
}

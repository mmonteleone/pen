using Pen.Platform;

namespace Pen.IntegrationTests.Harness;

/// <summary>Facts about the machine the integration tests run on: the pen under test, the real HOME and
/// Docker.</summary>
internal static class IntegrationEnvironment
{
    /// <summary>The reason a check that needs a nested session to reach the network skips in a nested run.</summary>
    public const string NoNestedEgress =
        "a session inside a Pen session can't reach the network: its proxy has no route out";

    /// <summary>The reason a check of a forwarded port skips in a nested run.</summary>
    public const string NoNestedPorts =
        "inside a Pen session, forwarded ports publish on the outer session's dind, not here";

    /// <summary>The reason a check that has the host remove or rename a directory a session's container binds skips
    /// on Docker Desktop for Mac.</summary>
    public const string NoHostRemovalOnDockerDesktop =
        "Docker Desktop for Mac puts a deny-delete ACL on each directory a running container binds, so the host " +
        "can't remove or rename it while the session runs";

    private static readonly Lazy<string> LazyPenPath = new(FindPen);
    private static readonly Lazy<string> LazyDockerPath = new(() => FindOnPath("docker")
        ?? throw new InvalidOperationException("docker not found on PATH"));
    private static readonly Lazy<bool> LazyIsRootless = new(ReadIsRootless);
    private static readonly Lazy<bool> LazyIsDockerDesktop = new(ReadIsDockerDesktop);
    private static readonly Lazy<(bool Confined, string Detail)> LazyAppArmor = new(ProbeAppArmor);
    private static readonly Lazy<string> LazyRealHome = new(FindRealHome);

    /// <summary>Gets the absolute path of the pen under test: $PEN, or pen on PATH.</summary>
    public static string PenPath => LazyPenPath.Value;

    /// <summary>Gets the absolute path of the real docker, found on PATH at the start.</summary>
    public static string DockerPath => LazyDockerPath.Value;

    /// <summary>Gets whether the tests run inside a Pen --docker session, which sets both PEN_DOCKER_SHARED and
    /// DOCKER_HOST.</summary>
    public static bool IsNested { get; } =
        NonEmpty("PEN_DOCKER_SHARED") is not null && NonEmpty("DOCKER_HOST") is not null;

    /// <summary>Gets whether the tests run in a Pen session without --docker, which sets PEN_UID but not
    /// PEN_DOCKER_SHARED.</summary>
    public static bool IsInSessionWithoutDocker =>
        NonEmpty("PEN_UID") is not null && NonEmpty("PEN_DOCKER_SHARED") is null;

    /// <summary>Gets the HOME the tests were started with.</summary>
    public static string StartHome { get; } = ReadStartHome();

    /// <summary>Gets the HOME the throwaway projects go under and real-HOME sessions run with, which in a nested run
    /// whose dind can't see <see cref="StartHome"/> is a pen-integration-home.* directory under /tmp made once per
    /// run.</summary>
    public static string RealHome => LazyRealHome.Value;

    /// <summary>Gets whether <see cref="RealHome"/> is a directory made for the run rather than
    /// <see cref="StartHome"/>.</summary>
    public static bool IsHomeRelocated => RealHome != StartHome;

    /// <summary>Gets the host's NuGet folder that sessions mount: $NUGET_PACKAGES or ~/.nuget/packages.</summary>
    public static string NuGetPackages { get; } = NonEmpty("NUGET_PACKAGES")
        ?? Path.Combine(RealHome, ".nuget", "packages");

    /// <summary>Gets the Docker client config pen uses under any HOME: $DOCKER_CONFIG or <see cref="StartHome"/>'s
    /// ~/.docker, which in a nested run holds the outer proxy that inner builds use.</summary>
    public static string DockerConfig { get; } = NonEmpty("DOCKER_CONFIG") ?? Path.Combine(StartHome, ".docker");

    /// <summary>Gets the repo root, which holds tests/pty-run.py.</summary>
    public static string RepoRoot { get; } = FindRepoRoot();

    /// <summary>Gets the host user's UID.</summary>
    public static uint HostUid { get; } = Native.GetUid();

    /// <summary>Gets the host user's primary GID.</summary>
    public static uint HostGid { get; } = Native.GetGid();

    /// <summary>Gets whether Docker runs rootless, which makes the agent container root (UID 0).</summary>
    public static bool IsRootless => LazyIsRootless.Value;

    /// <summary>Gets whether Docker is Docker Desktop for Mac, whose file sharing puts a deny-delete ACL on each host
    /// directory a running container has a bind over (so the host can't remove or rename a served .git or submodule
    /// checkout while a session runs) and keeps the owner's read and write on chmod 000.</summary>
    public static bool IsDockerDesktop => LazyIsDockerDesktop.Value;

    /// <summary>Gets whether Docker confines a container run as the agent's is (no capabilities, no new privileges)
    /// with an AppArmor profile in enforce mode, as rootful Docker's docker-default is where the host has AppArmor.
    /// </summary>
    /// <remarks>
    /// Only the check that the agent's kill(2) to pen-proxy is refused there reads it: docker-default lets a process
    /// signal only processes under that profile, and the proxy's container runs unconfined. Docker is asked once per
    /// run; where it can't tell, it's taken as not confined, and <see cref="AppArmorDetail"/> says why.
    /// </remarks>
    public static bool IsAgentConfinedByAppArmor => LazyAppArmor.Value.Confined;

    /// <summary>Gets what <see cref="IsAgentConfinedByAppArmor"/> found: the label, or why it's taken as not
    /// confined.</summary>
    public static string AppArmorDetail => LazyAppArmor.Value.Detail;

    /// <summary>Gets the agent's UID inside the sandbox: the host user's, or 0 under rootless Docker.</summary>
    public static uint AgentUid => IsRootless ? 0 : HostUid;

    /// <summary>Gets the agent's GID inside the sandbox: the host user's, or 0 under rootless Docker.</summary>
    public static uint AgentGid => IsRootless ? 0 : HostGid;

    /// <summary>Gets the agent's user name inside the sandbox: agent, or root under rootless Docker.</summary>
    public static string AgentUser => IsRootless ? "root" : "agent";

    /// <summary>Gets whether INTEGRATION_SLOW=1 asks for the slow checks too
    /// (<see cref="SlowFactAttribute"/>).</summary>
    public static bool IsSlow => Environment.GetEnvironmentVariable("INTEGRATION_SLOW") == "1";

    /// <summary>Skips the calling test in a nested run.</summary>
    /// <remarks>
    /// Call it from a fact, never from a fixture, as with <see cref="RequireCredential"/>: a fixture leaves out the
    /// session, or the part of its script, that can't work nested, and the facts that read it call this.
    /// </remarks>
    /// <param name="reason"><see cref="NoNestedEgress"/> or <see cref="NoNestedPorts"/>.</param>
    public static void SkipIfNested(string reason) => Assert.SkipWhen(IsNested, reason);

    /// <summary>Skips the calling test in a nested run unless what it checks shows it happened.</summary>
    /// <remarks>
    /// Nested, a refusal or an absence passes by itself when the inner container never started or the request never
    /// got out, so a check like that calls this with its evidence. On the host it never skips.
    /// </remarks>
    /// <param name="happened">Whether the session's inner containers ran or its requests got out, e.g. a sibling
    /// probe's "ok" line or a 200.</param>
    public static void SkipIfNestedUnless(bool happened) => Assert.SkipWhen(IsNested && !happened, NoNestedEgress);

    /// <summary>Gets a credential from the environment, or skips the calling test when it isn't set.</summary>
    /// <remarks>
    /// Call it from a fact, never from a fixture: Assert.Skip skips only a test, so in a fixture's setup it fails
    /// the whole class instead. A fixture uses <see cref="FindCredential"/>, leaves out its credential session
    /// when that's null, and the facts that read that session's result call this.
    /// </remarks>
    /// <param name="name">The environment variable, e.g. CLAUDE_CODE_OAUTH_TOKEN.</param>
    /// <returns>The credential.</returns>
    public static string RequireCredential(string name)
    {
        var value = FindCredential(name);
        if (value == null)
            Assert.Skip($"set {name} to run it");
        return value;
    }

    /// <summary>Gets a credential from the environment, for a fixture that runs a session only when it's set.</summary>
    /// <param name="name">The environment variable, e.g. CLAUDE_CODE_OAUTH_TOKEN.</param>
    /// <returns>The credential, or null if it isn't set or is empty.</returns>
    public static string? FindCredential(string name) => NonEmpty(name);

    /// <summary>Finds a program on PATH, as command -v does.</summary>
    /// <param name="name">The program's name.</param>
    /// <returns>Its absolute path, or null if it isn't on PATH.</returns>
    public static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate) && Native.CanEnter(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static string FindPen()
    {
        var pen = NonEmpty("PEN") ?? "pen";
        if (pen.Contains('/'))
            return Path.GetFullPath(pen);
        return FindOnPath(pen) ?? throw new InvalidOperationException($"{pen} not found on PATH: run cli/install.sh");
    }

    private static bool ReadIsRootless()
    {
        var info = Docker.Run("info", "--format", "{{json .SecurityOptions}}");
        if (info.ExitCode != 0)
            throw new InvalidOperationException($"docker info failed: {info.Output}");
        return info.Stdout.Contains("name=rootless", StringComparison.Ordinal);
    }

    private static bool ReadIsDockerDesktop()
    {
        var info = Docker.Run("info", "--format", "{{.OperatingSystem}}");
        if (info.ExitCode != 0)
            throw new InvalidOperationException($"docker info failed: {info.Output}");
        return OperatingSystem.IsMacOS() && info.Stdout.Trim() == "Docker Desktop";
    }

    /// <summary>Reads the AppArmor label of a container run as the agent's is, where docker info lists AppArmor, so
    /// another security module's label (SELinux's) isn't taken for one.</summary>
    /// <remarks>The proxy image is the one image every session runs that the harness can name before a session has
    /// run, and is there once one has; its busybox has no applet links. Nothing it fails on is cached as an
    /// exception: each failure is a detail.</remarks>
    /// <returns>Whether the label is a profile in enforce mode, e.g. "docker-default (enforce)", and the label or
    /// why it's taken as not confined.</returns>
    private static (bool Confined, string Detail) ProbeAppArmor()
    {
        const string unknown = "couldn't tell whether Docker confines the agent with AppArmor, so taken as not: ";
        try
        {
            var info = RunDockerBriefly("info", "--format", "{{json .SecurityOptions}}");
            if (info.ExitCode != 0)
                return (false, unknown + $"docker info failed: {info.Output}");
            if (!info.Stdout.Contains("name=apparmor", StringComparison.Ordinal))
                return (false, "Docker doesn't apply AppArmor here: docker info lists no apparmor security option");
            var probe = RunDockerBriefly(
                "run", "--rm", "--pull", "never", "--network", "none", "--cap-drop", "ALL", "--security-opt",
                "no-new-privileges:true", "--entrypoint", "/bin/busybox", ProxyContainers.Image, "sh", "-c",
                "{ /bin/busybox cat /proc/self/attr/apparmor/current || /bin/busybox cat /proc/self/attr/current; } " +
                "2> /dev/null; exit 0");
            if (probe.ExitCode != 0)
                return (false, unknown + $"reading a container's AppArmor label failed: {probe.Output}");
            var label = probe.Stdout.Trim('\0', '\n', ' ');
            return label.EndsWith("(enforce)", StringComparison.Ordinal)
                ? (true, $"Docker confines a container run as the agent's is with AppArmor: {label}")
                : (false, $"Docker doesn't confine the agent with AppArmor here: its container's label is '{label}'");
        }
        catch (Exception e)
        {
            // Docker missing, a probe past its time limit, or the proxy image not found: none fails the run.
            return (false, unknown + $"{e.GetType().Name}: {e.Message}");
        }

        static CommandResult RunDockerBriefly(params string[] args) =>
            new HostCommand(DockerPath, args) { Timeout = TimeSpan.FromSeconds(60) }.Run();
    }

    private static string ReadStartHome()
    {
        var home = NonEmpty("HOME") ?? throw new InvalidOperationException("HOME isn't set");
        return home.TrimEnd('/');
    }

    /// <summary>Gets <see cref="StartHome"/>, or in a nested run where it isn't under one of PEN_DOCKER_SHARED's
    /// paths, which the session's dind sees at the same paths, a new directory under /tmp.</summary>
    private static string FindRealHome()
    {
        if (!IsNested || IsSharedWithDind(StartHome))
            return StartHome;
        return Files.CreateUniqueDir("/tmp", "pen-integration-home.");
    }

    private static bool IsSharedWithDind(string path) =>
        (NonEmpty("PEN_DOCKER_SHARED") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(shared => shared.TrimEnd('/'))
            .Any(shared => path == shared || path.StartsWith(shared + "/", StringComparison.Ordinal));

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tests", "pty-run.py")))
                return dir.FullName;
        }
        throw new InvalidOperationException($"no tests/pty-run.py above {AppContext.BaseDirectory}");
    }

    private static string? NonEmpty(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value) ? null : value;
    }
}

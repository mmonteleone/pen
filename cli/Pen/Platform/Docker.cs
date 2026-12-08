namespace Pen.Platform;

/// <summary>Queries and changes to the Docker daemon that a session's setup and teardown depend on.</summary>
internal static class Docker
{
    /// <summary>How long <see cref="RemoveWriter"/> waits between tries while another removal is in progress.</summary>
    private static readonly TimeSpan RemovalInProgressDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>How many more tries <see cref="RemoveWriter"/> makes while another removal runs: 10 s.</summary>
    private const int RemovalInProgressTries = 40;

    /// <summary>Removes a container that can write to the project, before the Git check.</summary>
    /// <exception cref="PenException">The container's absence can't be established.</exception>
    /// <remarks>
    /// A failed rm is safe only when a successful daemon query establishes that the container is absent.
    /// Never infer absence from an inspect error (the daemon may be down). A stop's escalation can be removing the
    /// container already, and the daemon refuses a second removal until that one finishes, so that refusal is
    /// retried for a while.
    /// </remarks>
    public static void RemoveWriter(string container)
    {
        var removed = Proc.Capture("docker", ["rm", "-f", container]);
        for (var tries = 0; tries < RemovalInProgressTries && removed.ExitStatus.ExitCode != 0
            && IsRemovalInProgress(removed.StandardError); tries++)
        {
            Retry.Wait(RemovalInProgressDelay);
            removed = Proc.Capture("docker", ["rm", "-f", container]);
        }
        if (removed.ExitStatus.ExitCode == 0)
            return;
        var remaining = Proc.Capture("docker",
            ["ps", "-a", "--filter", $"name=^/{container}$", "--format", "{{.Names}}"]);
        if (remaining.ExitStatus.ExitCode == 0 && string.IsNullOrWhiteSpace(remaining.StandardOutput))
            return;
        // With the daemon down both commands say so; the text reads once.
        var said = new[] { DescribeError(removed.StandardError), DescribeError(remaining.StandardError) }
            .Where(text => text.Length > 0)
            .Distinct(StringComparer.Ordinal);
        throw new PenException($"couldn't establish that {container} has stopped: {string.Join(' ', said)}".Trim());
    }

    /// <summary>
    /// Checks whether docker rm refused because another removal of the container hasn't finished, or because the kill
    /// it sent had no exit event yet: a proxy whose PID namespace went with its agent's container can be in the middle
    /// of exiting, or of a restart that can't succeed.
    /// </summary>
    internal static bool IsRemovalInProgress(string stderr) =>
        stderr.Contains("is already in progress", StringComparison.Ordinal)
            || stderr.Contains("did not receive an exit event", StringComparison.Ordinal);

    /// <summary>Checks whether <paramref name="container"/> is running: not paused, stopped or gone.</summary>
    /// <exception cref="PenException">docker ps failed.</exception>
    public static bool IsRunning(string container) => HasStatus(container, "running");

    /// <summary>Checks whether <paramref name="container"/> is paused.</summary>
    /// <exception cref="PenException">docker ps failed.</exception>
    public static bool IsPaused(string container) => HasStatus(container, "paused");

    /// <summary>
    /// Checks whether <paramref name="container"/> is running or paused: a paused one carries on once unpaused.
    /// </summary>
    /// <exception cref="PenException">docker ps failed.</exception>
    public static bool IsRunningOrPaused(string container) => HasStatus(container, "running", "paused");

    /// <summary>Checks whether a container named exactly <paramref name="container"/> has any of these.</summary>
    private static bool HasStatus(string container, params ReadOnlySpan<string> statuses)
    {
        List<string> arguments = ["ps", "-a", "--filter", $"name=^/?{container}$"];
        foreach (var status in statuses)
            arguments.AddRange(["--filter", $"status={status}"]); // docker ps matches any of a filter's values
        arguments.AddRange(["--format", "{{.Names}}"]);
        var listed = Proc.Capture("docker", arguments);
        if (listed.ExitStatus.ExitCode != 0)
            throw new PenException(DescribeFailure("ps", listed.StandardError, daemonQuery: true));
        return listed.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(container, StringComparer.Ordinal);
    }

    /// <summary>
    /// Pauses <paramref name="container"/>: its processes, and those of any containers it runs, are frozen where
    /// they are until it's unpaused.
    /// </summary>
    /// <returns>Null once it's paused, or what docker said.</returns>
    public static string? TryPause(string container) => TryRun("pause", container);

    /// <summary>Unpauses <paramref name="container"/>, whose processes carry on where they were.</summary>
    /// <returns>Null once it's unpaused, or what docker said.</returns>
    public static string? TryUnpause(string container) => TryRun("unpause", container);

    /// <summary>Runs <c>docker <paramref name="command"/> <paramref name="container"/></c>.</summary>
    /// <returns>Null if it succeeded, or its stderr (or why it couldn't run).</returns>
    private static string? TryRun(string command, string container)
    {
        try
        {
            var result = Proc.Capture("docker", [command, container]);
            return result.ExitStatus.ExitCode == 0 ? null : DescribeFailure(command, result.StandardError);
        }
        catch (PenException error)
        {
            return error.Message;
        }
    }

    /// <summary>
    /// Lists a project's agent, dind and proxy containers, running or not: the ones that can write to its sandbox home
    /// or, as the proxy writes its event log there, its runtime dir.
    /// </summary>
    /// <param name="projectKey">The project's key, which starts each of its containers' names.</param>
    /// <returns>Their names, in ordinal order.</returns>
    /// <exception cref="PenException">docker ps failed, so their absence can't be established.</exception>
    /// <remarks>
    /// Names are matched by the key and a dash, so a longer key that starts with this one's counts too, which only
    /// refuses more.
    /// </remarks>
    public static IReadOnlyList<string> ListHomeWriters(string projectKey)
    {
        var containers = Proc.Capture("docker",
            ["ps", "-a", "--filter", $"name=^/?{projectKey}-", "--format", "{{.Names}}"]);
        if (containers.ExitStatus.ExitCode != 0)
            throw new PenException(DescribeFailure("ps", containers.StandardError, daemonQuery: true));
        return [.. containers.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => IsHomeWriter(projectKey, name))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Says what <paramref name="writers"/>, from <see cref="ListHomeWriters"/>, can still write: the agent and dind
    /// containers the sandbox home, a proxy container its session's event log in the runtime dir.
    /// </summary>
    /// <param name="writers">The containers' names.</param>
    /// <param name="whose">The determiner for the home and the runtime dir: "the" or "its".</param>
    /// <returns>A clause, starting with the names.</returns>
    internal static string DescribeWriting(IReadOnlyList<string> writers, string whose)
    {
        var proxies = writers.Where(name => name.EndsWith("-proxy", StringComparison.Ordinal)).ToList();
        var others = writers.Where(name => !name.EndsWith("-proxy", StringComparison.Ordinal)).ToList();
        var home = $"{whose} sandbox home";
        var runtimeDir = $"{whose} runtime dir";
        if (proxies.Count == 0)
            return $"{string.Join(", ", others)} can still write to {home}";
        if (others.Count == 0)
            return $"{string.Join(", ", proxies)} can still write to {runtimeDir}";
        return $"{string.Join(", ", others)} can still write to {home}, and {string.Join(", ", proxies)} to " +
            runtimeDir;
    }

    /// <summary>
    /// Whether <paramref name="name"/> is one of the project's agent, dind or proxy containers' names.
    /// </summary>
    private static bool IsHomeWriter(string projectKey, string name) =>
        name.StartsWith(projectKey + "-", StringComparison.Ordinal)
            && (name.EndsWith("-agent", StringComparison.Ordinal) || name.EndsWith("-dind", StringComparison.Ordinal)
                || name.EndsWith("-proxy", StringComparison.Ordinal));

    /// <summary>Checks whether the daemon is rootless Docker, from <c>docker info</c>'s security options.</summary>
    /// <exception cref="PenException">docker info failed.</exception>
    /// <remarks>
    /// Under rootless Docker the host user is root (UID 0) inside containers, and container UIDs
    /// above 0 are unprivileged sub-UIDs that can't touch the user's files.
    /// </remarks>
    public static bool IsRootless()
    {
        var info = Proc.Capture("docker", ["info", "--format", "{{json .SecurityOptions}}"]);
        if (info.ExitStatus.ExitCode != 0)
            throw new PenException(DescribeFailure("info", info.StandardError, daemonQuery: true));
        return IsRootless(info.StandardOutput);
    }

    /// <summary>Lists the containers, running or not, that use <paramref name="volume"/>.</summary>
    /// <returns>Their names.</returns>
    /// <exception cref="PenException">docker ps failed.</exception>
    /// <remarks>For the dind volume, any at all means an earlier session's dind outlived it.</remarks>
    public static IReadOnlyList<string> ListContainersUsing(string volume)
    {
        var containers = Proc.Capture("docker",
            ["ps", "-a", "--filter", $"volume={volume}", "--format", "{{.Names}}"]);
        if (containers.ExitStatus.ExitCode != 0)
            throw new PenException(DescribeFailure("ps", containers.StandardError, daemonQuery: true));
        return [.. containers.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    /// <summary>Removes the volume named exactly <paramref name="volume"/>, if Docker has one.</summary>
    /// <returns>Whether there was one; either way, there's none now.</returns>
    /// <exception cref="PenException">
    /// docker failed: it isn't running, say, or a container still uses the volume. The message says which.
    /// </exception>
    public static bool RemoveVolumeIfPresent(string volume)
    {
        var listed = Proc.Capture("docker", ["volume", "ls", "-q", "--filter", $"name={volume}"]);
        if (listed.ExitStatus.ExitCode != 0)
            throw new PenException(DescribeFailure("volume ls", listed.StandardError, daemonQuery: true));
        // The filter matches part of a name, so the listing is checked for the whole one.
        var names = listed.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries
            | StringSplitOptions.TrimEntries);
        if (!names.Contains(volume, StringComparer.Ordinal))
            return false;
        var removed = Proc.Capture("docker", ["volume", "rm", volume]);
        if (removed.ExitStatus.ExitCode != 0)
            throw new PenException(DescribeFailure($"volume rm {volume}", removed.StandardError));
        return true;
    }

    /// <summary>Words a failed docker command: what ran, then what docker said.</summary>
    /// <param name="command">The docker subcommand and its arguments, without "docker".</param>
    /// <param name="standardError">What docker wrote to stderr.</param>
    /// <param name="daemonQuery">Whether the command only asks the daemon something, so any failure may mean it
    /// isn't running.</param>
    public static string DescribeFailure(string command, string standardError, bool daemonQuery = false) =>
        $"docker {command} failed: {DescribeError(standardError, daemonQuery)}";

    /// <summary>
    /// Words what docker said, asking "is Docker running?" first when the daemon can't be reached.
    /// </summary>
    /// <param name="standardError">What docker wrote to stderr.</param>
    /// <param name="daemonQuery">Whether the command only asks the daemon something, so a failure that neither
    /// says the daemon refused nor that it couldn't be reached (or says nothing) may mean it isn't running.</param>
    /// <remarks>
    /// A refusal from a running daemon ("Error response from daemon: ...") never asks, unless it also says a
    /// connection failed ("cannot connect", or a "dial unix ...: connect:" failure, as Docker Desktop's backend
    /// being down shows), and a denied socket is
    /// worded on its own: Docker is there, but the user can't use it.
    /// </remarks>
    public static string DescribeError(string standardError, bool daemonQuery = false)
    {
        var error = standardError.Trim();
        if (IsSocketDenied(error))
            return $"can't reach Docker's socket: {error}";
        var asks = IsDaemonRefusal(error) ? IsUnreachable(error) : IsUnreachable(error) || daemonQuery;
        if (!asks || AlreadyAsks(error))
            return error;
        return $"is Docker running? {error}".TrimEnd();
    }

    /// <summary>Checks whether docker's error text says the daemon couldn't be connected to.</summary>
    private static bool IsUnreachable(string error) =>
        error.Contains("cannot connect to the docker daemon", StringComparison.OrdinalIgnoreCase)
            || error.Contains("error during connect", StringComparison.OrdinalIgnoreCase)
            || error.Contains("failed to connect to the docker api", StringComparison.OrdinalIgnoreCase)
            || AlreadyAsks(error)
            || error.Contains("dial unix", StringComparison.OrdinalIgnoreCase)
                && error.Contains(": connect:", StringComparison.OrdinalIgnoreCase)
            || (error.Contains("docker.sock", StringComparison.OrdinalIgnoreCase)
                && (error.Contains("cannot connect", StringComparison.OrdinalIgnoreCase)
                    || error.Contains("failed to connect", StringComparison.OrdinalIgnoreCase)
                    || error.Contains(": connect:", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Checks whether docker's error text is the running daemon's own refusal.</summary>
    private static bool IsDaemonRefusal(string error) =>
        error.Contains("error response from daemon", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks whether docker's error text already asks whether the daemon is running.</summary>
    private static bool AlreadyAsks(string error) =>
        error.Contains("is the docker daemon running", StringComparison.OrdinalIgnoreCase)
            || error.Contains("daemon is running", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks whether the docker socket exists but its use was denied.</summary>
    private static bool IsSocketDenied(string error) =>
        error.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
            && error.Contains("docker.sock", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks whether <c>docker info --format '{{json .SecurityOptions}}'</c> output names rootless
    /// (e.g. ["name=seccomp,profile=builtin","name=rootless"]).
    /// </summary>
    internal static bool IsRootless(string securityOptionsJson) =>
        securityOptionsJson.Split('"')
            .Any(option => option.Split(',').Contains("name=rootless", StringComparer.Ordinal));
}

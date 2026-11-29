namespace Pen.Platform;

/// <summary>Queries and changes to the Docker daemon that a session's setup and teardown depend on.</summary>
internal static class Docker
{
    /// <summary>Removes a container that can write to the project, before the Git check.</summary>
    /// <exception cref="PenException">The container's absence can't be established.</exception>
    /// <remarks>
    /// A failed rm is safe only when a successful daemon query establishes that the container is absent.
    /// Never infer absence from an inspect error (the daemon may be down).
    /// </remarks>
    public static void RemoveWriter(string container)
    {
        var removed = Proc.Capture("docker", ["rm", "-f", container]);
        if (removed.ExitStatus.ExitCode == 0)
            return;
        var remaining = Proc.Capture("docker",
            ["ps", "-a", "--filter", $"name=^/{container}$", "--format", "{{.Names}}"]);
        if (remaining.ExitStatus.ExitCode == 0 && string.IsNullOrWhiteSpace(remaining.StandardOutput))
            return;
        throw new PenException(($"can't establish that {container} has stopped: " +
            $"{removed.StandardError.Trim()} {remaining.StandardError.Trim()}").Trim());
    }

    /// <summary>Checks whether <paramref name="container"/> is running: not paused, stopped or gone.</summary>
    /// <exception cref="PenException">docker ps failed.</exception>
    public static bool IsRunning(string container) => HasStatus(container, "running");

    /// <summary>Checks whether <paramref name="container"/> is paused.</summary>
    /// <exception cref="PenException">docker ps failed.</exception>
    public static bool IsPaused(string container) => HasStatus(container, "paused");

    /// <summary>Checks whether a container named exactly <paramref name="container"/> has this status.</summary>
    private static bool HasStatus(string container, string status)
    {
        var listed = Proc.Capture("docker", ["ps", "-a", "--filter", $"name=^/?{container}$",
            "--filter", $"status={status}", "--format", "{{.Names}}"]);
        if (listed.ExitStatus.ExitCode != 0)
            throw new PenException($"docker ps failed: is Docker running? {listed.StandardError.Trim()}");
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
            return result.ExitStatus.ExitCode == 0 ? null : $"docker {command} failed: {result.StandardError.Trim()}";
        }
        catch (PenException error)
        {
            return error.Message;
        }
    }

    /// <summary>
    /// Lists a project's agent and dind containers, running or not: the ones that can write to its sandbox home.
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
            throw new PenException($"docker ps failed: is Docker running? {containers.StandardError.Trim()}");
        return [.. containers.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => IsHomeWriter(projectKey, name))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Whether <paramref name="name"/> is one of the project's agent or dind containers' names.</summary>
    private static bool IsHomeWriter(string projectKey, string name) =>
        name.StartsWith(projectKey + "-", StringComparison.Ordinal)
            && (name.EndsWith("-agent", StringComparison.Ordinal) || name.EndsWith("-dind", StringComparison.Ordinal));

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
            throw new PenException($"docker info failed: is Docker running? {info.StandardError.Trim()}");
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
            throw new PenException($"docker ps failed: {containers.StandardError.Trim()}");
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
            throw new PenException($"docker volume ls failed: is Docker running? {listed.StandardError.Trim()}");
        // The filter matches part of a name, so the listing is checked for the whole one.
        var names = listed.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries
            | StringSplitOptions.TrimEntries);
        if (!names.Contains(volume, StringComparer.Ordinal))
            return false;
        var removed = Proc.Capture("docker", ["volume", "rm", volume]);
        if (removed.ExitStatus.ExitCode != 0)
            throw new PenException($"docker volume rm {volume} failed: {removed.StandardError.Trim()}");
        return true;
    }

    /// <summary>
    /// Checks whether <c>docker info --format '{{json .SecurityOptions}}'</c> output names rootless
    /// (e.g. ["name=seccomp,profile=builtin","name=rootless"]).
    /// </summary>
    internal static bool IsRootless(string securityOptionsJson) =>
        securityOptionsJson.Split('"')
            .Any(option => option.Split(',').Contains("name=rootless", StringComparer.Ordinal));
}

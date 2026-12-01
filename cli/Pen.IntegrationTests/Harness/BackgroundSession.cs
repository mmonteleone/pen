using System.Globalization;
using System.Text.RegularExpressions;

namespace Pen.IntegrationTests.Harness;

/// <summary>A session's pen running in the background, and its agent container, for docker exec into it.</summary>
internal sealed class BackgroundSession : IDisposable
{
    /// <summary>The entrypoint's path in the image. docker exec runs it by this path, since it looks a bare name up
    /// on the container's PATH, which the user's [env] can set.</summary>
    public const string EntrypointPath = "/usr/local/bin/pen-entrypoint";

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ExecTimeout = TimeSpan.FromMinutes(2);

    private BackgroundSession(RunningCommand pen, string container)
    {
        Pen = pen;
        Container = container;
    }

    /// <summary>Gets the running pen.</summary>
    public RunningCommand Pen { get; }

    /// <summary>Gets the name of the session's agent container.</summary>
    public string Container { get; }

    /// <summary>Starts pen in the background and waits until its agent container is running.</summary>
    /// <param name="cli">The pen.</param>
    /// <param name="key">The project key, which starts the container's name.</param>
    /// <param name="args">Pen's arguments, e.g. run and a command.</param>
    /// <returns>The session.</returns>
    /// <exception cref="InvalidOperationException">No agent container came up in time.</exception>
    /// <remarks>Only one session of <paramref name="key"/> may be running.</remarks>
    public static BackgroundSession Start(PenCli cli, string key, params string[] args)
    {
        var pen = cli.Start(args);
        string? container = null;
        Polling.WaitUntil(() => (container = FindAgentContainer(key)) is not null || pen.HasExited, StartTimeout);
        if (container is null)
        {
            var output = pen.OutputSoFar;
            pen.Dispose();
            throw new InvalidOperationException($"the session's agent container didn't start: {output}");
        }
        return new(pen, container);
    }

    /// <summary>Finds the running agent container of a session of <paramref name="key"/>.</summary>
    /// <param name="key">The project key.</param>
    /// <returns>Its name, or null if there's none.</returns>
    public static string? FindAgentContainer(string key)
    {
        var pattern = new Regex($"^{Regex.Escape(key)}-.*-agent$");
        return Docker.ListRunningNames().FirstOrDefault(pattern.IsMatch);
    }

    /// <summary>Starts pen-entrypoint in an agent container as root (docker exec -u 0), in the background.</summary>
    /// <param name="container">The container.</param>
    /// <param name="args">Its arguments.</param>
    /// <returns>The running docker exec.</returns>
    public static RunningCommand StartEntrypoint(string container, params string[] args) =>
        CreateEntrypointCommand(container, [], args).Start();

    /// <summary>Runs pen-entrypoint in the agent container as root (docker exec -u 0), as pen does.</summary>
    /// <param name="args">Its arguments, e.g. --attach, an ID, -- and a command.</param>
    /// <returns>Its output and exit code.</returns>
    public CommandResult RunEntrypoint(params string[] args) => CreateEntrypointCommand(Container, [], args).Run();

    /// <summary>Runs pen-entrypoint in the agent container as root with an environment variable set.</summary>
    /// <param name="variable">The variable, as NAME=value for docker exec -e.</param>
    /// <param name="args">Its arguments.</param>
    /// <returns>Its output and exit code.</returns>
    public CommandResult RunEntrypointWith(string variable, params string[] args) =>
        CreateEntrypointCommand(Container, ["-e", variable], args).Run();

    /// <summary>Starts pen-entrypoint in the agent container as root, in the background.</summary>
    /// <param name="args">Its arguments.</param>
    /// <returns>The running docker exec.</returns>
    public RunningCommand StartEntrypoint(params string[] args) => StartEntrypoint(Container, args);

    /// <summary>Runs a command in the agent container as the agent's user and group, without the entrypoint, e.g. to
    /// change what the agent could change itself.</summary>
    /// <param name="args">The command and its arguments.</param>
    /// <returns>Its output and exit code.</returns>
    public CommandResult RunAsAgent(params string[] args)
    {
        var user = string.Create(CultureInfo.InvariantCulture,
            $"{IntegrationEnvironment.AgentUid}:{IntegrationEnvironment.AgentGid}");
        return Docker.Run(["exec", "-u", user, Container, .. args]);
    }

    /// <summary>Runs a command in the agent container as root (docker exec -u 0), without the entrypoint, with the
    /// container's capabilities: what only pen's own docker exec could do.</summary>
    /// <param name="args">The command and its arguments.</param>
    /// <returns>Its output and exit code.</returns>
    public CommandResult RunAsRoot(params string[] args) => Docker.Run(["exec", "-u", "0", Container, .. args]);

    /// <summary>Reads a value from docker inspect of the agent container.</summary>
    /// <param name="format">The Go template, e.g. {{.Config.Image}}.</param>
    /// <returns>The value, without the trailing newline.</returns>
    public string Inspect(string format) =>
        Docker.Run("inspect", "-f", format, Container).RequireSuccess().CapturedStdout;

    /// <summary>Checks whether the agent container is still running.</summary>
    /// <returns>True if it is.</returns>
    public bool IsContainerRunning() => Docker.ListRunningNames().Contains(Container, StringComparer.Ordinal);

    /// <summary>Waits until pen's output so far contains <paramref name="text"/>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <returns>True if it did in time.</returns>
    public bool WaitForOutput(string text, TimeSpan timeout) =>
        Polling.WaitUntil(() => Pen.OutputSoFar.Contains(text, StringComparison.Ordinal), timeout);

    /// <summary>Waits for pen to end.</summary>
    /// <returns>Its output and exit code.</returns>
    public CommandResult WaitForExit() => Pen.WaitForExit();

    /// <summary>Kills pen if it's still running.</summary>
    public void Dispose() => Pen.Dispose();

    private static HostCommand CreateEntrypointCommand(string container, string[] options, string[] args) =>
        new(IntegrationEnvironment.DockerPath, ["exec", "-u", "0", .. options, container, EntrypointPath, .. args])
        {
            Timeout = ExecTimeout,
        };
}

using System.Text.RegularExpressions;

namespace Pen.IntegrationTests.Harness;

/// <summary>Runs the real docker on the host, for setup, cleanup and checks on what pen left running.</summary>
internal static class Docker
{
    /// <summary>Runs docker to its end.</summary>
    /// <param name="args">Docker's arguments.</param>
    /// <returns>Its output and exit code.</returns>
    public static CommandResult Run(params string[] args) =>
        new HostCommand(IntegrationEnvironment.DockerPath, args).Run();

    /// <summary>Runs docker and gets its stdout lines, failing if docker fails.</summary>
    /// <param name="args">Docker's arguments.</param>
    /// <returns>The non-empty lines of its stdout.</returns>
    /// <exception cref="InvalidOperationException">Docker exited non-zero.</exception>
    public static IReadOnlyList<string> ReadLines(params string[] args)
    {
        var result = Run(args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"docker {string.Join(' ', args)} failed: {result.Output}");
        return result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Gets the names of the running containers.</summary>
    /// <returns>The names.</returns>
    public static IReadOnlyList<string> ListRunningNames() => ReadLines("ps", "--format", "{{.Names}}");

    /// <summary>Waits for pen-proxy to log that it started, so it has read its proxy.json.</summary>
    /// <param name="proxy">The proxy container's name.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <returns>Whether it started in time.</returns>
    public static bool WaitForProxyStarted(string proxy, TimeSpan timeout) => Polling.WaitUntil(
        () => Run("logs", proxy).Output.Contains("pen-proxy started with features", StringComparison.Ordinal),
        timeout);

    /// <summary>Counts a project key's containers, running or not (docker ps -a).</summary>
    /// <param name="key">The project key.</param>
    /// <returns>The count.</returns>
    public static int CountContainers(string key) => ReadLines("ps", "-aq", "--filter", $"name=^{key}-").Count;

    /// <summary>Lists a project key's containers, running or not, that could still write its sandbox home.</summary>
    /// <param name="key">The project key.</param>
    /// <returns>Their names; any name starting with the key and a dash counts.</returns>
    /// <exception cref="InvalidOperationException">Docker failed, so nothing is known.</exception>
    public static IReadOnlyList<string> ListContainerNames(string key) =>
        [.. ReadLines("ps", "-a", "--filter", $"name=^/?{key}-", "--format", "{{.Names}}")
            .Select(name => name.Trim())
            .Where(name => name.StartsWith(key + "-", StringComparison.Ordinal))];

    /// <summary>Lists a project key's per-session temp volumes, which Compose names &lt;key&gt;-&lt;id&gt;_tmp and
    /// &lt;key&gt;-&lt;id&gt;_var-tmp.</summary>
    /// <param name="key">The project key.</param>
    /// <returns>Their names, leaving out any other key's, even one the key is a prefix of.</returns>
    /// <exception cref="InvalidOperationException">Docker failed, so nothing is known.</exception>
    public static IReadOnlyList<string> ListTempVolumes(string key) =>
        [.. KeepTempVolumes(key, ReadLines("volume", "ls", "-q", "--filter", $"name=^{key}-"))];

    /// <summary>Gets the repository:tag of each image matching a reference filter.</summary>
    /// <param name="reference">The filter, e.g. pen-tools.</param>
    /// <returns>The images, sorted.</returns>
    public static IReadOnlyList<string> ListImages(string reference) =>
        [.. ReadLines("image", "ls", "--format", "{{.Repository}}:{{.Tag}}", "--filter", $"reference={reference}")
            .Order(StringComparer.Ordinal)];

    /// <summary>Removes a project key's containers, networks, volumes and images, ignoring failures.</summary>
    /// <param name="key">The project key.</param>
    /// <remarks>
    /// Its sandbox home is a host dir in its runtime dir, which <see cref="IntegrationProject"/> removes once the
    /// containers are gone. Sessions make no home volume, but a test may make a leftover one, so that goes too. Every
    /// dir's dind volume goes: &lt;key&gt;_dind, and &lt;key&gt;_dind-&lt;hash&gt; for each linked worktree. So do the
    /// temp volumes of docker sessions that never reached teardown, once their containers are gone.
    /// </remarks>
    public static void RemoveKey(string key)
    {
        RemoveEach(["rm", "-f"], Run("ps", "-aq", "--filter", $"name=^{key}-"));
        RemoveEach(["network", "rm"], Run("network", "ls", "-q", "--filter", $"name=^{key}-"));
        Run("volume", "rm", $"{key}_home", $"{key}_nuget");
        var dind = new Regex($"^{Regex.Escape(key)}_dind(-[0-9a-f]{{8}})?$");
        var listed = Run("volume", "ls", "-q", "--filter", $"name=^{key}_dind");
        string[] dindVolumes =
            [.. listed.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(volume => dind.IsMatch(volume))];
        if (listed.ExitCode == 0 && dindVolumes.Length > 0)
            Run(["volume", "rm", .. dindVolumes]);
        var listedTemp = Run("volume", "ls", "-q", "--filter", $"name=^{key}-");
        string[] tempVolumes =
            [.. KeepTempVolumes(key, listedTemp.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))];
        if (listedTemp.ExitCode == 0 && tempVolumes.Length > 0)
            Run(["volume", "rm", .. tempVolumes]);
        RemoveEach(["image", "rm", "-f"], Run("image", "ls", "-q", "--filter", $"reference={key}*"));
    }

    /// <summary>Removes images by name, ignoring failures.</summary>
    /// <param name="images">The images.</param>
    public static void RemoveImages(IEnumerable<string> images)
    {
        string[] names = [.. images];
        if (names.Length > 0)
            Run(["image", "rm", "-f", .. names]);
    }

    /// <summary>Removes containers by name or ID (docker rm -f), ignoring failures.</summary>
    /// <param name="containers">The containers.</param>
    public static void RemoveContainers(IEnumerable<string> containers)
    {
        string[] names = [.. containers];
        if (names.Length > 0)
            Run(["rm", "-f", .. names]);
    }

    private static IEnumerable<string> KeepTempVolumes(string key, IEnumerable<string> listed)
    {
        var temp = new Regex($"^{Regex.Escape(key)}-[0-9a-f]{{8}}_(tmp|var-tmp)$");
        return listed.Where(volume => temp.IsMatch(volume));
    }

    private static void RemoveEach(string[] command, CommandResult listed)
    {
        string[] ids = [.. listed.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct()];
        if (listed.ExitCode == 0 && ids.Length > 0)
            Run([.. command, .. ids]);
    }
}

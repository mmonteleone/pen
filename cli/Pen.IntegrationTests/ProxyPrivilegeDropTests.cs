namespace Pen.IntegrationTests;

/// <summary>What Pen's proxy image runs pen-proxy as: the user start.sh is given, with no groups, no capabilities and
/// no way to gain privileges, however much the container is given short of what start.sh refuses; and nothing at all
/// when the user is invalid.</summary>
/// <remarks>The image is the one the pen under test runs (<see cref="ProxyContainers.Image"/>).</remarks>
public sealed class ProxyPrivilegeDropTests
{
    private const int UsageExitCode = 64;

    /// <summary>Every capability but the two start.sh refuses.</summary>
    private static readonly string[] AllAllowedCapabilities =
        ["--cap-add=ALL", "--cap-drop=DAC_OVERRIDE", "--cap-drop=DAC_READ_SEARCH"];

    private static string Image => ProxyContainers.Image;

    [Theory(DisplayName = "pen-proxy runs as PEN_PROXY_USER, with no groups, no capabilities and no_new_privs")]
    [InlineData("1234:5678", false)]
    [InlineData("1234:5678", true)]
    [InlineData("0:0", false)]
    [InlineData("0:0", true)]
    public void DropsEveryPrivilege(string user, bool allCapabilities)
    {
        var (uid, gid) = (user.Split(':')[0], user.Split(':')[1]);
        var container = StartProxy(user, allCapabilities ? AllAllowedCapabilities : ProxyContainers.Capabilities);
        try
        {
            string[] status = [];
            var started = Polling.WaitUntil(
                () => (status = ReadStatus(container)).Contains("Name:\tpen-proxy"), ProxyContainers.StartTimeout);
            var described = $"{container} ({Image}), /proc/1/status:\n{string.Join('\n', status)}\n"
                + Docker.Run("logs", container).Output;
            Assert.True(started, $"pen-proxy didn't start; {described}");

            string[] expected =
            [
                $"Uid:\t{uid}\t{uid}\t{uid}\t{uid}",
                $"Gid:\t{gid}\t{gid}\t{gid}\t{gid}",
                "CapInh:\t0000000000000000",
                "CapPrm:\t0000000000000000",
                "CapEff:\t0000000000000000",
                "CapBnd:\t0000000000000000",
                "CapAmb:\t0000000000000000",
                "NoNewPrivs:\t1",
            ];
            var missing = expected.Where(line => !status.Contains(line)).ToList();
            Assert.True(missing.Count == 0, $"no line \"{string.Join("\", \"", missing)}\"; {described}");
            var groups = status.Single(line => line.StartsWith("Groups:", StringComparison.Ordinal));
            Assert.True(groups["Groups:".Length..].Trim().Length == 0, $"supplementary groups; {described}");
        }
        finally
        {
            Docker.RemoveContainers([container]);
        }
    }

    [Theory(DisplayName = "an invalid PEN_PROXY_USER stops start.sh with 64, before pen-proxy starts")]
    [InlineData("1234")]
    [InlineData("-1:0")]
    [InlineData("1234:")]
    [InlineData("4294967295:0")]
    public void RefusesAnInvalidUser(string user)
    {
        var container = StartProxy(user, ProxyContainers.Capabilities);
        try
        {
            var exited = ProxyContainers.WaitForExit(container);
            var logs = Docker.Run("logs", container);
            Assert.True(exited, $"{container} ({Image}) is still running; {logs.Describe()}");
            var exitCode = Docker.ReadLines("inspect", "--format", "{{.State.ExitCode}}", container).Single();
            Assert.True(exitCode == $"{UsageExitCode}", $"exit code {exitCode}; {logs.Describe()}");
            IntegrationAssert.StderrContains(logs, "pen-proxy start: PEN_PROXY_USER");
            IntegrationAssert.Lacks(logs, "pen-proxy started");
        }
        finally
        {
            Docker.RemoveContainers([container]);
        }
    }

    /// <summary>Starts the image with no features and an empty proxy.json.</summary>
    /// <param name="user">PEN_PROXY_USER.</param>
    /// <param name="runOptions">More docker run options.</param>
    /// <returns>The container's name.</returns>
    private static string StartProxy(string user, IReadOnlyList<string> runOptions)
    {
        var container = ProxyContainers.CreateName("proxy");
        ProxyContainers.Start(container, user, "", "{}\n", runOptions);
        return container;
    }

    /// <summary>Reads the status of the container's PID 1, which start.sh execs pen-proxy as, with the image's
    /// busybox.</summary>
    /// <returns>Its lines, or none if it can't be read yet.</returns>
    private static string[] ReadStatus(string container)
    {
        var read = Docker.Run("exec", container, "/bin/busybox", "cat", "/proc/1/status");
        return read.ExitCode == 0 ? read.Stdout.Split('\n') : [];
    }
}

using System.Text;
using Pen.Images;
using Pen.TestSupport;

namespace Pen.IntegrationTests;

/// <summary>What Pen's proxy image runs pen-proxy as: the user start.sh is given, with no groups, no capabilities and
/// no way to gain privileges, however much the container is given; and nothing at all when the user is invalid.
/// </summary>
/// <remarks>The image is the one the pen under test runs: $PEN_PROXY_IMAGE if it's set, as for pen, or else the
/// reference baked into $PEN.</remarks>
public sealed class ProxyPrivilegeDropTests
{
    private const int UsageExitCode = 64;

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    private static readonly Lazy<string> LazyImage = new(ResolveImage);

    private static string Image => LazyImage.Value;

    [Theory(DisplayName = "pen-proxy runs as PEN_PROXY_USER, with no groups, no capabilities and no_new_privs")]
    [InlineData("1234:5678", false)]
    [InlineData("1234:5678", true)]
    [InlineData("0:0", false)]
    [InlineData("0:0", true)]
    public void DropsEveryPrivilege(string user, bool allCapabilities)
    {
        var (uid, gid) = (user.Split(':')[0], user.Split(':')[1]);
        var container = StartProxy(user, allCapabilities ? ["--cap-add=ALL"] : []);
        try
        {
            string[] status = [];
            var started = Polling.WaitUntil(
                () => (status = ReadStatus(container)).Contains("Name:\tpen-proxy"), StartTimeout);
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
        var container = StartProxy(user, []);
        try
        {
            var exited = Polling.WaitUntil(
                () => Docker.Run("inspect", "--format", "{{.State.Status}}", container).Stdout.Trim() == "exited",
                StartTimeout);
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

    /// <summary>Starts the image with no features and an empty proxy.json, copied in rather than mounted so a
    /// nested run's Docker needn't see the host's files.</summary>
    /// <param name="user">PEN_PROXY_USER.</param>
    /// <param name="runOptions">More docker run options.</param>
    /// <returns>The container's name.</returns>
    private static string StartProxy(string user, string[] runOptions)
    {
        var container = $"pen-it-proxy-{Guid.NewGuid():N}"[..24];
        using var temp = new TempDir("pen-it-proxy.");
        var config = Path.Combine(temp.Path, "proxy.json");
        File.WriteAllText(config, "{}\n");
        File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        try
        {
            Docker.ReadLines([
                "create", "--name", container, "-e", $"PEN_PROXY_USER={user}", "-e", "PEN_PROXY_FEATURES=",
                "-e", "PEN_PROXY_CONFIG=/proxy.json", .. runOptions, Image]);
            Docker.ReadLines("cp", config, $"{container}:/proxy.json");
            Docker.ReadLines("start", container);
        }
        catch
        {
            Docker.RemoveContainers([container]);
            throw;
        }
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

    private static string ResolveImage()
    {
        var overridden = Environment.GetEnvironmentVariable(ProxyImage.Variable);
        if (!string.IsNullOrEmpty(overridden))
            return overridden;
        var pen = IntegrationEnvironment.PenPath;
        return ReadBakedImage(File.ReadAllBytes(pen))
            ?? throw new InvalidOperationException(
                $"no proxy image reference found in {pen}; set {ProxyImage.Variable} to the image it runs");
    }

    /// <summary>Reads the PenProxyImage assembly metadata from a Native AOT pen, which keeps an attribute's string
    /// value right after its key, prefixed by its UTF-8 length as a NativeFormat unsigned integer (one byte below
    /// 128, two below 16384).</summary>
    /// <returns>The reference, or null if there's none that's valid.</returns>
    private static string? ReadBakedImage(byte[] binary)
    {
        var key = Encoding.UTF8.GetBytes("PenProxyImage");
        var at = binary.AsSpan().IndexOf(key);
        if (at < 0 || at + key.Length + 2 > binary.Length)
            return null;
        var start = at + key.Length;
        int length;
        if ((binary[start] & 1) == 0)
        {
            length = binary[start] >> 1;
            start += 1;
        }
        else if ((binary[start] & 3) == 1)
        {
            length = (binary[start] | (binary[start + 1] << 8)) >> 2;
            start += 2;
        }
        else
        {
            return null;
        }
        if (start + length > binary.Length)
            return null;
        var reference = Encoding.UTF8.GetString(binary, start, length);
        return ProxyImage.IsValidReference(reference) ? reference : null;
    }
}

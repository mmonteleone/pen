using System.Text;
using Pen.Images;
using Pen.Sessions;
using Pen.TestSupport;

namespace Pen.IntegrationTests.Harness;

/// <summary>Runs Pen's proxy image on its own, for the tests of what it runs and what can reach it.</summary>
/// <remarks>The image is the one the pen under test runs: $PEN_PROXY_IMAGE if it's set, as for pen, or else the
/// reference baked into $PEN.</remarks>
internal static class ProxyContainers
{
    /// <summary>The time a proxy container has to start, or to stop when start.sh refuses.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    private static readonly Lazy<string> LazyImage = new(ResolveImage);

    /// <summary>Gets the capabilities a proxy container runs with: what start.sh needs to drop privileges, and never
    /// CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH, which start.sh refuses.</summary>
    public static IReadOnlyList<string> Capabilities { get; } =
        ["--cap-drop=ALL", "--cap-add=SETUID", "--cap-add=SETGID", "--cap-add=SETPCAP"];

    /// <summary>Gets the image under test.</summary>
    public static string Image => LazyImage.Value;

    /// <summary>Makes a container name for a test.</summary>
    /// <param name="role">What it is, e.g. proxy or agent.</param>
    /// <returns>The name.</returns>
    public static string CreateName(string role) => $"pen-it-{role}-{Guid.NewGuid():N}"[..28];

    /// <summary>Starts the image with <paramref name="config"/> as proxy.json, copied in rather than mounted so a
    /// nested run's Docker needn't see the host's files.</summary>
    /// <param name="name">The container's name.</param>
    /// <param name="user">PEN_PROXY_USER.</param>
    /// <param name="features">PEN_PROXY_FEATURES.</param>
    /// <param name="config">proxy.json's text.</param>
    /// <param name="runOptions">More docker create options, such as its capabilities.</param>
    /// <exception cref="InvalidOperationException">Docker failed; the container is removed.</exception>
    public static void Start(
        string name, string user, string features, string config, IReadOnlyList<string> runOptions)
    {
        using var temp = new TempDir("pen-it-proxy.");
        var configPath = Path.Combine(temp.Path, "proxy.json");
        File.WriteAllText(configPath, config);
        File.SetUnixFileMode(configPath, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        try
        {
            Docker.ReadLines([
                "create", "--name", name, "-e", $"PEN_PROXY_USER={user}", "-e", $"PEN_PROXY_FEATURES={features}",
                "-e", "PEN_PROXY_CONFIG=/proxy.json", .. runOptions, Image]);
            Docker.ReadLines("cp", configPath, $"{name}:/proxy.json");
            Docker.ReadLines("start", name);
        }
        catch
        {
            Docker.RemoveContainers([name]);
            throw;
        }
    }

    /// <summary>Runs the control bridge (<see cref="ProxyControl.BridgeCommand"/>) in <paramref name="container"/> as
    /// <paramref name="user"/>, sending a hello and then <paramref name="requests"/>, and closing stdin.</summary>
    /// <param name="container">The container.</param>
    /// <param name="user">The user, uid:gid.</param>
    /// <param name="requests">More request lines, each ending in a newline.</param>
    /// <returns>The bridge's output: the replies on stdout.</returns>
    public static CommandResult Converse(string container, string user, string requests) =>
        new HostCommand(
            IntegrationEnvironment.DockerPath,
            ["exec", "-i", "-u", user, container, .. ProxyControl.BridgeCommand(user)])
        {
            Stdin = "{\"type\":\"hello\",\"version\":1}\n" + requests,
            Timeout = StartTimeout,
        }.Run();

    /// <summary>Waits until <paramref name="container"/> has exited.</summary>
    /// <returns>Whether it did in time.</returns>
    public static bool WaitForExit(string container) =>
        Polling.WaitUntil(
            () => Docker.Run("inspect", "--format", "{{.State.Status}}", container).Stdout.Trim() == "exited",
            StartTimeout);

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

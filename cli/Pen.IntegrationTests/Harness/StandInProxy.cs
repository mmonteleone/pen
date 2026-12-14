namespace Pen.IntegrationTests.Harness;

/// <summary>A listener answering as <c>proxy:3128</c> on an internal network of its own, for running a session's
/// image without pen: its entrypoint runs the agent only once the session's proxy accepts a connection. It accepts
/// connections and closes them, so nothing on the network reaches anything else.</summary>
internal sealed class StandInProxy : IDisposable
{
    private StandInProxy(string name) => Network = name;

    /// <summary>Gets the network to run the image on (docker run --network), which no route leaves.</summary>
    public string Network { get; }

    /// <summary>Creates the network and starts the listener, both named <paramref name="name"/>.</summary>
    /// <param name="name">Their name: a project key's prefix has the key's cleanup remove them too.</param>
    /// <returns>The running stand-in.</returns>
    /// <exception cref="InvalidOperationException">Docker failed; whatever was made is removed.</exception>
    public static StandInProxy Start(string name)
    {
        var proxy = new StandInProxy(name);
        try
        {
            Docker.ReadLines("network", "create", "--internal", name);
            // The proxy image's busybox, as nobody with no capabilities: tcpsvd runs `true` for each connection.
            Docker.ReadLines([
                "run", "-d", "--name", name, "--network", name, "--network-alias", "proxy", "--read-only",
                "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true",
                "-u", "65534:65534", "--entrypoint", "/bin/busybox", ProxyContainers.Image,
                "tcpsvd", "0", "3128", "/bin/busybox", "true",
            ]);
        }
        catch
        {
            proxy.Dispose();
            throw;
        }
        return proxy;
    }

    /// <summary>Removes the listener, then the network.</summary>
    public void Dispose()
    {
        Docker.RemoveContainers([Network]);
        Docker.Run("network", "rm", Network);
    }
}

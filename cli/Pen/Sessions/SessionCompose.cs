using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Pen.GitProtection;
using Pen.Images;

namespace Pen.Sessions;

/// <summary>Writes the compose override for a session's mounts, Docker-in-Docker and forwarded ports.</summary>
internal static class SessionCompose
{
    /// <summary>The NO_PROXY compose.yaml gives every service; a docker session's agent adds dind's alias.</summary>
    internal const string NoProxy = "localhost,127.0.0.1,proxy,dind";

    /// <summary>
    /// The agent's temp dirs: the volume backing each in a docker session, where it's mounted and its tmpfs size.
    /// </summary>
    private static readonly (string Volume, string Target, string Size)[] TempDirs =
        [("tmp", "/tmp", "4g"), ("var-tmp", "/var/tmp", "1g")];

    /// <summary>The size of an empty tmpfs (<see cref="Mount.Tmpfs"/>), in bytes: it holds nothing.</summary>
    private const int EmptyTmpfsSize = 4096;

    /// <summary>The mode of an empty tmpfs's root, 0555, as pen-mount's fresh fail-closed mount has.</summary>
    private const int EmptyTmpfsMode = 0b101_101_101;

    /// <summary>
    /// Generates the session's compose override (session.yaml): the mounts over the project mount, the agent's temp
    /// dirs, and the dind and ports services when the session has them.
    /// </summary>
    /// <param name="mounts">The mounts over the project mount.</param>
    /// <param name="readOnlyRoot">
    /// Make the agent's root filesystem read-only: under rootless Docker the agent is container root and would
    /// otherwise own the image's files.
    /// </param>
    /// <param name="dind">In a docker session, the dind service's container name and alias.</param>
    /// <param name="ports">The ports to forward; none adds no ports service.</param>
    /// <param name="files">What the proxy watches and serves, and the agent's fail-closed mounts there.</param>
    /// <returns>The override, as indented JSON and a final newline.</returns>
    /// <remarks>
    /// <para>It's JSON, which YAML reads as is, so any path is quoted correctly; $ is doubled, since compose
    /// interpolates it, everywhere but in PEN_DOCKER_SHARED, which leaves ${PROJECT_DIR} for compose to fill in.</para>
    /// <para>Dind gets the agent's mounts, so containers the agent starts with -v $PWD:… can't write what the agent
    /// can't. Where the proxy's git filter serves a directory, both instead get an empty read-only tmpfs over it, which
    /// the filter is mounted over once the proxy (and in dind, proxy-dind) starts, and none of the mounts inside it;
    /// proxy-dind gets the proxy's binds outside the project, read-only.</para>
    /// <para>The agent's /tmp and /var/tmp are tmpfs mounts of its own, or in a docker session tmpfs-backed volumes
    /// that dind mounts at the same paths, so the agent's temp files can be bind-mounted into its containers.</para>
    /// <para>Forwarded ports need a service of their own because the agent's network is internal and Docker
    /// publishes no ports there. The agent can reach that service, but only to be relayed back to itself.</para>
    /// </remarks>
    public static string GenerateOverride(
        IReadOnlyList<Mount> mounts,
        bool readOnlyRoot,
        DindService? dind,
        PortForward? ports,
        ProxyFileWiring files)
    {
        if (ports is { Ports.Count: 0 })
            ports = null;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream,
            new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("x-pen",
                "this session's mounts over the project mount and its services, written by pen");
            writer.WriteStartObject("services");
            var agentMounts = files.SelectAgentMounts(mounts);
            WriteAgentService(writer, agentMounts, readOnlyRoot, dind, ports, files.Plan.FilterRoots,
                files.FormatProtect());
            if (files.Plan.ProxyMounts is { Count: > 0 } proxyMounts)
            {
                WriteProxyService(writer, "proxy", proxyMounts);
                // Read-only: containers in dind that can trace proxy-dind reach its files through /proc.
                if (dind is not null)
                {
                    WriteProxyService(writer, "proxy-dind",
                        [.. proxyMounts.Select(mount => mount with { ReadOnly = true })]);
                }
            }
            if (dind is not null)
                WriteDindService(writer, agentMounts, dind);
            if (ports is not null)
                WritePortsService(writer, ports);
            writer.WriteEndObject();
            if (dind is not null)
                WriteTempVolumes(writer);
            if (ports is not null)
                WritePortsNetwork(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    /// <summary>
    /// Writes the agent service: its root filesystem, dind's settings, where the entrypoint waits for the git filter
    /// (<paramref name="filterRoots"/>, none when it doesn't run) and for start.sh's protection
    /// (<paramref name="protect"/>, <see cref="ProxyFileWiring.FormatProtect()"/>), its dependencies, the mounts and
    /// its temp dirs.
    /// </summary>
    private static void WriteAgentService(
        Utf8JsonWriter writer,
        IReadOnlyList<Mount> mounts,
        bool readOnlyRoot,
        DindService? dind,
        PortForward? ports,
        IReadOnlyList<string> filterRoots,
        string? protect)
    {
        writer.WriteStartObject("agent");
        if (readOnlyRoot)
            writer.WriteBoolean("read_only", true);
        if (dind is not null || filterRoots.Count > 0 || protect is not null)
        {
            writer.WriteStartObject("environment");
            if (dind is not null)
            {
                // The Docker client sends a tcp:// daemon's API calls through HTTP_PROXY unless NO_PROXY names it, and
                // dind there matches only dind and names ending in .dind.
                writer.WriteString("DOCKER_HOST", dind.Host);
                writer.WriteString("NO_PROXY", $"{NoProxy},{dind.Alias}");
                writer.WriteString("no_proxy", $"{NoProxy},{dind.Alias}");
                writer.WriteString("PEN_DOCKER", "1");
                // The paths dind mounts at the same place, which bind mounts can name. Unlike every other string here,
                // its $ isn't doubled: compose fills in ${PROJECT_DIR}, as it does for compose.yaml's project mount.
                writer.WriteString("PEN_DOCKER_SHARED", "${PROJECT_DIR}:/tmp:/var/tmp");
            }
            // The entrypoint waits for the git filter's mount at each of these, a line each, before the agent runs.
            // None holds a control character.
            if (filterRoots.Count > 0)
            {
                writer.WriteString(ProxyFilePlan.GitFilterVariable,
                    string.Join('\n', filterRoots).Replace("$", "$$", StringComparison.Ordinal));
            }
            // And for what start.sh protects, a line each, before it mounts the git filter.
            if (protect is not null)
            {
                writer.WriteString(ProxyFileWiring.ProtectVariable,
                    protect.Replace("$", "$$", StringComparison.Ordinal));
            }
            writer.WriteEndObject();
        }
        if (dind is not null || ports is not null)
            WriteAgentDependencies(writer, hasDind: dind is not null, hasPorts: ports is not null);
        WriteMounts(writer, mounts, sharedTemp: dind is not null);
        if (dind is null)
            WriteTempTmpfs(writer);
        writer.WriteEndObject();
    }

    /// <summary>Writes the agent's depends_on: dind once healthy, the ports service once started.</summary>
    private static void WriteAgentDependencies(Utf8JsonWriter writer, bool hasDind, bool hasPorts)
    {
        // compose run starts only the agent's dependencies.
        writer.WriteStartObject("depends_on");
        if (hasDind)
        {
            writer.WriteStartObject("dind");
            writer.WriteString("condition", "service_healthy");
            writer.WriteEndObject();
        }
        if (hasPorts)
        {
            writer.WriteStartObject("ports");
            writer.WriteString("condition", "service_started");
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    /// <summary>
    /// Writes the dind service's container name, its alias on the sandbox, the agent's mounts and its temp volumes.
    /// </summary>
    private static void WriteDindService(Utf8JsonWriter writer, IReadOnlyList<Mount> mounts, DindService dind)
    {
        writer.WriteStartObject("dind");
        writer.WriteString("container_name", dind.Container);
        writer.WriteStartObject("networks");
        writer.WriteStartObject("sandbox");
        writer.WriteStartArray("aliases");
        writer.WriteStringValue(dind.Alias);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        WriteMounts(writer, mounts, sharedTemp: true);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Writes a proxy service's binds outside the project (<see cref="ProxyFilePlan.ProxyMounts"/>), each at the same
    /// path: the common dirs of linked worktrees the git filter serves, read-write, or the git dir the watcher follows
    /// a linked worktree's .git file into, read-only. proxy-dind serves the same directories in dind as the proxy does
    /// in the agent's container, from binds that are all read-only.
    /// </summary>
    private static void WriteProxyService(Utf8JsonWriter writer, string service, IReadOnlyList<Mount> mounts)
    {
        writer.WriteStartObject(service);
        WriteMounts(writer, mounts, sharedTemp: false);
        writer.WriteEndObject();
    }

    /// <summary>Writes the agent's own temp dirs, as tmpfs mounts.</summary>
    private static void WriteTempTmpfs(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("tmpfs");
        foreach (var (_, target, size) in TempDirs)
            writer.WriteStringValue($"{target}:exec,mode=1777,size={size}");
        writer.WriteEndArray();
    }

    /// <summary>
    /// Writes the volumes a docker session's agent and dind share as their temp dirs: tmpfs, so they hold nothing
    /// on disk, and each session's own, since compose names them after the session's project.
    /// </summary>
    private static void WriteTempVolumes(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("volumes");
        foreach (var (volume, _, size) in TempDirs)
        {
            writer.WriteStartObject(volume);
            writer.WriteString("driver", "local");
            writer.WriteStartObject("driver_opts");
            writer.WriteString("type", "tmpfs");
            writer.WriteString("device", "tmpfs");
            writer.WriteString("o", $"size={size},mode=1777,nosuid,nodev,exec");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    /// <summary>Writes the ports network, the non-internal one the ports service publishes on.</summary>
    private static void WritePortsNetwork(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("networks");
        writer.WriteStartObject("ports");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>Writes the ports service: a socat per port, relaying the host's 127.0.0.1 to the agent.</summary>
    private static void WritePortsService(Utf8JsonWriter writer, PortForward ports)
    {
        writer.WriteStartObject("ports");
        writer.WriteString("image", Image.Name);
        writer.WriteString("container_name", ports.Container);
        writer.WriteStartArray("entrypoint");
        writer.WriteEndArray();
        // A socat per port; tini (init) as PID 1 stops them all at once.
        var script = string.Concat(ports.Ports.Select(p => "socat " +
            $"TCP-LISTEN:{p},fork,reuseaddr TCP:{ports.AgentContainer}:{p} & ")) + "wait";
        writer.WriteStartArray("command");
        writer.WriteStringValue("sh");
        writer.WriteStringValue("-c");
        writer.WriteStringValue(script.Replace("$", "$$", StringComparison.Ordinal));
        writer.WriteEndArray();
        writer.WriteBoolean("init", true);
        writer.WriteString("user", "nobody");
        writer.WriteStartArray("cap_drop");
        writer.WriteStringValue("ALL");
        writer.WriteEndArray();
        writer.WriteStartArray("security_opt");
        writer.WriteStringValue("no-new-privileges:true");
        writer.WriteEndArray();
        writer.WriteBoolean("read_only", true);
        writer.WriteNumber("pids_limit", 1024);
        writer.WriteStartArray("ports");
        foreach (var port in ports.Ports)
            writer.WriteStringValue($"127.0.0.1:{port}:{port}");
        writer.WriteEndArray();
        writer.WriteStartArray("networks");
        writer.WriteStringValue("sandbox");
        writer.WriteStringValue("ports");
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Writes <paramref name="mounts"/> as the service's bind mounts and empty tmpfs mounts, followed by the shared
    /// temp volumes when <paramref name="sharedTemp"/> is set.
    /// </summary>
    private static void WriteMounts(Utf8JsonWriter writer, IReadOnlyList<Mount> mounts, bool sharedTemp)
    {
        writer.WriteStartArray("volumes");
        foreach (var mount in mounts)
        {
            var target = mount.Path.Replace("$", "$$", StringComparison.Ordinal);
            writer.WriteStartObject();
            if (mount.Tmpfs)
            {
                WriteEmptyTmpfs(writer, target, mount.ReadOnly);
                continue;
            }
            var source = (mount.Source ?? mount.Path).Replace("$", "$$", StringComparison.Ordinal);
            writer.WriteString("type", "bind");
            writer.WriteString("source", source);
            writer.WriteString("target", target);
            writer.WriteBoolean("read_only", mount.ReadOnly);
            // A missing source is an error, never created (as root, on Linux).
            writer.WriteStartObject("bind");
            writer.WriteBoolean("create_host_path", false);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        if (sharedTemp)
        {
            foreach (var (volume, target, _) in TempDirs)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "volume");
                writer.WriteString("source", volume);
                writer.WriteString("target", target);
                // Not seeded from the image of whichever service mounts it first, dind's.
                writer.WriteStartObject("volume");
                writer.WriteBoolean("nocopy", true);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
    }

    /// <summary>
    /// Writes the body of an empty tmpfs mount at <paramref name="target"/>, escaped for compose, and ends its object.
    /// </summary>
    /// <remarks>
    /// Docker Desktop for Mac puts a deny delete ACL on the host directory under a bind or a volume mount, which stays
    /// there once the container is gone; a tmpfs is the container's own, so the directory below it gets none.
    /// </remarks>
    private static void WriteEmptyTmpfs(Utf8JsonWriter writer, string target, bool readOnly)
    {
        writer.WriteString("type", "tmpfs");
        writer.WriteString("target", target);
        writer.WriteBoolean("read_only", readOnly);
        writer.WriteStartObject("tmpfs");
        writer.WriteNumber("size", EmptyTmpfsSize);
        writer.WriteNumber("mode", EmptyTmpfsMode);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}

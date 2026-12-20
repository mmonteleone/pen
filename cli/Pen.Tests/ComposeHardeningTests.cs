namespace Pen.Tests;

/// <summary>
/// The shipped compose.yaml's hardening of the containers that share the agent's PID namespace: the proxy, which the
/// agent can see and may share a user with, and the agent itself.
/// </summary>
public class ComposeHardeningTests
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Services =
        ReadServices(Embedded.ReadText("compose.yaml"));

    private static IReadOnlyDictionary<string, string> Proxy => Services["proxy"];

    private static IReadOnlyDictionary<string, string> Agent => Services["agent"];

    private static IReadOnlyDictionary<string, string> ProxyDind => Services["proxy-dind"];

    private static IReadOnlyDictionary<string, string> Dind => Services["dind"];

    [Fact]
    public void TheProxyDropsEveryCapability_AddingOnlyWhatItsStartNeedsToMountAndDropToTheHostUser()
    {
        Assert.Equal(["ALL"], ReadList(Proxy["cap_drop"]));
        Assert.Equal(
            ["SETGID", "SETPCAP", "SETUID", "SYS_ADMIN", "SYS_CHROOT"],
            ReadList(Proxy["cap_add"]).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(ReadList(Proxy["cap_add"]), cap => cap.StartsWith("DAC_", StringComparison.Ordinal));
        Assert.Equal(["/dev/fuse"], ReadList(Proxy["devices"]));
    }

    [Fact]
    public void TheProxyRunsReadOnly_WithoutDockersInit_OrNewPrivileges_OrAppArmor()
    {
        Assert.Equal("true", Proxy["read_only"]);
        Assert.Equal("false", Proxy["init"]);
        Assert.Equal(["no-new-privileges:true", "apparmor=unconfined"], ReadList(Proxy["security_opt"]));
        Assert.False(Proxy.ContainsKey("privileged"));
        Assert.False(Proxy.ContainsKey("user"));
    }

    [Fact]
    public void TheAgentKeepsDockersAppArmorProfile()
    {
        Assert.Equal(["no-new-privileges:true"], ReadList(Agent["security_opt"]));
    }

    [Fact]
    public void TheProxyMountsTheGitFilterInThePidOneOfTheAgentsContainer_AsTheCliSays()
    {
        Assert.Contains("\nPEN_PROXY_TARGET: \"1\"", Proxy["environment"], StringComparison.Ordinal);
        // Where it mounts comes from proxy.json alone.
        Assert.DoesNotContain("PEN_PROXY_MOUNT", Proxy["environment"], StringComparison.Ordinal);
        Assert.Contains(
            "\nPEN_PROXY_FEATURES: ${PEN_PROXY_FEATURES:?PEN_PROXY_FEATURES is required}",
            Proxy["environment"],
            StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheAgentGetsPenEnclosed_CountingUnsetAsEnclosed()
    {
        Assert.Contains("\nPEN_ENCLOSED: ${PEN_ENCLOSED:-1}\n", Agent["environment"] + "\n", StringComparison.Ordinal);
        Assert.Equal(["agent"], Services
            .Where(service => service.Value.Values.Any(value =>
                value.Contains("PEN_ENCLOSED", StringComparison.Ordinal)))
            .Select(service => service.Key));
        // The anchors above the services (x-proxy-env) merge into more than the agent, so the name stays out of them.
        Assert.Equal(1, Embedded.ReadText("compose.yaml").Split('\n')
            .Where(line => !line.TrimStart().StartsWith('#'))
            .Count(line => line.Contains("PEN_ENCLOSED", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheProxyBindsTheProject_AtTheSamePathAsTheAgent()
    {
        const string Bind = "\n- type: bind\nsource: ${PROJECT_DIR}\ntarget: ${PROJECT_DIR}\n";
        Assert.Contains(Bind, Proxy["volumes"] + "\n", StringComparison.Ordinal);
        Assert.Contains(Bind, Agent["volumes"] + "\n", StringComparison.Ordinal);
    }

    [Fact]
    public void TheProxyJoinsTheAgentsPidNamespace_AndComesBackOnlyFromFailures()
    {
        Assert.Equal("\"container:${COMPOSE_PROJECT_NAME}-agent\"", Proxy["pid"]);
        Assert.Equal("on-failure", Proxy["restart"]);
        Assert.Equal("${COMPOSE_PROJECT_NAME}-proxy", Proxy["container_name"]);
    }

    [Fact]
    public void TheProxyIsOnTheSandboxAsProxy_AndOnEgress()
    {
        Assert.Equal("\nsandbox:\naliases: [proxy]\negress: {}", Proxy["networks"]);
    }

    [Fact]
    public void OnlyTheProxiesShareAPidNamespace_TheAgentsAndDinds()
    {
        Assert.Equal(["proxy", "proxy-dind"],
            Services.Where(service => service.Value.ContainsKey("pid")).Select(s => s.Key));
        Assert.Equal("\"container:${COMPOSE_PROJECT_NAME}-dind\"", ProxyDind["pid"]);
    }

    [Fact]
    public void ProxyDindIsHardenedAsTheProxyIs_ForDockerSessionsOnly_WithNoNetwork()
    {
        foreach (var key in new[] { "image", "cap_drop", "cap_add", "devices", "security_opt", "read_only", "init",
            "pids_limit", "mem_limit", "memswap_limit", "ulimits", "stop_grace_period", "tmpfs", "restart" })
        {
            Assert.Equal(Proxy[key], ProxyDind[key]);
        }
        Assert.Equal("[docker]", ProxyDind["profiles"]);
        Assert.Equal("none", ProxyDind["network_mode"]);
        Assert.False(ProxyDind.ContainsKey("networks"));
        Assert.Equal("${COMPOSE_PROJECT_NAME}-proxy-dind", ProxyDind["container_name"]);
    }

    [Fact]
    public void ProxyDindRunsTheGitFilterAndTheControlChannelOnly_ThroughDindsAnchor()
    {
        Assert.Contains("\nPEN_PROXY_FEATURES: control,git-filter", ProxyDind["environment"], StringComparison.Ordinal);
        Assert.Contains("\nPEN_PROXY_TARGET: \"1\"", ProxyDind["environment"], StringComparison.Ordinal);
        Assert.Contains("\nPEN_PROXY_ANCHOR: ${PEN_DIND_ANCHOR:?PEN_DIND_ANCHOR is required}",
            ProxyDind["environment"], StringComparison.Ordinal);
        Assert.Contains("\nPEN_DIND_ANCHOR: ${PEN_DIND_ANCHOR:?PEN_DIND_ANCHOR is required}", Dind["environment"],
            StringComparison.Ordinal);
        // The anchor: no capabilities, no new privileges, started again while dockerd runs.
        Assert.Contains("nsenter -S \"$$anchor_uid\" -G \"$$anchor_gid\" -- setpriv --nnp sleep 2147483647 &",
            Dind["entrypoint"], StringComparison.Ordinal);
    }

    [Fact]
    public void NothingInTheAgentsPidNamespaceGetsSysPtrace_OrIsPrivileged()
    {
        // A process there with CAP_SYS_PTRACE in the proxy's user namespace could open the proxy's files whatever
        // their dumpability.
        Assert.Equal(["ALL"], ReadList(Agent["cap_drop"]));
        foreach (var service in new[] { Agent, Proxy, ProxyDind })
        {
            Assert.DoesNotContain("SYS_PTRACE", ReadList(service["cap_add"]));
            Assert.DoesNotContain("ALL", ReadList(service["cap_add"]));
            Assert.False(service.ContainsKey("privileged"));
        }
    }

    [Fact]
    public void TheSessionOverrideAddsNoCapabilities()
    {
        var overrides = new[]
        {
            SessionCompose.GenerateOverride(
                [new("/p/.pen", true)], readOnlyRoot: true, dind: null, ports: null, files: ProxyTestFiles.NoFilter),
            SessionCompose.GenerateOverride([], readOnlyRoot: false, dind: new("x-dind", "dind-0011aabb"),
                ports: new([80], "x-ports", "x-agent"), files: ProxyTestFiles.NoFilter),
        };

        Assert.All(overrides, json => Assert.DoesNotContain("cap_add", json, StringComparison.Ordinal));
        Assert.All(overrides, json => Assert.DoesNotContain("privileged", json, StringComparison.Ordinal));
        Assert.All(overrides, json => Assert.DoesNotContain("\"pid\"", json, StringComparison.Ordinal));
    }

    /// <summary>A memory limit, with no swap past it, bounds what the agent can make pen-proxy hold, and nothing in
    /// the environment moves .NET's heap cap from its default, 75% of it.</summary>
    [Fact]
    public void TheProxiesHaveAMemoryLimitWithNoSwapPastIt_AndTheRuntimesDefaultHeapCapUnderIt()
    {
        Assert.Equal("1 GiB", ProxyLiveness.ProxyMemoryLimit);
        foreach (var service in new[] { Proxy, ProxyDind })
        {
            Assert.Equal("1g", service["mem_limit"]);
            Assert.Equal("1g", service["memswap_limit"]);
            Assert.DoesNotContain("DOTNET_", service["environment"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheReaderSeesTheServicesAndTheirKeys()
    {
        Assert.Equal(["agent", "proxy", "dind", "proxy-dind"], Services.Keys);
        Assert.Equal("${PEN_PROXY_IMAGE:?PEN_PROXY_IMAGE is required}", Proxy["image"]);
        Assert.Equal("512", Proxy["pids_limit"]);
    }

    /// <summary>
    /// Reads compose.yaml's services: for each, its keys with their values as text, an inline value as it is and a
    /// block as its lines (each trimmed, after a newline), comments left out.
    /// </summary>
    /// <remarks>Only the layout compose.yaml uses: two spaces a level, services at the second level, their keys at
    /// the third.</remarks>
    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ReadServices(string yaml)
    {
        var services = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        Dictionary<string, string>? service = null;
        string? key = null;
        var inServices = false;
        foreach (var raw in yaml.Split('\n'))
        {
            var line = StripComment(raw);
            if (line.Trim().Length == 0)
                continue;
            var indent = line.Length - line.TrimStart(' ').Length;
            var text = line.Trim();
            if (indent == 0)
            {
                inServices = text == "services:";
                service = null;
                continue;
            }
            if (!inServices)
                continue;
            if (indent == 2)
            {
                service = [];
                services.Add(text.TrimEnd(':'), service);
                key = null;
            }
            else if (indent == 4 && service is not null)
            {
                var colon = text.IndexOf(':', StringComparison.Ordinal);
                key = text[..colon];
                service[key] = text[(colon + 1)..].Trim();
            }
            else if (service is not null && key is not null)
            {
                service[key] += "\n" + text;
            }
        }
        return services;
    }

    /// <summary>Drops a comment: a # at the start of the text or after a space.</summary>
    private static string StripComment(string line)
    {
        var trimmed = line.TrimStart(' ');
        if (trimmed.StartsWith('#'))
            return "";
        var comment = line.IndexOf(" #", StringComparison.Ordinal);
        return (comment >= 0 ? line[..comment] : line).TrimEnd();
    }

    /// <summary>Reads a flow list, [A, B] or ["a"], as its items; an empty value is an empty list.</summary>
    private static IReadOnlyList<string> ReadList(string value)
    {
        if (value.Length == 0)
            return [];
        Assert.True(value.StartsWith('[') && value.EndsWith(']'), $"not a flow list: {value}");
        return
        [
            .. value[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(item => item.Trim('"')),
        ];
    }
}

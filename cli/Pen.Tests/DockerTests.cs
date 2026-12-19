namespace Pen.Tests;

public class DockerTests
{
    [Theory]
    [InlineData("[\"name=seccomp,profile=builtin\",\"name=rootless\",\"name=cgroupns\"]\n", true)]
    [InlineData("[\"name=seccomp,profile=builtin\",\"name=cgroupns\"]\n", false)]
    [InlineData("[\"name=userns\",\"name=seccomp,profile=builtin\"]", false)]
    [InlineData("[\"name=seccomp,profile=name=rootlessish\"]", false)]
    [InlineData("null", false)]
    public void DetectsRootlessFromSecurityOptions(string json, bool rootless) =>
        Assert.Equal(rootless, Docker.IsRootless(json));

    [Theory]
    [InlineData("k-s1-agent k-s1-dind", "k-s1-agent, k-s1-dind can still write to its sandbox home")]
    [InlineData("k-s1-proxy", "k-s1-proxy can still write to its runtime dir")]
    [InlineData("k-s1-agent k-s1-proxy",
        "k-s1-agent can still write to its sandbox home, and k-s1-proxy to its runtime dir")]
    public void DescribesWhatEachLeftoverContainerCanStillWrite(string writers, string expected) =>
        Assert.Equal(expected, Docker.DescribeWriting(writers.Split(' '), "its"));

    [Fact]
    public void TheOverrideMakesTheRootFilesystemReadOnlyOnlyWhenAsked()
    {
        Assert.Contains("\"read_only\": true,\n      \"volumes\"", SessionCompose.GenerateOverride(
            [], readOnlyRoot: true, dind: null, ports: null, files: ProxyTestFiles.NoFilter));
        Assert.DoesNotContain("\"read_only\": true,\n      \"volumes\"", SessionCompose.GenerateOverride(
            [], readOnlyRoot: false, dind: null, ports: null, files: ProxyTestFiles.NoFilter));
    }

    private static System.Text.Json.JsonElement Services(string json) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("services");

    [Fact]
    public void APlainSessionsOverrideLeavesDindAlone()
    {
        var s = Services(SessionCompose.GenerateOverride(
            [new("/p/.git", false), new("/p/.pen", true)], readOnlyRoot: false, dind: null, ports: null,
            files: ProxyTestFiles.NoFilter));
        Assert.False(s.TryGetProperty("dind", out _));
        var agent = s.GetProperty("agent");
        Assert.False(agent.TryGetProperty("environment", out _));
        Assert.False(agent.TryGetProperty("depends_on", out _));
    }

    [Fact]
    public void ADockerSessionsOverrideGivesDindTheAgentsMountsAndWaitsForIt()
    {
        Mount[] mounts = [new("/p/.git", false), new("/p/.git/config", true), new("/p/.pen", true)];
        var s = Services(SessionCompose.GenerateOverride(
            mounts, readOnlyRoot: true, dind: new("pen-p-1234abcd-0011aabb-dind", "dind-89abcdef"), ports: null,
            files: ProxyTestFiles.NoFilter));

        var agent = s.GetProperty("agent");
        Assert.Equal("tcp://dind-89abcdef:2375", agent.GetProperty("environment").GetProperty("DOCKER_HOST").GetString());
        Assert.Equal("1", agent.GetProperty("environment").GetProperty("PEN_DOCKER").GetString());
        Assert.Equal("service_healthy", agent.GetProperty("depends_on").GetProperty("dind").GetProperty("condition").GetString());

        var dind = s.GetProperty("dind");
        Assert.Equal("pen-p-1234abcd-0011aabb-dind", dind.GetProperty("container_name").GetString());
        // dind keeps a writable root: read_only is the agent's alone.
        Assert.False(dind.TryGetProperty("read_only", out _));
        // The temp volumes have no read_only: they're writable.
        string Mounts(System.Text.Json.JsonElement svc) => string.Join(";", svc.GetProperty("volumes").EnumerateArray()
            .Select(v => $"{v.GetProperty("source").GetString()}>{v.GetProperty("target").GetString()}:" +
                $"{v.TryGetProperty("read_only", out var readOnly) && readOnly.GetBoolean()}"));
        Assert.Equal("/p/.git>/p/.git:False;/p/.git/config>/p/.git/config:True;/p/.pen>/p/.pen:True;" +
            "tmp>/tmp:False;var-tmp>/var/tmp:False", Mounts(dind));
        Assert.Equal(Mounts(agent), Mounts(dind));
    }

    [Fact]
    public void WithoutPortsThereIsNoPortsServiceOrNetwork()
    {
        foreach (var ports in new PortForward?[] { null, new([], "p-ports", "p-agent") })
        {
            var root = System.Text.Json.JsonDocument.Parse(SessionCompose.GenerateOverride(
                [new("/p/.pen", true)], readOnlyRoot: false, dind: null, ports: ports,
                files: ProxyTestFiles.NoFilter)).RootElement;
            Assert.False(root.GetProperty("services").TryGetProperty("ports", out _));
            Assert.False(root.TryGetProperty("networks", out _));
            Assert.False(root.GetProperty("services").GetProperty("agent").TryGetProperty("depends_on", out _));
        }
    }

    [Fact]
    public void PortsAddAHardenedForwarderOnTheSandboxAndANonInternalNetwork()
    {
        var json = SessionCompose.GenerateOverride([new("/p/.pen", true)], readOnlyRoot: false, dind: null,
            ports: new([8765, 3000], "pen-p-1234abcd-0011aabb-ports", "pen-p-1234abcd-0011aabb-agent"),
            files: ProxyTestFiles.NoFilter);
        var root = System.Text.Json.JsonDocument.Parse(json).RootElement;

        // A non-internal network of its own: Docker publishes no ports on an internal one.
        var networks = root.GetProperty("networks");
        Assert.Equal(System.Text.Json.JsonValueKind.Object, networks.GetProperty("ports").ValueKind);
        Assert.False(networks.GetProperty("ports").TryGetProperty("internal", out _));

        var ports = root.GetProperty("services").GetProperty("ports");
        Assert.Equal("pen:latest", ports.GetProperty("image").GetString());
        Assert.Equal("pen-p-1234abcd-0011aabb-ports", ports.GetProperty("container_name").GetString());
        Assert.Equal(0, ports.GetProperty("entrypoint").GetArrayLength());
        Assert.Equal("nobody", ports.GetProperty("user").GetString());
        Assert.Equal(["ALL"], ports.GetProperty("cap_drop").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["no-new-privileges:true"], ports.GetProperty("security_opt").EnumerateArray().Select(e => e.GetString()));
        Assert.True(ports.GetProperty("read_only").GetBoolean());
        Assert.True(ports.GetProperty("init").GetBoolean());
        Assert.Equal(["127.0.0.1:8765:8765", "127.0.0.1:3000:3000"], ports.GetProperty("ports").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["sandbox", "ports"], ports.GetProperty("networks").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(
            ["sh", "-c",
             "socat TCP-LISTEN:8765,fork,reuseaddr TCP:pen-p-1234abcd-0011aabb-agent:8765 & "
             + "socat TCP-LISTEN:3000,fork,reuseaddr TCP:pen-p-1234abcd-0011aabb-agent:3000 & wait"],
            ports.GetProperty("command").EnumerateArray().Select(e => e.GetString()));

        // compose run starts only the agent's dependencies; the agent stays on the sandbox alone.
        var agent = root.GetProperty("services").GetProperty("agent");
        Assert.Equal("service_started", agent.GetProperty("depends_on").GetProperty("ports").GetProperty("condition").GetString());
        Assert.False(agent.TryGetProperty("networks", out _));
    }

    [Fact]
    public void MountsWithoutASourceWriteTheSameOverrideAsBefore()
    {
        // The bind mounts' exact bytes, as written before mounts could have a separate source: a path over itself.
        const string expected = """
            {
              "x-pen": "this session's mounts over the project mount and its services, written by pen",
              "services": {
                "agent": {
                  "read_only": true,
                  "environment": {
                    "DOCKER_HOST": "tcp://dind-0011aabb:2375",
                    "NO_PROXY": "localhost,127.0.0.1,proxy,dind,dind-0011aabb",
                    "no_proxy": "localhost,127.0.0.1,proxy,dind,dind-0011aabb",
                    "PEN_DOCKER": "1",
                    "PEN_DOCKER_SHARED": "${PROJECT_DIR}:/tmp:/var/tmp"
                  },
                  "depends_on": {
                    "dind": {
                      "condition": "service_healthy"
                    }
                  },
                  "volumes": [
                    {
                      "type": "bind",
                      "source": "/p/.git",
                      "target": "/p/.git",
                      "read_only": false,
                      "bind": {
                        "create_host_path": false
                      }
                    },
                    {
                      "type": "bind",
                      "source": "/p/a$$b/config",
                      "target": "/p/a$$b/config",
                      "read_only": true,
                      "bind": {
                        "create_host_path": false
                      }
                    },
                    {
                      "type": "bind",
                      "source": "/p/.pen",
                      "target": "/p/.pen",
                      "read_only": true,
                      "bind": {
                        "create_host_path": false
                      }
                    },
                    {
                      "type": "volume",
                      "source": "tmp",
                      "target": "/tmp",
                      "volume": {
                        "nocopy": true
                      }
                    },
                    {
                      "type": "volume",
                      "source": "var-tmp",
                      "target": "/var/tmp",
                      "volume": {
                        "nocopy": true
                      }
                    }
                  ]
                },
                "dind": {
                  "container_name": "x-dind",
                  "networks": {
                    "sandbox": {
                      "aliases": [
                        "dind-0011aabb"
                      ]
                    }
                  },
                  "volumes": [
                    {
                      "type": "bind",
                      "source": "/p/.git",
                      "target": "/p/.git",
                      "read_only": false,
                      "bind": {
                        "create_host_path": false
                      }
                    },
                    {
                      "type": "bind",
                      "source": "/p/a$$b/config",
                      "target": "/p/a$$b/config",
                      "read_only": true,
                      "bind": {
                        "create_host_path": false
                      }
                    },
                    {
                      "type": "bind",
                      "source": "/p/.pen",
                      "target": "/p/.pen",
                      "read_only": true,
                      "bind": {
                        "create_host_path": false
                      }
                    },
                    {
                      "type": "volume",
                      "source": "tmp",
                      "target": "/tmp",
                      "volume": {
                        "nocopy": true
                      }
                    },
                    {
                      "type": "volume",
                      "source": "var-tmp",
                      "target": "/var/tmp",
                      "volume": {
                        "nocopy": true
                      }
                    }
                  ]
                }
              },
              "volumes": {
                "tmp": {
                  "driver": "local",
                  "driver_opts": {
                    "type": "tmpfs",
                    "device": "tmpfs",
                    "o": "size=4g,mode=1777,nosuid,nodev,exec"
                  }
                },
                "var-tmp": {
                  "driver": "local",
                  "driver_opts": {
                    "type": "tmpfs",
                    "device": "tmpfs",
                    "o": "size=1g,mode=1777,nosuid,nodev,exec"
                  }
                }
              }
            }
            """;
        Assert.Equal(expected + "\n", SessionCompose.GenerateOverride(
            [new("/p/.git", false), new("/p/a$b/config", true, Verify: true), new("/p/.pen", true)],
            readOnlyRoot: true, dind: new("x-dind", "dind-0011aabb"), ports: null, files: ProxyTestFiles.NoFilter));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APlainSessionsAgentHasTmpfsTempDirsOfItsOwn(bool readOnlyRoot)
    {
        var root = System.Text.Json.JsonDocument.Parse(SessionCompose.GenerateOverride([new("/p/.pen", true)],
            readOnlyRoot: readOnlyRoot, dind: null, ports: null, files: ProxyTestFiles.NoFilter)).RootElement;
        var agent = root.GetProperty("services").GetProperty("agent");
        Assert.Equal(["/tmp:exec,mode=1777,size=4g", "/var/tmp:exec,mode=1777,size=1g"],
            agent.GetProperty("tmpfs").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["bind"],
            agent.GetProperty("volumes").EnumerateArray().Select(v => v.GetProperty("type").GetString()));
        Assert.False(root.TryGetProperty("volumes", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADockerSessionsAgentSharesItsTempDirsWithDind_AsTmpfsVolumes(bool readOnlyRoot)
    {
        var root = System.Text.Json.JsonDocument.Parse(SessionCompose.GenerateOverride([new("/p/.pen", true)],
            readOnlyRoot: readOnlyRoot, dind: new("x-dind", "dind-0011aabb"), ports: null,
            files: ProxyTestFiles.NoFilter)).RootElement;
        var services = root.GetProperty("services");
        Assert.False(services.GetProperty("agent").TryGetProperty("tmpfs", out _));
        foreach (var service in new[] { services.GetProperty("agent"), services.GetProperty("dind") })
        {
            var temp = service.GetProperty("volumes").EnumerateArray()
                .Where(v => v.GetProperty("type").GetString() == "volume")
                .Select(v => $"{v.GetProperty("source").GetString()}>{v.GetProperty("target").GetString()}:" +
                    $"nocopy={v.GetProperty("volume").GetProperty("nocopy").GetBoolean()}");
            Assert.Equal(["tmp>/tmp:nocopy=True", "var-tmp>/var/tmp:nocopy=True"], temp);
        }
        var volumes = root.GetProperty("volumes");
        Assert.Equal(["tmp", "var-tmp"], volumes.EnumerateObject().Select(volume => volume.Name));
        foreach (var (name, size) in new[] { ("tmp", "4g"), ("var-tmp", "1g") })
        {
            var volume = volumes.GetProperty(name);
            Assert.Equal("local", volume.GetProperty("driver").GetString());
            var options = volume.GetProperty("driver_opts");
            Assert.Equal("tmpfs", options.GetProperty("type").GetString());
            Assert.Equal("tmpfs", options.GetProperty("device").GetString());
            Assert.Equal($"size={size},mode=1777,nosuid,nodev,exec", options.GetProperty("o").GetString());
        }
    }

    /// <summary>
    /// PEN_DOCKER_SHARED names ${PROJECT_DIR} for compose to fill in, so it's the one string whose $ isn't doubled.
    /// </summary>
    [Fact]
    public void PenDockerSharedLeavesProjectDirToCompose_WhileOtherDollarsAreDoubled()
    {
        var json = SessionCompose.GenerateOverride([new("/p/a$b/.pen", true)], readOnlyRoot: false,
            dind: new("x-dind", "dind-0011aabb"), ports: new([80], "x$-ports", "x$-agent"),
            files: ProxyTestFiles.NoFilter);
        var services = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("services");

        Assert.Equal("${PROJECT_DIR}:/tmp:/var/tmp",
            services.GetProperty("agent").GetProperty("environment").GetProperty("PEN_DOCKER_SHARED").GetString());
        Assert.Equal("/p/a$$b/.pen",
            services.GetProperty("agent").GetProperty("volumes")[0].GetProperty("source").GetString());
        Assert.Contains("TCP:x$$-agent:80", services.GetProperty("ports").GetProperty("command")[2].GetString(),
            StringComparison.Ordinal);
        Assert.Equal(1, json.Split("${PROJECT_DIR}").Length - 1);
    }

    [Fact]
    public void AMountWithASourceMountsItAtItsPathAndEscapesDollarsInBoth()
    {
        Mount[] mounts = [new("/p/a$b/.env", true, Source: "/run/s$1/masks/replace-0"), new("/p/.pen", true)];
        var s = Services(SessionCompose.GenerateOverride(
            mounts, readOnlyRoot: false, dind: new("x-dind", "dind-0011aabb"), ports: null,
            files: ProxyTestFiles.NoFilter));
        foreach (var service in new[] { s.GetProperty("agent"), s.GetProperty("dind") })
        {
            var volumes = service.GetProperty("volumes").EnumerateArray().ToList();
            Assert.Equal("/run/s$$1/masks/replace-0", volumes[0].GetProperty("source").GetString());
            Assert.Equal("/p/a$$b/.env", volumes[0].GetProperty("target").GetString());
            Assert.True(volumes[0].GetProperty("read_only").GetBoolean());
            Assert.False(volumes[0].GetProperty("bind").GetProperty("create_host_path").GetBoolean());
            Assert.Equal("/p/.pen", volumes[1].GetProperty("source").GetString());
            Assert.Equal("/p/.pen", volumes[1].GetProperty("target").GetString());
        }
    }

    [Fact]
    public void ADockerSessionWithPortsWaitsForBoth()
    {
        var agent = Services(SessionCompose.GenerateOverride(
            [], readOnlyRoot: false, dind: new("x-dind", "dind-0011aabb"), ports: new([80], "x-ports", "x-agent"),
            files: ProxyTestFiles.NoFilter)).GetProperty("agent");
        var deps = agent.GetProperty("depends_on");
        Assert.Equal("service_healthy", deps.GetProperty("dind").GetProperty("condition").GetString());
        Assert.Equal("service_started", deps.GetProperty("ports").GetProperty("condition").GetString());
        Assert.Equal("tcp://dind-0011aabb:2375", agent.GetProperty("environment").GetProperty("DOCKER_HOST").GetString());
    }

    /// <summary>
    /// The agent reaches its dind by the alias, past the proxy, since the Docker client would send the API calls
    /// through it; the alias keys the daemon's proxy in the shared ~/.docker/config.json.
    /// </summary>
    [Fact]
    public void ADockerSessionsAgentReachesItsDindByItsAlias_PastTheProxy()
    {
        var s = Services(SessionCompose.GenerateOverride([], readOnlyRoot: false,
            dind: new("x-dind", "dind-89abcdef"), ports: null, files: ProxyTestFiles.NoFilter));

        var environment = s.GetProperty("agent").GetProperty("environment");
        Assert.Equal("tcp://dind-89abcdef:2375", environment.GetProperty("DOCKER_HOST").GetString());
        Assert.Equal("localhost,127.0.0.1,proxy,dind,dind-89abcdef", environment.GetProperty("NO_PROXY").GetString());
        Assert.Equal("localhost,127.0.0.1,proxy,dind,dind-89abcdef", environment.GetProperty("no_proxy").GetString());
        var networks = s.GetProperty("dind").GetProperty("networks");
        Assert.Equal(["sandbox"], networks.EnumerateObject().Select(network => network.Name));
        Assert.Equal(["dind-89abcdef"],
            networks.GetProperty("sandbox").GetProperty("aliases").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void TheAgentsNoProxyInADockerSessionStartsWithComposeYamls()
    {
        var compose = Embedded.ReadText("compose.yaml");
        Assert.Contains($"\n  NO_PROXY: {SessionCompose.NoProxy}\n", compose, StringComparison.Ordinal);
        Assert.Contains($"\n  no_proxy: {SessionCompose.NoProxy}\n", compose, StringComparison.Ordinal);
    }

    [Fact]
    public void ComposeYamlMountsRunPenOnTheAgentOnly()
    {
        var compose = Embedded.ReadText("compose.yaml");
        var agent = compose.IndexOf("\n  agent:\n", StringComparison.Ordinal);
        var proxy = compose.IndexOf("\n  proxy:\n", StringComparison.Ordinal);
        Assert.True(agent >= 0 && proxy > agent, "compose.yaml has the agent service, then the proxy");
        Assert.Contains("- type: tmpfs\n        target: /run/pen\n", compose[agent..proxy], StringComparison.Ordinal);
        Assert.Equal(2, compose.Split("target: /run/pen").Length);
    }

    [Fact]
    public void ComposeYamlTurnsDockersInitOffOnTheAgent()
    {
        // A daemon's default-init would make the entrypoint PID 1's child, and a session's start PID 1 only.
        var compose = Embedded.ReadText("compose.yaml");
        var agent = compose.IndexOf("\n  agent:\n", StringComparison.Ordinal);
        var proxy = compose.IndexOf("\n  proxy:\n", StringComparison.Ordinal);
        Assert.True(agent >= 0 && proxy > agent, "compose.yaml has the agent service, then the proxy");
        Assert.Contains("\n    init: false\n", compose[agent..proxy], StringComparison.Ordinal);
    }

    [Fact]
    public void ComposeYamlNamesTheDindVolumeFromPenDindVolume()
    {
        Assert.Contains("name: ${PEN_DIND_VOLUME:?", Embedded.ReadText("compose.yaml"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheJavaToolExemptsEachDirsDindHostFromTheProxy()
    {
        var properties = Embedded.ReadText("tools/java/net.properties");
        Assert.Contains("http.nonProxyHosts=localhost|127.*|[::1]|proxy|dind|dind-*\n", properties,
            StringComparison.Ordinal);
        Assert.Contains("cat /pen-recipe/net.properties >>\"$props\"\n", Embedded.ReadText("tools/java/install.sh"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ADindsAliasAndHostAreItsDirs()
    {
        var dind = new DindService("x-dind", DindService.GetAlias("/p"));
        Assert.Equal($"dind-{Project.HashPath("/p")}", dind.Alias);
        Assert.Equal($"tcp://dind-{Project.HashPath("/p")}:2375", dind.Host);
        Assert.NotEqual(dind.Alias, DindService.GetAlias("/p/wt"));
    }
}

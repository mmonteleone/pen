namespace Pen.IntegrationTests;

/// <summary>What keeps an agent that shares the proxy container's PID namespace, and its user, from the control
/// socket and from pen-proxy's memory and environment: every process in the proxy container is non-dumpable from its
/// execve on, since its program is execute-only and the container can't read past that; start.sh refuses a container
/// that could; and pen-proxy's own prctl backs that up.</summary>
/// <remarks>The image is the one the pen under test runs (<see cref="ProxyContainers.Image"/>).</remarks>
public sealed class ProxyControlIsolationTests
{
    private const int UsageExitCode = 64;

    private const int Bridges = 5;

    private const string StatusRequest = "{\"type\":\"status\"}\n";

    /// <summary>The agent: a busybox sh loop that opens <c>/proc/&lt;pid&gt;/root</c> of every process it sees, over
    /// and over, until /tmp/stop appears. A process whose root isn't its own is another container's, so each such
    /// open prints "grabbed", then, a few seconds on, whether the control socket could be reached through it.
    /// Opens of its own processes show the loop works. A failed open is retried, since a process may be dumpable for
    /// a moment after its execve.</summary>
    private const string Grabber = """
        exec 2>/dev/null
        seen=' ' own=0 passes=0
        echo started
        while [ ! -e /tmp/stop ]; do
          passes=$((passes + 1))
          for d in /proc/[1-9]*; do
            p=${d#/proc/}
            case $seen in *" $p "*) continue ;; esac
            command exec 3<"$d/root" || continue
            seen="$seen$p "
            if [ /proc/self/fd/3 -ef / ]; then own=$((own + 1)); exec 3<&-; continue; fi
            echo "grabbed $p $(/bin/busybox cat "$d/comm")"
            (
              /bin/busybox sleep 3
              if [ -S /proc/self/fd/3/run/pen-proxy/control.sock ]; then echo "reached the socket through $p"; fi
            ) &
            exec 3<&-
          done
        done
        wait
        echo "done: $own own, $passes passes"
        """;

    [Theory(DisplayName = "an agent of the proxy's user, in its PID namespace, opens none of its processes' roots")]
    [InlineData("1234:5678")]
    [InlineData("0:0")]
    public void ASameUserAgentCantOpenTheProxysProcesses(string user)
    {
        var (uid, gid) = (user.Split(':')[0], user.Split(':')[1]);
        var agent = ProxyContainers.CreateName("agent");
        var proxy = ProxyContainers.CreateName("proxy");
        try
        {
            Docker.ReadLines(
                "run", "-d", "--name", agent, "-u", user, "--tmpfs", "/tmp:mode=1777", "--entrypoint", "/bin/busybox",
                ProxyContainers.Image, "sh", "-c", Grabber);
            var grabbing = Polling.WaitUntil(
                () => Docker.Run("logs", agent).Stdout.Contains("started\n", StringComparison.Ordinal),
                ProxyContainers.StartTimeout);
            Assert.True(grabbing, $"the grabber didn't start; {Docker.Run("logs", agent).Describe()}");

            ProxyContainers.Start(
                proxy, user, "control", "{\"Features\":[\"control\"]}\n",
                [
                    .. ProxyContainers.Capabilities, "--pid", $"container:{agent}",
                    "--tmpfs", $"/run/pen-proxy:mode=0700,uid={uid},gid={gid}",
                ]);
            var status = new CommandResult(-1, "", "", "");
            var ready = Polling.WaitUntil(
                () => (status = ProxyContainers.Converse(proxy, user, StatusRequest)).Stdout.Contains(
                    "\"ready\":true", StringComparison.Ordinal),
                ProxyContainers.StartTimeout);
            Assert.True(ready, $"pen-proxy didn't get ready; {status.Describe()}\n{Docker.Run("logs", proxy).Output}");
            for (var bridge = 0; bridge < Bridges; bridge++)
            {
                var conversation = ProxyContainers.Converse(proxy, user, StatusRequest);
                Assert.True(conversation.ExitCode == 0, $"bridge {bridge} failed; {conversation.Describe()}");
            }

            Docker.ReadLines("exec", agent, "/bin/busybox", "touch", "/tmp/stop");
            var stopped = ProxyContainers.WaitForExit(agent);
            var log = Docker.Run("logs", agent).Stdout;
            Assert.True(stopped, $"the grabber didn't stop:\n{log}");
            var worked = log.Contains("done: ", StringComparison.Ordinal)
                && !log.Contains("done: 0 own", StringComparison.Ordinal);
            Assert.True(worked, $"the grabber couldn't open even its own processes' roots:\n{log}");
            Assert.False(log.Contains("grabbed", StringComparison.Ordinal), $"it opened the proxy's:\n{log}");
        }
        finally
        {
            Docker.RemoveContainers([proxy, agent]);
        }
    }

    [Theory(DisplayName = "start.sh refuses a container that holds CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH")]
    [InlineData("DAC_OVERRIDE")]
    [InlineData("DAC_READ_SEARCH")]
    [InlineData(null)]
    public void RefusesAContainerThatCanReadPastFileModes(string? capability)
    {
        // Null: Docker's default capabilities, which include CAP_DAC_OVERRIDE.
        string[] capabilities = capability is null ? [] : [.. ProxyContainers.Capabilities, $"--cap-add={capability}"];
        var container = ProxyContainers.CreateName("proxy");
        ProxyContainers.Start(container, "1234:5678", "", "{}\n", capabilities);
        try
        {
            var exited = ProxyContainers.WaitForExit(container);
            var logs = Docker.Run("logs", container);
            Assert.True(exited, $"{container} is still running; {logs.Describe()}");
            var exitCode = Docker.ReadLines("inspect", "--format", "{{.State.ExitCode}}", container).Single();
            Assert.True(exitCode == $"{UsageExitCode}", $"exit code {exitCode}; {logs.Describe()}");
            IntegrationAssert.StderrContains(
                logs, "pen-proxy start: the container has CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH");
        }
        finally
        {
            Docker.RemoveContainers([container]);
        }
    }

    /// <summary>The sysctl is the host's and a container can't change it, so this checks start.sh against whatever
    /// the host has: it starts on 0 or 2 and refuses anything else.</summary>
    [Fact(DisplayName = "the proxy starts only on a host whose fs.suid_dumpable is 0 or 2")]
    public void StartsOnlyWhereSuidDumpableIsZeroOrTwo()
    {
        var value = Docker.ReadLines(
            "run", "--rm", "--entrypoint", "/bin/busybox", ProxyContainers.Image,
            "cat", "/proc/sys/fs/suid_dumpable").Single().Trim();
        var container = ProxyContainers.CreateName("proxy");
        ProxyContainers.Start(container, "1234:5678", "", "{}\n", ProxyContainers.Capabilities);
        try
        {
            if (value is "0" or "2")
            {
                Thread.Sleep(TimeSpan.FromSeconds(2));
                var state = Docker.ReadLines("inspect", "--format", "{{.State.Running}}", container).Single();
                var logs = Docker.Run("logs", container).Describe();
                Assert.True(state == "true", $"fs.suid_dumpable is {value}; {logs}");
                return;
            }

            Assert.True(ProxyContainers.WaitForExit(container));
            IntegrationAssert.StderrContains(Docker.Run("logs", container), "fs.suid_dumpable is " + value);
        }
        finally
        {
            Docker.RemoveContainers([container]);
        }
    }

    [Fact(DisplayName = "the programs in the proxy image are execute-only")]
    public void TheProgramsAreExecuteOnly()
    {
        var modes = Docker.Run(
            "run", "--rm", "--entrypoint", "/bin/busybox", ProxyContainers.Image,
            "stat", "-c", "%a %n", "/bin/busybox", "/bin/setpriv", "/usr/local/bin/pen-mount",
            "/usr/local/bin/pen-proxy");

        string[] expected =
        [
            "111 /bin/busybox", "111 /bin/setpriv", "111 /usr/local/bin/pen-mount", "111 /usr/local/bin/pen-proxy",
        ];
        Assert.True(modes.ExitCode == 0, modes.Describe());
        Assert.Equal(expected, modes.StdoutLines);
    }

    /// <summary>Runs pen-proxy straight from docker, skipping start.sh, with Docker's default capabilities: Linux then
    /// leaves it dumpable at execve, so only its own prctl makes it non-dumpable.</summary>
    [Fact(DisplayName = "pen-proxy makes itself non-dumpable where Linux would leave it dumpable, and says so")]
    public void TheServerMakesItselfNonDumpable()
    {
        const string User = "1234:5678";
        var container = ProxyContainers.CreateName("proxy");
        ProxyContainers.Start(
            container, User, "control", "{\"Features\":[\"control\"]}\n",
            [
                "--entrypoint", "/usr/local/bin/pen-proxy", "-u", User,
                "--tmpfs", "/run/pen-proxy:mode=0700,uid=1234,gid=5678",
            ]);
        try
        {
            var status = new CommandResult(-1, "", "", "");
            var ready = Polling.WaitUntil(
                () => (status = ProxyContainers.Converse(container, User, StatusRequest)).Stdout.Contains(
                    "\"ready\":true", StringComparison.Ordinal),
                ProxyContainers.StartTimeout);
            Assert.True(
                ready, $"pen-proxy didn't get ready; {status.Describe()}\n{Docker.Run("logs", container).Output}");

            Assert.Contains("\"dumpable\":false", status.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            Docker.RemoveContainers([container]);
        }
    }
}

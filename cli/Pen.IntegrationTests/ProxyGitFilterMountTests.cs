using System.Text.Json;
using Pen.TestSupport;

namespace Pen.IntegrationTests;

/// <summary>Pen's proxy image mounting the git filter into another container's mount namespace and serving it: the
/// descriptor start.sh opens and pen-mount mounts, handed to pen-proxy as the host user with no privileges; a crashed
/// pen-proxy brought back by Docker and mounted again while the target runs on; and the mounts it refuses.</summary>
/// <remarks>
/// Each test makes its own target, as a session's agent would be: a container running a readable busybox (so, like
/// the agent, it's dumpable) as the session's user with no capabilities, its project bound at the same path as on the
/// host, and an empty read-only directory over the project's <c>.git</c>, the fail-closed mount the filter goes over.
/// The project is a scratch repository. The image is the one the pen under test runs
/// (<see cref="ProxyContainers.Image"/>).
/// </remarks>
public sealed class ProxyGitFilterMountTests
{
    private const int UsageExitCode = 64;

    /// <summary>FUSE's file system type, as statfs reports it.</summary>
    private const string FuseType = "65735546";

    private const string StatusRequest = "{\"type\":\"status\"}\n";

    private static string User => $"{IntegrationEnvironment.AgentUid}:{IntegrationEnvironment.AgentGid}";

    [Fact(DisplayName = "pen-proxy serves the export mounted in the target's namespace, as the user, unprivileged")]
    public void ServesTheExportInTheTargetsNamespace()
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        scene.StartProxy(scene.GitDir);
        var status = scene.WaitUntilReady();

        Assert.Contains("\"dumpable\":false", status, StringComparison.Ordinal);
        Assert.Contains("\"git-filter\"", status, StringComparison.Ordinal);
        var mounts = scene.FilterMounts();
        Assert.True(mounts.Count == 1, $"filter mounts at {scene.GitDir}:\n{string.Join('\n', mounts)}");
        Assert.Contains(" rw,nosuid,nodev,", mounts[0], StringComparison.Ordinal);

        var head = scene.InAgent($"cat {scene.GitDir}/HEAD && stat -f -c %t {scene.GitDir}/HEAD");
        Assert.True(head.ExitCode == 0, head.Describe());
        Assert.Equal(["ref: refs/heads/main", FuseType], head.StdoutLines);

        const string Commit = "0123456789abcdef0123456789abcdef01234567";
        var written = scene.InAgent($"echo {Commit} > {scene.GitDir}/refs/heads/topic");
        Assert.True(written.ExitCode == 0, written.Describe());
        var topic = Path.Combine(scene.GitDir, "refs", "heads", "topic");
        Assert.Equal(Commit + "\n", File.ReadAllText(topic));
        Assert.Equal($"{IntegrationEnvironment.HostUid}", OwnerOf(topic));

        var refused = scene.InAgent($"touch {scene.GitDir}/hooks/post-checkout");
        Assert.True(refused.ExitCode != 0, $"a hook was written through the filter; {refused.Describe()}");
        Assert.Contains("Permission denied", refused.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(scene.GitDir, "hooks", "post-checkout")));

        var pid = scene.ProxyPid();
        var proc = scene.InAgent($"cat /proc/{pid}/status");
        Assert.True(proc.ExitCode == 0, proc.Describe());
        var (uid, gid) = (User.Split(':')[0], User.Split(':')[1]);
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
        var missing = expected.Where(line => !proc.StdoutLines.Contains(line)).ToList();
        Assert.True(missing.Count == 0, $"no line \"{string.Join("\", \"", missing)}\" in:\n{proc.Stdout}");

        // The target runs as pen-proxy's user, so only pen-proxy's non-dumpability keeps it out.
        foreach (var command in new[] { "cat environ", "cat mem", "ls root/", "ls fd/" })
        {
            var opened = scene.InAgent($"cd /proc/{pid} && {command} > /dev/null");
            Assert.True(
                opened.ExitCode != 0 && opened.Output.Contains("Permission denied", StringComparison.Ordinal),
                $"the target got past \"{command}\" in /proc/{pid}; {opened.Describe()}");
        }
    }

    [Fact(DisplayName = "pen-mount reaches an export in a project only its owner, the target's user, can search")]
    public void MountsInAProjectOnlyItsOwnerCanSearch()
    {
        using var scene = new Scene();
        // A project of mode 0700, as a umask of 077 makes them: root without CAP_DAC_READ_SEARCH can't search it.
        // Only Linux Docker hosts catch a broken fallback: on macOS (OrbStack) root can search a 0700 shared directory.
        File.SetUnixFileMode(scene.Project, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        scene.StartAgent(scene.Project);
        scene.StartProxy(scene.GitDir);
        scene.WaitUntilReady();

        Assert.Single(scene.FilterMounts());
        var head = scene.InAgent($"cat {scene.GitDir}/HEAD");
        Assert.Equal("ref: refs/heads/main", head.RequireSuccess().CapturedStdout);
    }

    [Fact(DisplayName = "a killed pen-proxy comes back and mounts again while the target runs, never showing .git")]
    public void ARestartMountsAgainWhileTheTargetRuns()
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        scene.StartProxy(scene.GitDir, restart: true);
        scene.WaitUntilReady();

        // What a process in the target sees at the git dir, as fast as it can look: the filter's type, or an error.
        var watcher = Docker.Run(
            "exec", "-d", scene.Agent, "sh", "-c",
            $"while [ ! -e /tmp/stop ]; do stat -f -c %t {scene.GitDir}/HEAD >> /tmp/seen 2>&1; done");
        Assert.True(watcher.ExitCode == 0, watcher.Describe());
        Thread.Sleep(TimeSpan.FromMilliseconds(500));
        var killed = scene.InAgent($"kill -9 {scene.ProxyPid()}");
        Assert.True(killed.ExitCode == 0, killed.Describe());

        var restarted = Polling.WaitUntil(
            () => Docker.Run("inspect", "--format", "{{.RestartCount}}", scene.Proxy).Stdout.Trim() is not ("0" or ""),
            ProxyContainers.StartTimeout);
        Assert.True(restarted, $"Docker didn't restart the proxy; {Docker.Run("logs", scene.Proxy).Output}");
        scene.WaitUntilReady();
        Thread.Sleep(TimeSpan.FromMilliseconds(500));
        scene.InAgent("touch /tmp/stop").RequireSuccess();
        Thread.Sleep(TimeSpan.FromMilliseconds(500));

        var seen = scene.InAgent("cat /tmp/seen").RequireSuccess().StdoutLines;
        var logs = Docker.Run("logs", scene.Proxy).Output;
        var outages = seen.Count(IsOutage);
        var empties = seen.Count(IsEmpty);
        var others = seen.Where(line => line != FuseType && !IsOutage(line) && !IsEmpty(line)).Distinct().ToList();
        var summary = $"{seen.Count} looks: {seen.Count(line => line == FuseType)} served, {outages} outages, " +
            $"{empties} empty, other: {string.Join(" | ", others)}\n{logs}";
        Assert.True(outages > 0, $"the target never saw the filter go; {summary}");
        Assert.True(others.Count == 0, $"the target saw something other than the filter; {summary}");
        // Replaced in place (Linux 6.5 and later), the dead mount gives way to the new one with nothing between. A
        // kernel without that detaches it first, and the fail-closed mount shows for the moment between.
        if (logs.Contains("replaced the dead git filter mount", StringComparison.Ordinal))
            Assert.True(empties == 0, $"the target saw the fail-closed mount; {summary}");
        else
            Assert.Contains("detached the dead git filter mount", logs, StringComparison.Ordinal);

        Assert.Single(scene.FilterMounts());
        var head = scene.InAgent($"cat {scene.GitDir}/HEAD");
        Assert.Equal("ref: refs/heads/main", head.RequireSuccess().CapturedStdout);
        Assert.Equal("true", Docker.ReadLines("inspect", "--format", "{{.State.Running}}", scene.Agent).Single());
    }

    [Theory(DisplayName = "pen-proxy check refuses a mount target that isn't the export, before anything is mounted")]
    [InlineData("")]
    [InlineData("/objects")]
    [InlineData("/../.git")]
    public void RefusesAMountTargetOutsideTheExports(string suffix)
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        var mount = suffix.Length == 0 ? scene.Project : scene.GitDir + suffix;
        scene.StartProxy(mount);

        var logs = scene.WaitForExit(1);
        Assert.Contains($"the mount target {mount} isn't one of the exports", logs, StringComparison.Ordinal);
        Assert.Empty(scene.FilterMounts());
    }

    [Theory(DisplayName = "pen-mount refuses a mount target with a symlink on its way in the target")]
    [InlineData(false)]
    [InlineData(true)]
    public void RefusesASymlinkedMountTarget(bool onTheWay)
    {
        using var scene = new Scene();
        // pen-proxy's side: the export is a real git dir. The target's side of the same path has a symlink.
        var nested = Git.Repo(Path.Combine(scene.Project, "nested"));
        var export = Path.Combine(nested, ".git");
        var targetTree = Directory.CreateDirectory(Path.Combine(scene.Root, "target-tree")).FullName;
        if (onTheWay)
        {
            Directory.CreateDirectory(Path.Combine(targetTree, "real", ".git"));
            File.CreateSymbolicLink(Path.Combine(targetTree, "nested"), "real");
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(targetTree, "nested", "elsewhere"));
            File.CreateSymbolicLink(Path.Combine(targetTree, "nested", ".git"), "elsewhere");
        }
        scene.StartAgent(targetTree);
        scene.StartProxy(export, exportRoot: export);

        var logs = scene.WaitForExit(1);
        Assert.Contains($"pen-mount: {export} has a symlink on its way in the target", logs, StringComparison.Ordinal);
        Assert.Empty(scene.FilterMounts());
    }

    [Fact(DisplayName = "pen-mount refuses to mount again where a directory above the export was moved and remade")]
    public void RefusesAMountTargetMovedFromUnderItsMounts()
    {
        using var scene = new Scene();
        var nested = Git.Repo(Path.Combine(scene.Project, "nested"));
        var export = Path.Combine(nested, ".git");
        scene.StartAgent(scene.Project, failClosed: export);
        scene.StartProxy(export, exportRoot: export);
        scene.WaitUntilReady();

        // The agent can't mount, but it can move the plain directory above the export, which takes the fail-closed
        // mount and the filter with it, and make a plain .git where they were. pen-proxy's check finds a directory
        // at the export's root, so only pen-mount stands between that directory and the filter.
        var moved = scene.InAgent($"cd {scene.Project} && mv nested moved && mkdir -p nested/.git");
        Assert.True(moved.ExitCode == 0, moved.Describe());
        scene.InAgent($"kill -9 {scene.ProxyPid()}").RequireSuccess();
        Assert.True(ProxyContainers.WaitForExit(scene.Proxy), Docker.Run("logs", scene.Proxy).Output);
        Docker.ReadLines("start", scene.Proxy);

        var logs = scene.WaitForExit(1);
        Assert.Contains(
            $"pen-mount: {export} isn't where a file system is mounted in the target", logs, StringComparison.Ordinal);
        var mounts = scene.FilterMounts();
        Assert.True(
            mounts.Count == 1 && mounts[0].Contains($" {scene.Project}/moved/.git ", StringComparison.Ordinal),
            $"filter mounts:\n{string.Join('\n', mounts)}");
        var seen = scene.InAgent($"ls -A {export}");
        Assert.Equal("", seen.RequireSuccess().CapturedStdout);
    }

    [Fact(DisplayName = "pen-mount refuses to mount over a git filter that still answers")]
    public void TheHelperRefusesToMountOverALiveFilter()
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        scene.StartProxy(scene.GitDir);
        scene.WaitUntilReady();

        var second = Docker.Run(
        [
            "run", "--rm", .. ProxyContainers.Capabilities, "--cap-add=SYS_ADMIN", "--cap-add=SYS_CHROOT",
            "--device", "/dev/fuse", "--security-opt", "apparmor=unconfined", "--pid", $"container:{scene.Agent}",
            "--network", "none", "--entrypoint", "/bin/busybox", ProxyContainers.Image,
            "sh", "-c", $"exec 3<>/dev/fuse; /usr/local/bin/pen-mount 1 3 {scene.GitDir}",
        ]);

        Assert.True(second.ExitCode == 1, second.Describe());
        Assert.Contains(
            $"pen-mount: a git filter that still answers is mounted at {scene.GitDir}", second.Stderr,
            StringComparison.Ordinal);
        Assert.Single(scene.FilterMounts());
        var head = scene.InAgent($"cat {scene.GitDir}/HEAD");
        Assert.Equal("ref: refs/heads/main", head.RequireSuccess().CapturedStdout);
    }

    [Theory(DisplayName = "start.sh refuses a container without /dev/fuse as a character device")]
    [InlineData(false)]
    [InlineData(true)]
    public void RefusesAMissingOrFakeFuseDevice(bool regularFile)
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        string[] device = [];
        if (regularFile)
        {
            var fake = Path.Combine(scene.Root, "fuse");
            File.WriteAllText(fake, "");
            device = ["--mount", $"type=bind,source={fake},target=/dev/fuse"];
        }
        scene.StartProxy(scene.GitDir, device: device);

        var logs = scene.WaitForExit(UsageExitCode);
        Assert.Contains("pen-proxy start: /dev/fuse isn't a character device", logs, StringComparison.Ordinal);
        Assert.Empty(scene.FilterMounts());
    }

    [Fact(DisplayName = "pen-mount refuses a descriptor that isn't /dev/fuse")]
    public void TheHelperRefusesADescriptorThatIsntTheFuseDevice()
    {
        var result = Docker.Run(
        [
            "run", "--rm", .. ProxyContainers.Capabilities, "--cap-add=SYS_ADMIN", "--cap-add=SYS_CHROOT",
            "--tmpfs", "/tmp", "--entrypoint", "/bin/busybox", ProxyContainers.Image,
            "sh", "-c", "exec 3<>/tmp/fuse; /usr/local/bin/pen-mount 1 3 /tmp",
        ]);

        Assert.True(result.ExitCode == 1, result.Describe());
        Assert.Contains("pen-mount: descriptor 3 isn't /dev/fuse", result.Stderr, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "the proxy ends with its target and stays ended")]
    public void TheProxyEndsWithItsTarget()
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        scene.StartProxy(scene.GitDir, restart: true);
        scene.WaitUntilReady();

        Docker.RemoveContainers([scene.Agent]);

        Assert.True(ProxyContainers.WaitForExit(scene.Proxy), Docker.Run("logs", scene.Proxy).Output);
        Thread.Sleep(TimeSpan.FromSeconds(3));
        Assert.Equal("exited", Docker.ReadLines("inspect", "--format", "{{.State.Status}}", scene.Proxy).Single());
    }

    /// <summary>Tells whether a look at the git dir found the filter gone: its server dead, or a request cut off.
    /// </summary>
    private static bool IsOutage(string seen) =>
        seen.Contains("not connected", StringComparison.OrdinalIgnoreCase)
        || seen.Contains("aborted", StringComparison.OrdinalIgnoreCase);

    /// <summary>Tells whether a look at the git dir found the fail-closed mount: nothing there.</summary>
    private static bool IsEmpty(string seen) => seen.Contains("No such file", StringComparison.Ordinal);

    /// <summary>Reads a host file's owner, as its user ID.</summary>
    private static string OwnerOf(string path) =>
        new HostCommand("stat", OperatingSystem.IsMacOS() ? ["-f", "%u", path] : ["-c", "%u", path])
            .Run().RequireSuccess().CapturedStdout;

    /// <summary>A scratch project, and the target and proxy containers a test runs over it.</summary>
    private sealed class Scene : IDisposable
    {
        /// <summary>The busybox applets the target's shell scripts use, linked to its readable busybox.</summary>
        private static readonly string[] Applets =
            ["sh", "cat", "echo", "grep", "kill", "ls", "mkdir", "mv", "stat", "touch", "sleep"];

        public Scene()
        {
            var parent = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
            Root = Directory.CreateDirectory(Path.Combine(parent, $"pen-it-gitfilter-{Guid.NewGuid():N}"[..28]))
                .FullName;
            Project = Git.Repo(Path.Combine(Root, "project"));
            GitDir = Path.Combine(Project, ".git");
            Directory.CreateDirectory(Path.Combine(GitDir, "hooks"));
            Empty = Directory.CreateDirectory(Path.Combine(Root, "empty")).FullName;
            Bin = Directory.CreateDirectory(Path.Combine(Root, "bin")).FullName;
            CopyBusybox();
        }

        public string Root { get; }

        public string Project { get; }

        public string GitDir { get; }

        public string Empty { get; }

        public string Bin { get; }

        public string Agent { get; } = ProxyContainers.CreateName("agent");

        public string Proxy { get; } = ProxyContainers.CreateName("proxy");

        /// <summary>Starts the target with <paramref name="tree"/> at the project's path, and the empty read-only
        /// directory over <paramref name="failClosed"/>, or else over its <c>.git</c> when that's a directory.
        /// </summary>
        public void StartAgent(string tree, string? failClosed = null)
        {
            string[] failClosedMount = failClosed is not null || (Directory.Exists(Path.Combine(tree, ".git"))
                && new DirectoryInfo(Path.Combine(tree, ".git")).LinkTarget is null)
                ? ["--mount", $"type=bind,source={Empty},target={failClosed ?? GitDir},readonly"]
                : [];
            Docker.ReadLines(
            [
                "run", "-d", "--name", Agent, "-u", User, "--cap-drop=ALL", "--security-opt", "no-new-privileges",
                "--network", "none", "--tmpfs", "/tmp:mode=1777", "-e", "PATH=/agent",
                "--mount", $"type=bind,source={Bin},target=/agent,readonly",
                "--mount", $"type=bind,source={tree},target={Project}",
                .. failClosedMount,
                "--entrypoint", "/agent/busybox", ProxyContainers.Image, "sleep", "3600",
            ]);
        }

        /// <summary>Starts the proxy over the target, with the git filter and the control channel, mounting at
        /// <paramref name="mount"/> and exporting <paramref name="exportRoot"/> (the git dir unless given).</summary>
        public void StartProxy(
            string mount, string? exportRoot = null, bool restart = false, IReadOnlyList<string>? device = null)
        {
            var config = JsonSerializer.Serialize(new
            {
                Features = new[] { "control", "git-filter" },
                GitFilter = new { Exports = new[] { new { Root = exportRoot ?? GitDir } } },
            });
            var (uid, gid) = (User.Split(':')[0], User.Split(':')[1]);
            ProxyContainers.Start(
                Proxy, User, "control,git-filter", config,
                [
                    .. ProxyContainers.Capabilities, "--cap-add=SYS_ADMIN", "--cap-add=SYS_CHROOT",
                    .. device ?? ["--device", "/dev/fuse"],
                    "--security-opt", "apparmor=unconfined", "--security-opt", "no-new-privileges",
                    "--pid", $"container:{Agent}", "--network", "none",
                    "--restart", restart ? "on-failure" : "no",
                    "--tmpfs", $"/run/pen-proxy:mode=0700,uid={uid},gid={gid}",
                    "--mount", $"type=bind,source={Project},target={Project}",
                    "-e", "PEN_PROXY_TARGET=1", "-e", $"PEN_PROXY_MOUNT={mount}",
                ]);
        }

        /// <summary>Waits until pen-proxy reports ready over its control channel.</summary>
        /// <returns>The status reply.</returns>
        public string WaitUntilReady()
        {
            var status = new CommandResult(-1, "", "", "");
            var ready = Polling.WaitUntil(
                () => (status = ProxyContainers.Converse(Proxy, User, StatusRequest)).Stdout.Contains(
                    "\"ready\":true", StringComparison.Ordinal),
                ProxyContainers.StartTimeout);
            Assert.True(ready, $"pen-proxy didn't get ready; {status.Describe()}\n{Docker.Run("logs", Proxy).Output}");
            return status.Stdout;
        }

        /// <summary>Waits for the proxy to exit, and checks its exit code.</summary>
        /// <returns>Its logs.</returns>
        public string WaitForExit(int exitCode)
        {
            var exited = ProxyContainers.WaitForExit(Proxy);
            var logs = Docker.Run("logs", Proxy).Output;
            Assert.True(exited, $"{Proxy} is still running:\n{logs}");
            var code = Docker.ReadLines("inspect", "--format", "{{.State.ExitCode}}", Proxy).Single();
            Assert.True(code == $"{exitCode}", $"exit code {code}:\n{logs}");
            return logs;
        }

        /// <summary>Runs a busybox shell script in the target, as its user.</summary>
        public CommandResult InAgent(string script) => Docker.Run("exec", Agent, "sh", "-c", script);

        /// <summary>Lists the target's filter mounts, from its mount table.</summary>
        public IReadOnlyList<string> FilterMounts()
        {
            var table = InAgent("cat /proc/self/mountinfo").RequireSuccess();
            return [.. table.StdoutLines.Where(
                line => line.Contains(" - fuse.pen-git-filter ", StringComparison.Ordinal))];
        }

        /// <summary>Finds pen-proxy's PID in the target's PID namespace, which the proxy shares.</summary>
        public string ProxyPid()
        {
            var found = InAgent(
                "for d in /proc/[0-9]*; do " +
                "if [ \"$(cat $d/comm 2>/dev/null)\" = pen-proxy ]; then echo ${d#/proc/}; fi; done");
            return Assert.Single(found.RequireSuccess().StdoutLines, line => line.Length > 0);
        }

        public void Dispose()
        {
            Docker.RemoveContainers([Proxy, Agent]);
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>Copies the image's busybox out, readable, so the target is dumpable as an agent is; and links
        /// the applets the scripts use.</summary>
        private void CopyBusybox()
        {
            var copier = ProxyContainers.CreateName("copy");
            Docker.ReadLines("create", "--name", copier, ProxyContainers.Image);
            try
            {
                Docker.ReadLines("cp", $"{copier}:/bin/busybox", Path.Combine(Bin, "busybox"));
            }
            finally
            {
                Docker.RemoveContainers([copier]);
            }
            File.SetUnixFileMode(
                Path.Combine(Bin, "busybox"),
                UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            foreach (var applet in Applets)
                File.CreateSymbolicLink(Path.Combine(Bin, applet), "busybox");
        }
    }
}

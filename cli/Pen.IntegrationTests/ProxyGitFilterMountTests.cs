using System.Text.Json;
using Pen.TestSupport;

namespace Pen.IntegrationTests;

/// <summary>Pen's proxy image mounting the git filter into another container's mount namespace and serving it: the
/// descriptors start.sh opens and pen-mount mounts, one for each export, handed to pen-proxy as the host user with no
/// privileges; a crashed pen-proxy brought back by Docker and mounting every export again while the target runs on;
/// and the mounts it refuses.</summary>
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
        scene.StartProxy();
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

        // The target runs as pen-proxy's user, so only pen-proxy's non-dumpability keeps it out. Under rootless
        // Docker the target is root in the user namespace that owns pen-proxy's /proc entries, so it may list fd/,
        // but not read a link there or open a file through one.
        string[] probes = IntegrationEnvironment.IsRootless
            ? ["cat environ", "cat mem", "ls root/"]
            : ["cat environ", "cat mem", "ls root/", "ls fd/"];
        foreach (var command in probes)
        {
            var opened = scene.InAgent($"cd /proc/{pid} && {command} > /dev/null");
            Assert.True(
                opened.ExitCode != 0 && opened.Output.Contains("Permission denied", StringComparison.Ordinal),
                $"the target got past \"{command}\" in /proc/{pid}; {opened.Describe()}");
        }
        if (IntegrationEnvironment.IsRootless)
            AssertDescriptorLinksRefused(scene, pid);
    }

    /// <summary>Checks that the target, which can list pen-proxy's <c>fd/</c>, can neither read a link there nor
    /// open a file through one.</summary>
    private static void AssertDescriptorLinksRefused(Scene scene, string pid)
    {
        var listed = scene.InAgent($"ls /proc/{pid}/fd/");
        // An empty stdout splits into one empty line, which has no digits.
        Assert.True(
            listed.ExitCode == 0 && listed.StdoutLines.All(fd => fd.Length > 0 && fd.All(char.IsAsciiDigit)),
            $"expected descriptor numbers; {listed.Describe()}");
        foreach (var fd in listed.StdoutLines)
        {
            // busybox's ls -l reads each link, saying why it can't; the redirection opens the file the link names.
            foreach (var command in new[] { $"ls -l fd/{fd}", $": < fd/{fd}" })
            {
                var tried = scene.InAgent($"cd /proc/{pid} && {command}");
                Assert.True(
                    tried.OutputComplete
                        && tried.Output.Contains("Permission denied", StringComparison.Ordinal)
                        && !tried.Output.Contains("->", StringComparison.Ordinal),
                    $"the target got past \"{command}\" in /proc/{pid}; {tried.Describe()}");
            }
        }
    }

    [Fact(DisplayName = "start.sh holds the mount while the target has a capability the proxy lacks, and mounts " +
        "once it's dropped, with no restart")]
    public void WaitsForTheTargetToDropItsCapabilities()
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project, holdsCapability: true);
        var held = scene.InAgent("while read -r name value; do [ \"$name\" != CapPrm: ] || echo $value; done " +
            "< /proc/1/status").RequireSuccess().StdoutLines;
        Assert.DoesNotContain("0000000000000000", held);
        scene.StartProxy(restart: true);

        // start.sh is polling the target: it has opened no FUSE connection yet, and Docker hasn't restarted it.
        Thread.Sleep(TimeSpan.FromSeconds(3));
        Assert.Equal("running", Docker.ReadLines("inspect", "--format", "{{.State.Status}}", scene.Proxy).Single());
        Assert.Empty(scene.FilterMounts());
        Assert.Equal(0, scene.RestartCount());

        scene.InAgent("touch /tmp/drop").RequireSuccess();
        scene.WaitUntilReady();

        Assert.Single(scene.FilterMounts());
        Assert.Equal(FuseType, scene.InAgent($"stat -f -c %t {scene.GitDir}/HEAD").RequireSuccess().Stdout.Trim());
        Assert.Equal(0, scene.RestartCount());
    }

    [Fact(DisplayName = "a target that has already dropped its capabilities is mounted without a restart")]
    public void MountsADroppedTargetWithoutARestart()
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        scene.StartProxy(restart: true);
        scene.WaitUntilReady();

        Assert.Single(scene.FilterMounts());
        Assert.Equal(0, scene.RestartCount());
    }

    [Fact(DisplayName = "pen-mount reaches an export in a project only its owner, the target's user, can search")]
    public void MountsInAProjectOnlyItsOwnerCanSearch()
    {
        using var scene = new Scene();
        // A project of mode 0700, as a umask of 077 makes them: root without CAP_DAC_READ_SEARCH can't search it.
        // Only Linux Docker hosts catch a broken fallback: on macOS (OrbStack) root can search a 0700 shared directory.
        File.SetUnixFileMode(scene.Project, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        scene.StartAgent(scene.Project);
        scene.StartProxy();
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
        scene.StartProxy(restart: true);
        scene.WaitUntilReady();

        // What a process in the target sees at the git dir, as fast as it can look: the filter's type, or an error.
        var watcher = Docker.Run(
            "exec", "-d", scene.Agent, "sh", "-c",
            $"while [ ! -e /tmp/stop ]; do stat -f -c %t {scene.GitDir}/HEAD >> /tmp/seen 2>&1; done");
        Assert.True(watcher.ExitCode == 0, watcher.Describe());
        Thread.Sleep(TimeSpan.FromMilliseconds(500));
        var killed = scene.KillProxy(scene.ProxyPid());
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

    [Fact(DisplayName = "start.sh mounts each export over a connection of its own, each served with its own rules")]
    public void ServesEachExportOverItsOwnConnection()
    {
        using var scene = new Scene();
        var sub = scene.AddCheckout("sub");
        var foo = scene.AddCheckout("libs/foo");
        scene.StartAgent(scene.Project, [scene.GitDir, sub, foo]);
        scene.StartProxy([(scene.GitDir, "GitDir"), (sub, "WorkingTree"), (foo, "WorkingTree")]);
        scene.WaitUntilReady();

        var mounts = scene.FilterMounts();
        Assert.True(mounts.Count == 3, $"filter mounts:\n{string.Join('\n', mounts)}");
        foreach (var root in new[] { scene.GitDir, sub, foo })
            Assert.Single(mounts, line => line.Contains($" {root} ", StringComparison.Ordinal));
        var read = scene.InAgent(
            $"cat {sub}/README {foo}/README {scene.GitDir}/HEAD && stat -f -c %t {sub} {foo} {scene.GitDir}");
        Assert.Equal(["sub", "libs/foo", "ref: refs/heads/main", FuseType, FuseType, FuseType], read.StdoutLines);

        // The working-tree rule: anything but a .git may be written, and lands on the host as the user's.
        scene.InAgent($"echo changed > {sub}/README && mkdir {foo}/src && echo x > {foo}/src/x").RequireSuccess();
        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(sub, "README")));
        Assert.Equal($"{IntegrationEnvironment.HostUid}", OwnerOf(Path.Combine(foo, "src", "x")));
        foreach (var command in new[]
            { $"echo gitdir: /tmp > {sub}/.git", $"mkdir {foo}/src/.GIT", $"mv {sub}/README {sub}/.git" })
        {
            var refused = scene.InAgent(command);
            Assert.True(refused.ExitCode != 0, $"\"{command}\" got through the filter; {refused.Describe()}");
        }
        Assert.False(Path.Exists(Path.Combine(sub, ".git")));
        Assert.False(Path.Exists(Path.Combine(foo, "src", ".GIT")));
        // The git dir rule still holds for the git dir, which a working tree's would allow.
        Assert.True(scene.InAgent($"touch {scene.GitDir}/hooks/post-checkout").ExitCode != 0);
    }

    [Fact(DisplayName = "start.sh mounts a dozen exports, its connections passing the descriptor busybox reads it on")]
    public void MountsADozenExports()
    {
        using var scene = new Scene();
        var checkouts = Enumerable.Range(0, 11).Select(i => scene.AddCheckout($"libs/sub{i}")).ToList();
        scene.StartAgent(scene.Project, [scene.GitDir, .. checkouts]);
        scene.StartProxy(
            [(scene.GitDir, "GitDir"), .. checkouts.Select(checkout => (checkout, "WorkingTree"))], restart: true);
        scene.WaitUntilReady();

        var mounts = scene.FilterMounts();
        Assert.True(mounts.Count == 12, $"filter mounts:\n{string.Join('\n', mounts)}");
        var read = scene.InAgent(string.Join(" && ", checkouts.Select(checkout => $"cat {checkout}/README")));
        Assert.Equal(
            Enumerable.Range(0, 11).Select(i => $"libs/sub{i}"), read.RequireSuccess().StdoutLines);
        Assert.Equal("0", Docker.Run("inspect", "--format", "{{.RestartCount}}", scene.Proxy).Stdout.Trim());
    }

    [Fact(DisplayName = "a killed pen-proxy comes back and mounts every export again")]
    public void ARestartMountsEveryExportAgain()
    {
        using var scene = new Scene();
        var sub = scene.AddCheckout("sub");
        var foo = scene.AddCheckout("libs/foo");
        scene.StartAgent(scene.Project, [scene.GitDir, sub, foo]);
        scene.StartProxy([(scene.GitDir, "GitDir"), (sub, "WorkingTree"), (foo, "WorkingTree")], restart: true);
        scene.WaitUntilReady();

        scene.KillProxy(scene.ProxyPid()).RequireSuccess();
        var restarted = Polling.WaitUntil(
            () => Docker.Run("inspect", "--format", "{{.RestartCount}}", scene.Proxy).Stdout.Trim() is not ("0" or ""),
            ProxyContainers.StartTimeout);
        Assert.True(restarted, $"Docker didn't restart the proxy; {Docker.Run("logs", scene.Proxy).Output}");
        scene.WaitUntilReady();

        var mounts = scene.FilterMounts();
        var logs = Docker.Run("logs", scene.Proxy).Output;
        Assert.True(mounts.Count == 3, $"filter mounts:\n{string.Join('\n', mounts)}\n{logs}");
        foreach (var root in new[] { scene.GitDir, sub, foo })
            Assert.Single(mounts, line => line.Contains($" {root} ", StringComparison.Ordinal));
        var read = scene.InAgent($"cat {sub}/README {foo}/README {scene.GitDir}/HEAD");
        Assert.Equal(["sub", "libs/foo", "ref: refs/heads/main"], read.RequireSuccess().StdoutLines);
        Assert.Equal("true", Docker.ReadLines("inspect", "--format", "{{.State.Running}}", scene.Agent).Single());
    }

    [Fact(DisplayName = "pen-proxy check refuses an export inside another, before anything is mounted")]
    public void RefusesAnExportInsideAnother()
    {
        using var scene = new Scene();
        var objects = Path.Combine(scene.GitDir, "objects");
        scene.StartAgent(scene.Project);
        scene.StartProxy([(scene.GitDir, "GitDir"), (objects, "WorkingTree")]);

        var logs = scene.WaitForExit(1);
        Assert.Contains("GitFilter:Exports:1:Root is inside another export", logs, StringComparison.Ordinal);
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
        scene.StartProxy([(export, "GitDir")]);

        var logs = scene.WaitForExit(1);
        Assert.Contains($"pen-mount: {export} has a symlink on its way in the target", logs, StringComparison.Ordinal);
        Assert.Empty(scene.FilterMounts());
    }

    /// <summary>
    /// A linked worktree's common dir outside the project is served at its own path, on the target's root file
    /// system, where no directory above it is one pen-proxy reaches: the root-fs rule takes the directories on the
    /// way only while the target can't rename them.
    /// </summary>
    [Theory(DisplayName = "pen-mount serves a git dir outside the project through root's directories on the " +
        "target's root file system, and not through a mount of the target's own, for a root target, or through a " +
        "directory the target could rename")]
    [InlineData("served")]
    [InlineData("tmp")]
    [InlineData("root")]
    [InlineData("world-writable")]
    [InlineData("agent-owned")]
    public void ServesAGitDirOutsideTheProject_ByTheRootFsRule(string shape)
    {
        using var scene = new Scene();
        var outside = Git.Repo(Path.Combine(scene.Root, "outside"));
        // Docker makes the directories on the way to the mount on the target's root file system, root's with mode
        // 0755; or, under the target's own /tmp, on that tmpfs.
        var parent = shape == "tmp" ? "/tmp" : "/srv";
        var above = $"{parent}/pen-it-{Guid.NewGuid():N}"[..(parent.Length + 20)];
        var export = above + "/.git";
        // As a session's agent has: read-only where it runs as root, under rootless Docker. The shapes that change
        // the directory above the export need a writable root file system, which a target that isn't root may have.
        var changesAbove = shape is "world-writable" or "agent-owned";
        // Under rootless Docker the agent is root, which the rule refuses on a writable root file system before it
        // looks at the directories: those shapes take a target that isn't root there, as dind's anchor is, so the
        // ownership check is what refuses.
        var user = shape == "root" ? "0:0" : changesAbove && User == "0:0" ? "1000:1000" : User;
        scene.StartAgent(scene.Project, user: user, ownTmp: shape == "tmp",
            closed: [scene.GitDir, export], readOnlyRoot: shape != "root" && !changesAbove);
        if (changesAbove)
        {
            string[] change = shape == "agent-owned" ? ["chown", user, above] : ["chmod", "0777", above];
            Docker.Run(["exec", "--privileged", "-u", "0", scene.Agent, "/agent/busybox", .. change])
                .RequireSuccess();
        }
        scene.StartProxy([(scene.GitDir, "GitDir"), (export, "GitDir")], pinned: [export],
            binds: [(Path.Combine(outside, ".git"), export)]);

        if (shape == "served")
        {
            scene.WaitUntilReady();
            var head = scene.InAgent($"cat {export}/HEAD && stat -f -c %t {export}/HEAD");
            Assert.True(head.ExitCode == 0, head.Describe());
            Assert.Equal(["ref: refs/heads/main", FuseType], head.StdoutLines);
            Assert.Equal(2, scene.FilterMounts().Count);
            return;
        }
        var logs = scene.WaitForExit(1);
        var refusal = shape switch
        {
            "root" => "the target runs as root on a writable root file system",
            "tmp" => "pen-mount: /tmp in the target isn't the directory pen-proxy serves at that path",
            _ => $"pen-mount: {above}, above {export} on the target's root file system, isn't root's with no group "
                + "or other write",
        };
        Assert.Contains(refusal, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(scene.FilterMounts(), line => line.Contains($" {export} ", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "a read-only export is mounted read-only: the target reads it, its writes get EROFS from the " +
        "kernel, and pen-proxy stays ready")]
    public void ServesAReadOnlyExportReadOnly()
    {
        // Bound read-write here, unlike in proxy-dind, so only the mount refuses the write (docker cp, which starts
        // the proxy's container, can't copy into one with a read-only bind under rootless Docker).
        using var scene = new Scene();
        var outside = Git.Repo(Path.Combine(scene.Root, "outside"));
        var export = $"/srv/pen-it-{Guid.NewGuid():N}"[..20] + "/.git";
        scene.StartAgent(scene.Project, closed: [scene.GitDir, export], readOnlyRoot: true);
        scene.StartProxy([(scene.GitDir, "GitDir"), (export, "GitDir")], pinned: [export],
            binds: [(Path.Combine(outside, ".git"), export)], readOnly: [export]);
        scene.WaitUntilReady();

        var head = scene.InAgent($"cat {export}/HEAD");
        Assert.Equal("ref: refs/heads/main", head.RequireSuccess().CapturedStdout);
        var write = scene.InAgent($"touch {export}/planted");
        Assert.NotEqual(0, write.ExitCode);
        Assert.Contains("Read-only file system", write.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(outside, ".git", "planted")));
        var mounts = scene.FilterMounts();
        Assert.Contains(mounts, line => line.Contains($" {export} ro,", StringComparison.Ordinal));
        Assert.Contains(mounts, line => line.Contains($" {scene.GitDir} rw,", StringComparison.Ordinal));
        Assert.Contains("\"ready\":true", scene.WaitUntilReady(), StringComparison.Ordinal);
    }

    [Fact(DisplayName = "pen-mount refuses a target that has another directory than pen-proxy at the project's path")]
    public void RefusesATargetWithAnotherProjectAtItsPath()
    {
        using var scene = new Scene();
        // The target's project is another repo, with its own .git under the fail-closed mount, at the same path.
        var other = Git.Repo(Path.Combine(scene.Root, "other"));
        scene.StartAgent(other);
        scene.StartProxy();

        var logs = scene.WaitForExit(1);
        Assert.Contains(
            $"pen-mount: {scene.Project} in the target isn't the directory pen-proxy serves at that path",
            logs, StringComparison.Ordinal);
        Assert.Empty(scene.FilterMounts());
        Assert.Equal("", scene.InAgent($"ls -A {scene.GitDir}").RequireSuccess().CapturedStdout);
    }

    [Fact(DisplayName = "where the host moved a directory above the export and remade it, the filter goes over that")]
    public void MountsOverAnExportRemadeUnderAMovedDirectory()
    {
        using var scene = new Scene();
        var nested = Git.Repo(Path.Combine(scene.Project, "nested"));
        var export = Path.Combine(nested, ".git");
        scene.StartAgent(scene.Project, [export]);
        scene.StartProxy([(export, "GitDir")], restart: true);
        scene.WaitUntilReady();
        // The target's nested wasn't a mount point; pen-mount bound it over itself, so the agent can't move it.
        AssertBusy(scene.InAgent($"cd {scene.Project} && mv nested moved"));

        // The host can: a fresh fail-closed mount and the filter go over what's at the export's path now, served
        // as pen-proxy finds it, and nested is bound over itself again. pen-proxy is killed, as a liveness check
        // would restart it, where the kernel doesn't take the old mounts away (Linux moves them with nested). The
        // count is read first: where the rename takes them away (Docker Desktop), pen-proxy may fail and be
        // restarted before the kill, which then finds no pen-proxy to kill.
        var restarts = scene.RestartCount();
        Directory.Move(nested, Path.Combine(scene.Project, "moved"));
        Directory.CreateDirectory(export);
        scene.KillProxy();
        scene.WaitUntilRemounted(restarts, export);

        var logs = Docker.Run("logs", scene.Proxy).Output;
        Assert.Contains($"pen-mount: bound {nested} over itself in the target", logs, StringComparison.Ordinal);
        Assert.Contains(
            $"pen-mount: mounted a fresh fail-closed mount at {export} in the target", logs, StringComparison.Ordinal);
        Assert.Equal("", scene.InAgent($"ls -A {export}").RequireSuccess().CapturedStdout);
        AssertBusy(scene.InAgent($"cd {scene.Project} && mv nested again"));
        Assert.True(scene.InAgent($"mkdir {export}/hooks/x").ExitCode != 0, "the git dir's rules don't hold");
    }

    [Fact(DisplayName = "an export the host removes and remakes gets a fresh fail-closed mount and the filter again")]
    public void AnExportTheHostRemadeIsMountedAgain()
    {
        using var scene = new Scene();
        var sub = scene.AddCheckout("sub");
        var foo = scene.AddCheckout("libs/foo");
        scene.StartAgent(scene.Project, [scene.GitDir, sub, foo]);
        scene.StartProxy([(scene.GitDir, "GitDir"), (sub, "WorkingTree"), (foo, "WorkingTree")], restart: true);
        scene.WaitUntilReady();

        // The kernel detaches the target's mounts over a directory that's gone, the fail-closed mount and the
        // filter's. With its connection ended while the target lives, pen-proxy fails, and Docker brings it back to
        // mount again.
        var restarts = scene.RestartCount();
        scene.SkipIfTheHostCantRemove(sub, restarts);
        scene.Remake(sub, restarts);
        scene.WaitUntilRemounted(restarts, sub);

        var logs = Docker.Run("logs", scene.Proxy).Output;
        Assert.Contains($"lost the git filter's mount at {sub} while its target runs", logs, StringComparison.Ordinal);
        Assert.Contains(
            $"pen-mount: mounted a fresh fail-closed mount at {sub} in the target", logs, StringComparison.Ordinal);
        Assert.Equal(3, scene.FilterMounts().Count);
        var read = scene.InAgent($"cat {sub}/README {foo}/README {scene.GitDir}/HEAD");
        Assert.Equal(["remade", "libs/foo", "ref: refs/heads/main"], read.RequireSuccess().StdoutLines);
        var refused = scene.InAgent($"echo gitdir: /tmp > {sub}/.git");
        Assert.True(refused.ExitCode != 0, $"a .git was written in the remade checkout; {refused.Describe()}");
        Assert.False(Path.Exists(Path.Combine(sub, ".git")));
        AssertBusy(scene.InAgent($"mv {sub} {sub}2"));
    }

    [Fact(DisplayName = "an export the host removes is left to the watcher, and mounted again once it's back")]
    public void AnExportTheHostRemovedIsMountedOnceItsBack()
    {
        using var scene = new Scene();
        var sub = scene.AddCheckout("sub");
        scene.StartAgent(scene.Project, [scene.GitDir, sub]);
        scene.StartProxy([(scene.GitDir, "GitDir"), (sub, "WorkingTree")], restart: true);
        scene.WaitUntilReady();

        var restarts = scene.RestartCount();
        scene.SkipIfTheHostCantRemove(sub, restarts);
        Directory.Delete(sub, recursive: true);
        var left = Polling.WaitUntil(
            () =>
            {
                _ = scene.InAgent($"stat {sub} > /dev/null 2>&1");
                return scene.RestartCount() > restarts
                    && Docker.Run("logs", scene.Proxy).Output.Contains($"not serving {sub}", StringComparison.Ordinal);
            },
            ProxyContainers.StartTimeout);
        Assert.True(left, $"pen-proxy didn't leave {sub} unmounted; {Docker.Run("logs", scene.Proxy).Output}");
        scene.WaitUntilReady();
        Assert.Contains(
            $"pen-mount: {sub} isn't a directory reached without a symlink in pen-proxy's container",
            Docker.Run("logs", scene.Proxy).Output, StringComparison.Ordinal);
        Assert.Equal("ref: refs/heads/main", scene.InAgent($"cat {scene.GitDir}/HEAD").RequireSuccess().CapturedStdout);

        restarts = scene.RestartCount();
        Directory.CreateDirectory(sub);
        scene.WaitUntilRemounted(restarts, sub);
        var refused = scene.InAgent($"mkdir {sub}/.git");
        Assert.True(refused.ExitCode != 0, $"a .git was made in the checkout once it was back; {refused.Describe()}");
    }

    [Fact(DisplayName = "a pinned export the host removes and remakes is never mounted again, and isn't waited for")]
    public void APinnedExportTheHostRemadeIsNeverMountedAgain()
    {
        using var scene = new Scene();
        var clone = Directory.CreateDirectory(Path.Combine(scene.Project, "vendor", "lib", ".git")).FullName;
        File.WriteAllText(Path.Combine(clone, "HEAD"), "ref: refs/heads/main\n");
        scene.StartAgent(scene.Project, [scene.GitDir, clone]);
        scene.StartProxy([(scene.GitDir, "GitDir"), (clone, "GitDir")], restart: true, pinned: [clone]);
        scene.WaitUntilReady();
        Assert.Contains(scene.FilterMounts(), line => line.Contains($" {clone} ", StringComparison.Ordinal));
        Assert.Equal("ref: refs/heads/main", scene.InAgent($"cat {clone}/HEAD").RequireSuccess().CapturedStdout);

        // The host clones it again: the kernel takes the fail-closed mount and the filter away with the old
        // directory, pen-proxy fails, and pen-mount --pinned won't mount over the new one.
        var restarts = scene.RestartCount();
        scene.SkipIfTheHostCantRemove(clone, restarts);
        scene.Remake(clone, restarts);
        var left = Polling.WaitUntil(
            () =>
            {
                _ = scene.InAgent($"stat {clone} > /dev/null 2>&1");
                return Docker.Run("logs", scene.Proxy).Output.Contains(
                    $"not serving {clone}: it isn't the directory the session started with", StringComparison.Ordinal);
            },
            ProxyContainers.StartTimeout);
        var logs = Docker.Run("logs", scene.Proxy).Output;
        Assert.True(left, $"pen-proxy didn't leave {clone} for good; {logs}");
        Assert.Contains($"pen-mount: {clone} isn't the directory the session started with in the target", logs,
            StringComparison.Ordinal);
        scene.WaitUntilReady();
        Assert.DoesNotContain(scene.FilterMounts(), line => line.Contains($" {clone} ", StringComparison.Ordinal));
        Assert.Equal("ref: refs/heads/main", scene.InAgent($"cat {scene.GitDir}/HEAD").RequireSuccess().CapturedStdout);

        // Nothing waits for it to come back, so the proxy isn't restarted again.
        restarts = scene.RestartCount();
        Thread.Sleep(TimeSpan.FromSeconds(3));
        Assert.Equal(restarts, scene.RestartCount());
    }

    [Fact(DisplayName = "pen-mount clears a filter mount whose connection never got as far as serving")]
    public void ClearsAFilterMountThatNeverServed()
    {
        using var scene = new Scene();
        var writable = scene.AddCheckout("writable");
        // A read-write mount at the second export, which pen-mount refuses to mount over, after it mounted the first.
        scene.StartAgent(scene.Project, [scene.GitDir], writable: [writable]);
        scene.StartProxy([(scene.GitDir, "GitDir"), (writable, "WorkingTree")]);
        var logs = scene.WaitForExit(1);
        Assert.Contains($"what's mounted at {writable} in the target isn't read-only", logs, StringComparison.Ordinal);
        var never = scene.InAgent($"stat -f -c %t {scene.GitDir} 2>&1");
        Assert.Single(scene.FilterMounts());

        Docker.RemoveContainers([scene.Proxy]);
        scene.StartProxy();
        scene.WaitUntilReady();

        var mounts = scene.FilterMounts();
        Assert.True(mounts.Count == 1, $"the target saw \"{never.Output.Trim()}\" before; filter mounts:\n" +
            string.Join('\n', mounts));
        Assert.Equal("ref: refs/heads/main", scene.InAgent($"cat {scene.GitDir}/HEAD").RequireSuccess().CapturedStdout);
    }

    [Fact(DisplayName = "pen-mount refuses to mount over a git filter that still answers")]
    public void TheHelperRefusesToMountOverALiveFilter()
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        scene.StartProxy();
        scene.WaitUntilReady();

        var second = Docker.Run(
        [
            "run", "--rm", .. ProxyContainers.Capabilities, "--cap-add=SYS_ADMIN", "--cap-add=SYS_CHROOT",
            "--device", "/dev/fuse", "--security-opt", "apparmor=unconfined", "--pid", $"container:{scene.Agent}",
            "--network", "none", "--mount", $"type=bind,source={scene.Project},target={scene.Project}",
            "--entrypoint", "/bin/busybox", ProxyContainers.Image,
            "sh", "-c", $"exec 3<>/dev/fuse; /usr/local/bin/pen-mount 1 3 {scene.GitDir}",
        ]);

        Assert.True(second.ExitCode == 1, second.Describe());
        Assert.True(
            second.Stderr.Contains(
                $"pen-mount: a git filter that still answers is mounted at {scene.GitDir}", StringComparison.Ordinal),
            second.Describe());
        Assert.Single(scene.FilterMounts());
        var head = scene.InAgent($"cat {scene.GitDir}/HEAD");
        Assert.Equal("ref: refs/heads/main", head.RequireSuccess().CapturedStdout);
    }

    [Theory(DisplayName = "pen-mount --namespace-of mounts through a target in the init's mount namespace, and " +
        "refuses one in another")]
    [InlineData("init")]
    [InlineData("other")]
    public void TheHelperChecksTheTargetIsInTheInitsMountNamespace(string target)
    {
        using var scene = new Scene();
        scene.StartAgent(scene.Project);
        // A process of the target's user with no capabilities, in the target's PID namespace but its own container's
        // mount namespace, as a container the agent starts in dind with --pid=host can be.
        var other = ProxyContainers.CreateName("other");
        // Its busybox is readable, as the target's is, so it's dumpable.
        Docker.Run("run", "-d", "--name", other, "-u", User, "--cap-drop=ALL", "--pid", $"container:{scene.Agent}",
            "--network", "none", "--mount", $"type=bind,source={scene.Bin},target=/agent,readonly",
            "--entrypoint", "/agent/busybox", ProxyContainers.Image, "sleep", "3601").RequireSuccess();
        try
        {
            var pid = target == "init" ? "1" : "$(/bin/busybox pgrep -f 'sleep 360[1]')";
            var result = Docker.Run(
            [
                "run", "--rm", .. ProxyContainers.Capabilities, "--cap-add=SYS_ADMIN", "--cap-add=SYS_CHROOT",
                "--device", "/dev/fuse", "--security-opt", "apparmor=unconfined", "--pid",
                $"container:{scene.Agent}", "--network", "none", "--mount",
                $"type=bind,source={scene.Project},target={scene.Project}", "--entrypoint", "/bin/busybox",
                ProxyContainers.Image, "sh", "-c",
                $"exec 3<>/dev/fuse; /usr/local/bin/pen-mount --namespace-of 1 {pid} 3 {scene.GitDir}",
            ]);

            if (target == "init")
            {
                Assert.True(result.ExitCode == 0, result.Describe());
                return;
            }
            Assert.True(result.ExitCode == 1, result.Describe());
            Assert.Contains("isn't in the mount namespace of this PID namespace's init", result.Stderr,
                StringComparison.Ordinal);
            Assert.Empty(scene.FilterMounts());
        }
        finally
        {
            Docker.Run("rm", "-f", other);
        }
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
        scene.StartProxy(device: device);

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
        scene.StartProxy(restart: true);
        scene.WaitUntilReady();

        Docker.RemoveContainers([scene.Agent]);

        Assert.True(ProxyContainers.WaitForExit(scene.Proxy), Docker.Run("logs", scene.Proxy).Output);
        Thread.Sleep(TimeSpan.FromSeconds(3));
        Assert.Equal("exited", Docker.ReadLines("inspect", "--format", "{{.State.Status}}", scene.Proxy).Single());
    }

    /// <summary>Checks a move in the target failed as a mount point's does.</summary>
    private static void AssertBusy(CommandResult moved) =>
        Assert.True(
            moved.ExitCode != 0 && moved.Output.Contains("busy", StringComparison.OrdinalIgnoreCase),
            $"the move didn't fail as a mount point's does; {moved.Describe()}");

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

        /// <summary>Makes a directory in the project, as a submodule's checkout, with a README naming it.</summary>
        /// <returns>Its path.</returns>
        public string AddCheckout(string relative)
        {
            var checkout = Directory.CreateDirectory(Path.Combine(Project, relative)).FullName;
            File.WriteAllText(Path.Combine(checkout, "README"), relative + "\n");
            return checkout;
        }

        /// <summary>Starts the target with <paramref name="tree"/> at the project's path, and the empty read-only
        /// directory over each of <paramref name="failClosed"/>, or else over its <c>.git</c> when that's a
        /// directory. The target runs as <c>user</c> (uid:gid) if given, has a /tmp of its own unless <c>ownTmp</c>
        /// is false, gets the fail-closed mounts in <c>closed</c>, if given, in place of those, and has a read-only
        /// root file system with <c>readOnlyRoot</c>. With <c>holdsCapability</c> it starts as root with CHOWN, which
        /// the proxy's container lacks, as a session's agent does, and drops to its user and every capability once
        /// <c>/tmp/drop</c> exists.</summary>
        public void StartAgent(
            string tree,
            IReadOnlyList<string>? failClosed = null,
            IReadOnlyList<string>? writable = null,
            string? user = null,
            bool ownTmp = true,
            IReadOnlyList<string>? closed = null,
            bool readOnlyRoot = false,
            bool holdsCapability = false)
        {
            var git = Path.Combine(tree, ".git");
            closed ??= failClosed
                ?? (Directory.Exists(git) && new DirectoryInfo(git).LinkTarget is null ? [GitDir] : []);
            Docker.ReadLines(
            [
                "run", "-d", "--name", Agent, "-u", holdsCapability ? "0:0" : user ?? User, "--cap-drop=ALL",
                .. holdsCapability
                    ? new[] { "--cap-add=CHOWN", "--cap-add=SETUID", "--cap-add=SETGID", "--cap-add=SETPCAP" }
                    : [],
                "--security-opt", "no-new-privileges", "--network", "none",
                .. ownTmp ? ["--tmpfs", "/tmp:mode=1777"] : Array.Empty<string>(),
                .. readOnlyRoot ? ["--read-only"] : Array.Empty<string>(),
                "-e", "PATH=/agent",
                "--mount", $"type=bind,source={Bin},target=/agent,readonly",
                "--mount", $"type=bind,source={tree},target={Project}",
                .. closed.SelectMany(path => new[] { "--mount", $"type=bind,source={Empty},target={path},readonly" }),
                .. (writable ?? []).SelectMany(path => new[] { "--mount", $"type=bind,source={Empty},target={path}" }),
                "--entrypoint", "/agent/busybox", ProxyContainers.Image,
                .. holdsCapability ? new[] { "sh", "-c", DropScript(user ?? User) } : ["sleep", "3600"],
            ]);
        }

        /// <summary>Makes the script of a target that holds its capabilities until <c>/tmp/drop</c> exists, then
        /// execs a sleep as <paramref name="user"/> (uid:gid) with none, keeping its PID.</summary>
        private static string DropScript(string user) =>
            "while [ ! -e /tmp/drop ]; do sleep 0.1; done; exec /bin/setpriv " +
            $"--reuid {user.Split(':')[0]} --regid {user.Split(':')[1]} --clear-groups --inh-caps=-all " +
            "--ambient-caps=-all --bounding-set=-all --no-new-privs -- /agent/busybox sleep 3600";

        /// <summary>Starts the proxy over the target, with the git filter and the control channel, serving
        /// <paramref name="exports"/> (the git dir unless given), each a root and its kind, those in
        /// <paramref name="pinned"/> pinned. Its container also binds each of <c>binds</c>, a host directory,
        /// read-write at its target.</summary>
        public void StartProxy(
            IReadOnlyList<(string Root, string Kind)>? exports = null,
            bool restart = false,
            IReadOnlyList<string>? device = null,
            IReadOnlyList<string>? pinned = null,
            IReadOnlyList<(string Source, string Target)>? binds = null,
            IReadOnlyList<string>? readOnly = null)
        {
            var config = JsonSerializer.Serialize(new
            {
                Features = new[] { "control", "git-filter" },
                GitFilter = new
                {
                    Exports = (exports ?? [(GitDir, "GitDir")])
                        .Select(export => new
                        {
                            export.Root,
                            export.Kind,
                            Pinned = pinned?.Contains(export.Root) ?? false,
                            ReadOnly = readOnly?.Contains(export.Root) ?? false,
                        }).ToArray(),
                    // As pen sets it: OrbStack's file sharing records no birth time.
                    RequireBirthTime = !OperatingSystem.IsMacOS(),
                },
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
                    .. (binds ?? []).SelectMany(bind => new[]
                        { "--mount", $"type=bind,source={bind.Source},target={bind.Target}" }),
                    "-e", "PEN_PROXY_TARGET=1",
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

        /// <summary>Removes and remakes a directory from the host, with a README saying so, until the target's
        /// mounts there are gone and the proxy has failed (Docker restarted it since <paramref name="restarts"/>).
        /// </summary>
        /// <remarks>Linux detaches the mounts over a directory as it's removed. OrbStack's file sharing does too, but
        /// while pen-proxy holds the directory open, only once the host has removed a directory there again.
        /// Until then the target finds the old directory, under its mounts, at the path, as pen-proxy does.
        /// </remarks>
        public void Remake(string directory, int restarts)
        {
            for (var round = 0; round < 5 && RestartCount() == restarts; round++)
            {
                Directory.Delete(directory, recursive: true);
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "README"), "remade\n");
                Polling.WaitUntil(() => RestartCount() > restarts, TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>On Docker Desktop, checks that the host can neither rename nor remove <paramref name="directory"/>,
        /// an export the target has mounts over, and that the target still has the filter there, served by the
        /// pen-proxy that ran at <paramref name="restarts"/>; then skips the calling test, whose removal can't happen
        /// there. Elsewhere it does nothing.</summary>
        /// <remarks>Removing it empties it first, as rm -rf does, through the host's file system.</remarks>
        public void SkipIfTheHostCantRemove(string directory, int restarts)
        {
            if (!IntegrationEnvironment.IsDockerDesktop)
                return;
            var identity = Files.FindIdentity(directory);
            Assert.True(Files.IsRefused(() => Directory.Move(directory, directory + "-moved")),
                $"the host renamed {directory}");
            Assert.True(Files.IsRefused(() => Directory.Delete(directory, recursive: true)),
                $"the host removed {directory}");
            Assert.True(identity is not null && Files.FindIdentity(directory) == identity,
                $"{directory} isn't the directory it was");
            Assert.Equal(FuseType, InAgent($"stat -f -c %t {directory}").RequireSuccess().Stdout.Trim());
            Assert.Contains(FilterMounts(), line => line.Contains($" {directory} ", StringComparison.Ordinal));
            WaitUntilReady();
            Assert.Equal(restarts, RestartCount());
            Assert.Skip(IntegrationEnvironment.NoHostRemovalOnDockerDesktop);
        }

        /// <summary>Kills pen-proxy, if it's running, as <see cref="KillProxy(string)"/> does.</summary>
        public void KillProxy() =>
            _ = InProxy("for d in /proc/[0-9]*; do if [ \"$(/bin/busybox cat $d/comm 2>/dev/null)\" = pen-proxy ]; " +
                "then /bin/busybox kill -9 ${d#/proc/}; fi; done");

        /// <summary>Kills pen-proxy, by its PID, as the target's user from the proxy's container.</summary>
        /// <remarks>Not from the target: where Docker applies AppArmor, the target's docker-default profile refuses its
        /// kill(2) to the unconfined proxy, even from a privileged exec, which keeps the container's profile. An
        /// agent still reaches pen-proxy by a signal a file delivers (F_SETSIG), which busybox can't send; a process
        /// in the proxy's container is unconfined, and the proxy's user may signal its own processes.</remarks>
        public CommandResult KillProxy(string pid) =>
            Docker.Run("exec", "-u", User, Proxy, "/bin/busybox", "kill", "-9", pid);

        /// <summary>Gets how many times Docker has restarted the proxy.</summary>
        public int RestartCount() =>
            int.Parse(Docker.ReadLines("inspect", "--format", "{{.RestartCount}}", Proxy).Single(),
                System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>Waits for Docker to have restarted the proxy since <paramref name="restarts"/>, for the filter to
        /// be the top mount at <paramref name="root"/> again and for pen-proxy to be ready, looking the path up in the
        /// target meanwhile, as a VM's file sharing finds a directory the host removed only then.</summary>
        public void WaitUntilRemounted(int restarts, string root)
        {
            var remounted = Polling.WaitUntil(
                () =>
                {
                    _ = InAgent($"stat {root} > /dev/null 2>&1");
                    return RestartCount() > restarts
                        && InAgent($"stat -f -c %t {root}").Stdout.Trim() == FuseType
                        && FilterMounts().Any(line => line.Contains($" {root} ", StringComparison.Ordinal));
                },
                ProxyContainers.StartTimeout);
            Assert.True(
                remounted,
                $"the filter wasn't mounted at {root} again; restarts {RestartCount()}; the target's mounts:\n" +
                $"{InAgent("cat /proc/self/mountinfo").Stdout}\n{Docker.Run("logs", Proxy).Output}");
            WaitUntilReady();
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

        /// <summary>Runs a busybox shell script in the proxy's container, as the proxy's user, calling each applet
        /// through /bin/busybox, which has no applet links there.</summary>
        private CommandResult InProxy(string script) =>
            Docker.Run("exec", "-u", User, Proxy, "/bin/busybox", "sh", "-c", script);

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
            // Docker Desktop leaves its deny-delete ACL on a bound directory the host renamed a directory above.
            if (IntegrationEnvironment.IsDockerDesktop)
                new HostCommand("chmod", ["-R", "-N", Root]).Run();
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

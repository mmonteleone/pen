namespace Pen.Tests;

/// <summary>
/// pen clean: removes the project's sandbox home with TreeRemover (a link in it removed, never followed) and its
/// volumes (every dir's dind volume, and a leftover home volume), after asking; refuses while an agent or dind
/// container is left.
/// </summary>
/// <remarks>
/// These reach <see cref="TreeRemover"/>, so they run only where the suite runs TreeRemover's own tests. Every tree
/// and link target is in the test's temp dir. Runs alone: the fake docker changes PATH for the process.
/// </remarks>
[Collection(nameof(LockAndProcessTests))]
public class CleanCommandTests
{
    /// <summary>
    /// A docker with the given volumes and containers, whose other calls succeed. Its volume ls ignores the filter
    /// and lists every volume, as a daemon whose filter matched loosely might.
    /// </summary>
    private static string DockerWith(IEnumerable<string> volumes, IEnumerable<string> containers)
    {
        var inspect = string.Concat(volumes.Select(volume => $"  \"volume inspect {volume}\") exit 0 ;;\n"));
        var volumesListed = string.Concat(volumes.Select(name => $" '{name}'"));
        var listed = string.Concat(containers.Select(name => $" '{name}'"));
        return $"""
            case "$*" in
            {inspect}  "volume inspect"*) exit 1 ;;
              "volume ls"*) [ -z "{volumesListed}" ] || printf '%s\n'{volumesListed} ;;
              "ps -a"*) [ -z "{listed}" ] || printf '%s\n'{listed} ;;
            esac
            exit 0

            """;
    }

    private static string MakeDir(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }

    private static (HostEnv Host, Project Project) Repo(TempDir t)
    {
        var host = t.Host();
        return (host, Project.Resolve(Git.Repo(t.Sub("repo")), host));
    }

    private static int Clean(HostEnv host, Project project, string answer) =>
        new CleanCommand(host, project, new Answers(new StringReader(answer), IsTerminal: false), TimeProvider.System)
            .Run();

    private static string CapturingStderr(Action action)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try { action(); }
        finally { Console.SetError(stderr); }
        return captured.ToString();
    }

    private static string[] Calls(TempDir t, string prefix)
    {
        var calls = Path.Combine(t.Path, "calls");
        return File.Exists(calls) ? [.. File.ReadAllLines(calls).Where(c => c.StartsWith(prefix, StringComparison.Ordinal))] : [];
    }

    [Fact]
    public void WithNoHomeAndNoVolumes_TheresNothingToClean()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        using var fake = new FakeDocker(t, DockerWith([], []));

        var code = -1;
        var stderr = CapturingStderr(() => code = Clean(host, project, "y\n"));

        Assert.Equal(0, code);
        Assert.Equal($"pen: nothing to clean: {project.Key} has no sandbox home or volumes\n", stderr);
        Assert.Empty(Calls(t, "ps"));
    }

    [Fact]
    public void Yes_RemovesTheHomeAndTheVolumes_LeavingWhatALinkInTheHomeLeadsTo()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var home = host.GetSandboxHomeDir(project.Key);
        File.WriteAllText(Path.Combine(MakeDir(Path.Combine(home, ".claude", "projects")), "transcript.jsonl"), "{}");
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "keep"), "mine");
        File.CreateSymbolicLink(Path.Combine(home, "out"), outside);
        File.CreateSymbolicLink(Path.Combine(home, ".claude", "keep"), Path.Combine(outside, "keep"));
        using var fake = new FakeDocker(t, DockerWith([$"{project.Key}_home", $"{project.Key}_nuget"], []));

        var code = -1;
        var stderr = CapturingStderr(() => code = Clean(host, project, "y\n"));

        Assert.Equal(0, code);
        var shown = $"~/.local/state/pen/{project.Key}/home, {project.Key}_home, {project.Key}_nuget";
        Assert.Contains($"pen: this removes {shown}:\n", stderr);
        Assert.EndsWith($"pen: removed {shown}\n", stderr);
        Assert.False(PathChecks.ExistsOrIsLink(home));
        Assert.True(Directory.Exists(host.GetRuntimeDir(project.Key)));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(outside, "keep")));
        Assert.Equal([$"volume rm {project.Key}_home {project.Key}_nuget"], Calls(t, "volume rm"));
    }

    /// <summary>
    /// Every dir's dind volume goes, the main checkout's and each linked worktree's, and with them their images; a
    /// volume the daemon lists that isn't exactly one of this key's (another key's, or a name that only starts like
    /// one) is left.
    /// </summary>
    [Fact]
    public void Yes_RemovesEveryDirsDindVolume_AndNoOtherVolume()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var key = project.Key;
        string[] ours = [$"{key}_dind", $"{key}_dind-0123abcd", $"{key}_dind-89abcdef"];
        string[] others =
        [
            $"{key}_dind-89abcdef_dind", $"{key}_dind-89abcdef_dind-01234567", $"{key}_dind-89abcde",
            $"{key}_dind-89ABCDEF", $"{key}_dindx", $"{key}_dind_dind", $"{key}x_dind",
        ];
        using var fake = new FakeDocker(t, DockerWith([.. others, ours[2], ours[0], ours[1]], []));

        var code = -1;
        var stderr = CapturingStderr(() => code = Clean(host, project, "y\n"));

        Assert.Equal(0, code);
        Assert.Contains($"pen: this removes {string.Join(", ", ours)}:\n", stderr);
        Assert.Contains(" and its Docker images.\n", stderr);
        Assert.Equal([$"volume ls -q --filter name=^{key}_dind"], Calls(t, "volume ls"));
        Assert.Equal([$"volume rm {string.Join(' ', ours)}"], Calls(t, "volume rm"));
    }

    [Fact]
    public void AWorktreesDindVolumeAlone_IsCleaned_WithItsImages()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var volume = $"{project.Key}_dind-89abcdef";
        using var fake = new FakeDocker(t, DockerWith([volume], []));

        var code = -1;
        var stderr = CapturingStderr(() => code = Clean(host, project, "y\n"));

        Assert.Equal(0, code);
        Assert.Contains($"pen: this removes {volume}:\n", stderr);
        Assert.Contains(" and its Docker images.\n", stderr);
        Assert.Equal([$"volume rm {volume}"], Calls(t, "volume rm"));
    }

    [Fact]
    public void ADockerThatCantListVolumes_StopsIt_BeforeItAsksOrRemovesAnything()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var home = host.GetSandboxHomeDir(project.Key);
        File.WriteAllText(Path.Combine(MakeDir(home), ".bash_history"), "ls\n");
        using var fake = new FakeDocker(t, """
            case "$*" in "volume ls"*) echo "daemon down" >&2; exit 1 ;; "volume inspect"*) exit 1 ;; esac
            exit 0

            """);

        PenException? error = null;
        var stderr = CapturingStderr(() => error = Assert.Throws<PenException>(() => Clean(host, project, "y\n")));

        Assert.Equal("docker volume ls failed: is Docker running? daemon down", error!.Message);
        Assert.DoesNotContain("[y/N]", stderr);
        Assert.Equal("ls\n", File.ReadAllText(Path.Combine(home, ".bash_history")));
        Assert.Empty(Calls(t, "volume rm"));
    }

    [Fact]
    public void No_RemovesNothing()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var home = host.GetSandboxHomeDir(project.Key);
        File.WriteAllText(Path.Combine(MakeDir(home), ".bash_history"), "ls\n");
        using var fake = new FakeDocker(t, DockerWith([$"{project.Key}_nuget"], []));

        var code = -1;
        var stderr = CapturingStderr(() => code = Clean(host, project, "n\n"));

        Assert.Equal(1, code);
        Assert.EndsWith("pen: nothing removed\n", stderr);
        Assert.Equal("ls\n", File.ReadAllText(Path.Combine(home, ".bash_history")));
        Assert.Empty(Calls(t, "volume rm"));
    }

    [Fact]
    public void AHomeThatsALink_IsUnlinked_AndItsTargetLeftAlone()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var home = host.GetSandboxHomeDir(project.Key);
        var elsewhere = t.Sub("elsewhere");
        File.WriteAllText(Path.Combine(elsewhere, "keep"), "mine");
        Directory.CreateDirectory(host.GetRuntimeDir(project.Key));
        File.CreateSymbolicLink(home, elsewhere);
        using var fake = new FakeDocker(t, DockerWith([], []));

        var code = -1;
        _ = CapturingStderr(() => code = Clean(host, project, "y\n"));

        Assert.Equal(0, code);
        Assert.False(PathChecks.ExistsOrIsLink(home));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(elsewhere, "keep")));
    }

    [Fact]
    public void AnAgentContainerLeftOver_StopsItBeforeItAsksOrRemovesAnything()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var home = host.GetSandboxHomeDir(project.Key);
        File.WriteAllText(Path.Combine(MakeDir(home), ".bash_history"), "ls\n");
        var agent = $"{project.Key}-s1-agent";
        using var fake = new FakeDocker(t,
            DockerWith([$"{project.Key}_nuget"], [agent, $"{project.Key}-s1-proxy-1", "pen-other-0123abcd-s1-agent"]));

        PenException? error = null;
        var stderr = CapturingStderr(() => error = Assert.Throws<PenException>(() => Clean(host, project, "y\n")));

        Assert.Equal($"pen: error: refusing to clean: {agent} can still write to the sandbox home\n"
            + $"  hint: remove it with docker rm -f {agent}, then try again", error!.Text());
        Assert.DoesNotContain("[y/N]", stderr);
        Assert.Equal("ls\n", File.ReadAllText(Path.Combine(home, ".bash_history")));
        Assert.Empty(Calls(t, "volume rm"));
    }

    [Fact]
    public void ADindContainerLeftOver_StopsItBeforeItAsksOrRemovesAnything()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var home = host.GetSandboxHomeDir(project.Key);
        File.WriteAllText(Path.Combine(MakeDir(home), ".bash_history"), "ls\n");
        var dind = $"{project.Key}-s1-dind";
        using var fake = new FakeDocker(t, DockerWith([$"{project.Key}_nuget"], [dind, $"{project.Key}-s1-proxy-1"]));

        PenException? error = null;
        var stderr = CapturingStderr(() => error = Assert.Throws<PenException>(() => Clean(host, project, "y\n")));

        Assert.Equal($"pen: error: refusing to clean: {dind} can still write to the sandbox home\n"
            + $"  hint: remove it with docker rm -f {dind}, then try again", error!.Text());
        Assert.DoesNotContain("[y/N]", stderr);
        Assert.Equal("ls\n", File.ReadAllText(Path.Combine(home, ".bash_history")));
        Assert.Empty(Calls(t, "volume rm"));
    }

    [Fact]
    public void ARuntimeDirThatsALinkOutOfTheStateRoot_IsRefused_AndItsTargetLeftAlone()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        // Inside the host's home but outside its state root, so only the state root base refuses the link.
        var elsewhere = t.Sub("home", "elsewhere");
        File.WriteAllText(Path.Combine(MakeDir(Path.Combine(elsewhere, "home")), "keep"), "mine");
        Directory.CreateDirectory(host.StateRoot);
        File.CreateSymbolicLink(host.GetRuntimeDir(project.Key), elsewhere);
        using var fake = new FakeDocker(t, DockerWith([], []));

        var error = Assert.Throws<PenException>(() => CapturingStderr(() => Clean(host, project, "y\n")));

        Assert.Contains("isn't inside", error.Message, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(elsewhere, "home", "keep")));
    }

    [Fact]
    public void ADockerThatCantListContainers_StopsIt_WhenThereIsAHome()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var home = host.GetSandboxHomeDir(project.Key);
        File.WriteAllText(Path.Combine(MakeDir(home), ".bash_history"), "ls\n");
        using var fake = new FakeDocker(t, """
            case "$1" in ps) echo "daemon down" >&2; exit 1 ;; volume) [ "$2" = ls ] && exit 0; exit 1 ;; esac
            exit 0

            """);

        var error = Assert.Throws<PenException>(() => CapturingStderr(() => Clean(host, project, "y\n")));

        Assert.StartsWith("docker ps failed", error.Message, StringComparison.Ordinal);
        Assert.Equal("ls\n", File.ReadAllText(Path.Combine(home, ".bash_history")));
    }
}

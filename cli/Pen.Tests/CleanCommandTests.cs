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
        Assert.Contains(":\n  the project's Docker images.\n", stderr);
        Assert.Equal(
            [$"volume ls -q --filter name=^{key}_dind", $"volume ls -q --filter name=^{key}-"],
            Calls(t, "volume ls"));
        Assert.Equal([$"volume rm {string.Join(' ', ours)}"], Calls(t, "volume rm"));
    }

    /// <summary>
    /// The temp volumes ended docker sessions left go, after the dind volumes, including those of one whose dir is
    /// still there with its proxy logs; an open session's (one kept for a retry, whose own teardown removes them)
    /// stay, as does every volume the daemon lists that isn't exactly one of this key's: another key's, including one
    /// that starts with this key or that this key starts with.
    /// </summary>
    [Fact]
    public void Yes_RemovesEndedSessionsTempVolumes_ButNotAnOpenSessionsOrAnotherKeys()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var key = project.Key;
        var sessions = Path.Combine(host.GetRuntimeDir(key), "sessions");
        var open = new SessionDir(key, MakeDir(Path.Combine(sessions, "deadbeef")));
        File.WriteAllText(open.ComposeFile, "");
        // Held, so the recovery pen clean runs first leaves the session open, as one kept for a retry stays.
        using var held = FileLock.TryTake(open.LockFile, exclusive: true);
        Assert.NotNull(held);
        MakeDir(Path.Combine(sessions, "0123abcd")); // ended: its dir and proxy logs outlive it
        string[] ours = [$"{key}_dind", $"{key}-0123abcd_tmp", $"{key}-0123abcd_var-tmp", $"{key}-89abcdef_var-tmp"];
        string[] others =
        [
            $"{key}-deadbeef_tmp", $"{key}-deadbeef_var-tmp", // the open session's
            $"{key}-0123abcd-89abcdef_tmp", $"{key}-0123abcd-89abcdef_var-tmp", // key {key}-0123abcd's
            $"{key}_tmp", // key {key} without its hash, for its session with this key's hash as its ID
            $"{key}x-0123abcd_tmp", $"{key}-0123abcd_tmpx", $"{key}-0123abcd_var_tmp", $"{key}-0123ABCD_tmp",
            $"{key}-0123abc_tmp", $"{key}-0123abcd_home", $"{key}-0123abcd_dind",
        ];
        using var fake = new FakeDocker(t, DockerWith([.. others, ours[3], ours[1], ours[0], ours[2]], []));

        var code = -1;
        var stderr = CapturingStderr(() => code = Clean(host, project, "y\n"));

        Assert.Equal(0, code);
        Assert.Contains($"pen: this removes {string.Join(", ", ours)}:\n", stderr);
        Assert.EndsWith($"pen: removed {string.Join(", ", ours)}\n", stderr);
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
        Assert.Contains($"pen: this removes {volume}:\n  the project's Docker images.\n", stderr);
        Assert.Equal([$"volume rm {volume}"], Calls(t, "volume rm"));
    }

    /// <summary>
    /// The note names only what's removed: no home when there's none, and the temp volumes when they go.
    /// </summary>
    [Theory]
    [InlineData(true, false, false, "the project's sandbox home (agent logins and config, shell history).")]
    [InlineData(true, true, false,
        "the project's sandbox home (agent logins and config, shell history) and its Docker images.")]
    [InlineData(true, false, true,
        "the project's sandbox home (agent logins and config, shell history) and empty temp volumes left by " +
        "earlier docker sessions.")]
    [InlineData(true, true, true,
        "the project's sandbox home (agent logins and config, shell history), its Docker images and empty temp " +
        "volumes left by earlier docker sessions.")]
    [InlineData(false, true, true,
        "the project's Docker images and empty temp volumes left by earlier docker sessions.")]
    [InlineData(false, false, true, "empty temp volumes left by earlier docker sessions.")]
    public void TheNote_SaysWhatsRemoved(bool home, bool dind, bool temp, string described)
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        if (home)
            MakeDir(host.GetSandboxHomeDir(project.Key));
        List<string> volumes = [];
        if (dind)
            volumes.Add($"{project.Key}_dind");
        if (temp)
            volumes.AddRange([$"{project.Key}-0123abcd_tmp", $"{project.Key}-0123abcd_var-tmp"]);
        using var fake = new FakeDocker(t, DockerWith(volumes, []));

        var code = -1;
        var stderr = CapturingStderr(() => code = Clean(host, project, "n\n"));

        Assert.Equal(1, code);
        Assert.Contains($":\n  {described}\n  The project's files, ", stderr);
        Assert.Empty(Calls(t, "volume rm"));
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
    public void AProxyContainerLeftOver_StopsItBeforeItAsksOrRemovesAnything()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var home = host.GetSandboxHomeDir(project.Key);
        File.WriteAllText(Path.Combine(MakeDir(home), ".bash_history"), "ls\n");
        // It writes the event log into the runtime dir pen clean removes.
        var proxy = $"{project.Key}-s1-proxy";
        using var fake = new FakeDocker(t, DockerWith([$"{project.Key}_nuget"], [proxy, $"{project.Key}-s1-ports"]));

        PenException? error = null;
        var stderr = CapturingStderr(() => error = Assert.Throws<PenException>(() => Clean(host, project, "y\n")));

        Assert.StartsWith($"pen: error: refusing to clean: {proxy} can still write to the runtime dir\n", error!.Text());
        Assert.Contains($"docker rm -f {proxy}, then try again", error!.Text());
        Assert.DoesNotContain("[y/N]", stderr);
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

    /// <summary>Pen's records of the home (its manifest, a pending record, leftover staging) go with it, after it;
    /// the seed and the user's own files are left.</summary>
    [Fact]
    public void Yes_RemovesTheHomesRecordsWithIt_AndNeverTheSeed()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        var runtime = host.GetRuntimeDir(project.Key);
        File.WriteAllText(Path.Combine(MakeDir(host.GetSandboxHomeDir(project.Key)), ".bashrc"), "home\n");
        File.WriteAllText(Path.Combine(runtime, Pen.Homes.HomeRefresher.ManifestName), "{}");
        File.WriteAllText(Path.Combine(runtime, Pen.Homes.HomeRefresher.PendingName), "{}");
        File.WriteAllText(Path.Combine(MakeDir(Path.Combine(runtime, HomeAdmission.StagingPrefix + "x")), "f"), "");
        File.WriteAllText(Path.Combine(MakeDir(host.SeedDir), ".bashrc"), "seed\n");
        using var fake = new FakeDocker(t, DockerWith([], []));

        var code = -1;
        CapturingStderr(() => code = Clean(host, project, "y\n"));

        Assert.Equal(0, code);
        Assert.Empty(HomeAdmission.ListRecords(runtime));
        Assert.False(Directory.Exists(host.GetSandboxHomeDir(project.Key)));
        Assert.Equal("seed\n", File.ReadAllText(Path.Combine(host.SeedDir, ".bashrc")));
    }

    /// <summary>Records left without a home (removed by hand) are cleaned too: they're of a home that's gone, and
    /// the next session's refresh would refuse them.</summary>
    [Fact]
    public void Yes_RemovesRecordsLeftWithoutAHome_AndNo_KeepsThem()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var manifest = Path.Combine(host.GetRuntimeDir(project.Key), Pen.Homes.HomeRefresher.ManifestName);
        File.WriteAllText(manifest, "{}");
        using var fake = new FakeDocker(t, DockerWith([], []));

        var declined = CapturingStderr(() => Clean(host, project, "n\n"));

        Assert.Contains($"pen: this removes ~/.local/state/pen/{project.Key}/home-manifest.json:", declined);
        Assert.True(File.Exists(manifest));

        var code = -1;
        CapturingStderr(() => code = Clean(host, project, "y\n"));

        Assert.Equal(0, code);
        Assert.False(File.Exists(manifest));
    }

    /// <summary>Puts something in <paramref name="home"/> that the tree removal can't remove, so removing the home
    /// fails part way: on macOS a file this user can't unlink (chflags uchg), elsewhere a directory whose name isn't
    /// valid UTF-8, which .NET can only name decoded. Dispose it to undo that.</summary>
    internal sealed class StuckEntry : IDisposable
    {
        private readonly string _home;

        public StuckEntry(string home)
        {
            _home = home;
            Directory.CreateDirectory(home);
            if (OperatingSystem.IsMacOS())
            {
                File.WriteAllText(Path.Combine(home, "stuck"), "stuck");
                Sh("chflags uchg stuck");
            }
            else
            {
                Sh("mkdir \"$(printf 'bad\\377')\"");
            }
        }

        public void Dispose()
        {
            if (OperatingSystem.IsMacOS())
                Sh("chflags nouchg stuck");
            else
                Sh("rmdir \"$(printf 'bad\\377')\" 2>/dev/null || true");
        }

        private void Sh(string script)
        {
            var result = Proc.Capture("sh", ["-c", "cd \"$1\" && " + script, "sh", _home]);
            Assert.True(result.ExitStatus.ExitCode == 0, result.StandardError);
        }
    }

    /// <summary>A home that can't be removed in full loses Pen's records of it anyway, so the next start adopts
    /// what's left rather than take what the clean removed as deleted; its volumes stay.</summary>
    [Fact]
    public void AHomeThatCantBeRemovedInFull_LosesItsRecords_AndKeepsTheVolumes()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var runtime = host.GetRuntimeDir(project.Key);
        File.WriteAllText(Path.Combine(runtime, Pen.Homes.HomeRefresher.ManifestName), "{}");
        File.WriteAllText(Path.Combine(runtime, Pen.Homes.HomeRefresher.PendingName), "{}");
        var home = host.GetSandboxHomeDir(project.Key);
        using var stuck = new StuckEntry(home);
        using var fake = new FakeDocker(t, DockerWith([$"{project.Key}_nuget"], []));

        Exception? error = null;
        CapturingStderr(() => error = Record.Exception(() => Clean(host, project, "y\n")));

        Assert.Equal(
            $"couldn't remove all of the sandbox home ~/.local/state/pen/{project.Key}/home; Pen's records of it " +
                "were removed, so the next session fills in what's missing from it; no volumes were removed:",
            Assert.IsType<PenException>(error).Message);
        Assert.Empty(HomeAdmission.ListRecords(runtime));
        Assert.True(Directory.Exists(home));
        Assert.Empty(Calls(t, "volume rm"));
    }

    /// <summary>Where Pen's records of a home that can't be removed in full can't all be removed either, the
    /// failure names both.</summary>
    [Fact]
    public void AHomeAndRecordsThatCantBeRemovedInFull_AreBothReported()
    {
        using var t = new TempDir();
        var (host, project) = Repo(t);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var runtime = host.GetRuntimeDir(project.Key);
        var manifest = Path.Combine(runtime, Pen.Homes.HomeRefresher.ManifestName);
        File.WriteAllText(manifest, "{}");
        var staging = Path.Combine(runtime, HomeAdmission.StagingPrefix + "x");
        using var stuckHome = new StuckEntry(host.GetSandboxHomeDir(project.Key));
        using var stuckStaging = new StuckEntry(staging);
        using var fake = new FakeDocker(t, DockerWith([], []));

        Exception? error = null;
        CapturingStderr(() => error = Record.Exception(() => Clean(host, project, "y\n")));

        var failure = Assert.IsType<PenException>(error);
        Assert.Equal(
            $"couldn't remove all of the sandbox home ~/.local/state/pen/{project.Key}/home or of Pen's records of it:",
            failure.Message);
        var details = Assert.IsType<IReadOnlyList<string>>(failure.Details, exactMatch: false);
        Assert.Contains(details, detail => NamesInside(detail, $"{project.Key}/home"));
        Assert.Contains(details, detail => NamesInside(detail, $"{project.Key}/{HomeAdmission.StagingPrefix}x"));
        Assert.False(File.Exists(manifest));
    }

    /// <summary>Whether <paramref name="detail"/> names <paramref name="dir"/> or an entry in it: on macOS the stuck
    /// file inside fails, on Linux the directory holding the name that isn't UTF-8.</summary>
    private static bool NamesInside(string detail, string dir) =>
        detail.Contains(dir + "/", StringComparison.Ordinal) || detail.Contains(dir + ":", StringComparison.Ordinal);
}

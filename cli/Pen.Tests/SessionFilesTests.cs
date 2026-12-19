using System.Text.Json;
using Pen.Masking;

namespace Pen.Tests;

/// <summary>
/// What a starting session writes to its dir and in what order, and what's left when a write fails: compose.yaml,
/// whose presence marks the session open, goes last, and a failed write deletes what was written, the masks too.
/// </summary>
/// <remarks>
/// The sessions run for real against a fake docker. The clock is asked for the start time once the env and the other
/// records are written, which is where <see cref="AtStarted"/> looks at the new session's dir and changes it.
/// </remarks>
[Collection(nameof(LockAndProcessTests))]
public class SessionFilesTests
{
    private const UnixFileMode Mode700 = (UnixFileMode)0b111_000_000;
    private const UnixFileMode Mode500 = (UnixFileMode)0b101_000_000;

    /// <summary>A clock that runs a hook the first time it's asked the time while a new session's files are written.</summary>
    private sealed class AtStarted(string projectKey, string sessions, Action<SessionDir> hook) : TimeProvider
    {
        private bool _ran;

        public override DateTimeOffset GetUtcNow()
        {
            if (!_ran && Directory.Exists(sessions))
            {
                foreach (var dir in Directory.GetDirectories(sessions))
                {
                    var session = new SessionDir(projectKey, dir);
                    if (File.Exists(session.EnvFile) && !File.Exists(session.StartedFile))
                    {
                        _ran = true;
                        hook(session);
                    }
                }
            }
            return base.GetUtcNow();
        }
    }

    private sealed record Started(Exception? Error, SessionDir Session, string Calls);

    private static string[] List(string dir) =>
        [.. Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    private static UserConfiguration Hiding(string pattern)
    {
        Assert.True(HidePattern.TryParse(pattern, out var hide, out _));
        return new([], [], [], [hide], [], [], []);
    }

    private static UserConfiguration Protecting(params string[] paths) =>
        new([], [], [], [],
            [
                .. paths.Select(path =>
                    ProtectEntry.TryParse(path, out var entry, out _) ? entry : throw new ArgumentException(path)),
            ],
            [], []);

    /// <summary>Runs a session of true in a new repo with secret.env in it.</summary>
    private static Started Run(
        TempDir t,
        bool docker,
        UserConfiguration? user = null,
        Action<SessionDir>? atStarted = null,
        Func<string, string>? dockerBody = null,
        bool linked = false,
        (Func<string, bool?> IsOnOverlay, Action<string> CopyUp)? overlay = null)
    {
        var host = t.Host();
        var repo = Git.Repo(t.Sub("repo"));
        File.WriteAllText(Path.Combine(repo, "secret.env"), "TOKEN=1\n");
        if (linked)
        {
            var worktree = Path.Combine(t.Path, "wt");
            Git.Run(repo, "worktree", "add", "-q", worktree);
            repo = worktree;
        }
        var project = Project.Resolve(repo, host);
        var sessions = Path.Combine(host.GetRuntimeDir(project.Key), "sessions");
        using var fake = new FakeDocker(t, dockerBody?.Invoke(sessions) ?? "exit 0\n");
        TimeProvider clock = atStarted is null ? TimeProvider.System : new AtStarted(project.Key, sessions, atStarted);
        var run = new SessionRunner(new ProjectContext(host, project, user ?? UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, clock)
        {
            IsOnOverlay = overlay?.IsOnOverlay ?? Native.IsOnOverlay,
            CopyUp = overlay?.CopyUp ?? Native.CopyUpDirectory,
        };

        var error = Record.Exception(() => run.Run(new(["true"]) { DockerSource = docker ? DockerSource.Flag : null }));

        var session = new SessionDir(project.Key, Assert.Single(Directory.GetDirectories(sessions)));
        return new(error, session, File.ReadAllText(Path.Combine(t.Path, "calls")));
    }

    private static void AssertAgentNeverRan(Started started) =>
        Assert.DoesNotContain(" run --rm ", started.Calls, StringComparison.Ordinal);

    /// <summary>
    /// Summarizes a compose volume: its type, its source (none for a tmpfs), its target and if it's read-only.
    /// </summary>
    private static (string? Type, string? Source, string? Target, bool ReadOnly) VolumeSummary(JsonElement volume) => (
        volume.GetProperty("type").GetString(),
        volume.TryGetProperty("source", out var source) ? source.GetString() : null,
        volume.GetProperty("target").GetString(),
        volume.TryGetProperty("read_only", out var readOnly) && readOnly.GetBoolean());

    /// <summary>The records a session has written when it writes its start time: a docker session's include the
    /// protected files' copies and the baselines its end check goes by.</summary>
    private static string[] Records(bool docker) =>
    [
        "command", .. docker ? ["docker", "modules"] : Array.Empty<string>(), "ports",
        .. docker ? ["protected"] : Array.Empty<string>(), "seed", "session.env", "session.lock",
        .. docker ? ["started-with-git"] : Array.Empty<string>(), "tool-domains", "tools",
    ];

    [Fact]
    public void ASessionThatProtectsFiles_RecordsThemBeforeItsAgentRuns_AndHasTheProxyProtectThem()
    {
        using var t = new TempDir();
        var seen = t.Sub("seen");
        string Body(string sessions) => $$"""
            case "$*" in *" run --rm "*)
              for d in '{{sessions}}'/*; do
                cat "$d/protected-files" > '{{seen}}/protected-files'
                cat "$d/session.yaml" > '{{seen}}/override'
                cat "$d/proxy/proxy.json" > '{{seen}}/proxy.json'
              done
              ;;
            esac
            exit 0

            """;

        var started = Run(t, docker: false, Protecting("secret.env", ".mcp.json", "tools/.idea/"), dockerBody: Body);

        Assert.Null(started.Error);
        var repo = Path.Combine(t.Path, "repo");
        var entries = File.ReadAllText(Path.Combine(seen, "protected-files"))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var records = entries.Select(SessionDir.ParseProtectedFile).OfType<ProtectedFileRecord>().ToList();
        var status = Native.Stat(Path.Combine(repo, "secret.env"), follow: false)!.Value;
        Assert.Equal(
        [
            new ProtectedFileRecord(".mcp.json", null),
            new ProtectedFileRecord("secret.env", new(status.Device, status.Inode, status.BirthTime,
                "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("TOKEN=1\n"u8)))),
        ], records);
        Assert.True(Directory.Exists(Path.Combine(repo, "tools", ".idea")));
        // The placeholder made for the missing directory, as it is on the host.
        var idea = Native.Stat(Path.Combine(repo, "tools", ".idea"), follow: false)!.Value;
        Assert.Equal(
            [new ProtectedDirRecord("tools/.idea", idea.Device, idea.Inode, idea.BirthTime)],
            entries.Select(SessionDir.ParseProtectedDir).OfType<ProtectedDirRecord>());
        var agent = JsonDocument.Parse(File.ReadAllText(Path.Combine(seen, "override"))).RootElement
            .GetProperty("services").GetProperty("agent");
        var binds = agent.GetProperty("volumes").EnumerateArray()
            .Select(VolumeSummary)
            .Where(mount => mount.Type == "bind" && mount.Target != Path.Combine(repo, ".pen"));
        // Docker binds none of them: it would follow a symlink at the source.
        Assert.DoesNotContain(binds,
            mount => !mount.Target!.StartsWith(Path.Combine(repo, ".git"), StringComparison.Ordinal));
        string[] lines =
        [
            $"self-bind:{Path.Combine(repo, "tools")}", $"protect:{Path.Combine(repo, "tools", ".idea")}",
            $"protect:{Path.Combine(repo, "secret.env")}",
        ];
        Assert.Equal(string.Join('\n', lines),
            agent.GetProperty("environment").GetProperty("PEN_PROTECT").GetString());
        var proxy = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(seen, "proxy.json")),
            Pen.Shared.Control.ProxyConfigJson.Default.ProxyConfigFile)!;
        Assert.Equal(
        [
            new(Path.Combine(repo, "tools"), "SelfBind"), new(Path.Combine(repo, "tools", ".idea"), "ReadOnly"),
            new(Path.Combine(repo, "secret.env"), "ReadOnly"),
        ], proxy.Protect!.Paths);
        // Kept with the records of what the session vouched for, until its files are deleted.
        Assert.False(File.Exists(started.Session.ProtectedFilesRecord));
    }

    [Fact]
    public void DindsAnchorRunsAsTheAgentsUser_OrNobodyWhereThatsRoot()
    {
        Assert.Equal("501:20", SessionFiles.ChooseDindAnchor("501", "20"));
        Assert.Equal("65534:65534", SessionFiles.ChooseDindAnchor("0", "0"));
    }

    /// <summary>
    /// PEN_ENCLOSED is 1 in the env of a session another project's open session encloses (one started in the folder
    /// holding the repo).
    /// </summary>
    [Fact]
    public void ASessionAnotherProjectsOpenSessionEnclosesIsMarkedEnclosed()
    {
        using var t = new TempDir();
        var outer = new SessionDir("pen-ws-11111111",
            Path.Combine(t.Host().GetRuntimeDir("pen-ws-11111111"), "sessions", "bbbb0001"));
        Directory.CreateDirectory(outer.Path);
        File.WriteAllText(outer.EnvFile, $"PROJECT_DIR={t.Path}\n");
        File.WriteAllText(outer.ComposeFile, "");
        string[] env = [];

        Run(t, docker: false, atStarted: session => env = File.ReadAllLines(session.EnvFile));

        Assert.Contains("PEN_ENCLOSED=1", env);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ASessionHasEveryFileWhenItsAgentRuns_AndOnlyItsEventLogAfter(bool docker, bool hide)
    {
        using var t = new TempDir();
        var seen = t.Sub("seen");
        string Body(string sessions) => $$"""
            case "$*" in *" run --rm "*)
              for d in '{{sessions}}'/*; do
                ls -A "$d" > '{{seen}}/entries'
                cat "$d/session.env" > '{{seen}}/env'
                cat "$d/session.yaml" > '{{seen}}/override'
                ls -A "$d/protected" > '{{seen}}/protected' 2>/dev/null || true
                cat "$d/proxy/proxy.json" > '{{seen}}/proxy.json'
                stat -f %Lp "$d/proxy" "$d/events" > '{{seen}}/modes' 2>/dev/null || stat -c %a "$d/proxy" "$d/events" > '{{seen}}/modes'
              done
              ;;
            esac
            exit 0

            """;

        var started = Run(t, docker, hide ? Hiding("secret.env") : null, dockerBody: Body);

        Assert.Null(started.Error);
        Assert.Contains(" run --rm ", started.Calls, StringComparison.Ordinal);
        // Every session records the repos its end leaves where they are and the directories it changes things in;
        // only a docker session saves the protected files' copies and the baselines its full end check goes by.
        string[] expected =
        [
            "attach", "attach.lock", "attachable", "command", "compose.yaml",
            .. docker ? ["docker"] : Array.Empty<string>(),
            "events", .. hide ? ["masks"] : Array.Empty<string>(),
            .. docker ? ["modules"] : Array.Empty<string>(), "ports", .. docker ? ["protected"] : Array.Empty<string>(),
            "proxy", .. docker ? ["proxy-dind", "proxy-dind-started"] : Array.Empty<string>(), "seed",
            .. docker ? ["served-hooks"] : Array.Empty<string>(), "served-repos", "served-worktrees", "session.env",
            "session.lock", "session.yaml", "started", "started-with-git",
            "tool-domains", "tools", "trusted-roots",
        ];
        Assert.Equal(expected, File.ReadAllLines(Path.Combine(seen, "entries")).Order(StringComparer.Ordinal));
        if (docker)
            Assert.Contains("manifest.json", File.ReadAllLines(Path.Combine(seen, "protected")));
        var host = t.Host();
        var env = File.ReadAllLines(Path.Combine(seen, "env"));
        Assert.Equal(
            ["PROJECT_DIR", "PEN_PROJECT", "PEN_UID", "PEN_GID", "NUGET_PACKAGES", "PEN_IMAGE", "PEN_SEED", "PEN_HOME",
                "PEN_NUGET", "PEN_NUGET_SCRATCH", "PEN_DIND_VOLUME", "PEN_PROXY_IMAGE", "PEN_PROXY_FEATURES",
                "PEN_DIND_ANCHOR", "PEN_ENCLOSED"],
            env.Select(line => line[..line.IndexOf('=')]));
        Assert.Equal([
            $"PROJECT_DIR={Path.Combine(t.Path, "repo")}", $"PEN_PROJECT={started.Session.ProjectKey}", "PEN_UID=501",
            "PEN_GID=20", $"NUGET_PACKAGES={host.NuGetPackages}",
        ], env[..5]);
        Assert.Equal($"PEN_SEED={started.Session.SeedDir}", env[6]);
        Assert.Equal($"PEN_HOME={host.GetSandboxHomeDir(started.Session.ProjectKey)}", env[7]);
        Assert.Equal([$"PEN_NUGET={host.NuGetCacheDir}", $"PEN_NUGET_SCRATCH={host.NuGetScratchDir}"], env[8..10]);
        Assert.Equal($"PEN_DIND_VOLUME={started.Session.ProjectKey}_dind", env[10]);
        var agent = JsonDocument.Parse(File.ReadAllText(Path.Combine(seen, "override"))).RootElement
            .GetProperty("services").GetProperty("agent");
        Assert.Equal(docker ? $"tcp://dind-{Project.HashPath(Path.Combine(t.Path, "repo"))}:2375" : null,
            agent.GetProperty("environment").TryGetProperty("DOCKER_HOST", out var dockerHost)
                ? dockerHost.GetString()
                : null);
        Assert.Equal($"PEN_PROXY_IMAGE={ProxyImage.Resolve(host)}", env[11]);
        var gitDir = Path.Combine(t.Path, "repo", ".git");
        Assert.Equal(
            ["PEN_PROXY_FEATURES=control,egress,watcher,git-filter", "PEN_DIND_ANCHOR=501:20", "PEN_ENCLOSED=0"],
            env[12..]);
        // The agent's .git is an empty tmpfs, read-only, until the git filter is mounted over it, and nothing of
        // the .git mounts is inside it; so is dind's, where proxy-dind mounts the filter.
        Assert.Equal(gitDir, agent.GetProperty("environment").GetProperty("PEN_GIT_FILTER").GetString());
        var agentMounts = agent.GetProperty("volumes").EnumerateArray().Select(VolumeSummary).ToList();
        Assert.Contains(("tmpfs", null, gitDir, true), agentMounts);
        Assert.DoesNotContain(agentMounts, mount => mount.Target!.StartsWith(gitDir + "/", StringComparison.Ordinal));
        Assert.Single(agentMounts, mount => mount.Target == gitDir);
        if (docker)
        {
            var dind = JsonDocument.Parse(File.ReadAllText(Path.Combine(seen, "override"))).RootElement
                .GetProperty("services").GetProperty("dind").GetProperty("volumes").EnumerateArray()
                .Select(VolumeSummary)
                .ToList();
            Assert.Equal(agentMounts, dind);
            Assert.DoesNotContain(dind, mount => mount.Target == Path.Combine(gitDir, "config"));
        }
        // proxy.json: the features a session runs, its policy as revision 1, where the proxy's container has the
        // events dir, and the tree it watches and the git dir it serves. Both dirs are the host user's alone.
        var proxy = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(seen, "proxy.json")),
            Pen.Shared.Control.ProxyConfigJson.Default.ProxyConfigFile)!;
        Assert.Equal(["control", "egress", "watcher", "git-filter"], proxy.Features);
        Assert.Equal(Path.Combine(t.Path, "repo"), proxy.Watcher!.Tree);
        Assert.Equal(gitDir, proxy.Watcher.GitDir);
        Assert.Empty(proxy.Watcher.Kept);
        Assert.Equal(gitDir, Assert.Single(proxy.GitFilter!.Exports).Root);
        Assert.Equal("internal", proxy.Egress.ListenAddress);
        Assert.Equal("/var/log/pen-proxy", proxy.Events!.Directory);
        Assert.Equal(1, proxy.Policy.Revision);
        Assert.Contains("github.com", proxy.Policy.NamedAllow);
        Assert.Equal(["700", "700"], File.ReadAllLines(Path.Combine(seen, "modes")));
        Assert.Equal([started.Session.EventsDir], Directory.EnumerateFileSystemEntries(started.Session.Path));
        Assert.Equal(Mode700, File.GetUnixFileMode(started.Session.EventsDir) & (UnixFileMode)0b111_111_111);
        Assert.Equal(Mode700, File.GetUnixFileMode(started.Session.Path) & (UnixFileMode)0b111_111_111);
    }

    /// <summary>A linked worktree's dind volume and daemon host come from its own dir, not the main checkout's.</summary>
    [Fact]
    public void ALinkedWorktreesDindVolumeAndHostAreItsOwn()
    {
        // On Linux, outside /tmp, where pen refuses to serve the common dir.
        using var t = TempDir.OutsideContainerDirs();
        var seen = t.Sub("seen");
        string Body(string sessions) => $$"""
            case "$*" in *" run --rm "*)
              for d in '{{sessions}}'/*; do
                cat "$d/session.env" > '{{seen}}/env'
                cat "$d/session.yaml" > '{{seen}}/override'
              done
              ;;
            esac
            exit 0

            """;

        var started = Run(t, docker: true, dockerBody: Body, linked: true);

        Assert.Null(started.Error);
        var hash = Project.HashPath(Path.Combine(t.Path, "wt"));
        Assert.Contains($"PEN_DIND_VOLUME={started.Session.ProjectKey}_dind-{hash}",
            File.ReadAllLines(Path.Combine(seen, "env")));
        var agent = JsonDocument.Parse(File.ReadAllText(Path.Combine(seen, "override"))).RootElement
            .GetProperty("services").GetProperty("agent");
        Assert.Equal($"tcp://dind-{hash}:2375", agent.GetProperty("environment").GetProperty("DOCKER_HOST").GetString());
    }

    /// <summary>
    /// A linked worktree's proxy watches its tree with the common dir as the git dir, bound read-only in the proxy's
    /// container, and doesn't run the git filter: the agent keeps the common dir's mounts.
    /// </summary>
    [Fact]
    public void ALinkedWorktreesCommonDirIsServed_BoundReadWriteInTheProxy_WithTheAgentsFailClosedMountThere()
    {
        // On Linux, outside /tmp, where pen refuses to serve the common dir.
        using var t = TempDir.OutsideContainerDirs();
        var seen = t.Sub("seen");
        string Body(string sessions) => $$"""
            case "$*" in *" run --rm "*)
              for d in '{{sessions}}'/*; do
                ls -A "$d" > '{{seen}}/entries'
                cat "$d/session.env" > '{{seen}}/env'
                cat "$d/session.yaml" > '{{seen}}/override'
                cat "$d/proxy/proxy.json" > '{{seen}}/proxy.json'
                cat "$d/served-worktrees" > '{{seen}}/served' 2>/dev/null || true
              done
              ;;
            esac
            exit 0

            """;

        var started = Run(t, docker: false, dockerBody: Body, linked: true);

        Assert.Null(started.Error);
        var common = Path.Combine(t.Path, "repo", ".git");
        var gitFile = Path.Combine(t.Path, "wt", ".git");
        var env = File.ReadAllLines(Path.Combine(seen, "env"));
        Assert.Contains("PEN_PROXY_FEATURES=control,egress,watcher,git-filter", env);
        // The watcher keeps the .git file by its content (below), and so does the session's end.
        Assert.Equal($"{gitFile}\0{File.ReadAllText(gitFile)}\0", File.ReadAllText(Path.Combine(seen, "served")));
        var proxy = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(seen, "proxy.json")),
            Pen.Shared.Control.ProxyConfigJson.Default.ProxyConfigFile)!;
        var export = Assert.Single(proxy.GitFilter!.Exports);
        Assert.Equal((common, true, false), (export.Root, export.Pinned, export.MainWorktree));
        Assert.Equal(["wt"], export.Worktrees);
        Assert.Equal(Path.Combine(t.Path, "wt"), proxy.Watcher!.Tree);
        Assert.Equal(common, proxy.Watcher.GitDir);
        Assert.Equal(".git", Assert.Single(proxy.Watcher.KeptFiles!).Path);
        var services = JsonDocument.Parse(File.ReadAllText(Path.Combine(seen, "override"))).RootElement
            .GetProperty("services");
        var proxyMount = Assert.Single(services.GetProperty("proxy").GetProperty("volumes").EnumerateArray());
        Assert.Equal(common, proxyMount.GetProperty("source").GetString());
        Assert.Equal(common, proxyMount.GetProperty("target").GetString());
        Assert.False(proxyMount.GetProperty("read_only").GetBoolean());
        var agent = services.GetProperty("agent");
        Assert.Equal(common, agent.GetProperty("environment").GetProperty(ProxyFilePlan.GitFilterVariable)
            .GetString());
        var atCommon = Assert.Single(agent.GetProperty("volumes").EnumerateArray(),
            volume => volume.GetProperty("target").GetString() == common);
        Assert.Equal(("tmpfs", null, common, true), VolumeSummary(atCommon));
        Assert.DoesNotContain(agent.GetProperty("volumes").EnumerateArray(), volume =>
            volume.GetProperty("target").GetString()!.StartsWith(common + "/", StringComparison.Ordinal));
        Assert.Contains(agent.GetProperty("volumes").EnumerateArray(), volume =>
            volume.GetProperty("target").GetString() == gitFile && volume.GetProperty("read_only").GetBoolean());
    }

    /// <summary>
    /// The start time is the last record written before the stack's files. A write that fails there leaves no
    /// compose.yaml, and what was written by then, the lock and the protected files' copies among it, is deleted.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedRecordWrite_LeavesNoComposeYaml_AndDeletesWhatWasWritten(bool docker)
    {
        using var t = new TempDir();
        string[]? seen = null;
        string[]? copies = null;
        var failure = new IOException("planted failure");

        var started = Run(t, docker, atStarted: session =>
        {
            seen = List(session.Path);
            copies = docker ? List(session.ProtectedDir) : [];
            throw failure;
        });

        Assert.Same(failure, started.Error);
        Assert.Equal(Records(docker), seen);
        if (docker)
            Assert.Contains("manifest.json", copies!);
        Assert.False(started.Session.IsOpen());
        Assert.Empty(Directory.EnumerateFileSystemEntries(started.Session.Path));
        Assert.Empty(SessionRegistry.FindOpen(started.Session.ProjectKey, Paths.GetParent(Paths.GetParent(started.Session.Path))));
        AssertAgentNeverRan(started);
    }

    /// <summary>
    /// When what was written can't be deleted either (the session dir can't be written to), the write's failure is
    /// what's thrown, and the records are all that's there: no compose.yaml, nor any of the stack's files.
    /// </summary>
    [Fact]
    public void AFailedWriteWhoseFilesCantBeDeleted_ThrowsTheWritesFailure_AndLeavesTheSessionNotOpen()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root writes anywhere, so this would prove nothing");
        using var t = new TempDir();
        SessionDir? locked = null;
        try
        {
            var started = Run(t, docker: false, atStarted: session =>
            {
                locked = session;
                File.SetUnixFileMode(session.Path, Mode500);
            });

            var error = Assert.IsType<UnauthorizedAccessException>(started.Error);
            Assert.Contains(started.Session.StartedFile, error.Message, StringComparison.Ordinal);
            Assert.Equal(Records(docker: false), List(started.Session.Path));
            Assert.False(started.Session.IsOpen());
            AssertAgentNeverRan(started);
        }
        finally
        {
            if (locked is not null)
                File.SetUnixFileMode(locked.Path, Mode700);
        }
    }

    /// <summary>
    /// Each of the stack's files is written before compose.yaml: with compose.yaml a symlink to a file outside, and
    /// the stack's file a directory, that write fails, nothing reaches the file outside, and the session's files,
    /// the masks among them, are deleted.
    /// </summary>
    [Theory]
    [InlineData("proxy/proxy.json.tmp")]
    [InlineData("masks")]
    [InlineData("session.yaml")]
    public void ComposeYamlIsWrittenAfter(string file)
    {
        using var t = new TempDir();
        var outside = Path.Combine(t.Path, "outside");
        File.WriteAllText(outside, "");

        var started = Run(t, docker: true, Hiding("secret.env"), session =>
        {
            File.CreateSymbolicLink(session.ComposeFile, outside);
            Directory.CreateDirectory(session.GetPath(file));
        });

        Assert.True(started.Error is IOException or UnauthorizedAccessException, started.Error?.ToString());
        Assert.Equal("", File.ReadAllText(outside));
        Assert.False(started.Session.IsOpen());
        Assert.Empty(List(started.Session.Path));
        AssertAgentNeverRan(started);
    }

    /// <summary>
    /// The masks' plan is looked at again after proxy.json is written and just before the mask files are: a hidden
    /// file gone by then stops the start before a planted masks dir would, but after a dir planted where proxy.json
    /// is written first.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("masks")]
    [InlineData("proxy/proxy.json.tmp")]
    public void TheLateMaskCheckComesAfterProxyJson_AndJustBeforeTheMasks(string? planted)
    {
        using var t = new TempDir();
        var outside = Path.Combine(t.Path, "outside");
        File.WriteAllText(outside, "");

        var started = Run(t, docker: false, Hiding("secret.env"), session =>
        {
            File.Delete(Path.Combine(t.Path, "repo", "secret.env"));
            File.CreateSymbolicLink(session.ComposeFile, outside);
            if (planted is not null)
                Directory.CreateDirectory(session.GetPath(planted));
        });

        if (planted == "proxy/proxy.json.tmp")
        {
            Assert.True(started.Error is IOException or UnauthorizedAccessException, started.Error?.ToString());
        }
        else
        {
            var error = Assert.IsType<PenException>(started.Error);
            Assert.Equal("not starting: secret.env, which this session hides, is gone: the project changed while the " +
                "session was being prepared, so run pen again", error.Message);
        }
        Assert.Equal("", File.ReadAllText(outside));
        Assert.False(started.Session.IsOpen());
        Assert.Empty(Directory.EnumerateFileSystemEntries(started.Session.Path));
        AssertAgentNeverRan(started);
    }

    // ---- The project dir's pin on an overlay file system ----

    /// <summary>Makes the files of a project in a new repo, with the overlay probe and copy-up given.</summary>
    private static (SessionFiles Files, string Repo) Pinning(TempDir t, Func<string, bool?> isOnOverlay,
        Action<string> copyUp)
    {
        var host = t.Host();
        var repo = Git.Repo(t.Sub("repo"));
        var project = Project.Resolve(repo, host);
        return (new(host, project, TimeProvider.System) { IsOnOverlay = isOnOverlay, CopyUp = copyUp }, project.Dir);
    }

    /// <summary>
    /// On an overlay file system the project dir is copied up before it's pinned: the pin is of what's there once the
    /// copy-up is done, as the session's end will find it, not of the directory in the lower layer.
    /// </summary>
    [Fact]
    public void OnAnOverlay_TheProjectDirIsCopiedUpBeforeItsPinned()
    {
        using var t = new TempDir();
        List<string> copied = [];
        var (files, dir) = Pinning(t, _ => true, path =>
        {
            copied.Add(path);
            // As a copy-up gives the directory the upper layer's identity, which stays from then on.
            Directory.Move(path, path + "-lower");
            Directory.CreateDirectory(path);
        });

        var pin = files.PinProjectDir();

        Assert.Equal([dir], copied);
        var now = Native.Stat(dir, follow: false)!.Value;
        Assert.NotNull(pin);
        Assert.Equal(dir, pin.Path);
        Assert.True(pin.IsSameRoot(now));
        Assert.False(pin.IsSameRoot(Native.Stat(dir + "-lower", follow: false)!.Value));
    }

    /// <summary>Not on an overlay file system, nothing is copied up and the project dir is pinned as it is.</summary>
    [Fact]
    public void NotOnAnOverlay_NothingIsCopiedUp()
    {
        using var t = new TempDir();
        var (files, dir) = Pinning(t, _ => false, _ => Assert.Fail("copied up"));

        var pin = files.PinProjectDir();

        Assert.NotNull(pin);
        Assert.True(pin.IsSameRoot(Native.Stat(dir, follow: false)!.Value));
    }

    /// <summary>
    /// A copy-up that fails (the user doesn't own the dir, a read-only upper layer) refuses the start: a pin that's
    /// wrong from the start would make the end change nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnAnOverlay_AFailedCopyUpRefuses(bool denied)
    {
        using var t = new TempDir();
        var (files, dir) = Pinning(t, _ => true, path =>
            throw (denied
                ? new UnauthorizedAccessException($"Access to the path '{path}' is denied.")
                : new IOException("Read-only file system")));

        var error = Assert.Throws<PenException>(files.PinProjectDir).Text();

        var reason = denied ? $"permission denied: {dir}" : "Read-only file system";
        Assert.Equal($"pen: error: not starting: {dir} is on an overlay file system and pen couldn't copy it up " +
            $"({reason}), so it couldn't tell at the session's end whether it was replaced", error);
    }

    /// <summary>Where it can't be told whether the project dir is on an overlay file system, the start refuses.
    /// </summary>
    [Fact]
    public void WhereOverlayCantBeTold_TheStartRefuses()
    {
        using var t = new TempDir();
        var (files, dir) = Pinning(t, _ => null, _ => Assert.Fail("copied up"));

        var error = Assert.Throws<PenException>(files.PinProjectDir).Text();

        Assert.Equal($"pen: error: not starting: pen can't tell whether {dir} is on an overlay file system, where it " +
            "would have to copy it up to tell at the session's end whether it was replaced", error);
    }

    /// <summary>
    /// The copy-up sets the directory's times to the ones it has, through a descriptor opened without following a
    /// symlink: the mode (a setgid bit included) and the modification time stay, it works on a directory that can be
    /// searched and not read, and a symlink in its place is refused, changing nothing it leads to.
    /// </summary>
    [Fact]
    public void TheCopyUp_ChangesNeitherModeNorTimes_AndRefusesASymlink()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux has overlay file systems to copy up on");
        using var t = new TempDir();
        var dir = t.Sub("dir");
        var mode = UnixFileMode.SetGroup | (UnixFileMode)0b111_001_000;
        File.SetUnixFileMode(dir, mode);
        var modified = new DateTime(2020, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(dir, modified);
        var status = Native.Stat(dir, follow: false)!.Value;

        Native.CopyUpDirectory(dir);

        Assert.Equal(mode, File.GetUnixFileMode(dir));
        Assert.Equal(modified, Directory.GetLastWriteTimeUtc(dir));
        Assert.Equal(status.Inode, Native.Stat(dir, follow: false)!.Value.Inode);
        var link = Path.Combine(t.Path, "link");
        File.CreateSymbolicLink(link, dir);
        Assert.Throws<IOException>(() => Native.CopyUpDirectory(link));
        Assert.Equal(mode, File.GetUnixFileMode(dir));
        Assert.Equal(modified, Directory.GetLastWriteTimeUtc(dir));
    }

    /// <summary>A directory that can be searched and not read is copied up too: it's opened without read access.
    /// </summary>
    [Fact]
    public void TheCopyUp_WorksOnADirectoryThatCantBeRead()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux has overlay file systems to copy up on");
        Assert.SkipWhen(Native.GetUid() == 0, "root reads any directory");
        using var t = new TempDir();
        var dir = t.Sub("dir");
        File.SetUnixFileMode(dir, UnixFileMode.UserExecute | UnixFileMode.UserWrite);
        try
        {
            Native.CopyUpDirectory(dir);
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// A session's start pins the project dir through <see cref="SessionFiles.PinProjectDir"/>: on an overlay it's
    /// copied up before the pin that trusted-roots records is taken, which is of what the dir is once that's done.
    /// </summary>
    [Fact]
    public void ASessionsStart_RecordsTheProjectDirAsItIsOnceCopiedUp()
    {
        using var t = new TempDir();
        var repo = Path.Combine(t.Path, "repo");
        List<string> copied = [];
        var seen = t.Sub("seen");
        string Body(string sessions) => $$"""
            case "$*" in *" run --rm "*)
              for d in '{{sessions}}'/*; do
                cp "$d/trusted-roots" '{{seen}}/trusted-roots'
              done
              ;;
            esac
            exit 0

            """;

        var started = Run(t, docker: false, dockerBody: Body, overlay: (_ => true, path =>
        {
            copied.Add(path);
            // As a copy-up gives the directory the upper layer's identity, which stays from then on.
            Directory.Move(path, path + "-lower");
            Directory.CreateDirectory(path);
            foreach (var entry in Directory.EnumerateFileSystemEntries(path + "-lower"))
                Directory.Move(entry, Path.Combine(path, Path.GetFileName(entry)));
        }));

        Assert.Null(started.Error);
        Assert.Equal([repo], copied);
        var recorded = new SessionDir(started.Session.ProjectKey, seen).ReadTrustedRoots()![repo];
        Assert.True(recorded.IsSameRoot(Native.Stat(repo, follow: false)!.Value));
        Assert.False(recorded.IsSameRoot(Native.Stat(repo + "-lower", follow: false)!.Value));
    }
}

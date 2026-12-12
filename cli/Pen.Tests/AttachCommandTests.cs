using System.Runtime.InteropServices;

namespace Pen.Tests;

/// <summary>pen attach's command line: --session, the command, and where Pen's arguments end.</summary>
public class AttachParsingTests
{
    private static CliInvocation P(params string[] args) =>
        CommandParser.Parse(args, () => null, RecipeCatalog.Embedded);

    /// <summary>Parses <paramref name="args"/>, which must be pen attach, as its session and command, joined.</summary>
    private static (string? Session, string Command) A(params string[] args)
    {
        var attach = Assert.IsType<AttachInvocation>(P(args));
        return (attach.SessionId, string.Join(' ', attach.Command.Select(arg => $"[{arg}]")));
    }

    private static string C(params string[] command) => string.Join(' ', command.Select(arg => $"[{arg}]"));

    private static PenException Refused(params string[] args)
    {
        var e = Assert.Throws<PenException>(() => P(args));
        Assert.Equal(2, e.ExitCode);
        return e;
    }

    [Fact]
    public void WithoutACommandItsAShell()
    {
        Assert.Equal((null, C()), A("attach"));
        Assert.Equal((null, C()), A("attach", "--"));
        Assert.Equal(("s1", C()), A("attach", "--session", "s1"));
    }

    [Fact]
    public void EverythingFromTheCommandsNameOnIsTheCommands()
    {
        Assert.Equal((null, C("npm", "test")), A("attach", "npm", "test"));
        Assert.Equal(("x", C("cmd", "--flag")), A("attach", "--session", "x", "cmd", "--flag"));
        Assert.Equal(("x", C("cmd", "--flag")), A("attach", "--session=x", "cmd", "--flag"));
        Assert.Equal(("x", C("cmd")), A("attach", "--session:x", "cmd"));
        Assert.Equal((null, C("cmd", "--session", "y")), A("attach", "cmd", "--session", "y"));
        Assert.Equal((null, C("claude", "--help")), A("attach", "claude", "--help"));
        Assert.Equal((null, C("attach", "ps")), A("attach", "attach", "ps"));
        Assert.Equal((null, C("-x")), A("attach", "-x"));
    }

    [Fact]
    public void ADoubleDashLetsTheCommandStartWithADash()
    {
        Assert.Equal((null, C("--session")), A("attach", "--", "--session"));
        Assert.Equal(("x", C("--help")), A("attach", "--session", "x", "--", "--help"));
        Assert.Equal((null, C("a", "--", "b")), A("attach", "--", "a", "--", "b"));
    }

    [Theory]
    [InlineData("attach", "--session")]
    [InlineData("attach", "--session=")]
    [InlineData("attach", "--session:")]
    [InlineData("attach", "--session", "--", "cmd")]
    public void SessionNeedsItsId(params string[] args) =>
        Assert.Equal(("--session: missing the session's ID", "Run 'pen attach --help' for usage."),
            (Refused(args).Message, Refused(args).Hint));

    [Fact]
    public void SessionTakesOneId() =>
        Assert.Equal("--session: give one session's ID", Refused("attach", "--session", "x", "--session", "y").Message);

    [Fact]
    public void TheOptionsForRunningDontGoWithAttach()
    {
        Assert.StartsWith("--docker goes only with a command to run, not pen attach", Refused("-d", "attach").Message);
        Assert.StartsWith("--port goes only with a command to run, not pen attach",
            Refused("--port", "80", "attach", "x").Message);
        var run = Assert.IsType<RunInvocation>(P("run", "attach", "--session", "x"));
        Assert.Equal(["attach", "--session", "x"], run.Command);
    }

    [Fact]
    public void HelpBeforeTheCommandIsAttachs()
    {
        string[][] asks = [["attach", "--help"], ["attach", "-h"], ["attach", "--session", "x", "-h"]];
        foreach (var args in asks)
            Assert.Contains("USAGE:\n  pen attach ", CliTests.Render(args));
        var help = CliTests.Render("attach", "--help");
        Assert.StartsWith("DESCRIPTION:\n  run a shell, or a command, in a running session\n", help,
            StringComparison.Ordinal);
        Assert.Contains("--session <id>", help);
        Assert.Contains("pen attach [--session <id>] [<cmd…>]", help);
        Assert.Contains("use pen attach -- for one whose name starts with a\ndash", help);
        Assert.Matches("\n  attach <cmd> +run a shell, or a command, in a running session", CliTests.Render("--help"));
        foreach (var line in help.Split('\n'))
            Assert.True(line.TrimEnd().Length <= 80, line);
    }
}

/// <summary>
/// Which session pen attach picks, what it refuses, and what it hands docker exec, against session dirs as their Pen
/// writes them and a fake docker. Takes locks and changes PATH: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class AttachCommandTests : IDisposable
{
    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly string _repo;
    private readonly Project _project;
    private readonly List<IDisposable> _owners = [];

    public AttachCommandTests()
    {
        _host = _t.Host() with { Variables = new Dictionary<string, string> { ["SHELL"] = "/bin/zsh" } };
        _repo = Git.Repo(_t.Sub("repo"));
        _project = Project.Resolve(_repo, _host);
    }

    public void Dispose()
    {
        foreach (var owner in _owners)
            owner.Dispose();
        _t.Dispose();
    }

    /// <summary>
    /// A session open in <paramref name="dir"/> (by default the repo), supporting attaching, with its Pen alive
    /// (session.lock held) unless <paramref name="owned"/> is false.
    /// </summary>
    private SessionDir Session(string id, string? dir = null, bool owned = true, string? key = null)
    {
        dir ??= _repo;
        key ??= _project.Key;
        var session = new SessionDir(key, Path.Combine(_host.GetRuntimeDir(key), "sessions", id));
        Directory.CreateDirectory(session.AttachDir);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={dir}\nPEN_PROJECT={key}\n");
        File.WriteAllText(session.StartedWithGit, Path.Combine(_repo, ".git") + "\n");
        File.WriteAllText(session.ModulesFile, "");
        ProxyTestFiles.WriteEvents(session);
        File.WriteAllText(session.AttachGateFile, "");
        File.WriteAllText(session.AttachableMarker, "");
        session.WriteStarted(DateTime.UtcNow.AddMinutes(-12));
        session.WriteCommand(["claude", "--resume"]);
        File.WriteAllText(session.ComposeFile, "stack");
        if (owned)
            _owners.Add(FileLock.TryTake(session.LockFile, exclusive: true)!);
        return session;
    }

    private AttachCommand Command(string? startDir) =>
        new(_host, new StartDir(startDir), RecipeCatalog.Embedded, TimeProvider.System);

    private SessionDir Select(string? startDir, string? sessionId = null) => Command(startDir).Select(sessionId);

    private PenException Unselected(string? startDir, string? sessionId = null) =>
        Assert.Throws<PenException>(() => Select(startDir, sessionId));

    private static string CapturingStderr(Action action)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try { action(); }
        finally { Console.SetError(stderr); }
        return captured.ToString();
    }

    /// <summary>Runs pen attach from <paramref name="startDir"/>, capturing stderr.</summary>
    private (int ExitCode, string Stderr) Run(string? startDir, string? sessionId, params string[] command) =>
        RunWith(Command(startDir), sessionId, command);

    private static (int ExitCode, string Stderr) RunWith(
        AttachCommand attach, string? sessionId, params string[] command)
    {
        var exitCode = -1;
        var stderr = CapturingStderr(() => exitCode = attach.Run(new AttachInvocation(sessionId, command)));
        return (exitCode, stderr);
    }

    /// <summary>
    /// pen attach from the repo, whose signal handlers get SIGINT as soon as the <paramref name="interrupted"/>th of
    /// them is made: the first holds signals through recovery, the second while the command runs.
    /// </summary>
    private AttachCommand InterruptedAt(int interrupted)
    {
        var made = 0;
        return new(_host, new StartDir(_repo), RecipeCatalog.Embedded, TimeProvider.System)
        {
            CreateSignals = clock =>
            {
                var signals = new AttachSignals(clock);
                if (++made == interrupted)
                    signals.Receive(PosixSignal.SIGINT);
                return signals;
            },
        };
    }

    /// <summary>
    /// A fake docker whose ps lists <paramref name="session"/>'s container as running and whose exec records its
    /// arguments, the value of MY_TEST_SECRET in its env and whether the session's gate and an attach file are held,
    /// then runs <paramref name="exec"/>.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="exec">What the exec does after recording.</param>
    /// <param name="running">A shell condition for listing the container as running; by default always.</param>
    private FakeDocker Docker(SessionDir session, string exec = "exit 7", string running = "true") => new(_t, $$"""
        case "$1" in
          ps)
            case "$*" in *status=running*) if {{running}}; then echo '{{session.Container}}'; fi ;; esac ;;
          exec)
            case "$*" in *" --attach "*)
              printf '%s\n' "$@" > exec-args
              printf '%s' "${MY_TEST_SECRET-unset}" > exec-secret
              ls '{{session.AttachDir}}' > exec-attach-files
              {{exec}} ;;
            esac ;;
        esac
        exit 0

        """);

    /// <summary>
    /// A fake exec's wait for the test to write exec-release, which also ends once the temp dir is gone, so a test that
    /// fails first leaves no process behind.
    /// </summary>
    private string WaitForRelease => $"until [ -e exec-release ] || [ ! -d '{_t.Path}' ]; do sleep 0.05; done";

    private string[] ExecArgs => File.ReadAllLines(Path.Combine(_t.Path, "exec-args"));

    private string[] Calls =>
        File.Exists(Path.Combine(_t.Path, "calls")) ? File.ReadAllLines(Path.Combine(_t.Path, "calls")) : [];

    [Fact]
    public void NoSessionRunningHereIsRefused_PointingAtPsAndSession()
    {
        Session("00000001", owned: false);

        var e = Unselected(_repo);

        Assert.Equal("no session is running here", e.Message);
        Assert.Equal("pen ps lists the running sessions; pen attach --session <id> attaches to one from any directory",
            e.Hint);
        Assert.Equal("no session 00000001 is running", Unselected(_repo, "00000001").Message);
        Assert.Equal("pen ps lists the sessions and their IDs, marking (pen exited) those pen attach can't reach",
            Unselected(_repo, "00000001").Hint);
    }

    [Fact]
    public void TheOneSessionRunningHereIsPicked_FromTheRepoOrASubdirectory()
    {
        var session = Session("00000001");
        var other = Git.Repo(_t.Sub("repo2"));
        Session("00000002", dir: other, key: Project.Resolve(other, _host).Key);

        Assert.Equal(session.Path, Select(_repo).Path);
        Assert.Equal(session.Path, Select(_t.Sub("repo", "src", "deep")).Path);
        // A dir whose name only starts like the repo's isn't in it.
        Assert.Equal("no session is running here", Unselected(_t.Sub("repo-other")).Message);
    }

    [Fact]
    public void SeveralSessionsRunningHereAreListed_NotPickedFrom()
    {
        Session("00000001");
        Session("00000002");

        var e = Unselected(_t.Sub("repo", "src"));

        Assert.Equal("2 sessions are running here:", e.Message);
        Assert.Equal(["00000001  12m  claude --resume", "00000002  12m  claude --resume"], e.Details);
        Assert.Equal("pick one with pen attach --session <id>", e.Hint);
    }

    [Fact]
    public void SessionPicksBySessionId_FromAnotherProjectOrPensStateDir()
    {
        Session("00000001");
        var session = Session("00000002");
        var other = Git.Repo(_t.Sub("repo2"));
        Session("00000003", dir: other, key: Project.Resolve(other, _host).Key);
        Directory.CreateDirectory(_host.StateRoot);

        Assert.Equal(session.Path, Select(other, "00000002").Path);
        Assert.Equal(session.Path, Select(_host.StateRoot, "00000002").Path);
        Assert.Equal(session.Path, Select(null, "00000002").Path);
    }

    [Fact]
    public void FromPensStateDir_TheRefusalSaysWhereANewPaneOpens()
    {
        Session("00000001");
        Directory.CreateDirectory(Path.Combine(_host.StateRoot, _project.Key));

        foreach (var dir in new[] { _host.StateRoot, Path.Combine(_host.StateRoot, _project.Key) })
        {
            var e = Unselected(dir);
            Assert.Equal("no session is running here", e.Message);
            Assert.Equal("this is pen's state directory, where a new pane split off a session's opens: cd to the " +
                "project, or run pen attach --session <id> with an ID from pen ps", e.Hint);
        }
    }

    [Fact]
    public void AnIdRunningInTwoProjectsIsRefused()
    {
        Session("00000001");
        var other = Git.Repo(_t.Sub("repo2"));
        Session("00000001", dir: other, key: Project.Resolve(other, _host).Key);

        var e = Unselected(_repo, "00000001");

        Assert.Equal("sessions with the ID 00000001 are running in 2 projects:", e.Message);
        Assert.Equal(new[] { _repo, other }.Order(StringComparer.Ordinal), e.Details!.Order(StringComparer.Ordinal));
        Assert.Equal("run pen attach without --session in the session's directory", e.Hint);
    }

    [Fact]
    public void WithoutAStartDir_OnlySessionWorks()
    {
        Session("00000001");

        Assert.StartsWith("pen can't read the current directory", Unselected(null).Message);
    }

    /// <summary>
    /// A session whose Pen died while a shell is attached runs on, but pen attach refuses it, saying how to end it
    /// once nothing is attached, and starts nothing.
    /// </summary>
    [Fact]
    public void ASessionWhosePenDiedIsRefused()
    {
        var session = Session("00000001", owned: false);
        using var docker = Docker(session);
        using var attacher = FileLock.TryTakeExisting(session.AttachGateFile, exclusive: false, out _);

        var (exitCode, stderr) = Run(_repo, null, "true");

        Assert.Equal(1, exitCode);
        Assert.Contains("pen: error: session 00000001 can't be attached to: its pen has exited\n" +
            $"  hint: once no shells are attached to it, run pen true in {_repo} to end it\n", stderr);
        Assert.True(session.IsOpen());
        Assert.DoesNotContain(Calls, call => call.StartsWith("exec", StringComparison.Ordinal));
    }

    [Fact]
    public void ASessionAnOlderPenStartedIsRefused()
    {
        var session = Session("00000001");
        File.Delete(session.AttachableMarker);
        using var docker = Docker(session);

        var (exitCode, stderr) = Run(_repo, null, "true");

        Assert.Equal(1, exitCode);
        Assert.Contains("pen: error: session 00000001 was started by an older pen, which doesn't let anything " +
            "attach\n" +
            "  hint: restart it to attach\n", stderr);
        Assert.DoesNotContain(Calls, call => call.StartsWith("exec", StringComparison.Ordinal));
    }

    /// <summary>A Pen ending the session holds its gate exclusive: pen attach refuses to attach to it.</summary>
    [Fact]
    public void ASessionThatsEndingIsRefused()
    {
        var session = Session("00000001");
        using var docker = Docker(session);
        using var ending = FileLock.TryTakeExisting(session.AttachGateFile, exclusive: true, out _);

        var (exitCode, stderr) = Run(_repo, "00000001", "true");

        Assert.Equal(1, exitCode);
        Assert.Contains("pen: error: session 00000001 is ending\n", stderr);
        Assert.Empty(Directory.EnumerateFileSystemEntries(session.AttachDir));
        Assert.DoesNotContain(Calls, call => call.StartsWith("exec", StringComparison.Ordinal));
    }

    /// <summary>
    /// A session whose gate is gone has ended: pen attach refuses it and never creates the gate, which would let it
    /// count as attached.
    /// </summary>
    [Fact]
    public void ASessionWithoutItsGateIsRefused_AndTheGateIsntCreated()
    {
        var session = Session("00000001");
        File.Delete(session.AttachGateFile);
        using var docker = Docker(session);

        var (exitCode, stderr) = Run(_repo, null, "true");

        Assert.Equal(1, exitCode);
        Assert.Contains("pen: error: session 00000001 is ending\n", stderr);
        Assert.False(File.Exists(session.AttachGateFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(session.AttachDir));
        Assert.DoesNotContain(Calls, call => call.StartsWith("exec", StringComparison.Ordinal));
    }

    [Fact]
    public void AContainerThatIsntRunningIsRefused()
    {
        var session = Session("00000001");
        using var docker = new FakeDocker(_t, "exit 0\n");

        var (exitCode, stderr) = Run(_repo, null, "true");

        Assert.Equal(1, exitCode);
        Assert.Contains("pen: error: session 00000001 isn't running: it's starting or ending\n", stderr);
        Assert.DoesNotContain(Calls, call => call.StartsWith("exec", StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(session.AttachDir));
    }

    [Fact]
    public void AContainerItsPenPausedWhileItsProxyIsntReady_IsRefusedUntilThen()
    {
        var session = Session("00000001");
        File.WriteAllText(session.ProxyPausedMarker, "");
        using var docker = new FakeDocker(_t, $$"""
            case "$*" in *status=paused*) echo '{{session.Container}}' ;; esac
            exit 0

            """);

        var (exitCode, stderr) = Run(_repo, null, "true");

        Assert.Equal(1, exitCode);
        Assert.Contains("pen: error: session 00000001 is paused until its proxy is ready again\n" +
            "  hint: try again in a moment\n", stderr);
        Assert.DoesNotContain(Calls, call => call.StartsWith("exec", StringComparison.Ordinal));
    }

    /// <summary>
    /// An attach file that can't be made is pen attach's own failure: reported, with the gate released and no exec.
    /// </summary>
    [Fact]
    public void AnAttachFileThatCantBeMade_IsReported_AndTheGateReleased()
    {
        var session = Session("00000001");
        using var docker = Docker(session);
        File.SetUnixFileMode(session.AttachDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var (exitCode, stderr) = Run(_repo, null, "true");

            Assert.True(exitCode == 1, stderr);
            Assert.Contains("pen: error: couldn't make an attach file in session 00000001: IOException\n", stderr);
            Assert.False(SessionRegistry.HasAttached(session));
            Assert.True(session.IsOpen());
            Assert.DoesNotContain(Calls, call => call.StartsWith("exec", StringComparison.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(session.AttachDir, (UnixFileMode)0b111_000_000);
        }
    }

    [Fact]
    public void ASessionWithoutItsAttachDirHasEnded()
    {
        var session = Session("00000001");
        using var docker = Docker(session);
        Directory.Delete(session.AttachDir);

        var (exitCode, stderr) = Run(_repo, null, "true");

        Assert.True(exitCode == 1, stderr);
        Assert.Contains("pen: error: session 00000001 has ended\n", stderr);
        Assert.False(SessionRegistry.HasAttached(session));
        Assert.DoesNotContain(Calls, call => call.StartsWith("exec", StringComparison.Ordinal));
    }

    /// <summary>
    /// From a subdirectory, pen attach holds the worktree lock of the dir the session started in, not the start
    /// dir's, so pen sign and pen worktree remove there wait for it.
    /// </summary>
    [Fact]
    public async Task FromASubdirectory_TheSessionsWorktreeLockIsHeld()
    {
        var session = Session("00000001");
        using var docker = Docker(session, $"touch exec-started; {WaitForRelease}; exit 0");
        var sub = _t.Sub("repo", "src");

        var attach = Task.Run(() => Run(sub, null, "true"));
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(_t.Path, "exec-started")),
            TimeSpan.FromSeconds(20)), string.Join('\n', Calls));
        var worktreeLock = SessionRegistry.GetWorktreeLockFile(session.RuntimeDir, _repo);
        bool worktreeLockFree;
        using (var probe = FileLock.TryTake(worktreeLock, exclusive: true))
            worktreeLockFree = probe is not null;
        File.WriteAllText(Path.Combine(_t.Path, "exec-release"), "");
        var (exitCode, stderr) = await attach;

        Assert.True(exitCode == 0, stderr);
        Assert.False(worktreeLockFree);
    }

    /// <summary>
    /// The exec: as root, by the entrypoint's full path, in the start dir, with the user's [env] by name and its values
    /// only in docker's env; the command's exit code is pen attach's; the gate and an attach file are held while it
    /// runs and released after.
    /// </summary>
    [Fact]
    public void TheCommandRunsThroughTheEntrypoint_WithTheEnvByName_AndItsExitCodeIsPensAttachs()
    {
        var session = Session("00000001");
        using var docker = Docker(session);
        File.WriteAllText(Path.Combine(_t.Sub("home", ".config", "pen"), "config.toml"),
            "[env]\nMY_TEST_SECRET = \"s3cret value\"\n");
        var sub = _t.Sub("repo", "src");

        var (exitCode, stderr) = Run(sub, null, "npm", "test", "--", "-x");

        Assert.True(exitCode == 7, stderr);
        var args = ExecArgs;
        var attachId = args[Array.IndexOf(args, "--attach") + 1];
        Assert.Matches("^[0-9]+-[0-9a-f]{16}$", attachId);
        Assert.Equal(
            [
                "exec", "-i", "-u", "0", "-w", sub, "--detach-keys", AttachCommand.DetachKeys, "-e", "MY_TEST_SECRET",
                session.Container, "/usr/local/bin/pen-entrypoint", "--attach", attachId, "--", "npm", "test", "--",
                "-x",
            ],
            args);
        Assert.DoesNotContain(Calls, call => call.Contains("s3cret", StringComparison.Ordinal));
        Assert.Equal("s3cret value", File.ReadAllText(Path.Combine(_t.Path, "exec-secret")));
        Assert.Equal([attachId + ".lock"], File.ReadAllLines(Path.Combine(_t.Path, "exec-attach-files")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(session.AttachDir));
        Assert.False(SessionRegistry.HasAttached(session));
        Assert.True(session.IsOpen());
        Assert.DoesNotContain("ended", stderr);
    }

    [Fact]
    public void WithoutACommand_ItsTheLoginShellMatchingTheHosts_InTheSessionsDirFromElsewhere()
    {
        var session = Session("00000001");
        using var docker = Docker(session, "exit 0");

        var (exitCode, stderr) = Run(_t.Sub("elsewhere"), "00000001");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal(["-w", _repo], ExecArgs.Skip(4).Take(2));
        Assert.Equal(["--", "zsh", "-l"], ExecArgs[^3..]);
    }

    [Fact]
    public void ABrokenUserConfig_AttachesWithoutItsEnv_AndWarns()
    {
        var session = Session("00000001");
        using var docker = Docker(session, "exit 0");
        File.WriteAllText(Path.Combine(_t.Sub("home", ".config", "pen"), "config.toml"),
            "[env]\nMY_TEST_SECRET = \"x\"\nallow = [\n");

        var (exitCode, stderr) = Run(_repo, null, "true");

        Assert.True(exitCode == 0, stderr);
        Assert.Contains("pen: warning: attaching without the [env] in ~/.config/pen/config.toml, which can't be used\n",
            stderr);
        Assert.Contains("  hint: fix it for the next pen attach\n", stderr);
        Assert.DoesNotContain("-e", ExecArgs);
        Assert.Equal("unset", File.ReadAllText(Path.Combine(_t.Path, "exec-secret")));
    }

    /// <summary>
    /// pen attach never reads the project's .pen/ or .git/, which the agent can write: with both unreadable, it still
    /// attaches.
    /// </summary>
    [Fact]
    public void ItNeverReadsThePensDirOrGitConfig()
    {
        var session = Session("00000001");
        using var docker = Docker(session, "exit 0");
        var pen = _t.Sub("repo", ".pen");
        File.WriteAllText(Path.Combine(pen, "config.toml"), "[env]\nMY_TEST_SECRET = \"from .pen\"\n");
        var gitConfig = Path.Combine(_repo, ".git", "config");
        File.SetUnixFileMode(pen, UnixFileMode.None);
        File.SetUnixFileMode(gitConfig, UnixFileMode.None);
        try
        {
            var (exitCode, stderr) = Run(_t.Sub("repo", "src"), null, "true");

            Assert.True(exitCode == 0, stderr);
            Assert.Equal("unset", File.ReadAllText(Path.Combine(_t.Path, "exec-secret")));
        }
        finally
        {
            File.SetUnixFileMode(pen, (UnixFileMode)0b111_000_000);
            File.SetUnixFileMode(gitConfig, (UnixFileMode)0b110_000_000);
        }
    }

    /// <summary>
    /// When the container is gone after the command, pen attach says the session ended and passes the exit code on.
    /// </summary>
    [Fact]
    public void ASessionThatEndsUnderTheCommandIsSaidToHaveEnded()
    {
        var session = Session("00000001");
        using var docker = Docker(session, "touch gone; exit 137", running: "[ ! -e gone ]");

        var (exitCode, stderr) = Run(_repo, null, "sleep", "600");

        Assert.Equal(137, exitCode);
        Assert.EndsWith("pen: error: session 00000001 ended\n", stderr);
    }

    /// <summary>
    /// A command that fails as the last thing attached to a session whose agent has exited stops the container
    /// itself: its exit code is its own, and pen attach doesn't say the session ended under it.
    /// </summary>
    [Fact]
    public void ACommandThatFailsAsTheSessionStopsIsntSaidToHaveEndedWithIt()
    {
        var session = Session("00000001");
        using var docker = Docker(session, "touch gone; exit 1", running: "[ ! -e gone ]");

        var (exitCode, stderr) = Run(_repo, null, "false");

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("ended", stderr);
    }

    /// <summary>
    /// The last pen attach of a session whose Pen died while it ran ends the session as pen true would: once it has
    /// released its attach file and the gate, and still holding the project and worktree locks.
    /// </summary>
    [Fact]
    public async Task TheLastAttachOfASessionWhosePenDiedEndsIt()
    {
        var session = Session("00000001");
        var owner = _owners[^1];
        using var docker = Docker(session,
            $"touch exec-started; {WaitForRelease}; exit 4",
            running: "[ ! -e exec-release ]");
        var started = Path.Combine(_t.Path, "exec-started");

        var attach = Task.Run(() => Run(_repo, null, "make"));
        Assert.True(SpinWait.SpinUntil(() => File.Exists(started), TimeSpan.FromSeconds(20)), string.Join('\n', Calls));
        Assert.True(SessionRegistry.HasAttached(session));
        owner.Dispose();
        Assert.True(SessionRegistry.IsRunning(session));
        Assert.Equal(["00000001"], SessionRegistry.FindRunning(_project.Key, session.RuntimeDir).Select(s => s.Id));
        File.WriteAllText(Path.Combine(_t.Path, "exec-release"), "");
        var (exitCode, stderr) = await attach;

        Assert.Equal(4, exitCode);
        Assert.Contains("ending session 00000001, whose pen exited without ending it", stderr);
        Assert.False(session.IsOpen());
        Assert.Contains($"rm -f {session.Container}", Calls);
        Assert.DoesNotContain("pen: error", stderr);
    }

    /// <summary>
    /// A clock that releases the probe it holds, another Pen's lock on a session's session.lock, on a timestamp read
    /// once <paramref name="when"/> holds.
    /// </summary>
    private sealed class ReleasingProbes(Func<bool> when) : TimeProvider, IDisposable
    {
        private FileLock? _probe;

        /// <summary>Takes a probe of <paramref name="lockFile"/> exclusive, to release on a later read.</summary>
        public void Probe(string lockFile)
        {
            var probe = FileLock.TryTake(lockFile, exclusive: true);
            Assert.NotNull(probe);
            Interlocked.Exchange(ref _probe, probe)?.Dispose();
        }

        public override long GetTimestamp()
        {
            if (Volatile.Read(ref _probe) is not null && when())
                Interlocked.Exchange(ref _probe, null)?.Dispose();
            return base.GetTimestamp();
        }

        public void Dispose() => Interlocked.Exchange(ref _probe, null)?.Dispose();
    }

    /// <summary>
    /// Another Pen's probe of whether the session is running holds its session.lock exclusive for a moment. Probes held
    /// as the last pen attach of a session whose Pen died decides whether it's owned, and again as its recovery takes
    /// the lock to end it, don't make it take the session for owned: it waits each out and ends the session.
    /// </summary>
    [Fact]
    public async Task TheLastAttachWaitsOutAProbeOfTheSessionLock_AndEndsTheSession()
    {
        var session = Session("00000001");
        var owner = _owners[^1];
        using var docker = Docker(session,
            $"touch exec-started; {WaitForRelease}; exit 4",
            running: "[ ! -e exec-release ]");
        var release = Path.Combine(_t.Path, "exec-release");
        // Once the attach has released its attach file, as it decides and as it ends the session.
        bool Deciding() => File.Exists(release) && !Directory.EnumerateFiles(session.AttachDir, "*.lock").Any();
        using var clock = new ReleasingProbes(Deciding);
        var command = new AttachCommand(_host, new StartDir(_repo), RecipeCatalog.Embedded, clock)
        {
            CreateSignals = signalClock =>
            {
                // Recovery holds signals from before it takes session.lock.
                if (Deciding())
                    clock.Probe(session.LockFile);
                return new AttachSignals(signalClock);
            },
        };

        var attach = Task.Run(() => RunWith(command, null, "make"));
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(_t.Path, "exec-started")),
            TimeSpan.FromSeconds(20)), string.Join('\n', Calls));
        owner.Dispose();
        clock.Probe(session.LockFile);
        File.WriteAllText(release, "");
        var (exitCode, stderr) = await attach;

        Assert.Equal(4, exitCode);
        Assert.Contains("ending session 00000001, whose pen exited without ending it", stderr);
        Assert.False(session.IsOpen());
        Assert.Contains($"rm -f {session.Container}", Calls);
    }

    /// <summary>A pen attach that exits while the session's Pen runs leaves the session running.</summary>
    [Fact]
    public void AnAttachLeavesASessionWhosePenRunsRunning()
    {
        var session = Session("00000001");
        using var docker = Docker(session, "exit 0");

        var (exitCode, stderr) = Run(_repo, null, "true");

        Assert.True(exitCode == 0, stderr);
        Assert.True(session.IsOpen());
        Assert.True(SessionRegistry.IsOwned(session));
        Assert.DoesNotContain("ending session", stderr);
        Assert.DoesNotContain(Calls, call => call.StartsWith("rm ", StringComparison.Ordinal));
    }

    /// <summary>
    /// When the last pen attach of a session whose Pen died can't end it (its container can't be removed), it says
    /// why, and its exit code is still the command's.
    /// </summary>
    [Fact]
    public async Task ALastAttachThatCantEndTheSession_SaysWhy_AndKeepsTheCommandsExitCode()
    {
        var session = Session("00000001");
        var owner = _owners[^1];
        using var docker = new FakeDocker(_t, $$"""
            case "$1" in
              ps)
                case "$*" in
                  *status=running*) [ -e exec-release ] || echo '{{session.Container}}' ;;
                  *" -a "*) echo '{{session.Container}}' ;;
                esac ;;
              rm) echo 'Error response from daemon: cannot remove container' >&2; exit 1 ;;
              exec)
                case "$*" in *" --attach "*)
                  touch exec-started; {{WaitForRelease}}; exit 4 ;;
                esac ;;
            esac
            exit 0

            """);

        var attach = Task.Run(() => Run(_repo, null, "make"));
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(_t.Path, "exec-started")),
            TimeSpan.FromSeconds(20)), string.Join('\n', Calls));
        owner.Dispose();
        File.WriteAllText(Path.Combine(_t.Path, "exec-release"), "");
        var (exitCode, stderr) = await attach;

        Assert.True(exitCode == 4, stderr);
        Assert.Contains("ending session 00000001, whose pen exited without ending it", stderr);
        Assert.Contains($"pen: error: couldn't establish that {session.Container} has stopped", stderr);
        Assert.Contains("session 00000001 is retained for retry by the next pen command here", stderr);
        Assert.True(session.IsOpen());
    }

    /// <summary>
    /// While another pen attach holds a session whose Pen died, one that exits leaves it running, and the session
    /// ends once that one has gone too.
    /// </summary>
    [Fact]
    public async Task AnAttachThatIsntTheLastLeavesTheSessionRunning()
    {
        var session = Session("00000001");
        using var docker = Docker(session,
            $"touch exec-started; {WaitForRelease}; exit 0");
        var otherGate = FileLock.TryTakeExisting(session.AttachGateFile, exclusive: false, out _);
        var otherFile = AttachFile.Create(session);

        var attach = Task.Run(() => Run(_repo, null, "true"));
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(_t.Path, "exec-started")),
            TimeSpan.FromSeconds(20)), string.Join('\n', Calls));
        _owners[^1].Dispose();
        File.WriteAllText(Path.Combine(_t.Path, "exec-release"), "");
        var (exitCode, stderr) = await attach;

        Assert.True(exitCode == 0, stderr);
        Assert.True(session.IsOpen());
        Assert.True(SessionRegistry.IsRunning(session));
        Assert.DoesNotContain("ending session", stderr);
        Assert.DoesNotContain("attached", stderr);

        otherFile.Dispose();
        otherGate!.Dispose();
        Assert.False(SessionRegistry.IsRunning(session));
    }

    /// <summary>A signal while recovery runs stops pen attach once it's done, before the command starts.</summary>
    [Fact]
    public void ASignalDuringRecovery_StopsPenAttachBeforeTheCommandStarts()
    {
        var session = Session("00000001");
        using var docker = Docker(session, "exit 0");

        var (exitCode, stderr) = RunWith(InterruptedAt(1), null, "true");

        Assert.True(exitCode == 1, stderr);
        Assert.Contains("pen: stopped before the command started\n", stderr);
        Assert.DoesNotContain(Calls, call => call.Contains(" --attach ", StringComparison.Ordinal));
    }

    /// <summary>A signal held before the docker exec starts stops pen attach instead of starting it.</summary>
    [Fact]
    public void ASignalBeforeTheDockerExecStarts_StopsPenAttachBeforeTheCommandStarts()
    {
        var session = Session("00000001");
        using var docker = Docker(session, "exit 0");

        var (exitCode, stderr) = RunWith(InterruptedAt(2), null, "true");

        Assert.True(exitCode == 1, stderr);
        Assert.Contains("pen: stopped before the command started\n", stderr);
        Assert.DoesNotContain(Calls, call => call.Contains(" --attach ", StringComparison.Ordinal));
        Assert.False(SessionRegistry.HasAttached(session));
    }

    /// <summary>
    /// A docker exec Docker refused as the container was paused isn't started again when a signal came while it ran:
    /// the signal never reached a command.
    /// </summary>
    [Fact]
    public async Task ARefusalAsPausedAfterASignal_IsntStartedAgain()
    {
        var session = Session("00000001");
        using var docker = new FakeDocker(_t, $$"""
            case "$1" in
              ps)
                case "$*" in *status=running* | *status=paused*) echo '{{session.Container}}' ;; esac ;;
              info) echo '2026-12-02T10:00:00.123456789Z' ;;
              events) echo '1 create' ;;
              exec)
                case "$*" in *" --attach "*)
                  touch exec-started; {{WaitForRelease}}; exit 1 ;;
                esac ;;
            esac
            exit 0

            """);
        AttachSignals? running = null;
        var made = 0;
        var attach = new AttachCommand(_host, new StartDir(_repo), RecipeCatalog.Embedded, TimeProvider.System)
        {
            CreateSignals = clock =>
            {
                var signals = new AttachSignals(clock);
                if (++made == 2)
                    Volatile.Write(ref running, signals);
                return signals;
            },
        };

        var run = Task.Run(() => RunWith(attach, null, "make"));
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(_t.Path, "exec-started")),
            TimeSpan.FromSeconds(20)), string.Join('\n', Calls));
        Volatile.Read(ref running)!.Receive(PosixSignal.SIGINT);
        File.WriteAllText(Path.Combine(_t.Path, "exec-release"), "");
        var (exitCode, stderr) = await run;

        Assert.True(exitCode == 1, stderr);
        Assert.Contains("pen: stopped before the command started\n", stderr);
        Assert.DoesNotContain("was paused", stderr);
        Assert.Single(Calls, call => call.Contains(" --attach ", StringComparison.Ordinal));
    }

    [Fact]
    public void TheExecsArgumentsAskForATerminalOnlyOnOne()
    {
        var withTerminal = AttachCommand.CreateExecArgs("c", "1-ab", "/p", ["A", "B"], terminal: true, ["x", "--y"]);
        var without = AttachCommand.CreateExecArgs("c", "1-ab", "/p", [], terminal: false, ["--z"]);

        Assert.Equal(
            ["exec", "-i", "-t", "-u", "0", "-w", "/p", "--detach-keys", AttachCommand.DetachKeys, "-e", "A", "-e", "B",
                "c", "/usr/local/bin/pen-entrypoint", "--attach", "1-ab", "--", "x", "--y"],
            withTerminal);
        Assert.Equal(
            ["exec", "-i", "-u", "0", "-w", "/p", "--detach-keys", AttachCommand.DetachKeys, "c",
                "/usr/local/bin/pen-entrypoint", "--attach", "1-ab", "--", "--z"],
            without);
        // Ctrl-P, docker's default first detach key, isn't held back.
        Assert.DoesNotContain("ctrl-p", AttachCommand.DetachKeys, StringComparison.Ordinal);
    }

    /// <summary>
    /// --signal runs as root, by the entrypoint's full path, so a PATH from the user's [env] in the container can't
    /// make docker exec run another pen-entrypoint.
    /// </summary>
    [Fact]
    public void TheSignalsExecRunsTheEntrypointByItsFullPath()
    {
        Assert.Equal(
            ["exec", "-u", "0", "c", "/usr/local/bin/pen-entrypoint", "--signal", "1-ab", "INT"],
            AttachSignals.CreateExecArgs("c", "1-ab", PosixSignal.SIGINT));
        Assert.Equal(
            ["QUIT", "HUP", "TERM"],
            new[] { PosixSignal.SIGQUIT, PosixSignal.SIGHUP, PosixSignal.SIGTERM }
                .Select(signal => AttachSignals.CreateExecArgs("c", "1-ab", signal)[^1]));
    }

    [Fact]
    public void ASignalsExitCodeIsAShells()
    {
        Assert.Equal(
            [129, 130, 131, 143],
            new[] { PosixSignal.SIGHUP, PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGTERM }
                .Select(AttachSignals.ExitCodeFor));
    }

    /// <summary>
    /// The docker exec client's exits, each with pen attach's exit code for it: after a signal, its own reactions (0,
    /// 2 after QUIT, 128+n for the signal, and 137 or 143 once pen attach has stopped it) give 128+n; any other code
    /// is the command's.
    /// </summary>
    /// <param name="signal">The first signal pen attach got, or NONE.</param>
    /// <param name="killed">Whether pen attach's own SIGTERM or SIGKILL ended the client.</param>
    /// <param name="expected">pen attach's exit codes for the client's exits 0, 2, 128+n, 137, 143 and 7.</param>
    [Theory]
    [InlineData("NONE", false, "0 2 128 137 143 7")]
    [InlineData("NONE", true, "0 2 128 137 143 7")]
    [InlineData("INT", false, "130 2 130 137 143 7")]
    [InlineData("INT", true, "130 2 130 130 130 7")]
    [InlineData("QUIT", false, "131 131 131 137 143 7")]
    [InlineData("QUIT", true, "131 131 131 131 131 7")]
    [InlineData("TERM", false, "143 2 143 137 143 7")]
    [InlineData("TERM", true, "143 2 143 143 143 7")]
    [InlineData("HUP", false, "129 2 129 137 143 7")]
    [InlineData("HUP", true, "129 2 129 129 129 7")]
    public void TheClientsExitIsTheCommandsUnlessItsItsOwnReactionToTheSignal(
        string signal, bool killed, string expected)
    {
        PosixSignal? got = signal switch
        {
            "INT" => PosixSignal.SIGINT,
            "QUIT" => PosixSignal.SIGQUIT,
            "TERM" => PosixSignal.SIGTERM,
            "HUP" => PosixSignal.SIGHUP,
            _ => null,
        };
        int? signalled = got is { } some ? AttachSignals.ExitCodeFor(some) : null;
        int[] exits = [0, 2, signalled ?? 128, 137, 143, 7];

        PosixSignal[] signals = got is { } one ? [one] : [];
        var outcomes = exits.Select(exit => AttachOutcome.Decide(signals, killed, exit)).ToList();

        Assert.Equal(expected, string.Join(' ', outcomes.Select(outcome => outcome.ExitCode)));
        // Interrupted exactly when pen attach's exit code is the signal's.
        Assert.Equal(
            outcomes.Select(outcome => outcome.ExitCode == signalled ? got : null),
            outcomes.Select(outcome => outcome.Interruption));
    }

    /// <summary>
    /// After several signals, the client's own reaction to any of them gives the first one's 128+n: a group SIGQUIT or
    /// SIGHUP after a SIGINT to pen attach alone, which the command ignored, still leaves the command running.
    /// </summary>
    [Fact]
    public void AfterSeveralSignals_TheClientsReactionToAnyIsntTakenForTheCommands()
    {
        PosixSignal[] intThenQuit = [PosixSignal.SIGINT, PosixSignal.SIGQUIT];
        PosixSignal[] intThenHup = [PosixSignal.SIGINT, PosixSignal.SIGHUP];

        Assert.Equal(new(130, PosixSignal.SIGINT), AttachOutcome.Decide(intThenQuit, false, 2));
        Assert.Equal(new(130, PosixSignal.SIGINT), AttachOutcome.Decide(intThenQuit, false, 131));
        Assert.Equal(new(130, PosixSignal.SIGINT), AttachOutcome.Decide(intThenHup, false, 129));
        Assert.Equal(
            new(129, PosixSignal.SIGHUP), AttachOutcome.Decide([PosixSignal.SIGHUP, .. intThenQuit], false, 2));
        Assert.Equal(new(2, null), AttachOutcome.Decide(intThenHup, false, 2));
        Assert.Equal(new(7, null), AttachOutcome.Decide(intThenQuit, false, 7));
    }

    /// <summary>A fake docker whose --signal says the attach isn't registered until its call number
    /// <paramref name="registeredAt"/>, then succeeds; or, given <paramref name="failure"/>, always fails with
    /// it.</summary>
    private FakeDocker SignalDocker(int registeredAt = int.MaxValue, int failure = AttachSignals.NotRegistered) =>
        new(_t, $$"""
            case "$*" in *" --signal "*)
              n=$(grep -c -e ' --signal ' calls)
              if [ "$n" -ge {{registeredAt}} ]; then exit 0; fi
              exit {{failure}} ;;
            esac
            exit 0

            """);

    private int SignalCalls => Calls.Count(call => call.Contains(" --signal ", StringComparison.Ordinal));

    /// <summary>Tracks a docker exec that has exited at once, as on a group signal, and gives it a signal.</summary>
    /// <param name="signals">The signals.</param>
    /// <param name="started">When it started, on the system clock; by default now.</param>
    /// <param name="giveUp">Whether its exit was the command's, so the tries stop.</param>
    /// <returns>The first signal, whether pen attach stopped it, and whether the signal got through.</returns>
    private (PosixSignal? First, bool Killed, bool PassedOn) Forward(
        AttachSignals signals, long? started = null, bool giveUp = false)
    {
        var runtimeDir = _t.Sub("runtime");
        using var client = Proc.Start(Proc.CreateStartInfo("true", []));
        signals.Track("c", runtimeDir, "1-ab", client, started ?? TimeProvider.System.GetTimestamp());
        signals.Receive(PosixSignal.SIGINT);
        var status = client.WaitForExitStatus();
        var (got, killed) = signals.Untrack(status);
        return (got is [var first, ..] ? first : null, killed, signals.FinishForwarding(giveUp));
    }

    [Fact]
    public void EachSignalADockerExecGetsIsRecordedOnce_FirstComeFirst()
    {
        using var docker = SignalDocker(registeredAt: 1);
        using var signals = new AttachSignals(TimeProvider.System);
        using var client = Proc.Start(Proc.CreateStartInfo("true", []));

        signals.Track("c", _t.Sub("runtime"), "1-ab", client, TimeProvider.System.GetTimestamp());
        foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGHUP, PosixSignal.SIGINT })
            signals.Receive(signal);
        var (got, killed) = signals.Untrack(client.WaitForExitStatus());

        Assert.Equal([PosixSignal.SIGINT, PosixSignal.SIGHUP], got);
        Assert.False(killed);
        Assert.True(signals.FinishForwarding(giveUp: false));
    }

    /// <summary>
    /// A signal that waits for the attach to register is noted once a retry finds it still unregistered, and not when
    /// the first retry gets through.
    /// </summary>
    [Fact]
    public void ASignalThatWaitsForTheCommandIsNoted_OnceARetryFindsItUnregistered()
    {
        string Forwarded(int registeredAt)
        {
            File.Delete(Path.Combine(_t.Path, "calls"));
            using var docker = SignalDocker(registeredAt);
            using var signals = new AttachSignals(TimeProvider.System);
            return CapturingStderr(() => Assert.True(Forward(signals).PassedOn));
        }

        Assert.Equal("", Forwarded(registeredAt: 2));
        Assert.Equal("pen: passing SIGINT on once the command starts (up to 105 s)\n", Forwarded(registeredAt: 4));
    }

    [Fact]
    public void ASignalIsTriedAgainUntilTheAttachRegisters_ThoughItsDockerExecHasExited()
    {
        using var docker = SignalDocker(registeredAt: 4);
        using var signals = new AttachSignals(TimeProvider.System);

        var (first, killed, passedOn) = Forward(signals);

        Assert.Equal(((PosixSignal?)PosixSignal.SIGINT, false, true), (first, killed, passedOn));
        Assert.Equal(4, SignalCalls);
    }

    [Fact]
    public void ASignalIsntTriedAgainPastTheRegistrationWindow()
    {
        using var docker = SignalDocker();
        using var signals = new AttachSignals(TimeProvider.System);
        var clock = TimeProvider.System;
        var longAgo = clock.GetTimestamp()
            - (long)((AttachSignals.RegistrationWindow.TotalSeconds + 1) * clock.TimestampFrequency);

        Assert.False(Forward(signals, longAgo).PassedOn);
        Assert.Equal(1, SignalCalls);
    }

    [Fact]
    public void ASignalForAnAttachThatHasEnded_OrThatDockerCantReach_IsntTriedAgain()
    {
        using var docker = SignalDocker(failure: 1);
        using var signals = new AttachSignals(TimeProvider.System);

        Assert.False(Forward(signals).PassedOn);
        Assert.Equal(1, SignalCalls);
    }

    [Fact]
    public void GivingUp_StopsTheTries()
    {
        using var docker = SignalDocker();
        using var signals = new AttachSignals(TimeProvider.System);
        var clock = TimeProvider.System;
        var started = clock.GetTimestamp();

        Assert.False(Forward(signals, giveUp: true).PassedOn);
        Assert.True(clock.GetElapsedTime(started) < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void ASignalWhileNoDockerExecIsTrackedIsHeld_ThenPassedOnToTheNext_WhoseSignalsAreItsOwn()
    {
        using var docker = SignalDocker(registeredAt: 1);
        using var signals = new AttachSignals(TimeProvider.System);
        var runtimeDir = _t.Sub("runtime");

        signals.Receive(PosixSignal.SIGQUIT);
        Assert.True(signals.IsHolding);

        using (var client = Proc.Start(Proc.CreateStartInfo("true", [])))
        {
            signals.Track("c", runtimeDir, "1-ab", client, TimeProvider.System.GetTimestamp());
            Assert.False(signals.IsHolding);
            var (got, killed) = signals.Untrack(client.WaitForExitStatus());
            Assert.Equal([PosixSignal.SIGQUIT], got);
            Assert.False(killed);
            Assert.True(signals.FinishForwarding(giveUp: false));
        }
        Assert.Equal(1, SignalCalls);
        Assert.EndsWith(" --signal 1-ab QUIT", Calls[^1], StringComparison.Ordinal);

        using (var client = Proc.Start(Proc.CreateStartInfo("true", [])))
        {
            signals.Track("c", runtimeDir, "1-ab", client, TimeProvider.System.GetTimestamp());
            var (got, killed) = signals.Untrack(client.WaitForExitStatus());
            Assert.Empty(got);
            Assert.False(killed);
            Assert.False(signals.FinishForwarding(giveUp: true));
        }
        Assert.False(signals.IsHolding);
    }

    private static readonly DateTimeOffset WindowStart = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    /// <summary>The daemon's events as docker events --format '{{.TimeNano}} {{.Action}}' gives them.</summary>
    private static string Events(params (long Seconds, string Action)[] events) =>
        string.Concat(events.Select(e => $"{e.Seconds}000000000 {e.Action}\n"));

    [Fact]
    public void EventsFromBeforeTheWindowWithoutTheExecsCreation_ShowItWasntCreated() =>
        Assert.True(AttachCommand.ShowNoCreation(
            Events((1_799_999_999, "exec_die"),
                (1_800_000_001, "exec_create: /usr/local/bin/pen-entrypoint --attach 1-other -- true"),
                (1_800_000_002, "pause")),
            "1-ab", WindowStart));

    [Fact]
    public void TheExecsCreation_ShowsItMayHaveRun()
    {
        Assert.False(AttachCommand.ShowNoCreation(
            Events((1_799_999_999, "exec_die"),
                (1_800_000_001, "exec_create: /usr/local/bin/pen-entrypoint --attach 1-ab -- sh -c 'a\nb'"),
                (1_800_000_002, "pause")),
            "1-ab", WindowStart));
    }

    /// <summary>
    /// The daemon keeps only its latest events: with none left from before the window, the creation may have been
    /// dropped, so the exec may have run.
    /// </summary>
    [Fact]
    public void EventsThatDontReachBackToTheWindow_DontShowItWasntCreated()
    {
        Assert.False(AttachCommand.ShowNoCreation(Events((1_800_000_000, "x"), (1_800_000_003, "pause")).Replace(
            "1800000000000000000", "1800000000000000001", StringComparison.Ordinal), "1-ab", WindowStart));
        Assert.False(AttachCommand.ShowNoCreation(Events((1_800_000_001, "exec_die"), (1_800_000_002, "pause")),
            "1-ab", WindowStart));
        Assert.False(AttachCommand.ShowNoCreation("", "1-ab", WindowStart));
        Assert.False(AttachCommand.ShowNoCreation("garbage pause\n", "1-ab", WindowStart));
        Assert.True(AttachCommand.ShowNoCreation(Events((1_800_000_000, "x")), "1-ab", WindowStart));
    }

    [Fact]
    public void AnAttachFilesIdIsWhatTheEntrypointTakes()
    {
        var session = Session("00000001");
        using var file = AttachFile.Create(session);

        Assert.Matches("^[0-9]+-[0-9a-f]{16}$", file.Id);
        Assert.Equal(file.Id + ".lock", Path.GetFileName(file.Path));
    }
}

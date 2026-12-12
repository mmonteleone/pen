namespace Pen.Tests;

// Takes session locks: runs alone, with the other lock tests.
[Collection(nameof(LockAndProcessTests))]
public class PsTests
{
    /// <summary>Formats pen ps's table as it's written without color, header first.</summary>
    private static string Render(HostEnv host, IEnumerable<SessionDir> sessions, DateTime now) =>
        OutputStyle.FormatTable(PsCommand.Header, PsCommand.ListRows(host, sessions, now), "  ", true, false) + "\n";

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    private static readonly DateTime Now = new(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>An open session under <paramref name="key"/>; its lock is held (running) unless dead.</summary>
    private static FileLock? Session(HostEnv host, string key, string id, string projectDir, string[]? command, DateTime? started, bool docker = false, bool dead = false, int[]? ports = null, ToolSpec[]? tools = null, bool? openEgress = null)
    {
        var s = new SessionDir(key, Path.Combine(host.GetRuntimeDir(key), "sessions", id));
        Directory.CreateDirectory(s.Path);
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={projectDir}\nPEN_PROJECT={key}\n");
        if (command != null) s.WriteCommand(command);
        if (started is { } t) s.WriteStarted(t);
        if (docker) File.WriteAllText(s.DockerMarker, "");
        if (ports != null) s.WritePorts(ports);
        if (tools != null) s.WriteTools(tools, []);
        if (openEgress is { } open) ProxyTestFiles.WriteConfig(s, new([], open, [], []));
        File.WriteAllText(s.ComposeFile, "");
        return dead ? null : FileLock.TryTake(s.LockFile, exclusive: true);
    }

    [Fact]
    public void CommandAndStartedRoundTrip()
    {
        using var t = new TempDir();
        var s = new SessionDir("k", t.Sub("s"));
        Assert.Null(s.ReadCommand()!);
        Assert.Null(s.ReadStarted());
        s.WriteCommand(["bash", "-c", "echo a\necho b"]);
        s.WriteStarted(Now);
        Assert.Equal(["bash", "-c", "echo a\necho b"], s.ReadCommand()!);
        Assert.Equal(Now, s.ReadStarted());
        Assert.Equal(DateTimeKind.Utc, s.ReadStarted()!.Value.Kind);
        s.WriteCommand([]);
        Assert.Equal([], s.ReadCommand()!);
    }

    [Fact]
    public void RunHonorsShowHeader()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var lease = Session(host, "pen-a-11111111", "bbbb0001", "/srv/a", ["claude"], Now.AddMinutes(-5));
        string Capture(bool showHeader)
        {
            var stdout = Console.Out;
            var captured = new StringWriter();
            Console.SetOut(captured);
            try { new PsCommand(host, new FixedClock(Now)).Run(showHeader); }
            finally { Console.SetOut(stdout); }
            return captured.ToString();
        }

        var without = Capture(false).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var with = Capture(true).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(without);
        Assert.Contains("bbbb0001", without[0]);
        Assert.Equal(2, with.Length);
        // Piped, the cells are separated by tabs rather than aligned.
        Assert.Equal(string.Join('\t', PsCommand.Header), with[0]);
        Assert.StartsWith("/srv/a\tbbbb0001\t", without[0]);
        Assert.Equal(without[0], with[1]);
    }

    [Fact]
    public void ListsRunningSessionsOfEveryProject_ByProjectThenAge()
    {
        using var t = new TempDir();
        var host = t.Host();
        var b = Path.Combine(host.Home, "src", "b");
        using var l1 = Session(host, "pen-b-22222222", "aaaa0001", b, ["claude"], Now.AddMinutes(-5));
        using var l2 = Session(host, "pen-b-22222222", "aaaa0002", b, [], Now.AddHours(-3).AddMinutes(-7), docker: true, tools: [new("a", "1"), new("b", "2")]);
        using var l3 = Session(host, "pen-a-11111111", "bbbb0001", "/srv/a", ["npm", "run", "dev server"], Now.AddDays(-2).AddHours(-4), ports: [5173, 3000], openEgress: true);
        using var dead = Session(host, "pen-a-11111111", "bbbb0002", "/srv/a", ["dead"], Now, dead: true);

        var sessions = SessionRegistry.FindRunningEverywhere(host);
        Assert.Equal(3, sessions.Count);
        Assert.Equal("""
            PROJECT  SESSION   DOCKER  EGRESS  PORTS      TOOLS    AGE    COMMAND
            /srv/a   bbbb0001          open    5173,3000           2d04h  npm run 'dev server'
            ~/src/b  aaaa0002  docker                     a:1,b:2  3h07m  (shell)
            ~/src/b  aaaa0001                                      5m     claude

            """, Render(host, sessions, Now));
    }

    [Fact]
    public void ASessionFromAnOlderPenShowsQuestionMarks()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var l = Session(host, "pen-a-11111111", "cccc0001", "/srv/a", command: null, started: null);
        Assert.EndsWith("/srv/a   cccc0001                                ?    ?\n", Render(host, SessionRegistry.FindRunningEverywhere(host), Now));
    }

    [Fact]
    public void OnlyAnOpenEgressFileThatOpensMarksTheSession()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var closed = Session(host, "pen-a-11111111", "dddd0001", "/srv/a", ["a"], Now, openEgress: false);
        using var open = Session(host, "pen-a-11111111", "dddd0002", "/srv/a", ["b"], Now.AddSeconds(1), openEgress: true);
        using var old = Session(host, "pen-a-11111111", "dddd0003", "/srv/a", ["c"], Now.AddSeconds(2));
        var rows = Render(host, SessionRegistry.FindRunningEverywhere(host), Now.AddSeconds(5)).Split('\n');
        Assert.Equal("PROJECT  SESSION   DOCKER  EGRESS  PORTS  TOOLS  AGE  COMMAND", rows[0]);
        Assert.Equal("/srv/a   dddd0001                                5s   a", rows[1]);
        Assert.Equal("/srv/a   dddd0002          open                  4s   b", rows[2]);
        Assert.Equal("/srv/a   dddd0003                                3s   c", rows[3]);
    }

    /// <summary>
    /// A session whose agent container its project's paused file lists is marked paused; a dind name, or another
    /// project's file, marks nothing.
    /// </summary>
    [Fact]
    public void ASessionTheProjectsPausedFileListsIsMarked()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var paused = Session(host, "pen-a-11111111", "eeee0001", "/srv/a", ["a"], Now);
        using var dind = Session(host, "pen-a-11111111", "eeee0002", "/srv/a", ["b"], Now.AddSeconds(1), docker: true);
        using var other = Session(host, "pen-b-22222222", "eeee0003", "/srv/b", ["c"], Now.AddSeconds(2));
        File.WriteAllText(SessionPause.GetPausedFile(host.GetRuntimeDir("pen-a-11111111")),
            "pen-a-11111111-eeee0001-agent\npen-a-11111111-eeee0002-dind\npen-b-22222222-eeee0003-agent\n");
        using var docker = new FakeDocker(t, PausedBody("pen-a-11111111-eeee0001-agent"));
        var rows = Render(host, SessionRegistry.FindRunningEverywhere(host), Now.AddSeconds(5)).Split('\n');
        Assert.Equal("PROJECT  SESSION            DOCKER  EGRESS  PORTS  TOOLS  AGE  COMMAND", rows[0]);
        Assert.Equal("/srv/a   eeee0001 (paused)                                5s   a", rows[1]);
        Assert.Equal("/srv/a   eeee0002           docker                        4s   b", rows[2]);
        Assert.Equal("/srv/b   eeee0003                                         3s   c", rows[3]);
    }

    /// <summary>
    /// A session its own pen has paused while its proxy isn't ready is marked paused, once Docker says it is.
    /// </summary>
    [Fact]
    public void ASessionPausedWhileItsProxyIsntReadyIsMarked()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var paused = Session(host, "pen-a-11111111", "eeee0001", "/srv/a", ["a"], Now);
        using var running = Session(host, "pen-a-11111111", "eeee0002", "/srv/a", ["b"], Now.AddSeconds(1));
        foreach (var id in (string[])["eeee0001", "eeee0002"])
        {
            var session = new SessionDir("pen-a-11111111",
                Path.Combine(host.GetRuntimeDir("pen-a-11111111"), "sessions", id));
            File.WriteAllText(session.ProxyPausedMarker, "");
        }
        using var docker = new FakeDocker(t, PausedBody("pen-a-11111111-eeee0001-agent"));
        var rows = Render(host, SessionRegistry.FindRunningEverywhere(host), Now.AddSeconds(5)).Split('\n');
        Assert.Equal("/srv/a   eeee0001 (paused)                                5s   a", rows[1]);
        Assert.Equal("/srv/a   eeee0002                                         4s   b", rows[2]);
    }

    /// <summary>Holds <paramref name="count"/> attach files in session <paramref name="id"/>.</summary>
    private static AttachFile[] Attach(HostEnv host, string key, string id, int count)
    {
        var s = new SessionDir(key, Path.Combine(host.GetRuntimeDir(key), "sessions", id));
        Directory.CreateDirectory(s.AttachDir);
        return [.. Enumerable.Range(0, count).Select(_ => AttachFile.Create(s))];
    }

    /// <summary>
    /// A session with pen attaches running is marked with how many; one whose attach files' holders died isn't.
    /// </summary>
    [Fact]
    public void ASessionWithAttachedShellsIsMarkedWithTheirCount()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var two = Session(host, "pen-a-11111111", "abab0001", "/srv/a", ["a"], Now);
        using var one = Session(host, "pen-a-11111111", "abab0002", "/srv/a", ["b"], Now.AddSeconds(1));
        using var none = Session(host, "pen-a-11111111", "abab0003", "/srv/a", ["c"], Now.AddSeconds(2));
        AttachFile[] attached =
            [.. Attach(host, "pen-a-11111111", "abab0001", 2), .. Attach(host, "pen-a-11111111", "abab0002", 1)];
        var stale = new SessionDir("pen-a-11111111",
            Path.Combine(host.GetRuntimeDir("pen-a-11111111"), "sessions", "abab0003"));
        Directory.CreateDirectory(stale.AttachDir);
        File.WriteAllText(Path.Combine(stale.AttachDir, "4242-00000000deadbeef.lock"), "");
        try
        {
            var rows = Render(host, SessionRegistry.FindRunningEverywhere(host), Now.AddSeconds(5)).Split('\n');
            Assert.Equal("PROJECT  SESSION                DOCKER  EGRESS  PORTS  TOOLS  AGE  COMMAND", rows[0]);
            Assert.Equal("/srv/a   abab0001 (2 attached)                                5s   a", rows[1]);
            Assert.Equal("/srv/a   abab0002 (1 attached)                                4s   b", rows[2]);
            Assert.Equal("/srv/a   abab0003                                             3s   c", rows[3]);
        }
        finally
        {
            foreach (var file in attached)
                file.Dispose();
        }
    }

    /// <summary>
    /// A paused session with attached shells carries both marks in one, and a session whose Pen exited is listed and
    /// marked so while shells are attached to it; the columns stay tab-separated when piped.
    /// </summary>
    [Fact]
    public void APausedSessionWithAttachedShellsIsMarkedWithBoth()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var owned = Session(host, "pen-a-11111111", "cdcd0001", "/srv/a", ["a"], Now);
        using var ownerless = Session(host, "pen-a-11111111", "cdcd0002", "/srv/a", ["b"], Now.AddSeconds(1),
            dead: true);
        var ownerlessDir = new SessionDir("pen-a-11111111",
            Path.Combine(host.GetRuntimeDir("pen-a-11111111"), "sessions", "cdcd0002"));
        File.WriteAllText(ownerlessDir.AttachGateFile, "");
        using var gate = FileLock.TryTake(ownerlessDir.AttachGateFile, exclusive: false);
        File.WriteAllText(SessionPause.GetPausedFile(host.GetRuntimeDir("pen-a-11111111")),
            "pen-a-11111111-cdcd0001-agent\n");
        using var docker = new FakeDocker(t, PausedBody("pen-a-11111111-cdcd0001-agent"));
        AttachFile[] attached =
            [.. Attach(host, "pen-a-11111111", "cdcd0001", 2), .. Attach(host, "pen-a-11111111", "cdcd0002", 1)];
        try
        {
            var sessions = SessionRegistry.FindRunningEverywhere(host);
            var rows = Render(host, sessions, Now.AddSeconds(5)).Split('\n');
            Assert.Equal("/srv/a   cdcd0001 (paused, 2 attached)                                    5s   a", rows[1]);
            Assert.Equal("/srv/a   cdcd0002 (pen exited, 1 attached)                                4s   b", rows[2]);
            var piped = PsCommand.ListRows(host, sessions, Now.AddSeconds(5));
            Assert.Equal(["/srv/a", "cdcd0001 (paused, 2 attached)", "", "", "", "", "5s", "a"], piped[0]);
        }
        finally
        {
            foreach (var file in attached)
                file.Dispose();
        }
    }

    /// <summary>A docker that lists only these containers as paused.</summary>
    private static string PausedBody(params string[] paused) => $$"""
        case "$*" in *status=paused*) for name in {{string.Join(' ', paused)}}; do
          case "$4" in "name=^/?$name\$") echo "$name" ;; esac
        done ;; esac
        exit 0

        """;

    /// <summary>A paused file that lists a container Docker says is running, as after a crash before pausing, marks nothing.</summary>
    [Fact]
    public void ASessionTheFileListsButDockerSaysIsRunningIsNotMarked()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var running = Session(host, "pen-a-11111111", "ffff0001", "/srv/a", ["a"], Now);
        File.WriteAllText(SessionPause.GetPausedFile(host.GetRuntimeDir("pen-a-11111111")),
            "pen-a-11111111-ffff0001-agent\n");
        using var docker = new FakeDocker(t, PausedBody());
        var rows = Render(host, SessionRegistry.FindRunningEverywhere(host), Now.AddSeconds(5)).Split('\n');
        Assert.Equal("/srv/a   ffff0001                                5s   a", rows[1]);
    }

    /// <summary>When docker can't be asked, pen ps still lists the session, unmarked.</summary>
    [Fact]
    public void WhenDockerFails_TheSessionIsListedUnmarked()
    {
        using var t = new TempDir();
        var host = t.Host();
        using var running = Session(host, "pen-a-11111111", "ffff0001", "/srv/a", ["a"], Now);
        File.WriteAllText(SessionPause.GetPausedFile(host.GetRuntimeDir("pen-a-11111111")),
            "pen-a-11111111-ffff0001-agent\n");
        using var docker = new FakeDocker(t, "exit 1\n");
        var rows = Render(host, SessionRegistry.FindRunningEverywhere(host), Now.AddSeconds(5)).Split('\n');
        Assert.Equal("/srv/a   ffff0001                                5s   a", rows[1]);
    }

    [Fact]
    public void PortsRoundTrip()
    {
        using var t = new TempDir();
        var s = new SessionDir("k", t.Sub("s"));
        Assert.Empty(s.ReadPorts()); // a session from an older Pen
        s.WritePorts([8765, 3000]);
        Assert.Equal("8765\n3000\n", File.ReadAllText(s.PortsFile));
        Assert.Equal([8765, 3000], s.ReadPorts());
        s.WritePorts([]);
        Assert.Equal("", File.ReadAllText(s.PortsFile));
        Assert.Empty(s.ReadPorts());
    }

    /// <summary>
    /// A session kept open because its end check couldn't finish has ended, so it isn't listed, and no note says none
    /// are running, but pen ps warns of it: a check of its working tree, or a docker session's check of Git. When its project dir isn't there any more, no pen command can check it again, so the hint says how
    /// to end it.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RunWarnsOfASessionWhoseEndCheckIsPending(bool docker, bool gone)
    {
        using var t = new TempDir();
        var host = t.Host();
        var dir = gone ? Path.Combine(t.Path, "gone") : t.Sub("a");
        _ = Session(host, "pen-a-11111111", "bbbb0001", dir, ["claude"], Now.AddMinutes(-5), docker, dead: true);
        var pending = new SessionDir("pen-a-11111111", Path.Combine(host.GetRuntimeDir("pen-a-11111111"), "sessions",
            "bbbb0001"));
        pending.WriteTrustedRoots([]);
        File.WriteAllText(pending.EndCheckPendingMarker, "");
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try { new PsCommand(host, new FixedClock(Now)).Run(showHeader: true); }
        finally { Console.SetError(stderr); }

        var hint = gone
            ? $"  hint: {dir} isn't there any more, so no pen command checks it again: if the project was moved, " +
                "inspect its .git and any repos nested in it by hand, then end the session with rm -r " +
                $"{Shell.Quote(pending.Path)}\n"
            : "  hint: run pen true there to see what it couldn't check\n";
        Assert.Equal((docker
            ? $"pen: warning: session bbbb0001 ended, but pen couldn't finish checking Git in {dir}\n" +
                "  Git run there could run code the sandbox planted where the check couldn't look. The next pen " +
                "command there checks again, and no session starts there until that check finishes.\n"
            : $"pen: warning: session bbbb0001 ended, but pen couldn't check all of {dir} for repos its sandbox made\n" +
                "  Git run there could use a repo the sandbox planted where the check couldn't look. The next pen " +
                "command there checks again, and no session starts there until that check finishes.\n") +
            hint, captured.ToString());
    }

    /// <summary>Runs pen ps, capturing what it writes to stdout and to stderr.</summary>
    private static (string Stdout, string Stderr) RunPs(HostEnv host)
    {
        var stdout = Console.Out;
        var stderr = Console.Error;
        var capturedOut = new StringWriter();
        var capturedErr = new StringWriter();
        Console.SetOut(capturedOut);
        Console.SetError(capturedErr);
        try { new PsCommand(host, new FixedClock(Now)).Run(showHeader: false); }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
        return (capturedOut.ToString(), capturedErr.ToString());
    }

    [Fact]
    public void RunSaysNoSessionsRunning_OnlyWhenNoneIsOpen()
    {
        using var t = new TempDir();
        Assert.Equal(("", "pen: no sessions running\n"), RunPs(t.Host()));
    }

    /// <summary>
    /// A session whose Pen has exited with no shells attached is listed, marked, beside the running ones, and pen ps
    /// warns that its containers may still run and says how to end it: pen true in its project's main checkout, which
    /// ends the sessions of all its dirs, or, where that's gone, pen clean --stale.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunListsASessionWhosePenHasExited_AndSaysHowToEndIt(bool gone)
    {
        using var t = new TempDir();
        var host = t.Host();
        var main = gone ? Path.Combine(t.Path, "gone") : t.Sub("main");
        var worktree = gone ? Path.Combine(t.Path, "gone-wt") : t.Sub("wt");
        using var running = Session(host, "pen-a-11111111", "bbbb0001", main, ["a"], Now.AddMinutes(-5));
        _ = Session(host, "pen-a-11111111", "bbbb0002", worktree, ["b"], Now.AddMinutes(-1), dead: true);
        File.WriteAllText(Path.Combine(host.GetRuntimeDir("pen-a-11111111"), ProjectRuntime.ProjectDirFile),
            main + "\n");

        var (stdout, stderr) = RunPs(host);

        var rows = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, rows.Length);
        Assert.StartsWith($"{main}\tbbbb0001\t", rows[0]);
        Assert.StartsWith($"{worktree}\tbbbb0002 (pen exited)\t", rows[1]);
        var hint = gone
            ? $"{main} isn't there any more, so no pen command there ends it: pen clean --stale lists how to"
            : $"run pen true in {main} to end it";
        Assert.Equal("pen: warning: session bbbb0002's pen has exited: its containers may still be running, with " +
            "nothing checking its proxy, until a pen command in its project ends it\n" +
            $"  hint: {hint}\n", stderr);
    }

    /// <summary>
    /// A docker session whose end kept it open for the copies of protected files it couldn't put back, as its project
    /// dir isn't the one it pinned any more, has ended, so it isn't listed, but pen ps warns of it with the advice its
    /// end gave; once its end leaves it pending instead, only the pending check is warned of.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunWarnsOfASessionKeptForItsCopies_WithoutListingIt(bool pending)
    {
        using var t = new TempDir();
        var host = t.Host();
        var dir = t.Sub("a");
        _ = Session(host, "pen-a-11111111", "bbbb0001", dir, ["claude"], Now, docker: true, dead: true);
        var kept = new SessionDir("pen-a-11111111", Path.Combine(host.GetRuntimeDir("pen-a-11111111"), "sessions",
            "bbbb0001"));
        kept.WriteTrustedRoots([]);
        kept.WriteKeptForCopies([dir]);
        if (pending)
            File.WriteAllText(kept.EndCheckPendingMarker, "");

        var (stdout, stderr) = RunPs(host);

        Assert.Equal("", stdout);
        Assert.DoesNotContain("no sessions running", stderr);
        Assert.DoesNotContain("pen has exited", stderr);
        if (pending)
        {
            Assert.StartsWith($"pen: warning: session bbbb0001 ended, but pen couldn't finish checking Git in {dir}\n",
                stderr);
            Assert.DoesNotContain("copies", stderr);
            return;
        }
        var advice = GitCheckWording.KeptCopiesGoneAdvice(kept, [dir]);
        Assert.Equal($"pen: warning: session bbbb0001 in {dir} ended, but stays open for the copies of its protected " +
            "files\n" + string.Concat(new[] { advice.Headline }.Concat(advice.Details).Select(line => $"  {line}\n")),
            stderr);
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(59, "59s")]
    [InlineData(60, "1m")]
    [InlineData(3599, "59m")]
    [InlineData(3600, "1h00m")]
    [InlineData(86400 + 3 * 3600 + 59, "1d03h")]
    [InlineData(-5, "0s")]
    public void Age(int seconds, string expected) =>
        Assert.Equal(expected, PsCommand.FormatAge(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void DescribeQuotesFlattensAndCuts()
    {
        Assert.Equal("bash -c 'echo it'\\''s; ls'", PsCommand.Describe(["bash", "-c", "echo it's;\n  ls"]));
        Assert.Equal("echo ''", PsCommand.Describe(["echo", ""]));
        var cut = PsCommand.Describe(["echo", new string('x', 200)]);
        Assert.Equal(80, cut.Length);
        Assert.EndsWith("x…", cut);
    }
}

using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>A session's end reports what its protected paths went through, once: after its containers are gone, from
/// pen-proxy's record and the proxy's last start, which it reads once the agent's container is gone and before it
/// removes the proxy's; and an end that only checks again says none of it.</summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class ProtectSessionEndTests : IDisposable
{
    private const string LastStart = "2026-12-18T10:00:00.123456789Z";

    /// <summary>Docker that removes, stops and inspects: the proxy last started at <see cref="LastStart"/>.</summary>
    private const string Inspecting = $$"""
        case "$1" in rm|compose) exit 0 ;; inspect) echo {{LastStart}} ;; *) exit 99 ;; esac

        """;

    private readonly TempDir _t = new();
    private readonly string _repo;
    private readonly SessionDir _session;

    public ProtectSessionEndTests()
    {
        _repo = Git.Repo(_t.Sub("repo"));
        _session = new SessionDir("pen-test-12345678", _t.Sub("runtime", "sessions", "12345678"));
        File.WriteAllText(_session.ComposeFile, "stack");
        File.WriteAllText(_session.EnvFile, $"PROJECT_DIR={_repo}\n");
        File.WriteAllText(_session.StartedWithGit, Path.Combine(_repo, ".git") + "\n");
        File.WriteAllText(_session.ModulesFile, "");
        _session.WriteServedRepos([]);
        _session.WriteServedWorktrees([]);
        var pinned = Native.Stat(_repo, follow: false) ?? throw new InvalidOperationException("no stat");
        _session.WriteTrustedRoots([new(_repo, "", pinned.Device, pinned.Inode, pinned.BirthTime)]);
        Directory.CreateDirectory(_session.ProxyConfigDir);
        _session.WriteProxyConfig(ProxyConfigFile.ForSession(
            SessionFiles.ProxyEventsDir, new([], open: false, deny: [], toolDomains: []), 1,
            new(_repo, Path.Combine(_repo, ".git"), []), new([new(Path.Combine(_repo, ".git"))]),
            new([new(Path.Combine(_repo, ".vscode"), ProxyConfigFile.ReadOnlyKind)])));
        ProxyTestFiles.WriteEvents(_session);
        var vscode = Directory.CreateDirectory(Path.Combine(_repo, ".vscode")).FullName;
        var dir = Native.Stat(vscode, follow: false) ?? throw new InvalidOperationException("no stat");
        _session.WriteProtectedPaths(
            new([new(".mcp.json", null)], [new(".vscode", dir.Device, dir.Inode, dir.BirthTime)]));
        WriteRecord(new(2026, 12, 18, 10, 0, 1, TimeSpan.Zero), ProtectLoss.Replaced);
    }

    public void Dispose() => _t.Dispose();

    [Fact]
    public void TheEnd_ReportsTheProtectedPaths_FromTheProxysLastStartReadBeforeItsRemoved()
    {
        File.WriteAllText(Path.Combine(_repo, ".mcp.json"), "{}");
        using var docker = new FakeDocker(_t, Inspecting);

        var output = CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System));

        Assert.Contains(
            "pen: warning: .vscode/, which you protect, was replaced on the host during the session, and the agent " +
                "may have changed it until the session ended; review it\n",
            output, StringComparison.Ordinal);
        Assert.Contains(
            "pen: warning: the session created .mcp.json, which you protect; review it before your tools use it\n",
            output, StringComparison.Ordinal);
        var calls = File.ReadAllLines(Path.Combine(_t.Path, "calls"));
        Assert.Equal(
            [$"rm -f {_session.Container}",
                $"inspect --type container --format {{{{.State.StartedAt}}}} {_session.ProxyContainer}",
                $"rm -f {_session.ProxyContainer}"],
            calls.Take(3));
        Assert.False(_session.IsOpen());
    }

    [Fact]
    public void ARecordFromBeforeTheProxysLastStart_CantTellWhichWereLost()
    {
        WriteRecord(new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), lost: null);
        using var docker = new FakeDocker(_t, Inspecting);

        var output = CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System));

        Assert.Contains(
            "pen: warning: couldn't tell which protected paths lost their protection during the session: the proxy " +
                "restarted after it last recorded them, and stopped before it looked again",
            output, StringComparison.Ordinal);
    }

    /// <summary>An end whose proxy's container is gone already (an earlier end removed it, then stopped) reads the
    /// time that end recorded; with none, it can't tell.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AProxyGoneAlready_LeavesTheTimeAnEarlierEndRead(bool recorded)
    {
        if (recorded)
            _session.WriteProxyLastStart(LastStart);
        using var docker = new FakeDocker(_t, """
            case "$1" in
              rm|compose) exit 0 ;;
              inspect) echo 'Error: No such container' >&2; exit 1 ;;
              *) exit 99 ;;
            esac

            """);

        var output = CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System));

        Assert.Contains(".vscode/, which you protect, was replaced", output, StringComparison.Ordinal);
        Assert.Equal(!recorded, output.Contains("pen couldn't read when the proxy last started",
            StringComparison.Ordinal));
    }

    /// <summary>An end that checks again, after one that couldn't finish and reported them, doesn't report them again.
    /// </summary>
    [Fact]
    public void AnEndThatChecksAgain_DoesntReportThemAgain()
    {
        File.WriteAllText(Path.Combine(_repo, ".mcp.json"), "{}");
        File.WriteAllText(_session.EndCheckPendingMarker, "");
        File.WriteAllText(_session.ProtectReportedMarker, "");
        using var docker = new FakeDocker(_t, Inspecting);

        var output = CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System));

        Assert.DoesNotContain("which you protect", output, StringComparison.Ordinal);
        Assert.False(_session.IsOpen());
    }

    /// <summary>An end killed after its check was marked pending, before it reported them, leaves them to the next,
    /// which only checks again.</summary>
    [Fact]
    public void AnEndThatChecksAgain_ReportsThem_WhereNoEndBeforeItDid()
    {
        File.WriteAllText(Path.Combine(_repo, ".mcp.json"), "{}");
        File.WriteAllText(_session.EndCheckPendingMarker, "");
        using var docker = new FakeDocker(_t, Inspecting);

        var output = CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System));

        Assert.Contains(".vscode/, which you protect, was replaced", output, StringComparison.Ordinal);
        Assert.Contains("the session created .mcp.json, which you protect", output, StringComparison.Ordinal);
        Assert.False(_session.IsOpen());
    }

    /// <summary>An end that reported them, and whose session stays open, marks them reported.</summary>
    [Fact]
    public void AnEndThatKeepsTheSession_MarksThemReported()
    {
        using var docker = new FakeDocker(_t, $$"""
            case "$1" in rm) exit 0 ;; inspect) echo {{LastStart}} ;; compose) exit 1 ;; *) exit 99 ;; esac

            """);

        var output = CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System));

        Assert.Contains(".vscode/, which you protect, was replaced", output, StringComparison.Ordinal);
        Assert.True(_session.IsOpen());
        Assert.True(File.Exists(_session.ProtectReportedMarker));
    }

    /// <summary>An end that can't remove the agent's container keeps the session, and forgets when the proxy last
    /// started, which Docker may change while the agent's container runs: the next end reads it again, or can't tell.
    /// </summary>
    [Fact]
    public void AnEndThatCantRemoveTheAgent_DoesntReadTheProxysLastStart_AndForgetsAnEarlierOne()
    {
        _session.WriteProxyLastStart(LastStart);
        using var docker = new FakeDocker(_t, $$"""
            case "$*" in "rm -f {{_session.Container}}") echo 'Error: busy' >&2; exit 1 ;; esac
            case "$1" in rm|compose) exit 0 ;; inspect) echo {{LastStart}} ;; *) exit 99 ;; esac

            """);

        Assert.Throws<PenException>(() => CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System)));

        Assert.False(File.Exists(_session.ProxyLastStartFile));
        Assert.DoesNotContain(File.ReadAllLines(Path.Combine(_t.Path, "calls")),
            call => call.StartsWith("inspect", StringComparison.Ordinal));
        Assert.True(_session.IsOpen());
    }

    /// <summary>A session whose start recorded the paths it made read-only has its proxy's last start read, and its
    /// report made, though its proxy.json can't be read.</summary>
    [Fact]
    public void AProxyConfigThatCantBeRead_StillHasTheProxysLastStartRead()
    {
        File.Delete(_session.ProxyConfigPath);
        using var docker = new FakeDocker(_t, Inspecting);

        var output = CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System));

        Assert.Contains(".vscode/, which you protect, was replaced on the host", output, StringComparison.Ordinal);
        Assert.DoesNotContain("couldn't tell", output, StringComparison.Ordinal);
        Assert.Contains(File.ReadAllLines(Path.Combine(_t.Path, "calls")),
            call => call.StartsWith("inspect", StringComparison.Ordinal));
    }

    /// <summary>A session whose pen was killed is ended by the next pen command's recovery, which reports the same.
    /// </summary>
    [Fact]
    public void RecoveryOfAKilledPensSession_ReportsThem()
    {
        File.WriteAllText(Path.Combine(_repo, ".mcp.json"), "{}");
        using var docker = new FakeDocker(_t, Inspecting);

        var output = CapturingStderr(() =>
            SessionRecovery.FinishAbandoned("pen-test-12345678", _t.Sub("runtime"), TimeProvider.System));

        Assert.Contains(".vscode/, which you protect, was replaced", output, StringComparison.Ordinal);
        Assert.Contains("the session created .mcp.json, which you protect", output, StringComparison.Ordinal);
        Assert.False(_session.IsOpen());
    }

    [Fact]
    public void ASessionThatProtectsNothing_IsntInspected_AndGetsNoReport()
    {
        ProxyTestFiles.WriteConfig(_session);
        File.Delete(_session.ProtectedFilesRecord);
        File.Delete(Path.Combine(_session.EventsDir, ProtectRecord.FileName));
        using var docker = new FakeDocker(_t, Inspecting);

        var output = CapturingStderr(() => SessionTeardown.End(_session, TimeProvider.System));

        Assert.DoesNotContain("protect", output, StringComparison.Ordinal);
        Assert.DoesNotContain(File.ReadAllLines(Path.Combine(_t.Path, "calls")),
            call => call.StartsWith("inspect", StringComparison.Ordinal));
    }

    private void WriteRecord(DateTimeOffset runStarted, ProtectLoss? lost) =>
        File.WriteAllBytes(Path.Combine(_session.EventsDir, ProtectRecord.FileName), new ProtectRecord(
            _repo, runStarted,
            [new(".vscode", true, ProtectMountState.Protected, new(1041, 41, "0:40", 7, null), lost)]).Format());

    private static string CapturingStderr(Action action)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            action();
        }
        finally
        {
            Console.SetError(stderr);
        }
        return captured.ToString();
    }
}

using System.Diagnostics;
using System.Globalization;

namespace Pen.Tests;

/// <summary>
/// <see cref="ProxyRunEvents"/> against a fake docker whose <c>events</c> stream follows the file stream.
/// </summary>
[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH
public sealed class ProxyRunEventsTests : IDisposable
{
    private const string Proxy = "pen-repo-0123abcd-s1-proxy";

    private const string Docker = """
        case "$*" in
          "events --since "*) echo $$ > stream-pid; exec tail -n +1 -f stream ;;
        esac
        exit 1

        """;

    private readonly TempDir _t = new();
    private readonly FakeDocker _docker;

    public ProxyRunEventsTests()
    {
        _docker = new FakeDocker(_t, Docker, readyProxyDind: false);
        File.WriteAllText(StreamPath, StartEvent(1));
    }

    private string StreamPath => Path.Combine(_t.Path, "stream");

    /// <summary>When the proxy's <paramref name="run"/>th run started, by Docker's clock, as docker inspect gives it.
    /// </summary>
    private static string StartOf(int run) => $"2026-12-11T10:00:{run:D2}.25Z";

    private static string NanosOf(int run, int laterMs) =>
        ((new DateTimeOffset(2026, 12, 11, 10, 0, run, TimeSpan.Zero) - DateTimeOffset.UnixEpoch).Ticks * 100
            + 250_000_000 + laterMs * 1_000_000L).ToString(CultureInfo.InvariantCulture);

    private static string StartEvent(int run) => $"{NanosOf(run, 5)} start {Proxy} \n";

    /// <summary>A line for an exit with <paramref name="status"/> just before the <paramref name="run"/>th run.
    /// </summary>
    private static string DieEvent(int run, int status) => $"{NanosOf(run, -100)} die {Proxy} {status}\n";

    /// <summary>Opens the stream from the first run, live and trusted from it.</summary>
    private static ProxyRunEvents OpenLive()
    {
        var stream = ProxyRunEvents.Open(Proxy, StartOf(1), TimeProvider.System);
        Assert.NotNull(stream);
        Assert.True(stream.WaitUntilLive(TimeSpan.FromSeconds(5)));
        stream.TrustFrom(StartOf(1));
        return stream;
    }

    /// <summary>Drains <paramref name="stream"/> until it holds <paramref name="count"/> events, for up to 5 s, as
    /// the fake docker's lines come when they come.</summary>
    private static void DrainUntilHeld(ProxyRunEvents stream, int count)
    {
        var waited = Stopwatch.StartNew();
        stream.Drain(null);
        while (stream.Held < count && waited.Elapsed < TimeSpan.FromSeconds(5))
        {
            Thread.Sleep(20);
            stream.Drain(null);
        }
        Assert.Equal(count, stream.Held);
    }

    [Fact]
    public void AReadThatTimesOut_FailsTheStream_SoTheNextSaysNothingAtOnce()
    {
        using var stream = OpenLive();

        Assert.Null(stream.ReadExitsBetween(StartOf(1), StartOf(2), TimeSpan.FromMilliseconds(200)));
        File.AppendAllText(StreamPath, DieEvent(2, 137) + StartEvent(2));
        var took = Stopwatch.StartNew();

        Assert.Null(stream.ReadExitsBetween(StartOf(1), StartOf(2), TimeSpan.FromSeconds(5)));
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(1), $"took {took.Elapsed}");
    }

    [Fact]
    public void ADrain_KeepsTheExitsALaterReadNeeds()
    {
        File.AppendAllText(StreamPath, DieEvent(2, 137) + StartEvent(2));
        using var stream = OpenLive();

        DrainUntilHeld(stream, 3);
        stream.Drain(StartOf(1));
        // Stopped, so the read has only what the drain kept.
        stream.Kill();

        Assert.Equal([137], stream.ReadExitsBetween(StartOf(1), StartOf(2), TimeSpan.Zero)?.Statuses);
    }

    /// <summary>Docker's oom event, which comes just before the exit it brings about, is told apart from the run's
    /// start, and said of the runs it came between.</summary>
    [Fact]
    public void AnOutOfMemoryKillIsSaidOfTheRunsItCameBetween_AndIsntTakenForAStart()
    {
        File.AppendAllText(StreamPath, $"{NanosOf(2, -200)} oom {Proxy} \n" + DieEvent(2, 137) + StartEvent(2)
            + DieEvent(3, 1) + StartEvent(3));
        using var stream = OpenLive();
        DrainUntilHeld(stream, 6);
        stream.Kill();

        var killed = stream.ReadExitsBetween(StartOf(1), StartOf(2), TimeSpan.Zero);
        var crashed = stream.ReadExitsBetween(StartOf(2), StartOf(3), TimeSpan.Zero);

        Assert.NotNull(killed);
        Assert.NotNull(crashed);
        Assert.Equal([137], killed.Statuses);
        Assert.True(killed.OutOfMemory);
        Assert.Equal([1], crashed.Statuses);
        Assert.False(crashed.OutOfMemory);
    }

    [Fact]
    public void ADrain_DropsWhatNoLaterReadCanAskFor()
    {
        File.AppendAllText(StreamPath, DieEvent(2, 1) + StartEvent(2) + DieEvent(3, 137) + StartEvent(3));
        using var stream = OpenLive();
        DrainUntilHeld(stream, 5);

        stream.Drain(StartOf(2));
        stream.Kill();

        Assert.Equal(3, stream.Held);
        Assert.Equal([137], stream.ReadExitsBetween(StartOf(2), StartOf(3), TimeSpan.Zero)?.Statuses);
        // A read from before what was dropped can't be told all there was, so it's left to Docker's replay.
        Assert.Null(stream.ReadExitsBetween(StartOf(1), StartOf(3), TimeSpan.Zero));
    }

    [Fact]
    public void ADrain_DropsWhatCameBeforeTheRunTheStreamIsTrustedFrom()
    {
        File.AppendAllText(StreamPath, DieEvent(2, 1) + StartEvent(2));
        var stream = ProxyRunEvents.Open(Proxy, StartOf(1), TimeProvider.System);
        Assert.NotNull(stream);
        using (stream)
        {
            Assert.True(stream.WaitUntilLive(TimeSpan.FromSeconds(5)));
            stream.TrustFrom(StartOf(2));
            DrainUntilHeld(stream, 3);

            stream.Drain(StartOf(1));

            Assert.Equal(1, stream.Held);
        }
    }

    /// <summary>The stream's stdin ends when Pen does, killed or not, and docker events ends with it rather than run
    /// on until Docker's next event.</summary>
    [Fact]
    public void ClosingTheStreamsInput_AsPensEndDoes_StopsDockerEvents()
    {
        using var stream = OpenLive();
        var pid = int.Parse(File.ReadAllText(Path.Combine(_t.Path, "stream-pid")).Trim(), CultureInfo.InvariantCulture);
        Assert.True(IsRunning(pid));

        stream.CloseInput();

        var waited = Stopwatch.StartNew();
        while (IsRunning(pid) && waited.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(20);
        Assert.False(IsRunning(pid));
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _docker.Dispose();
        _t.Dispose();
    }
}

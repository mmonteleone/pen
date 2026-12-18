using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Health;
using Pen.Proxy.Platform;
using Pen.Proxy.Protection;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The watch on protect's mounts in pen-proxy's real host, without the git filter: ready while each mount is
/// on top at its path, it publishes each path whose mount is lost to the event log, and fails pen-proxy with
/// <see cref="ProxyExitCodes.Reprotect"/> once there's something start.sh protects at a path no mount protects, so
/// start.sh protects it again; it records each loss, before it publishes it, in the record it keeps in the events dir;
/// and a run after another in the session takes each path whose mount was lost between them, or may have been, as
/// lost, from the record the last left.</summary>
public sealed class ProtectServiceTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TempDir _dir = new();
    private readonly FakeTarget _target = new();
    private readonly string _project;
    private readonly string _events;
    private readonly string _vscode;
    private readonly string _envrc;

    public ProtectServiceTests()
    {
        _project = _dir.Sub("project");
        _events = _dir.Sub("events");
        _vscode = _dir.Sub("project", ".vscode");
        _envrc = Path.Combine(_project, ".envrc");
        File.WriteAllText(_envrc, "x");
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void RunsOnlyWherePathsAreProtected()
    {
        using var host = TestProxyHost.CreateBuilder(_dir, "{}").Build();

        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<ProtectService>());
        Assert.DoesNotContain(host.Services.GetRequiredService<Readiness>().Snapshot().Components,
            component => component.Component == ProtectWatch.ComponentName);
    }

    [Fact]
    public async Task IsReadyWhileEachMountIsOnTop_AndALostOneFailsPenProxyToProtectItAgain()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);
        Assert.Equal((HealthState.Ready, null), HealthOf(readiness));

        // The host replaced .envrc: Linux detached the mount on it.
        _target.Mounts = Table(Mount(41, _vscode));

        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal((HealthState.Unhealthy, $"lost {_envrc}"), HealthOf(readiness));
    }

    [Fact]
    public async Task ALostPath_IsInTheEventLogWhenPenProxyFails()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        await WaitUntilAsync(() => host.Services.GetRequiredService<Readiness>().Snapshot().IsReady);

        // The host replaced .envrc.
        _target.Mounts = Table(Mount(41, _vscode));

        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal([new ProtectLost(default, _project, ".envrc", ProtectLoss.Replaced)], ReadLost());
    }

    [Fact]
    public async Task ARemovedPath_IsPublishedAndLeftUnprotected_UntilItsBack()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        File.Delete(_envrc);
        _target.Mounts = Table(Mount(41, _vscode));
        await WaitUntilAsync(() => HealthOf(readiness).Detail is not null);
        Assert.Equal((HealthState.Ready, $"not protected: {_envrc}"), HealthOf(readiness));
        await Task.Delay(300, Cancellation);
        Assert.False(running.IsCompleted);

        File.WriteAllText(_envrc, "back");

        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal((HealthState.Unhealthy, $"to protect {_envrc}"), HealthOf(readiness));
        Assert.Equal([new ProtectLost(default, _project, ".envrc", ProtectLoss.Removed)], ReadLost());
    }

    [Fact]
    public async Task APathTurnedIntoWhatPenMountRefuses_IsPublishedAndLeftUnprotected_WhileAnotherIsProtectedAgain()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        // The host made .vscode a symlink, which pen-mount refuses.
        Directory.Delete(_vscode);
        Directory.CreateSymbolicLink(_vscode, _dir.Sub("elsewhere"));
        _target.Mounts = Table(Mount(42, _envrc));
        await WaitUntilAsync(() => HealthOf(readiness).Detail is not null);
        Assert.Equal((HealthState.Ready, $"not protected: {_vscode} (not something pen-mount protects)"),
            HealthOf(readiness));
        await Task.Delay(300, Cancellation);
        Assert.False(running.IsCompleted);

        // start.sh goes on past what pen-mount refuses, so a path it would protect fails pen-proxy all the same.
        File.WriteAllText(_envrc, "replaced");
        _target.Mounts = Table();

        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal((HealthState.Unhealthy, $"lost {_envrc}"), HealthOf(readiness));
        Assert.Equal(
            [
                new ProtectLost(default, _project, ".vscode", ProtectLoss.Unprotectable),
                new ProtectLost(default, _project, ".envrc", ProtectLoss.Replaced),
            ],
            ReadLost());
    }

    [Fact]
    public async Task TheSessionsFirstRun_TakesNothingAsLost_WhereEachPathIsProtected()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));

        await RunUntilReadyAndStopAsync(Build());

        var record = ReadRecord();
        Assert.Equal(_project, record.Tree);
        Assert.Equal(
            [
                new(".vscode", true, ProtectMountState.Protected, _target.IdentifyMountAt(_vscode), null),
                new(".envrc", true, ProtectMountState.Protected, _target.IdentifyMountAt(_envrc), null),
            ],
            record.Paths);
        Assert.Empty(ReadLost());
    }

    /// <summary>The entrypoint runs the agent only once start.sh has protected each path, so a path no mount protects
    /// at the session's first look lost its protection after that, as the agent may have run.</summary>
    [Fact]
    public async Task TheSessionsFirstRun_TakesAPathNoMountProtectsAtItsFirstLook_AsLost()
    {
        File.Delete(_envrc);
        _target.Mounts = Table(Mount(41, _vscode));

        await RunUntilReadyAndStopAsync(Build());

        Assert.Equal(
            [
                new(".vscode", true, ProtectMountState.Protected, _target.IdentifyMountAt(_vscode), null),
                new(".envrc", true, ProtectMountState.Unprotected, null, ProtectLoss.Removed),
            ],
            ReadRecord().Paths);
        Assert.Equal([new ProtectLost(default, _project, ".envrc", ProtectLoss.Removed)], ReadLost());
    }

    /// <summary>A directory bound over itself is never named lost: a path below one is, by its own mount. One with no
    /// mount at the first look is bound again all the same.</summary>
    [Fact]
    public async Task TheSessionsFirstRun_NamesNoDirectoryBoundOverItself_AsLost()
    {
        var claude = _dir.Sub("project", ".claude");
        var settings = Path.Combine(claude, "settings.json");
        File.WriteAllText(settings, "{}");
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc), Mount(44, settings));
        using var host = Build(selfBind: claude, below: settings);

        Assert.Equal(ProxyExitCodes.Reprotect, await Program.RunHostAsync(host).WaitAsync(Patience, Cancellation));

        var record = ReadRecord();
        Assert.Equal((ProtectMountState.Unprotected, null), (record.Paths[0].State, record.Paths[0].Lost));
        Assert.Empty(record.FindLost());
        Assert.Empty(ReadLost());
    }

    /// <summary>The agent can stop pen-mount before it says what it did, and pen-proxy before it looks: Linux gives
    /// the next mount the lowest free ID, so the mount start.sh made again may have the lost one's, and only its ID
    /// that's never reused tells them apart.</summary>
    [Theory]
    [InlineData(52)]
    [InlineData(42)]
    public async Task ARestart_PublishesEachPathTheLastRunHadProtected_ThatAnotherMountProtectsNow(int id)
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        await RunUntilReadyAndStopAsync(Build());

        // The host replaced .envrc after the last run's last look, and start.sh bound the new file.
        _target.Mounts = Table(Mount(41, _vscode), Mount(id, _envrc));
        _target.Remade.Add(_envrc);
        using var host = Build();
        var running = Program.RunHostAsync(host);
        await WaitUntilAsync(() => host.Services.GetRequiredService<Readiness>().Snapshot().IsReady);

        Assert.Equal([(".envrc", ProtectLoss.Replaced)], ReadRecord().FindLost());
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Equal(ProxyExitCodes.Failed, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal([new ProtectLost(default, _project, ".envrc", ProtectLoss.Replaced)], ReadLost());
    }

    [Fact]
    public async Task ARestartWithNoMountIdThatsNeverReused_TakesEachPathTheLastRunHadProtected_AsPossiblyLost()
    {
        _target.Unique = false;
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        await RunUntilReadyAndStopAsync(Build());

        await RunUntilReadyAndStopAsync(Build());

        Assert.Equal(
            [(".vscode", ProtectLoss.Unverified), (".envrc", ProtectLoss.Unverified)], ReadRecord().FindLost());
        Assert.Equal(
            [
                new ProtectLost(default, _project, ".vscode", ProtectLoss.Unverified),
                new ProtectLost(default, _project, ".envrc", ProtectLoss.Unverified),
            ],
            ReadLost());
    }

    [Fact]
    public async Task ARestart_KeepsWhatTheLastRunRecorded_AndPublishesNothingAgain_WhereTheMountsAreTheSame()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using (var first = Build())
        {
            var running = Program.RunHostAsync(first);
            await WaitUntilAsync(() => first.Services.GetRequiredService<Readiness>().Snapshot().IsReady);
            // The host replaced .envrc, and the next run, Docker's restart, finds it bound again.
            File.WriteAllText(_envrc, "new");
            _target.Mounts = Table(Mount(41, _vscode));
            Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        }
        _target.Mounts = Table(Mount(41, _vscode), Mount(52, _envrc));

        await RunUntilReadyAndStopAsync(Build());
        await RunUntilReadyAndStopAsync(Build());

        Assert.Equal([(".envrc", ProtectLoss.Replaced)], ReadRecord().FindLost());
        Assert.Equal([new ProtectLost(default, _project, ".envrc", ProtectLoss.Replaced)], ReadLost());
    }

    [Fact]
    public async Task ARestart_PublishesEachPathTheLastRunHadProtected_ThatsGoneNow()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        await RunUntilReadyAndStopAsync(Build());

        File.Delete(_envrc);
        _target.Mounts = Table(Mount(41, _vscode));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        Assert.Equal((HealthState.Ready, $"not protected: {_envrc}"), HealthOf(readiness));
        Assert.Equal([(".envrc", ProtectLoss.Removed)], ReadRecord().FindLost());
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Equal(ProxyExitCodes.Failed, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal([new ProtectLost(default, _project, ".envrc", ProtectLoss.Removed)], ReadLost());
    }

    [Fact]
    public async Task ARestart_DoesntTakeAsLostAgainAPathTheLastRunHadntProtected()
    {
        // .envrc was gone by the first look, and the last run failed once the host made it.
        File.Delete(_envrc);
        _target.Mounts = Table(Mount(41, _vscode));
        using (var first = Build())
        {
            var running = Program.RunHostAsync(first);
            await WaitUntilAsync(() => first.Services.GetRequiredService<Readiness>().Snapshot().IsReady);
            File.WriteAllText(_envrc, "new");
            Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        }

        _target.Mounts = Table(Mount(41, _vscode), Mount(52, _envrc));
        await RunUntilReadyAndStopAsync(Build());

        Assert.Equal([(".envrc", ProtectLoss.Removed)], ReadRecord().FindLost());
        Assert.Equal([new ProtectLost(default, _project, ".envrc", ProtectLoss.Removed)], ReadLost());
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("another tree")]
    public async Task ARecordItCantRead_TakesEachPathAsPossiblyLost(string how)
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        if (how == "not JSON")
        {
            await File.WriteAllTextAsync(RecordPath, "11\n", Cancellation);
        }
        else
        {
            await RunUntilReadyAndStopAsync(Build());
            await File.WriteAllBytesAsync(RecordPath, (ReadRecord() with { Tree = _dir.Path }).Format(), Cancellation);
        }

        await RunUntilReadyAndStopAsync(Build());

        Assert.Equal(
            [(".vscode", ProtectLoss.Unverified), (".envrc", ProtectLoss.Unverified)], ReadRecord().FindLost());
    }

    [Fact]
    public async Task ARecordItCantWrite_LeavesItNotReady_AndPublishesNothing_UntilItCan()
    {
        // Something in the way of the record's rename.
        var blocking = BlockRecordWrites();
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        using var published = host.Services.GetRequiredService<EventPublisher>().Subscribe();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => HealthOf(readiness).Detail is not null);
        Assert.Equal((HealthState.Unhealthy, "can't write its record of protect's mounts"), HealthOf(readiness));

        File.WriteAllText(_envrc, "replaced");
        _target.Mounts = Table(Mount(41, _vscode));
        await WaitUntilAsync(() => File.Exists(MarkerPath));
        await Task.Delay(300, Cancellation);
        Assert.False(running.IsCompleted);
        Assert.False(published.Reader.TryRead(out var early), $"published {early} before it was recorded");
        Directory.Delete(blocking, recursive: true);

        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal([(".envrc", ProtectLoss.Replaced)], ReadRecord().FindLost());
        Assert.Equal([new ProtectLost(default, _project, ".envrc", ProtectLoss.Replaced)], ReadLost());
        Assert.False(File.Exists(MarkerPath));
    }

    /// <summary>The session can end while the record can't be written (the agent can fill the disk through the
    /// project), with the record on disk as the last write left it, without the loss: the marker says so.</summary>
    [Fact]
    public async Task ALossItCantRecord_LeavesTheRecordMarkedIncomplete_UntilItsWrittenWhole()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        using var published = host.Services.GetRequiredService<EventPublisher>().Subscribe();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);
        var blocking = BlockRecordWrites();

        File.WriteAllText(_envrc, "replaced");
        _target.Mounts = Table(Mount(41, _vscode));
        await WaitUntilAsync(() => File.Exists(MarkerPath));

        Assert.Empty(ReadRecord().FindLost());
        Assert.Equal((HealthState.Unhealthy, "can't write its record of protect's mounts"), HealthOf(readiness));
        Assert.False(published.Reader.TryRead(out var early), $"published {early} before it was recorded");
        Directory.Delete(blocking, recursive: true);
        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.False(File.Exists(MarkerPath));
        Assert.Equal([(".envrc", ProtectLoss.Replaced)], ReadRecord().FindLost());
    }

    /// <summary>Where the marker can't be made either, the record is truncated, which needs no space and reads as
    /// damaged; the next write of it whole puts it back.</summary>
    [Fact]
    public async Task ALossItCantRecordOrMark_TruncatesTheRecord()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);
        var blocking = BlockRecordWrites();
        // A non-empty directory in the marker's way.
        Directory.CreateDirectory(Path.Combine(MarkerPath, "x"));

        File.WriteAllText(_envrc, "replaced");
        _target.Mounts = Table(Mount(41, _vscode));
        await WaitUntilAsync(() => new FileInfo(RecordPath).Length == 0);

        Assert.False(running.IsCompleted);
        Directory.Delete(blocking, recursive: true);
        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal([(".envrc", ProtectLoss.Replaced)], ReadRecord().FindLost());
    }

    /// <summary>A marker a run left whose record write failed goes once the next run writes the record whole: its
    /// first look takes the loss the record lacked from the mount there now.</summary>
    [Fact]
    public async Task TheNextRun_TakesTheLossTheRecordLacked_AndDeletesTheMarker()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using (var first = Build())
        {
            var running = Program.RunHostAsync(first);
            await WaitUntilAsync(() => first.Services.GetRequiredService<Readiness>().Snapshot().IsReady);
            var blocking = BlockRecordWrites();
            File.WriteAllText(_envrc, "replaced");
            _target.Mounts = Table(Mount(41, _vscode));
            await WaitUntilAsync(() => File.Exists(MarkerPath));
            first.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            Assert.Equal(ProxyExitCodes.Failed, await running.WaitAsync(Patience, Cancellation));
            Directory.Delete(blocking, recursive: true);
        }
        // start.sh protected the new file.
        _target.Mounts = Table(Mount(41, _vscode), Mount(52, _envrc));
        _target.Remade.Add(_envrc);

        await RunUntilReadyAndStopAsync(Build());

        Assert.False(File.Exists(MarkerPath));
        Assert.Equal([(".envrc", ProtectLoss.Replaced)], ReadRecord().FindLost());
    }

    /// <summary>A run that lost the record whole, and left the marker, may have lost paths start.sh has since
    /// protected again, which no first look can tell: the next run takes itself for a restart with no record, and
    /// takes each path as possibly lost before the marker goes.</summary>
    [Fact]
    public async Task ARunThatFindsTheMarkerButNoRecord_TakesEachPathAsPossiblyLost()
    {
        File.WriteAllBytes(MarkerPath, []);
        File.Delete(_envrc);
        _target.Mounts = Table(Mount(41, _vscode));

        await RunUntilReadyAndStopAsync(Build());

        Assert.Equal(
            [(".vscode", ProtectLoss.Unverified), (".envrc", ProtectLoss.Removed)], ReadRecord().FindLost());
        Assert.Equal(
            [
                new ProtectLost(default, _project, ".vscode", ProtectLoss.Unverified),
                new ProtectLost(default, _project, ".envrc", ProtectLoss.Removed),
            ],
            ReadLost());
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public async Task AWritableMountWhereThePathIsMadeReadOnly_FailsPenProxyToHaveItMadeReadOnly()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc, "rw,relatime"));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();

        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal((HealthState.Unhealthy, $"to protect {_envrc}"), HealthOf(readiness));
        Assert.Equal(ProtectMountState.Unprotected, ReadRecord().Paths[1].State);
        // Writable, it didn't protect the file while the agent may have run.
        Assert.Equal([(".envrc", ProtectLoss.Replaced)], ReadRecord().FindLost());
    }

    [Fact]
    public async Task APathStartShFoundNothingAt_IsProtectedOnceItsBack()
    {
        File.Delete(_envrc);
        _target.Mounts = Table(Mount(41, _vscode));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);
        Assert.Equal((HealthState.Ready, $"not protected: {_envrc}"), HealthOf(readiness));
        await Task.Delay(300, Cancellation);
        Assert.False(running.IsCompleted);

        File.WriteAllText(_envrc, "back");

        Assert.Equal(ProxyExitCodes.Reprotect, await running.WaitAsync(Patience, Cancellation));
        Assert.Equal((HealthState.Unhealthy, $"to protect {_envrc}"), HealthOf(readiness));
    }

    [Fact]
    public async Task MountsItCantReadLeaveItNotReady_UntilItCan()
    {
        var table = Table(Mount(41, _vscode), Mount(42, _envrc));
        _target.Mounts = table;
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        _target.Mounts = null;
        await WaitUntilAsync(() => !readiness.Snapshot().IsReady);
        Assert.Equal((HealthState.Unhealthy, "can't read its target's mounts"), HealthOf(readiness));
        _target.Mounts = table;
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        Assert.False(running.IsCompleted);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        // Only the sandbox can stop it while its target runs, so it fails, and Docker starts it again.
        Assert.Equal(ProxyExitCodes.Failed, await running.WaitAsync(Patience, Cancellation));
    }

    [Fact]
    public async Task AStopOnceItsTargetIsGone_LeavesItStopped()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        await WaitUntilAsync(() => host.Services.GetRequiredService<Readiness>().Snapshot().IsReady);

        _target.Gone = true;
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        Assert.Equal(ProxyExitCodes.Stopped, await running.WaitAsync(Patience, Cancellation));
    }

    [Fact]
    public async Task MountsGoneWithTheirTargetArentLost()
    {
        _target.Mounts = Table(Mount(41, _vscode), Mount(42, _envrc));
        using var host = Build();
        var running = Program.RunHostAsync(host);
        var readiness = host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(() => readiness.Snapshot().IsReady);

        _target.Gone = true;
        _target.Mounts = Table();
        await Task.Delay(500, Cancellation);

        Assert.False(running.IsCompleted);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Equal(ProxyExitCodes.Stopped, await running.WaitAsync(Patience, Cancellation));
    }

    private string RecordPath => Path.Combine(_events, ProtectRecord.FileName);

    private string MarkerPath => Path.Combine(_events, ProtectRecord.IncompleteMarkerName);

    /// <summary>Puts a non-empty directory in the way of the record's rename.</summary>
    /// <returns>The directory, which the test deletes to let writes through again.</returns>
    private string BlockRecordWrites()
    {
        var blocking = Directory.CreateDirectory(RecordPath + ".new").FullName;
        File.WriteAllText(Path.Combine(blocking, "x"), "");
        return blocking;
    }

    /// <summary>Reads the record pen-proxy keeps in the events dir, which it writes before it reports ready.</summary>
    private ProtectRecord ReadRecord() =>
        ProtectRecord.Parse(File.ReadAllBytes(RecordPath)) ?? throw new InvalidDataException("not a record");

    /// <summary>Runs <paramref name="host"/> until it's ready, then stops it, as a run of pen-proxy that a restart
    /// ends: the target still runs, so it fails.</summary>
    private static async Task RunUntilReadyAndStopAsync(IHost host)
    {
        using (host)
        {
            var running = Program.RunHostAsync(host);
            await WaitUntilAsync(() => host.Services.GetRequiredService<Readiness>().Snapshot().IsReady);
            host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            Assert.Equal(ProxyExitCodes.Failed, await running.WaitAsync(Patience, Cancellation));
        }
    }

    /// <summary>Builds the host protecting .vscode and .envrc, watched every 100 ms in the fake target, with its event
    /// log and record in <see cref="_events"/>; and where <paramref name="selfBind"/> is given, that directory bound
    /// over itself first and <paramref name="below"/> made read-only last.</summary>
    private IHost Build(string? selfBind = null, string? below = null)
    {
        var first = selfBind is null ? "" : $$"""{ "Path": "{{selfBind}}", "Kind": "SelfBind" },""";
        var last = below is null ? "" : $$""",{ "Path": "{{below}}", "Kind": "ReadOnly" }""";
        var json = $$"""
            {
              "Events": { "Directory": "{{_events}}" },
              "Watcher": { "Tree": "{{_project}}" },
              "Protect": {
                "Paths": [
                  {{first}}
                  { "Path": "{{_vscode}}", "Kind": "ReadOnly" },
                  { "Path": "{{_envrc}}", "Kind": "ReadOnly" }
                  {{last}}
                ],
                "CheckInterval": "00:00:00.1"
              }
            }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json);
        builder.Services.AddSingleton<IProtectTarget>(_target);
        return builder.Build();
    }

    /// <summary>Reads the protect-lost events in the event log, their times left out.</summary>
    /// <remarks>Its writer writes them as it gets to them, so a test reads them only once the host has stopped.
    /// </remarks>
    private List<ProtectLost> ReadLost()
    {
        List<ProtectLost> lost = [];
        var log = Path.Combine(_events, EventLogFiles.Current);
        if (!File.Exists(log))
            return lost;
        foreach (var line in File.ReadLines(log))
        {
            if (JsonSerializer.Deserialize(line, ControlJson.Default.ControlReply)
                is ControlReply.Event { Body: ProtectLost found })
            {
                lost.Add(found with { Time = default });
            }
        }
        return lost;
    }

    private static (HealthState State, string? Detail) HealthOf(Readiness readiness)
    {
        var health = readiness.Snapshot().Components.Single(c => c.Component == ProtectWatch.ComponentName);
        return (health.State, health.Detail);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10, Cancellation);
        }
    }

    /// <summary>Makes the table: the root, the project at the temp directory, and <paramref name="lines"/>.</summary>
    private string Table(params string[] lines) =>
        "29 1 0:30 / / rw,relatime - overlay overlay rw\n" +
        $"40 29 0:40 / {_project} rw,relatime - ext4 /dev/sda1 rw\n" +
        string.Concat(lines.Select(line => line + "\n"));

    private static string Mount(int id, string path, string options = "ro,relatime") =>
        $"{id} 40 0:40 {path} {path} {options} - ext4 /dev/sda1 rw";

    /// <summary>A target the test says is gone or not, with the mount table the test gives it, which identifies the
    /// mount on top at a path from that table: its ID that's never reused is the ID plus 1000, or 2000 for a path
    /// <see cref="Remade"/>, unless it has none (<see cref="Unique"/>), and its root is what's at the path.
    /// </summary>
    private sealed class FakeTarget : IProtectTarget
    {
        private volatile string? _mounts;

        public bool Gone { get; set; }

        public HashSet<string> Remade { get; } = new(StringComparer.Ordinal);

        public bool Unique { get; set; } = true;

        public string? Mounts
        {
            get => _mounts;
            set => _mounts = value;
        }

        public bool IsGone() => Gone;

        public ReadOnlySpan<byte> ReadMounts() =>
            Encoding.UTF8.GetBytes(Mounts ?? throw new IOException("no table"));

        public ProtectMountIdentity? IdentifyMountAt(string path)
        {
            if (Mounts is not { } mounts || MountTable.Parse(mounts).TopAt(path) is not { } top
                || !Native.TryStatEntry(path, out var entry))
            {
                return null;
            }
            ulong? unique = Unique ? (ulong)(top.Id + (Remade.Contains(path) ? 2000 : 1000)) : null;
            return new(unique, top.Id, top.Device, entry.Stat.File.Inode, null);
        }
    }
}

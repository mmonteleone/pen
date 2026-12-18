using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class ProxyHostTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>Records what the test services saw.</summary>
    private sealed class Recorder
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Drained { get; set; }
    }

    /// <summary>Serves until stopped, then drains.</summary>
    private sealed class DrainingService(Recorder recorder, Readiness readiness)
        : ProxyService("draining", readiness)
    {
        protected override async Task ServeAsync(CancellationToken stoppingToken)
        {
            Readiness.Report(Component, HealthState.Ready, null);
            recorder.Started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                recorder.Drained = true;
            }
        }
    }

    /// <summary>Reports ready only once the test releases it.</summary>
    private sealed class GatedService(Recorder recorder, Readiness readiness) : ProxyService("gated", readiness)
    {
        protected override async Task ServeAsync(CancellationToken stoppingToken)
        {
            await recorder.Release.Task.WaitAsync(stoppingToken);
            Readiness.Report(Component, HealthState.Ready, null);
            recorder.Started.SetResult();
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
    }

    /// <summary>Reports ready, then returns while the host is still running.</summary>
    private sealed class QuittingService(Readiness readiness) : ProxyService("quitting", readiness)
    {
        protected override async Task ServeAsync(CancellationToken stoppingToken)
        {
            Readiness.Report(Component, HealthState.Ready, null);
            await Task.Yield();
        }
    }

    /// <summary>Fails once started.</summary>
    private sealed class CrashingService(Readiness readiness) : ProxyService("crashing", readiness)
    {
        protected override async Task ServeAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("crashed");
        }
    }

    /// <summary>Never finishes, whatever it's told.</summary>
    private sealed class StuckService(Recorder recorder) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            recorder.Started.SetResult();
            await new TaskCompletionSource().Task;
        }
    }

    private static ProxyFeature Feature<TService>(string name, params string[] components)
        where TService : class, IHostedService =>
        new(name, components, builder =>
        {
            builder.Services.AddSingleton<Recorder>();
            builder.Services.AddHostedService<TService>();
        });

    [Fact]
    public async Task StoppingTheApplicationDrainsServicesAndStops()
    {
        using var dir = new TempDir();
        var builder = TestProxyHost.CreateBuilder(
            dir, """{ "Features": ["draining"] }""", Feature<DrainingService>("draining", "draining"));
        using var host = builder.Build();
        var recorder = host.Services.GetRequiredService<Recorder>();
        var readiness = host.Services.GetRequiredService<Readiness>();

        await host.StartAsync(Cancellation);
        await recorder.Started.Task.WaitAsync(Patience, Cancellation);
        Assert.True(readiness.Snapshot().IsReady);

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await host.WaitForShutdownAsync(Cancellation).WaitAsync(Patience, Cancellation);

        Assert.True(recorder.Drained);
        var report = readiness.Snapshot();
        Assert.False(report.IsReady);
        Assert.Contains(new ComponentHealth(ProxyLifecycle.ComponentName, HealthState.Unhealthy, "stopping"),
            report.Components);
    }

    [Fact]
    public async Task StoppingGivesUpOnAStuckServiceAtTheDeadline()
    {
        using var dir = new TempDir();
        var builder = TestProxyHost.CreateBuilder(
            dir, """{ "Features": ["stuck"], "ShutdownTimeout": "00:00:00.300" }""", Feature<StuckService>("stuck"));
        using var host = builder.Build();
        await host.StartAsync(Cancellation);
        await host.Services.GetRequiredService<Recorder>().Started.Task.WaitAsync(Patience, Cancellation);

        var stopwatch = Stopwatch.StartNew();
        await host.StopAsync(Cancellation).WaitAsync(Patience, Cancellation);

        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void TheCoreServicesAreSingletons()
    {
        using var dir = new TempDir();
        using var host = TestProxyHost.CreateBuilder(dir, "{}").Build();

        var services = host.Services;
        Assert.Same(services.GetRequiredService<EventPublisher>(), services.GetRequiredService<EventPublisher>());
        Assert.Same(services.GetRequiredService<Readiness>(), services.GetRequiredService<Readiness>());
        Assert.Same(TimeProvider.System, services.GetRequiredService<TimeProvider>());
    }

    [Fact]
    public void ServicesGetTheClockTheHostIsGiven()
    {
        using var dir = new TempDir();
        var clock = new StoppedClock();
        using var host = TestProxyHost.CreateBuilder(dir, "{}", clock).Build();

        Assert.Same(clock, host.Services.GetRequiredService<TimeProvider>());
    }

    /// <summary>A clock that isn't the system's.</summary>
    private sealed class StoppedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    [Fact]
    public void ReadinessRefusesAComponentNobodyDeclared()
    {
        var readiness = new Readiness(["declared"], NullLogger<Readiness>.Instance);

        var error = Assert.Throws<ArgumentException>(() => readiness.Report("declard", HealthState.Ready, null));

        Assert.Contains("'declard'", error.Message, StringComparison.Ordinal);
        Assert.Equal([new ComponentHealth("declared", HealthState.Starting, null)], readiness.Snapshot().Components);
    }

    [Fact]
    public void AReadinessReportIsReadyOnlyWhenEveryComponentIs()
    {
        Assert.False(new HealthReport([]).IsReady);
        Assert.True(new HealthReport([new("a", HealthState.Ready, null)]).IsReady);
        Assert.False(new HealthReport(
            [new("a", HealthState.Ready, null), new("b", HealthState.Starting, null)]).IsReady);
    }

    [Fact]
    public async Task IsntReadyUntilEveryDeclaredComponentReportsReady()
    {
        using var dir = new TempDir();
        var builder = TestProxyHost.CreateBuilder(
            dir, """{ "Features": ["gated"] }""", Feature<GatedService>("gated", "gated"));
        using var host = builder.Build();
        var recorder = host.Services.GetRequiredService<Recorder>();
        var readiness = host.Services.GetRequiredService<Readiness>();
        Assert.Contains(new ComponentHealth("gated", HealthState.Starting, null), readiness.Snapshot().Components);

        await host.StartAsync(Cancellation);

        var report = readiness.Snapshot();
        Assert.Contains(new ComponentHealth(ProxyLifecycle.ComponentName, HealthState.Ready, null), report.Components);
        Assert.Contains(new ComponentHealth("gated", HealthState.Starting, null), report.Components);
        Assert.False(report.IsReady);

        recorder.Release.SetResult();
        await recorder.Started.Task.WaitAsync(Patience, Cancellation);
        Assert.True(readiness.Snapshot().IsReady);
        await host.StopAsync(Cancellation);
    }

    [Fact]
    public async Task AServiceThatStopsOnItsOwnFailsTheProcess()
    {
        using var dir = new TempDir();
        var builder = TestProxyHost.CreateBuilder(
            dir, """{ "Features": ["quitting"] }""", Feature<QuittingService>("quitting", "quitting"));
        using var host = builder.Build();
        var readiness = host.Services.GetRequiredService<Readiness>();

        var exitCode = await Program.RunHostAsync(host).WaitAsync(Patience, Cancellation);

        Assert.Equal(1, exitCode);
        var expected = new ComponentHealth("quitting", HealthState.Unhealthy, "stopped on its own");
        Assert.Contains(expected, readiness.Snapshot().Components);
    }

    [Fact]
    public async Task AFailingServiceFailsTheProcess()
    {
        using var dir = new TempDir();
        var builder = TestProxyHost.CreateBuilder(
            dir, """{ "Features": ["crashing"] }""", Feature<CrashingService>("crashing", "crashing"));
        using var host = builder.Build();
        var readiness = host.Services.GetRequiredService<Readiness>();

        var exitCode = await Program.RunHostAsync(host).WaitAsync(Patience, Cancellation);

        Assert.Equal(1, exitCode);
        var expected = new ComponentHealth("crashing", HealthState.Unhealthy, "failed");
        Assert.Contains(expected, readiness.Snapshot().Components);
    }

    [Fact]
    public void AFailureExitsWithRemountOnlyWhenEveryServiceEndedToBeMountedAgain()
    {
        var remount = new ServiceEndedException("lost /a", "lost", ProxyExitCodes.Remount);

        Assert.Equal(ProxyExitCodes.Remount, Program.ExitCodeOf(remount));
        Assert.Equal(ProxyExitCodes.Remount, Program.ExitCodeOf(new AggregateException(remount, remount)));
        Assert.Equal(ProxyExitCodes.Failed,
            Program.ExitCodeOf(new AggregateException(remount, new InvalidOperationException("x"))));
        Assert.Equal(ProxyExitCodes.Failed, Program.ExitCodeOf(new ServiceEndedException("failed", "x")));
        Assert.Equal(ProxyExitCodes.Failed, Program.ExitCodeOf(new IOException("x")));
    }

    [Fact]
    public void AFailureExitsWithReprotectWhenEveryServiceEndedToBeMountedOrProtectedAgain_AndOneToBeProtected()
    {
        var remount = new ServiceEndedException("lost /a", "lost", ProxyExitCodes.Remount);
        var reprotect = new ServiceEndedException("lost /b", "lost", ProxyExitCodes.Reprotect);

        Assert.Equal(ProxyExitCodes.Reprotect, Program.ExitCodeOf(reprotect));
        Assert.Equal(ProxyExitCodes.Reprotect, Program.ExitCodeOf(new AggregateException(remount, reprotect)));
        Assert.Equal(ProxyExitCodes.Reprotect, Program.ExitCodeOf(new AggregateException(reprotect, reprotect)));
        Assert.Equal(ProxyExitCodes.Failed,
            Program.ExitCodeOf(new AggregateException(reprotect, new InvalidOperationException("x"))));
    }

    [Fact]
    public async Task ARequestedStopExitsZero()
    {
        using var dir = new TempDir();
        var builder = TestProxyHost.CreateBuilder(
            dir, """{ "Features": ["draining"] }""", Feature<DrainingService>("draining", "draining"));
        using var host = builder.Build();
        var recorder = host.Services.GetRequiredService<Recorder>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        var running = Program.RunHostAsync(host);
        await recorder.Started.Task.WaitAsync(Patience, Cancellation);
        lifetime.StopApplication();

        Assert.Equal(0, await running.WaitAsync(Patience, Cancellation));
        Assert.True(recorder.Drained);
    }

    [Fact]
    public void EveryOptionsAccessorGivesTheLoadedFile()
    {
        using var dir = new TempDir();
        using var host = TestProxyHost.CreateBuilder(dir, """{ "Events": { "SubscriberCapacity": 8 } }""").Build();
        using var scope = host.Services.CreateScope();

        var options = host.Services.GetRequiredService<IOptions<ProxyOptions>>().Value;
        var monitored = host.Services.GetRequiredService<IOptionsMonitor<ProxyOptions>>().CurrentValue;
        var snapshot = scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<ProxyOptions>>().Value;

        Assert.Equal(8, options.Events.SubscriberCapacity);
        Assert.Same(options, monitored);
        Assert.Same(options, snapshot);
    }
}

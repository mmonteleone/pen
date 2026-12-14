using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Shared.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The event log writing pen-proxy's events to its directory, through the real host.</summary>
public sealed class EventLogTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TempDir _dir = new("pen-proxy.");
    private readonly string _events;
    private IHost? _host;

    public EventLogTests()
    {
        _events = Path.Combine(_dir.Path, "events");
        Directory.CreateDirectory(_events);
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private string Current => Path.Combine(_events, EventLogFiles.Current);

    private string Previous => Path.Combine(_events, EventLogFiles.Previous);

    private IHost Host => _host ?? throw new InvalidOperationException("the host isn't built");

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }
        _dir.Dispose();
    }

    /// <summary>Builds pen-proxy with no features and the event log on.</summary>
    private void Build(string events = "")
    {
        var json = $$"""{ "Events": { {{events}} "Directory": "{{_events}}" } }""";
        _host = TestProxyHost.CreateBuilder(_dir, json).Build();
    }

    private async Task StartAsync(string events = "")
    {
        if (_host is null)
            Build(events);
        await Host.StartAsync(Cancellation);
        await WaitUntilAsync(() => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready");
    }

    /// <summary>Stops a host whose event log failed, which reports the failure.</summary>
    private async Task StopFailedAsync()
    {
        await Assert.ThrowsAnyAsync<IOException>(() => Host.StopAsync(Cancellation));
        Host.Dispose();
        _host = null;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"never {what}");
            await Task.Delay(10, Cancellation);
        }
    }

    private void Publish(int first, int count)
    {
        var publisher = Host.Services.GetRequiredService<EventPublisher>();
        for (var i = first; i < first + count; i++)
            publisher.Publish(Decision(i));
    }

    /// <summary>A decision numbered <paramref name="number"/>, by its port.</summary>
    private static EgressDecided Decision(int number) => new(
        new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero), "172.18.0.3", "GET", "example.com", number,
        EgressOutcome.Refused, EgressReason.NotAllowed);

    private static List<ControlReply> ReadLines(string path)
    {
        var text = File.ReadAllText(path);
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        return [.. text[..^1].Split('\n').Select(line =>
            JsonSerializer.Deserialize(line, ControlJson.Default.ControlReply)
            ?? throw new InvalidOperationException("a null line"))];
    }

    private static int CountLines(string path) =>
        File.Exists(path) ? File.ReadAllText(path).Count(c => c == '\n') : 0;

    private static List<int> Numbers(IEnumerable<ControlReply> lines) =>
        [.. lines.Select(line => ((EgressDecided)Assert.IsType<ControlReply.Event>(line).Body).Port)];

    [Fact]
    public async Task WritesEachEventAsOneLine_InTheControlChannelsShape()
    {
        await StartAsync();

        Publish(1, 2);
        Host.Services.GetRequiredService<EventPublisher>().Publish(new PolicyApplied(7));

        await WaitUntilAsync(() => CountLines(Current) == 3, "wrote three lines");
        Assert.Equal(
            [new ControlReply.Event(Decision(1)), new ControlReply.Event(Decision(2)),
                new ControlReply.Event(new PolicyApplied(7))],
            ReadLines(Current));
        Assert.StartsWith(
            """{"type":"event","event":{"kind":"egress","time":"2026-12-07T12:00:00+00:00",""",
            File.ReadAllText(Current), StringComparison.Ordinal);
        Assert.False(File.Exists(Previous));
    }

    [Fact]
    public async Task MakesTheFileOwnerOnly()
    {
        await StartAsync();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Current));
    }

    [Fact]
    public async Task RotatesBeforeAFileWouldPassItsLimit_KeepingOnePreviousFile()
    {
        await StartAsync(""" "MaxFileBytes": 1024, """);

        Publish(0, 100);
        await Host.StopAsync(Cancellation);

        Assert.Equal(
            [EventLogFiles.Current, EventLogFiles.Previous],
            Directory.GetFiles(_events).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.InRange(new FileInfo(Previous).Length, 900, 1024);
        Assert.InRange(new FileInfo(Current).Length, 1, 1024);
        var kept = Numbers([.. ReadLines(Previous), .. ReadLines(Current)]);
        Assert.Equal(Enumerable.Range(100 - kept.Count, kept.Count), kept);
    }

    [Fact]
    public async Task RotatesOverAPreviousFile_WithoutFollowingASymlinkThere()
    {
        var outside = Path.Combine(_dir.Path, "outside");
        File.WriteAllText(outside, "untouched");
        File.CreateSymbolicLink(Previous, outside);
        await StartAsync(""" "MaxFileBytes": 1024, """);

        Publish(0, 20);
        await Host.StopAsync(Cancellation);

        Assert.Equal("untouched", File.ReadAllText(outside));
        Assert.Null(new FileInfo(Previous).LinkTarget);
        Assert.NotEmpty(ReadLines(Previous));
    }

    [Fact]
    public async Task WritesTheDroppedNotice_BeforeTheEventsAfterTheDrops()
    {
        Build(""" "SubscriberCapacity": 4, """);
        // Created now, it subscribes now: before the host starts and its buffer is read.
        Host.Services.GetRequiredService<EventLogWriter>();
        Publish(0, 10);

        await StartAsync();

        await WaitUntilAsync(() => CountLines(Current) == 5, "wrote five lines");
        var lines = ReadLines(Current);
        Assert.Equal(new ControlReply.Dropped(6), lines[0]);
        Assert.Equal([6, 7, 8, 9], Numbers(lines[1..]));
    }

    [Fact]
    public async Task CountsEventsItCouldntWrite_AsDropped_AndKeepsTheFileWithinItsLimit()
    {
        await StartAsync(""" "MaxFileBytes": 1024, """);
        Publish(0, 3);
        await WaitUntilAsync(() => CountLines(Current) == 3, "wrote three lines");
        File.SetUnixFileMode(_events, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.SkipWhen(CanCreateIn(_events), "permissions don't bind this user");

            // Rotating can't rename the file now: the events that don't fit are lost.
            Publish(3, 20);

            await WaitUntilAsync(
                () => ReadLost() + Numbers(ReadEvents(Current)).Count == 23, "lost the events that didn't fit");
            Assert.InRange(new FileInfo(Current).Length, 1, 1024);
        }
        finally
        {
            File.SetUnixFileMode(_events, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Publish(23, 1);
        await Host.StopAsync(Cancellation);

        List<ControlReply> lines = [.. ReadLines(Previous), .. ReadLines(Current)];
        var lost = ReadLost();
        Assert.InRange(lost, 1, 20);
        Assert.Equal(lost, lines.OfType<ControlReply.Dropped>().Sum(dropped => dropped.Count));
        var kept = Numbers(lines.OfType<ControlReply.Event>());
        Assert.Equal([.. Enumerable.Range(0, 23 - (int)lost), 23], kept);
        Assert.Equal(new ControlReply.Event(Decision(23)), lines[^1]);
    }

    private static IEnumerable<ControlReply> ReadEvents(string path) =>
        ReadLines(path).Where(line => line is ControlReply.Event);

    private long ReadLost() =>
        Host.Services.GetRequiredService<ProxyMetrics>().ReadTotals()["pen_proxy.events.log_lost"];

    private static bool CanCreateIn(string directory)
    {
        var probe = Path.Combine(directory, "probe");
        try
        {
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public async Task WritesWhatWasPublishedBeforeTheStop_AsWholeLines()
    {
        await StartAsync();

        Publish(0, 2000);
        await Host.StopAsync(Cancellation);

        Assert.Equal(Enumerable.Range(0, 2000), Numbers(ReadLines(Current)));
    }

    [Fact]
    public async Task AppendsToAnExistingFile_EndingAPartLineFirst()
    {
        const string earlier = """{"type":"dropped","count":1}""" + "\n" + """{"type":"ev""";
        File.WriteAllText(Current, earlier);
        await StartAsync();

        Publish(5, 1);

        await WaitUntilAsync(() => CountLines(Current) == 3, "wrote a line");
        var text = File.ReadAllText(Current);
        Assert.StartsWith(earlier + "\n{", text, StringComparison.Ordinal);
        Assert.Equal(new ControlReply.Event(Decision(5)), JsonSerializer.Deserialize(
            text.Split('\n')[2], ControlJson.Default.ControlReply));
    }

    [Fact]
    public async Task RefusesToWriteThroughASymlink()
    {
        var outside = Path.Combine(_dir.Path, "outside");
        File.WriteAllText(outside, "untouched");
        File.CreateSymbolicLink(Current, outside);
        Build();

        await Host.StartAsync(Cancellation);

        var readiness = Host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(
            () => readiness.Snapshot().Components.Any(
                component => component is { Component: EventLog.ComponentName, State: HealthState.Unhealthy }),
            "reported the event log unhealthy");
        await StopFailedAsync();
        Assert.Equal("untouched", File.ReadAllText(outside));
    }

    [Fact]
    public async Task RefusesAFileWithAnotherHardLink_LeavingItsOtherNameUntouched()
    {
        var other = Path.Combine(_dir.Path, "other");
        File.WriteAllText(other, "{\"kept\":1}\n");
        File.CreateHardLink(Current, other);
        Build();

        await Host.StartAsync(Cancellation);

        var readiness = Host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(
            () => readiness.Snapshot().Components.Any(
                component => component is { Component: EventLog.ComponentName, State: HealthState.Unhealthy }),
            "reported the event log unhealthy");
        await StopFailedAsync();
        Assert.Equal("{\"kept\":1}\n", File.ReadAllText(other));
    }

    [Fact]
    public async Task WritesTheEventsPublishedWhileOtherServicesDrain()
    {
        var json = $$"""{ "Events": { "Directory": "{{_events}}" } }""";
        var builder = TestProxyHost.CreateBuilder(_dir, json);
        builder.Services.AddHostedService(provider => new SlowDrain(provider.GetRequiredService<EventPublisher>()));
        _host = builder.Build();
        await StartAsync();

        await Host.StopAsync(Cancellation);

        Assert.Equal([1, 2], Numbers(ReadLines(Current)));
    }

    [Fact]
    public async Task WritesTheEventsPublishedWhenAnotherServiceDrainsForTheWholeDeadline()
    {
        const int count = DeadlineDrain.Count;
        var json = $$"""
            { "ShutdownTimeout": "00:00:00.2",
              "Events": { "Directory": "{{_events}}", "SubscriberCapacity": {{count}} } }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json);
        builder.Services.AddHostedService(provider => new DeadlineDrain(provider.GetRequiredService<EventPublisher>()));
        _host = builder.Build();
        await StartAsync();

        await Host.StopAsync(Cancellation);

        Assert.Equal(Enumerable.Range(1, count), Numbers(ReadLines(Current)));
    }

    /// <summary>A service that publishes an event as it begins to stop, drains until the host's deadline has passed,
    /// and then publishes many more, enough that writing them takes a while.</summary>
    private sealed class DeadlineDrain(EventPublisher publisher) : IHostedService
    {
        public const int Count = 20_000;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            publisher.Publish(Decision(1));
            await Task.Delay(Timeout.Infinite, cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            for (var number = 2; number <= Count; number++)
                publisher.Publish(Decision(number));
        }
    }

    /// <summary>A service that publishes an event as it begins to stop and another once it has drained.</summary>
    private sealed class SlowDrain(EventPublisher publisher) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            publisher.Publish(Decision(1));
            await Task.Delay(200, cancellationToken);
            publisher.Publish(Decision(2));
        }
    }

    [Fact]
    public async Task RefusesADirectoryThatIsntThere()
    {
        Directory.Delete(_events);
        Build();

        await Host.StartAsync(Cancellation);

        var readiness = Host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(
            () => readiness.Snapshot().Components.Any(
                component => component is { Component: EventLog.ComponentName, State: HealthState.Unhealthy }),
            "reported the event log unhealthy");
        await StopFailedAsync();
    }

    [Fact]
    public async Task ReportsReadyOnceItsFileIsOpen()
    {
        await StartAsync();

        Assert.Contains(
            Host.Services.GetRequiredService<Readiness>().Snapshot().Components,
            component => component is { Component: EventLog.ComponentName, State: HealthState.Ready });
        Assert.True(File.Exists(Current));
    }

    [Fact]
    public void IsOff_WithoutADirectory()
    {
        using var host = TestProxyHost.CreateBuilder(_dir, "{}").Build();

        Assert.Null(host.Services.GetService<EventLogWriter>());
        Assert.DoesNotContain(
            host.Services.GetRequiredService<Readiness>().Snapshot().Components,
            component => component.Component == EventLog.ComponentName);
    }
}

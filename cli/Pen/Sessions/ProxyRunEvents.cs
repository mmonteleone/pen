using System.Globalization;
using System.Text;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>Records when a proxy's container started and the statuses it exited with, by Docker's clock, from a
/// <c>docker events</c> stream that stays open while <see cref="ProxyLiveness"/> looks at the proxy.</summary>
/// <remarks>
/// <para>
/// Docker replays only its last 256 events to <c>docker events --since</c>, so on a busy host a replay asked for once
/// the proxy is ready again can have lost the exits between its starts. The stream asks from a start of the
/// container and goes on live. Docker subscribes it to new events as it takes the events it replays, so once it has
/// read the start it asked from, nothing that comes later is lost; but the replay of what came before that may have
/// lost some, so the stream is trusted only for the runs that started no earlier than one found running once it had
/// read that start (<see cref="TrustFrom"/>).
/// </para>
/// <para>
/// It records starts as well as exits: Docker records a start after the run's StartedAt and each exit before the next
/// run's, so once a start at or after a run's StartedAt has been read, so has every exit before that run.
/// </para>
/// <para>
/// Docker's <c>container=</c> filter matches names by prefix, so the stream of a session's proxy carries its
/// proxy-dind's events too: each line names its container, and those of others are passed over.
/// </para>
/// <para>
/// A stream that ends, or writes a line that can't be read, has failed for good and says nothing more, and callers go
/// back to Docker's replay.
/// </para>
/// </remarks>
internal sealed class ProxyRunEvents : IDisposable
{
    /// <summary>The longest line read; an event's is under 40 bytes.</summary>
    private const int MaxLineBytes = 1024;

    private const string Format =
        "{{.TimeNano}} {{.Action}} {{.Actor.Attributes.name}} {{index .Actor.Attributes \"exitCode\"}}";

    private readonly ProcLink _link;
    private readonly string _container;
    private readonly TimeProvider _clock;

    /// <summary>When the stream starts from, in nanoseconds since the Unix epoch.</summary>
    private readonly long _since;

    /// <summary>The events read, in Docker's order.</summary>
    private readonly List<RunEvent> _events = [];

    /// <summary>When the earliest run the stream holds every exit after started, in nanoseconds since the Unix epoch;
    /// null until <see cref="TrustFrom"/> has found one.</summary>
    private long? _trustedFrom;

    /// <summary>Whether the stream ended or wrote a line that couldn't be read, so what it recorded can't be trusted
    /// to be all there was.</summary>
    private bool _failed;

    private ProxyRunEvents(ProcLink link, string container, TimeProvider clock, long since)
    {
        _link = link;
        _container = container;
        _clock = clock;
        _since = since;
        // It reads nothing.
        _link.CloseInput();
    }

    /// <summary>Opens the stream of a container's starts and exits from <paramref name="since"/>.</summary>
    /// <param name="container">The container.</param>
    /// <param name="since">When a run of the container started, its first where it's known, by Docker's clock, as
    /// docker inspect gives it.</param>
    /// <param name="clock">The clock a wait for the stream to catch up is timed by.</param>
    /// <returns>The stream, which the caller disposes and which says nothing until <see cref="TrustFrom"/>; or null
    /// when <paramref name="since"/> isn't a time or docker can't be run.</returns>
    /// <remarks>Unlike other docker calls, it has no timeout: it runs until disposed, and each read of it is bounded.
    /// </remarks>
    public static ProxyRunEvents? Open(string container, string since, TimeProvider clock)
    {
        if (!TryParseTime(since, out var from))
            return null;
        try
        {
            return new(Proc.StartLink(Proc.CreateStartInfo("docker",
                ["events", "--since", since, "--filter", $"container={container}", "--filter", "event=die",
                    "--filter", "event=start", "--format", Format]), MaxLineBytes), container, clock, from);
        }
        catch (PenException)
        {
            return null;
        }
    }

    /// <summary>Waits up to <paramref name="catchUp"/> for the stream to read the start it asks from, which tells that
    /// Docker has subscribed it to what comes next.</summary>
    /// <returns>Whether it did; when it didn't, the stream has failed.</returns>
    /// <remarks>Called from one thread at a time.</remarks>
    public bool WaitUntilLive(TimeSpan catchUp)
    {
        if (ReadUntilStartFrom(_since, catchUp))
            return true;
        Fail();
        return false;
    }

    /// <summary>Trusts the stream for the runs that started no earlier than the one found running once it was live.
    /// </summary>
    /// <param name="runningSince">When the container's run found running after <see cref="WaitUntilLive"/> started,
    /// by Docker's clock, as docker inspect gives it; null when it wasn't running, or Docker couldn't say, which
    /// leaves the stream failed: the replay of its exits before then may have lost some.</param>
    public void TrustFrom(string? runningSince)
    {
        if (runningSince is not null && TryParseTime(runningSince, out var from))
            _trustedFrom = from;
        else
            Fail();
    }

    /// <summary>Gets the statuses the container exited with after <paramref name="since"/> and before
    /// <paramref name="until"/>, waiting up to <paramref name="catchUp"/> for the stream to read the start of the run
    /// that began at <paramref name="until"/>.</summary>
    /// <param name="since">When an earlier run started, by Docker's clock.</param>
    /// <param name="until">When a later run started, by Docker's clock.</param>
    /// <param name="catchUp">How long to wait for the stream.</param>
    /// <returns>The statuses, none when it exited none; or null when the stream can't say: it has failed, isn't
    /// trusted from <paramref name="since"/>, or didn't read that start in time.</returns>
    /// <remarks>Called from one thread at a time.</remarks>
    public IReadOnlyList<int>? ReadExitsBetween(string since, string until, TimeSpan catchUp)
    {
        if (_failed || _trustedFrom is not { } trustedFrom || !TryParseTime(since, out var from)
            || !TryParseTime(until, out var to) || from < trustedFrom || !ReadUntilStartFrom(to, catchUp))
        {
            return null;
        }
        var exits = new List<int>();
        foreach (var read in _events)
        {
            if (read.ExitCode is { } exitCode && read.At > from && read.At < to)
                exits.Add(exitCode);
        }
        return exits;
    }

    /// <summary>Reads the stream until it has read a start at or after <paramref name="time"/>, for up to
    /// <paramref name="catchUp"/>.</summary>
    /// <returns>Whether it has; false too when the stream has failed, which this notes.</returns>
    private bool ReadUntilStartFrom(long time, TimeSpan catchUp)
    {
        var started = _clock.GetTimestamp();
        while (!HasStartFrom(time))
        {
            if (_failed)
                return false;
            var left = catchUp - _clock.GetElapsedTime(started);
            switch (_link.Read(left > TimeSpan.Zero ? left : TimeSpan.Zero))
            {
                case LinkRead.Line line when TryParseEvent(line.Bytes, out var name, out var read):
                    if (name == _container)
                        _events.Add(read);
                    break;
                case LinkRead.TimedOut:
                    return false;
                default:
                    // It ended, or wrote what it never writes: from here on, callers read Docker's replay.
                    Fail();
                    return false;
            }
        }
        return true;
    }

    /// <summary>Notes that the stream can't say, for good, and stops it.</summary>
    private void Fail()
    {
        _failed = true;
        _link.Kill();
    }

    /// <summary>Stops the stream; safe to call from another thread while a read is under way.</summary>
    public void Kill() => _link.Kill();

    /// <summary>Stops the stream, if it still runs, and lets it go.</summary>
    public void Dispose() => _link.Dispose();

    /// <summary>Reads a Docker time, as docker inspect gives a StartedAt ("2026-12-11T10:00:00.30949659Z"), in
    /// nanoseconds since the Unix epoch, keeping the nanoseconds <see cref="DateTimeOffset"/> can't hold.</summary>
    internal static bool TryParseTime(string text, out long nanoseconds)
    {
        nanoseconds = 0;
        var whole = text;
        var fraction = "";
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot >= 0)
        {
            var end = dot + 1;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
                end++;
            fraction = text[(dot + 1)..end];
            whole = text[..dot] + text[end..];
        }
        if (fraction.Length > 9
            || !DateTimeOffset.TryParseExact(whole, "yyyy'-'MM'-'dd'T'HH':'mm':'ssK", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)
            || time < DateTimeOffset.UnixEpoch)
        {
            return false;
        }
        nanoseconds = (time - DateTimeOffset.UnixEpoch).Ticks * 100
            + (fraction.Length == 0 ? 0 : long.Parse(fraction.PadRight(9, '0'), CultureInfo.InvariantCulture));
        return true;
    }

    /// <summary>Tells whether the stream has read a start at or after <paramref name="time"/>.</summary>
    private bool HasStartFrom(long time)
    {
        for (var i = _events.Count - 1; i >= 0; i--)
        {
            if (_events[i].ExitCode is null && _events[i].At >= time)
                return true;
        }
        return false;
    }

    /// <summary>Reads a line of the stream: "time start name", or "time die name status".</summary>
    /// <param name="line">The line.</param>
    /// <param name="name">The container it's about, which may be another whose name starts with the one asked for.
    /// </param>
    /// <param name="read">The start or exit.</param>
    private static bool TryParseEvent(byte[] line, out string name, out RunEvent read)
    {
        name = "";
        read = default;
        var fields = Encoding.UTF8.GetString(line).Split(' ',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length < 3
            || !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var at))
        {
            return false;
        }
        name = fields[2];
        switch (fields)
        {
            case [_, "start", _]:
                read = new(at, null);
                return true;
            case [_, "die", _, var status]
                when int.TryParse(status, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code):
                read = new(at, code);
                return true;
            default:
                return false;
        }
    }

    /// <summary>A start, or an exit, of the container.</summary>
    /// <param name="At">When, in nanoseconds since the Unix epoch, by Docker's clock.</param>
    /// <param name="ExitCode">The status it exited with; null for a start.</param>
    private readonly record struct RunEvent(long At, int? ExitCode);
}

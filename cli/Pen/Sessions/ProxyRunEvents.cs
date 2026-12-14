using System.Globalization;
using System.Text;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>Records when a proxy's container started, the statuses it exited with, and when the kernel killed a process
/// in it for reaching its memory limit, by Docker's clock, from a <c>docker events</c> stream that stays open while
/// <see cref="ProxyLiveness"/> looks at the proxy.</summary>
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
/// run's, so once a start at or after a run's StartedAt has been read, so has every exit before that run. Docker
/// records an out-of-memory kill (its <c>oom</c> event) before the exit it brings about, so the same holds for those.
/// </para>
/// <para>
/// Docker's <c>container=</c> filter matches names by prefix, so the stream of a session's proxy carries its
/// proxy-dind's events too: each line names its container, and those of others are passed over.
/// </para>
/// <para>
/// A stream that ends, writes a line that can't be read, or doesn't catch up within a wait has failed for good and
/// says nothing more, and callers go back to Docker's replay: one that fell behind on a busy host may stay behind, and
/// a wait for it would hold up every stop after.
/// </para>
/// <para>
/// Each look drains what the stream has read ahead (<see cref="Drain"/>), dropping the events no later read can ask
/// for, so a long session holds only those since the run that was ready last.
/// </para>
/// <para>
/// <c>docker events</c> runs under a shell that starts a watcher on its stdin, which Pen holds open and never writes,
/// then becomes <c>docker events</c>. Once Pen ends, killed or not, the watcher reads the end of its stdin and stops
/// <c>docker events</c>, which would otherwise run on until Docker sends it another event. It does so only while
/// <c>docker events</c> is still its parent, so a PID reused after that has ended is never signalled.
/// </para>
/// </remarks>
internal sealed class ProxyRunEvents : IDisposable
{
    /// <summary>The longest line read; an event's is under 40 bytes.</summary>
    private const int MaxLineBytes = 1024;

    /// <summary>The most lines a drain reads, so a stream Docker floods never holds up a look.</summary>
    private const int MaxDrainLines = 1024;

    private const string Format =
        "{{.TimeNano}} {{.Action}} {{.Actor.Attributes.name}} {{index .Actor.Attributes \"exitCode\"}}";

    /// <summary>The shell that starts the watcher (its first argument) on its stdin, its stdout and stderr shut out
    /// of the stream's, and then becomes <c>docker</c> with the rest of its arguments.</summary>
    /// <remarks>The watcher's stdin goes by way of descriptor 3, as a shell gives a command it runs in the background
    /// /dev/null for stdin otherwise.</remarks>
    private const string Wrapper =
        "w=$1; shift; exec 3<&0; /bin/sh -c \"$w\" <&3 3<&- >/dev/null 2>&1 & exec docker \"$@\" 3<&-";

    /// <summary>The watcher: once its stdin ends, it stops its parent, <c>docker events</c>, unless that has ended and
    /// left it to another parent.</summary>
    /// <remarks>ps pads the PID it prints, so <c>$p</c> is left unquoted; where ps fails, nothing is stopped.
    /// </remarks>
    private const string Watcher = "read -r _; p=$(ps -o ppid= -p $$) && [ $p -eq \"$PPID\" ] && kill \"$PPID\"";

    private readonly ProcLink _link;
    private readonly string _container;
    private readonly TimeProvider _clock;

    /// <summary>When the stream starts from, in nanoseconds since the Unix epoch.</summary>
    private readonly long _since;

    /// <summary>When the stream was opened, by <see cref="_clock"/>.</summary>
    private readonly long _opened;

    /// <summary>The events read, in Docker's order.</summary>
    private readonly List<RunEvent> _events = [];

    /// <summary>When the earliest run the stream holds every exit after started, in nanoseconds since the Unix epoch;
    /// null until <see cref="TrustFrom"/> has found one.</summary>
    private long? _trustedFrom;

    /// <summary>When the earliest event still held may be, in nanoseconds since the Unix epoch: those before were
    /// dropped by <see cref="Drain"/>.</summary>
    private long _droppedBefore = long.MinValue;

    /// <summary>Whether the stream ended, wrote a line that couldn't be read, or didn't catch up in time, so what it
    /// recorded can't be trusted to be all there was.</summary>
    private bool _failed;

    private ProxyRunEvents(ProcLink link, string container, TimeProvider clock, long since)
    {
        _link = link;
        _container = container;
        _clock = clock;
        _since = since;
        _opened = clock.GetTimestamp();
    }

    /// <summary>Opens the stream of a container's starts and exits from <paramref name="since"/>.</summary>
    /// <param name="container">The container.</param>
    /// <param name="since">When a run of the container started, its first where it's known, by Docker's clock, as
    /// docker inspect gives it.</param>
    /// <param name="clock">The clock a wait for the stream to catch up is timed by.</param>
    /// <returns>The stream, which the caller disposes and which says nothing until <see cref="TrustFrom"/>; or null
    /// when <paramref name="since"/> isn't a time or the shell can't be run.</returns>
    /// <remarks>Unlike other docker calls, it has no timeout: it runs until disposed, and each read of it is bounded.
    /// A docker that can't be run ends the stream at once, which fails it.</remarks>
    public static ProxyRunEvents? Open(string container, string since, TimeProvider clock)
    {
        if (!TryParseTime(since, out var from))
            return null;
        try
        {
            return new(Proc.StartLink(Proc.CreateStartInfo("/bin/sh",
                ["-c", Wrapper, "sh", Watcher, "events", "--since", since, "--filter", $"container={container}",
                    "--filter", "event=die", "--filter", "event=start", "--filter", "event=oom", "--format", Format]),
                    MaxLineBytes),
                container, clock, from);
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

    /// <summary>Reads what the stream has read ahead, without waiting, until it has read the start it asks from, which
    /// tells that Docker has subscribed it to what comes next.</summary>
    /// <param name="catchUp">How long after it was opened it has to read that start.</param>
    /// <returns>True once it has; false once it has failed, or hasn't read it within <paramref name="catchUp"/> of
    /// being opened, which fails it; null while it may still.</returns>
    /// <remarks>Called from one thread at a time.</remarks>
    public bool? PollUntilLive(TimeSpan catchUp)
    {
        for (var lines = 0; lines < MaxDrainLines && !_failed && !HasStartFrom(_since); lines++)
        {
            if (!TryReadEvent(TimeSpan.Zero))
                break;
        }
        if (_failed)
            return false;
        if (HasStartFrom(_since))
            return true;
        if (_clock.GetElapsedTime(_opened) < catchUp)
            return null;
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
    /// <paramref name="until"/>, and whether it ran out of memory meanwhile, waiting up to <paramref name="catchUp"/>
    /// for the stream to read the start of the run that began at <paramref name="until"/>.</summary>
    /// <param name="since">When an earlier run started, by Docker's clock.</param>
    /// <param name="until">When a later run started, by Docker's clock.</param>
    /// <param name="catchUp">How long to wait for the stream.</param>
    /// <returns>The exits, none when it exited none; or null when the stream can't say: it has failed, isn't trusted
    /// from <paramref name="since"/>, dropped events from before <paramref name="since"/>, or didn't read that start in
    /// time, which fails it.</returns>
    /// <remarks>Called from one thread at a time.</remarks>
    public ProxyExits? ReadExitsBetween(string since, string until, TimeSpan catchUp)
    {
        if (_failed || _trustedFrom is not { } trustedFrom || !TryParseTime(since, out var from)
            || !TryParseTime(until, out var to) || from < trustedFrom || from < _droppedBefore)
        {
            return null;
        }
        if (!ReadUntilStartFrom(to, catchUp))
        {
            // A stream that hasn't read that start in time may not have read the exits before it either, and may stay
            // that far behind: from here on, callers read Docker's replay without waiting on it.
            Fail();
            return null;
        }
        var statuses = new List<int>();
        var outOfMemory = false;
        foreach (var read in _events)
        {
            if (read.At <= from || read.At >= to)
                continue;
            if (read.Kind == RunEventKind.Exit)
                statuses.Add(read.ExitCode);
            outOfMemory |= read.Kind == RunEventKind.OutOfMemory;
        }
        return new(statuses, outOfMemory);
    }

    /// <summary>Reads what the stream has read ahead, without waiting, and drops the events no later
    /// <see cref="ReadExitsBetween"/> can ask for: those before <paramref name="keepFrom"/> or the run it's trusted
    /// from, whichever is later.</summary>
    /// <param name="keepFrom">The earliest <c>since</c> a later read can give, by Docker's clock; null to drop none.
    /// A read that gives an earlier one returns null, so a wrong bound costs only a read of Docker's replay.</param>
    /// <remarks>Called from one thread at a time.</remarks>
    public void Drain(string? keepFrom)
    {
        for (var lines = 0; lines < MaxDrainLines && !_failed && TryReadEvent(TimeSpan.Zero); lines++)
        {
        }
        if (_failed || _trustedFrom is not { } trustedFrom || keepFrom is null
            || !TryParseTime(keepFrom, out var from))
        {
            return;
        }
        var dropBefore = Math.Max(from, trustedFrom);
        if (dropBefore <= _droppedBefore)
            return;
        // Exits are read only after since, and starts only at or after until, which is later: an event at since is
        // kept all the same.
        _events.RemoveAll(read => read.At < dropBefore);
        _droppedBefore = dropBefore;
    }

    /// <summary>Gets how many events the stream holds.</summary>
    internal int Held => _events.Count;

    /// <summary>Reads the stream until it has read a start at or after <paramref name="time"/>, for up to
    /// <paramref name="catchUp"/>.</summary>
    /// <returns>Whether it has; false too when the stream has failed, which this notes.</returns>
    private bool ReadUntilStartFrom(long time, TimeSpan catchUp)
    {
        var started = _clock.GetTimestamp();
        while (!HasStartFrom(time))
        {
            var left = catchUp - _clock.GetElapsedTime(started);
            if (_failed || !TryReadEvent(left > TimeSpan.Zero ? left : TimeSpan.Zero))
                return false;
        }
        return true;
    }

    /// <summary>Reads a line of the stream within <paramref name="timeout"/>, keeping the container's start or exit.
    /// </summary>
    /// <returns>Whether it read one; false when it timed out, or when the stream ended or wrote what it never writes,
    /// which fails it.</returns>
    private bool TryReadEvent(TimeSpan timeout)
    {
        switch (_link.Read(timeout))
        {
            case LinkRead.Line line when TryParseEvent(line.Bytes, out var name, out var read):
                if (name == _container)
                    _events.Add(read);
                return true;
            case LinkRead.TimedOut:
                return false;
            default:
                // It ended, or wrote what it never writes: from here on, callers read Docker's replay.
                Fail();
                return false;
        }
    }

    /// <summary>Notes that the stream can't say, for good, and stops it.</summary>
    private void Fail()
    {
        _failed = true;
        _link.Kill();
        // Its watcher, left behind where docker events had ended, ends too.
        _link.CloseInput();
    }

    /// <summary>Closes the stream's stdin, as Pen's end does, which has its watcher stop it.</summary>
    internal void CloseInput() => _link.CloseInput();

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
            if (_events[i].Kind == RunEventKind.Start && _events[i].At >= time)
                return true;
        }
        return false;
    }

    /// <summary>Reads a line of the stream: "time start name", "time oom name", or "time die name status".</summary>
    /// <param name="line">The line.</param>
    /// <param name="name">The container it's about, which may be another whose name starts with the one asked for.
    /// </param>
    /// <param name="read">The start, exit or out-of-memory kill.</param>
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
                read = new(at, RunEventKind.Start);
                return true;
            case [_, "oom", _]:
                read = new(at, RunEventKind.OutOfMemory);
                return true;
            case [_, "die", _, var status]
                when int.TryParse(status, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code):
                read = new(at, RunEventKind.Exit, code);
                return true;
            default:
                return false;
        }
    }

    /// <summary>What happened to the container.</summary>
    private enum RunEventKind
    {
        Start,
        Exit,

        /// <summary>The kernel killed a process in it for reaching its memory limit.</summary>
        OutOfMemory,
    }

    /// <summary>A start, an exit, or an out-of-memory kill in the container.</summary>
    /// <param name="At">When, in nanoseconds since the Unix epoch, by Docker's clock.</param>
    /// <param name="Kind">What happened.</param>
    /// <param name="ExitCode">The status it exited with, for an exit.</param>
    private readonly record struct RunEvent(long At, RunEventKind Kind, int ExitCode = 0);
}

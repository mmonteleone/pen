using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Pen.Platform;
using Pen.Shared.Control;

namespace Pen.Sessions;

/// <summary>
/// Keeps a session's agent paused while its proxy can't keep the project safe, and ends the session when its proxy
/// keeps stopping or stays down.
/// </summary>
/// <remarks>
/// <para>
/// The agent runs as the proxy's user, in its PID namespace, so it can kill pen-proxy, stop it with SIGSTOP or SIGTERM,
/// kill the control bridges pen talks to it through, or use up the inotify instances and watches its watcher needs;
/// and host Git can take the git filter's mounts away. Any of those leaves the watcher, which moves planted repos
/// aside, or the git filter off. So about once a <see cref="ProxyLivenessTiming.Interval"/> the session's own pen asks
/// the proxy for its status over the control channel, on one bridge kept open, and while the proxy doesn't answer
/// within its deadline (<see cref="ProxyControlTiming.Liveness"/>) or isn't ready (its watcher is starting, behind or
/// can't watch the whole project, or the git filter lost an export's mount), or when it says it was held up since the
/// last look (<see cref="ControlReply.Status.Stalls"/>: stopped, then let go on before a status went unanswered), it
/// pauses the agent's container, and dind's in a docker session, whose containers can write to the project too, first
/// and at once. Once the proxy is ready again (a restarted one has scanned the whole tree first), it unpauses what it
/// paused. While the agent is paused for the proxy starting or its watcher scanning, it looks again after
/// <see cref="ProxyLivenessTiming.SoonAfterStarting"/>, for up to <see cref="ProxyLivenessTiming.QuietFor"/>, so a
/// start holds the agent only about as long as the proxy takes to be ready. A status that's overdue pauses the agent
/// at once, and the look waits on for it until the exchange's deadline: one that comes by then tells how the proxy
/// is, as on time, and the proxy is unanswering only without it. The proxy is never paused.
/// </para>
/// <para>
/// Until the proxy first answers, one that doesn't is taken to be starting, and nothing is paused, while its first run
/// lasts and only so long that the look that pauses the agent does so within
/// <see cref="ProxyLivenessTiming.FirstAnswerWithin"/> of the start: start.sh waits for the agent's
/// entrypoint to drop its capabilities, which a pause would hold up, and the entrypoint holds the agent back until
/// pen-proxy listens. A proxy that has run again since (Docker restarted it), or has stopped, is past start.sh's wait.
/// A docker inspect that fails tells neither, so within that window the proxy is still taken to be starting.
/// </para>
/// <para>
/// It takes no lock: a pause can't wait. It pauses only what runs and unpauses only what it paused, so the pauses of
/// pen worktree add and remove stay theirs (<see cref="PausedRepo"/>), and a container they unpause while the proxy
/// isn't ready is paused again at the next look.
/// </para>
/// <para>
/// Docker restarts a proxy that exits with a status other than 0, waiting longer after each quick failure. A proxy
/// that has exited for good (as pen-proxy does on a SIGTERM where it serves no git filter), or that hasn't answered for
/// <see cref="ProxyLivenessTiming.RestartAfter"/> whether it runs (stopped, or hung) or waits for Docker's restart,
/// is restarted here with docker restart.
/// </para>
/// <para>
/// A stop counts towards <see cref="ProxyLivenessTiming.Stops"/>, at which the session ends, when the proxy said it was
/// held up; when pen-proxy exited during it with any status but <see cref="ProxyExitCodes.Remount"/> or
/// <see cref="ProxyExitCodes.Reprotect"/> (its die events
/// since the run that was ready last, from a stream of Docker's events kept open from its first start,
/// <see cref="ProxyRunEvents"/>, or from Docker's replay of its last events where the stream ended or wrote what it
/// couldn't read, couldn't be opened, once didn't catch up with the current run within
/// <see cref="RunEventsCatchUp"/>, or isn't trusted from the run that was ready last, as the proxy had run again
/// before the stream was live), or ran again with no exit found; or, where pen-proxy didn't run again or that can't
/// be told, when it didn't answer. The agent can cause each of those. A kill for reaching the proxy's memory limit
/// counts as any exit does, and the stop's messages name it: Docker's inspect says so until the proxy runs again,
/// moments later, and its <c>oom</c> event, read with the exits, after. Neither a stall nor a look that goes
/// unanswered counts within <see cref="ProxyLivenessTiming.LateGrace"/> of a look of pen's own that came more than
/// <see cref="ProxyLivenessTiming.Late"/> late (the host slept, or was too busy to run pen on time): the proxy
/// was likely held up with it, which the agent can't cause. A watcher that falls behind or can't watch, and a remount
/// after host Git took a mount away, pause the agent without counting, but a stop that lasts
/// <see cref="ProxyLivenessTiming.PauseLimit"/> ends the session too, or, while the watcher is scanning or catching up,
/// which it does while the agent is paused, <see cref="ProxyLivenessTiming.CatchUpLimit"/>, or, while its watcher can't
/// move a <c>.git</c> aside, <see cref="ProxyLivenessTiming.MoveAsideLimit"/>. Ending removes the agent's container and
/// leaves dind paused for the teardown.
/// </para>
/// <para>
/// At each look, the check of the session's proxy also makes sure the project dir is still the directory the session
/// pinned at its path (<see cref="SessionDir.ReadTrustedRoots"/>, matched as the end check matches it,
/// <see cref="PinnedDir.IsSameRoot(FileStatus)"/>). Where it was moved or replaced, the agent may have reached the real
/// git dirs below it, as Docker Desktop's and OrbStack's file sharing can take the mounts below a renamed directory
/// away, and the watcher, its root gone, moves nothing, so it pauses the agent and ends the session at once: Pen can't
/// check a project it can't find. It's one stat, with no lock; a session an older Pen started pinned nothing, and
/// isn't checked.
/// </para>
/// <para>
/// A docker session whose proxy runs the git filter has a second check, of its proxy-dind, which serves dind the same
/// exports in dind's PID namespace and is ready before the agent starts, so it gets no first-start grace. The two pause
/// the same containers, sharing <see cref="PauseHolds"/>, so neither unpauses what the other still needs paused, and
/// count their stops together. In a docker session, containers in dind can take an export's mounts away as host Git
/// can, so a remount counts once the session has had <see cref="ProxyLivenessTiming.FreeRemounts"/>. In any session,
/// the agent can have the proxy protect a path again (<see cref="ProxyExitCodes.Reprotect"/>: through another spelling
/// of a protected file on a host that folds names, or by making a protected path that was gone), so a stop for that
/// counts the same way.
/// </para>
/// </remarks>
internal sealed class ProxyLiveness : IDisposable
{
    private const int OutputLimit = 64 * 1024;

    /// <summary>How long a docker pause is taken to take, for the first start's window.</summary>
    private static readonly TimeSpan PauseTakes = TimeSpan.FromMilliseconds(500);

    /// <summary>How long the proxy's run events are waited for to reach its current run, which they have long before
    /// it's ready but for a host too busy to deliver them, before Docker's replay is read instead.</summary>
    private static readonly TimeSpan RunEventsCatchUp = TimeSpan.FromSeconds(2);

    /// <summary>What the session's proxy is called in messages.</summary>
    internal const string SessionProxyLabel = "the session's proxy";

    /// <summary>What a docker session's proxy-dind is called in messages.</summary>
    internal const string DindProxyLabel = "the session's proxy-dind";

    /// <summary>The proxies' memory limit, compose.yaml's <c>mem_limit</c>, as messages give it.</summary>
    internal const string ProxyMemoryLimit = "1 GiB";

    /// <summary>What to do about a proxy that ran out of memory.</summary>
    private const string OutOfMemoryHint =
        "start the session in a folder with fewer repos; if it happens with few, report it as a bug in Pen";

    private readonly SessionDir _session;
    private readonly ProxyControl _control;

    /// <summary>The container of the proxy this looks at: the session's proxy, or its proxy-dind.</summary>
    private readonly string _proxy;

    /// <summary>What the proxy is called in messages.</summary>
    private readonly string _label;

    /// <summary>Whether this check counts stops together with another, of the session's other proxy: in a docker
    /// session whose proxy-dind runs.</summary>
    private readonly bool _sharesStops;

    /// <summary>What the session's checks hold paused, and the stops they counted, shared by both checks of a docker
    /// session.</summary>
    private readonly PauseHolds _holds;
    private readonly ProxyLivenessTiming _timing;
    private readonly TimeProvider _clock;
    private readonly long _started;

    // Monitor's, for the wait between looks: not a Lock.
    private readonly object _gate = new();
    private Thread? _thread;
    private bool _disposed;
    private bool _running;
    private bool _closeOnExit;

    /// <summary>The containers this paused and hasn't unpaused yet, the agent's first.</summary>
    private readonly List<string> _paused = [];

    /// <summary>The stop under way, while the proxy isn't ready.</summary>
    private Stop? _stop;

    /// <summary>Whether the proxy has answered since the session started.</summary>
    private bool _answeredOnce;

    /// <summary>Whether the proxy's first start is over: it answered, ran again, stopped, or took too long.</summary>
    private bool _firstStartOver;

    /// <summary>When the proxy's run that was ready last started, by Docker's clock; null until read.</summary>
    private string? _startedAt;

    /// <summary>The live stream of the proxy's starts and exits, from its first start that this read, which says
    /// nothing until it's trusted; null until that's read, or when it couldn't be opened.</summary>
    private ProxyRunEvents? _runEvents;

    /// <summary>Whether the stream of the proxy's run events was opened, or tried.</summary>
    private bool _runEventsOpened;

    /// <summary>Whether the stream of the proxy's run events is open but hasn't yet caught up, or failed to.</summary>
    private bool _runEventsCatchingUp;

    /// <summary>The proxy's count of stalls at the last look.</summary>
    private long _stallsSeen;

    /// <summary>When the last look started, by the monotonic clock and the wall clock, and when it ended; null before
    /// the first.</summary>
    private long? _lookStarted;

    private DateTimeOffset _lookStartedWall;

    private long _lookEnded;

    /// <summary>When a look of its own last came late; null when none has.</summary>
    private long? _lateAt;

    /// <summary>Gets the project dir as the session pinned it, which each look checks is still there; null for the
    /// check of proxy-dind, and where the session pinned none.</summary>
    internal PinnedDir? Project { get; }

    /// <param name="session">The session.</param>
    /// <param name="control">The control channel, which this disposes.</param>
    /// <param name="timing">How often to look, and the bounds.</param>
    /// <param name="clock">The clock the bounds are measured on.</param>
    /// <param name="holds">What the session's checks hold paused, shared with its other check, if any; a new one when
    /// null.</param>
    /// <param name="dind">Whether this looks at the session's proxy-dind, which was ready before the agent started,
    /// so it gets no grace for its first start; otherwise at the session's proxy.</param>
    /// <param name="project">The project dir as the session pinned it, which each look checks is still the directory
    /// at its path; null to check nothing.</param>
    internal ProxyLiveness(
        SessionDir session, ProxyControl control, ProxyLivenessTiming timing, TimeProvider clock,
        PauseHolds? holds = null, bool dind = false, PinnedDir? project = null)
    {
        Project = project;
        _session = session;
        _control = control;
        _timing = timing;
        _clock = clock;
        _holds = holds ?? new(session.ProxyPausedMarker);
        _proxy = dind ? session.ProxyDindContainer : session.ProxyContainer;
        _label = dind ? DindProxyLabel : SessionProxyLabel;
        _sharesStops = dind || session.HasProxyDind;
        _firstStartOver = dind;
        _started = clock.GetTimestamp();
    }

    /// <summary>Starts looking at a session's proxy, which pen has just started, and in a docker session at its
    /// proxy-dind too, which is ready, each on a thread of its own, which reads its baseline first, sharing what they
    /// hold paused and the stops they count.</summary>
    /// <param name="session">The session.</param>
    /// <param name="env">The env the session started with.</param>
    /// <param name="clock">The clock.</param>
    /// <returns>The checks; disposing it stops them.</returns>
    /// <exception cref="PenException">The env has no valid PEN_UID or PEN_GID.</exception>
    /// <remarks>They go on while the session is being stopped, as attached processes may keep the container
    /// running after the agent has stopped.</remarks>
    public static IDisposable StartAll(SessionDir session, IReadOnlyDictionary<string, string> env, TimeProvider clock)
    {
        var (proxy, dind) = Create(session, env, clock);
        Launch(proxy);
        if (dind is null)
            return proxy;
        try
        {
            Launch(dind);
            return new Both(proxy, dind);
        }
        catch
        {
            proxy.Dispose();
            dind.Dispose();
            throw;
        }
    }

    /// <summary>Makes the checks <see cref="StartAll"/> starts: of the session's proxy, which checks the project dir
    /// the session pinned, and in a docker session of its proxy-dind, sharing what they hold paused.</summary>
    /// <returns>The checks, not yet started; the caller disposes them.</returns>
    /// <exception cref="PenException">The env has no valid PEN_UID or PEN_GID.</exception>
    [SuppressMessage("Reliability", "CA2000", Justification = "The checks own the control channels and dispose them")]
    internal static (ProxyLiveness Proxy, ProxyLiveness? Dind) Create(
        SessionDir session, IReadOnlyDictionary<string, string> env, TimeProvider clock)
    {
        var holds = new PauseHolds(session.ProxyPausedMarker);
        var proxy = new ProxyLiveness(session, ProxyControl.ForSession(session, env, clock,
            ProxyControlTiming.Liveness), ProxyLivenessTiming.Default, clock, holds, project: FindPin(session, env));
        if (!session.HasProxyDind)
            return (proxy, null);
        try
        {
            return (proxy, new ProxyLiveness(session, ProxyControl.ForDind(session, env, clock,
                ProxyControlTiming.Liveness), ProxyLivenessTiming.Default, clock, holds, dind: true));
        }
        catch
        {
            proxy.Dispose();
            throw;
        }
    }

    /// <summary>Finds the project dir as <paramref name="session"/> pinned it at its start.</summary>
    /// <returns>The pin, or null where the session pinned none: one an older Pen started.</returns>
    internal static PinnedDir? FindPin(SessionDir session, IReadOnlyDictionary<string, string> env) =>
        env.TryGetValue("PROJECT_DIR", out var dir) && session.ReadTrustedRoots() is { } pinned
            && pinned.TryGetValue(dir, out var pin)
                ? pin
                : null;

    /// <summary>Starts reading the baseline and then looking, on a thread of its own.</summary>
    internal static ProxyLiveness Launch(ProxyLiveness liveness)
    {
        // Background, so a docker call that never returns can't keep Pen running.
        liveness._thread = new Thread(liveness.Run) { IsBackground = true, Name = "proxy liveness" };
        liveness._running = true;
        liveness._thread.Start();
        return liveness;
    }

    /// <summary>Notes when the proxy's current run started, which the first stop's restarts are told from, and opens
    /// the stream of its run events from then, waiting up to <see cref="RunEventsCatchUp"/> for it to catch up.
    /// </summary>
    /// <remarks>When Docker can't say, the first look that finds the proxy ready tries again.</remarks>
    internal void ReadBaseline()
    {
        _startedAt = ReadContainers()?.StartedAt(_proxy);
        OpenRunEvents(wait: true);
    }

    /// <summary>Stops looking, waiting up to <see cref="ProxyLivenessTiming.DockerTimeout"/> for a look under way to
    /// finish, and closes the control channel and the stream of the proxy's run events, or, when the look is still
    /// under way, kills the stream and leaves the rest to the look.</summary>
    /// <remarks>What this paused stays paused: the session is ending, and its teardown removes the containers.
    /// </remarks>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Monitor.PulseAll(_gate);
        }
        if (_thread is { } thread && !thread.Join(_timing.DockerTimeout))
        {
            lock (_gate)
            {
                // A docker call that hangs past its own timeout: the teardown goes ahead without it. The stream is
                // killed now, as it would run on past pen, and the look, which may be reading it, disposes it.
                if (_running)
                {
                    _closeOnExit = true;
                    _runEvents?.Kill();
                    return;
                }
            }
        }
        Close();
    }

    /// <summary>Closes the control channel and the stream of the proxy's run events, once no look is under way.
    /// </summary>
    private void Close()
    {
        _control.Dispose();
        _runEvents?.Dispose();
    }

    /// <summary>Reads the baseline, then looks at once, and again after each <see cref="NextLookIn"/> until disposed
    /// or done.</summary>
    [SuppressMessage("Design", "CA1031", Justification = "A thread's exception would end Pen without its teardown")]
    private void Run()
    {
        try
        {
            ReadBaseline();
            if (IsDisposed())
                return;
            while (Check() && WaitForNextLook())
            {
            }
        }
        catch (Exception error)
        {
            // Without this check the agent would run on unwatched, so the session ends.
            End($"couldn't check that {_label} is ready, so the session is ending: {Out.Describe(error)}");
        }
        finally
        {
            bool close;
            lock (_gate)
            {
                _running = false;
                close = _closeOnExit;
            }
            if (close)
                Close();
        }
    }

    /// <summary>Waits <see cref="NextLookIn"/>, or until disposed.</summary>
    /// <returns>False once disposed.</returns>
    private bool WaitForNextLook()
    {
        var wait = NextLookIn;
        lock (_gate)
        {
            if (!_disposed)
                Monitor.Wait(_gate, wait);
            return !_disposed;
        }
    }

    private bool IsDisposed()
    {
        lock (_gate)
            return _disposed;
    }

    /// <summary>Gets how long after the last look the next comes: <see cref="ProxyLivenessTiming.SoonAfterStarting"/>
    /// while the stop under way is the proxy starting or its watcher scanning and hasn't lasted
    /// <see cref="ProxyLivenessTiming.QuietFor"/>, so a start that pauses the agent holds it only about as long as the
    /// proxy takes to be ready; otherwise <see cref="ProxyLivenessTiming.Interval"/>.</summary>
    /// <remarks>Neither what counts nor a look's lateness goes by looks: the stop's bounds are measured from when it
    /// began, and a look is late only past <see cref="ProxyLivenessTiming.Interval"/> and
    /// <see cref="ProxyLivenessTiming.Late"/> after the last ended.</remarks>
    internal TimeSpan NextLookIn =>
        _stop is { Problem.Kind: ProblemKind.Starting or ProblemKind.Scanning } stop
            && _clock.GetElapsedTime(stop.Started) < _timing.QuietFor
                ? _timing.SoonAfterStarting
                : _timing.Interval;

    /// <summary>Looks at the proxy once, pausing, restarting, unpausing or ending the session as it finds it.</summary>
    /// <returns>Whether to look again: false once the session is ending, or this ended it.</returns>
    internal bool Check()
    {
        NoteLateness();
        try
        {
            return Look();
        }
        finally
        {
            _lookEnded = _clock.GetTimestamp();
        }
    }

    private bool Look()
    {
        if (Project is { } project && IsMoved(project))
        {
            // Paused first: the end that follows takes a docker call of its own.
            PauseAtOnce();
            End($"{Out.Field(project.Path)} was moved or replaced during the session, so the session is ending");
            return false;
        }
        // Every read of the stream's exits goes from a stop's baseline: the run that was ready last when the stop
        // began, which is _startedAt then, and _startedAt moves on only to later runs once a stop ends. So no later
        // read goes from before the baseline of the stop under way, or, with none, _startedAt.
        _runEvents?.Drain(_stop is { Baseline: { } baseline } ? baseline : _startedAt);
        var late = IsLate();
        var stalled = false;
        bool? firstStart = null;
        long? overdueAt = null;

        // A status that's overdue pauses the agent at once, but the look waits on for it: one that comes late
        // still tells how the proxy is, and the agent carries on without the stop counting.
        void PauseOverdue()
        {
            overdueAt = _clock.GetTimestamp();
            firstStart = IsFirstStart(_control.OverdueStatusWithin);
            if (firstStart == false)
                PauseAtOnce();
        }

        Problem? problem;
        if (ReadStatus(PauseOverdue) is { } status)
        {
            _answeredOnce = true;
            stalled = NoteStalls(status.Stalls) && !late;
            problem = status.Ready ? null : Diagnose(status.Components, _label);
        }
        else
        {
            problem = new(ProblemKind.NoAnswer, $"{_label} isn't answering");
        }
        if (problem is null && !stalled)
        {
            if (!Recover())
                return false;
            // With the proxy ready and nothing paused, the stream can be opened as a baseline Docker couldn't give
            // left it, and followed until it has caught up, without holding up the next look.
            OpenRunEvents(wait: false);
            return true;
        }
        if (problem?.Kind == ProblemKind.NoAnswer && (firstStart ?? IsFirstStart(TimeSpan.Zero)))
            return true;

        problem ??= new(ProblemKind.Stalled, $"{_label} was held up (stopped, or starved of CPU)");
        // A stop whose agent was paused while the status was overdue began then.
        var stop = _stop ??= new Stop(overdueAt ?? _clock.GetTimestamp(), _startedAt);
        stop.Stalled |= stalled;
        stop.Unanswered = problem.Kind == ProblemKind.NoAnswer;
        stop.EverUnanswered |= stop.Unanswered && !late;
        // Paused before anything else is asked of Docker: what's wrong is worked out with the agent held.
        if (!PauseAll(stop, out var containers))
            return false;
        stop.Problem = problem.Kind == ProblemKind.NoAnswer && containers is not null
            ? DescribeNoAnswer(containers, stop.Baseline)
            : problem;
        stop.Remounted |= stop.Problem.Kind == ProblemKind.Remount;
        stop.Reprotected |= stop.Problem.Reprotect;
        stop.OutOfMemory |= stop.Problem.OutOfMemory;
        if (stop.Problem.Kind == ProblemKind.NotMovedAside)
            stop.NotMovedAsideSince ??= _clock.GetTimestamp();
        Announce(stop);
        // A .git the watcher can't move aside stays where host Git would use it: the session ends soon, for the end
        // check to try, measured from when this stop first found it.
        if (stop.Problem.Kind == ProblemKind.NotMovedAside && stop.NotMovedAsideSince is { } since
            && _clock.GetElapsedTime(since) >= _timing.MoveAsideLimit)
        {
            End($"{stop.Problem.Text} for {Describe(_timing.MoveAsideLimit)}, so the session is ending",
                stop.Problem.Hint);
            return false;
        }
        // A watcher scanning or catching up, after a large change or at the start, makes progress while the agent is
        // paused, so it has longer.
        var limit = stop.Problem.Kind is ProblemKind.Behind or ProblemKind.Scanning
            ? _timing.CatchUpLimit
            : _timing.PauseLimit;
        if (_clock.GetElapsedTime(stop.Started) > limit)
        {
            End($"{_label} hasn't been ready for {Describe(limit)}, so the session is " +
                $"ending: {stop.Problem.Text}", stop.Problem.Hint ?? "start the session again");
            return false;
        }
        if (problem.Kind == ProblemKind.NoAnswer && containers is not null)
            return RestartIfDue(stop, containers.StatusOf(_proxy));
        return true;
    }

    /// <summary>Opens the live stream of the proxy's starts and exits from the run it first read, once it has read one,
    /// and trusts it from the run it then finds running.</summary>
    /// <param name="wait">Whether to wait for the stream to catch up, as the baseline does before the first look;
    /// otherwise this and each later look that finds the proxy ready read what it has read ahead, until it has.
    /// </param>
    /// <remarks>Opened once, at the baseline or by a look that found the proxy ready, which paused nothing: one that
    /// can't be opened, doesn't read that first start within <see cref="RunEventsCatchUp"/> of being opened, or finds
    /// the proxy no longer running leaves each stop the stream can't say for to Docker's replay, as does a stream not
    /// yet trusted. The proxy is read after the stream has read that start, as Docker has subscribed it to new events
    /// by then: a run found running then ends, if it does, while the stream is live, but the runs before it may have
    /// ended in a gap Docker's replay lost.</remarks>
    private void OpenRunEvents(bool wait)
    {
        if (!_runEventsOpened && _startedAt is { } since)
        {
            _runEventsOpened = true;
            if (IsDisposed())
                return;
            var opened = ProxyRunEvents.Open(_proxy, since, _clock);
            lock (_gate)
            {
                // Held where Dispose kills it, should a wait for it hang.
                if (!_disposed)
                {
                    _runEvents = opened;
                    opened = null;
                }
            }
            opened?.Dispose();
            _runEventsCatchingUp = _runEvents is not null;
        }
        if (!_runEventsCatchingUp || _runEvents is not { } runEvents)
            return;
        var live = wait ? runEvents.WaitUntilLive(RunEventsCatchUp) : runEvents.PollUntilLive(RunEventsCatchUp);
        if (live is null)
            return;
        _runEventsCatchingUp = false;
        if (live == true)
            runEvents.TrustFrom(ReadContainers()?.Find(_proxy) is { Status: "running" } proxy ? proxy.StartedAt : null);
    }

    /// <summary>Tells whether the project dir isn't the directory <paramref name="project"/> pinned at its path any
    /// more: nothing is there, or something else is, a symlink to the pinned directory, moved, among them.</summary>
    /// <remarks>
    /// The path is a real path, pinned without following its last component, and isn't followed here either: the
    /// rename that put a symlink there can still have taken the agent's mounts away. A stat that fails for another
    /// reason tells nothing, and the next look tries again.
    /// </remarks>
    private static bool IsMoved(PinnedDir project) =>
        Native.Stat(project.Path, follow: false, out var missing) is { } now
            ? !now.IsDirectory || !project.IsSameRoot(now)
            : missing;

    /// <summary>Notes a look of its own that comes more than <see cref="ProxyLivenessTiming.Late"/> after it was due,
    /// or after the host slept since the last began: the wall clock goes on while the host sleeps, and the monotonic
    /// clock doesn't.</summary>
    private void NoteLateness()
    {
        var now = _clock.GetTimestamp();
        var wall = _clock.GetUtcNow();
        if (_lookStarted is { } started
            && (_clock.GetElapsedTime(_lookEnded, now) > _timing.Interval + _timing.Late
                || (wall - _lookStartedWall) - _clock.GetElapsedTime(started, now) > _timing.Late))
        {
            _lateAt = now;
        }
        _lookStarted = now;
        _lookStartedWall = wall;
    }

    /// <summary>Tells whether a look of its own came late within <see cref="ProxyLivenessTiming.LateGrace"/>.</summary>
    private bool IsLate() => _lateAt is { } lateAt && _clock.GetElapsedTime(lateAt) <= _timing.LateGrace;

    /// <summary>Notes the proxy's count of stalls.</summary>
    /// <returns>Whether it rose since the last look; a count lower than the last is a new run's.</returns>
    private bool NoteStalls(long stalls)
    {
        var rose = stalls > _stallsSeen || (stalls < _stallsSeen && stalls > 0);
        _stallsSeen = stalls;
        return rose;
    }

    /// <summary>Tells whether a proxy that doesn't answer may still be starting: it hasn't answered yet, its first
    /// run goes on (running, not restarted, started when it was first seen) or Docker can't say for now, and the next
    /// look, which pauses the agent if it's still unanswered, would do so within
    /// <see cref="ProxyLivenessTiming.FirstAnswerWithin"/> of the start. Once it isn't, it never is again.</summary>
    /// <param name="rest">The longest the look under way goes on for.</param>
    /// <remarks>The time is checked before the containers are read, so a look past the window pauses the agent
    /// without waiting on Docker, and again after, so the read is counted in the window. A read that fails (Docker
    /// busy, or slow past its timeout) tells nothing either way, so only the window ends the grace then.</remarks>
    private bool IsFirstStart(TimeSpan rest)
    {
        if (_answeredOnce || _firstStartOver)
            return false;
        if (IsWithinFirstStart(rest))
        {
            var containers = ReadContainers();
            if (IsWithinFirstStart(rest))
            {
                if (containers is null)
                    return true;
                if (containers.Find(_proxy) is { Status: "running", RestartCount: 0 } proxy)
                {
                    _startedAt ??= proxy.StartedAt;
                    if (proxy.StartedAt == _startedAt)
                        return true;
                }
            }
        }
        _firstStartOver = true;
        return false;
    }

    /// <summary>Tells whether a look starting once the look under way ends, after <paramref name="rest"/> at most,
    /// and <see cref="ProxyLivenessTiming.Interval"/>, would pause the agent within
    /// <see cref="ProxyLivenessTiming.FirstAnswerWithin"/> of the start, its docker pause taking up to
    /// <see cref="PauseTakes"/>.</summary>
    private bool IsWithinFirstStart(TimeSpan rest) =>
        _clock.GetElapsedTime(_started) + rest + _timing.Interval + _control.StatusOnceWithin + PauseTakes
            <= _timing.FirstAnswerWithin;

    /// <summary>Pauses the agent's container and dind's while the status is overdue, before the look knows how the
    /// proxy is: a pause that fails is left to <see cref="PauseAll"/>, should the proxy not answer.</summary>
    private void PauseAtOnce()
    {
        foreach (var container in ListPausable())
        {
            if (_paused.Contains(container, StringComparer.Ordinal))
                continue;
            if (_holds.Hold(this, container, Pause) is null)
                _paused.Add(container);
        }
    }

    /// <summary>Asks the proxy for its status.</summary>
    /// <param name="overdue">Called once the status is overdue, while the read goes on.</param>
    /// <returns>The status; or null when it didn't answer.</returns>
    private ControlReply.Status? ReadStatus(Action overdue)
    {
        try
        {
            return _control.ReadStatusOnce(overdue);
        }
        catch (PenException)
        {
            return null;
        }
    }

    /// <summary>Says why a proxy that answered isn't ready, from its components' readiness.</summary>
    /// <param name="components">The components, as the proxy reported them: data from the proxy container.</param>
    /// <param name="label">What the proxy is called in messages.</param>
    internal static Problem Diagnose(IReadOnlyList<ComponentStatus> components, string label = SessionProxyLabel)
    {
        Problem? found = null;
        foreach (var component in components)
        {
            if (component.State == "ready")
                continue;
            var problem = Diagnose(component, label);
            if (found is null || problem.Kind < found.Kind)
                found = problem;
        }
        return found ?? new(ProblemKind.Starting, $"{label} is starting");
    }

    private static Problem Diagnose(ComponentStatus component, string label)
    {
        var detail = component.Detail ?? "";
        return component.Name switch
        {
            "git-filter" when detail.StartsWith("lost ", StringComparison.Ordinal) => new(ProblemKind.Remount,
                $"the git filter's mount at {Out.Field(detail["lost ".Length..])} is gone (host Git removed, " +
                "replaced or moved it), and the proxy is mounting it again"),
            "git-filter" when detail.StartsWith("to mount ", StringComparison.Ordinal) => new(ProblemKind.Remount,
                $"{Out.Field(detail["to mount ".Length..])} is back, and the proxy is mounting the git filter there"),
            "protect" when detail.StartsWith("lost ", StringComparison.Ordinal) => new(ProblemKind.Remount,
                $"{Out.Field(detail["lost ".Length..])}, which you protect, was replaced, removed or moved, and the " +
                    "proxy is protecting it again",
                Reprotect: true),
            "protect" when detail.StartsWith("to protect ", StringComparison.Ordinal) => new(ProblemKind.Remount,
                $"{Out.Field(detail["to protect ".Length..])}, which you protect, is back, and the proxy is " +
                    "protecting it",
                Reprotect: true),
            "watcher" when detail.StartsWith(WatcherDetails.NotMovedAside + WatcherDetails.Separator,
                    StringComparison.Ordinal) => new(ProblemKind.NotMovedAside,
                "the proxy's watcher couldn't move aside " +
                    Out.Field(detail[(WatcherDetails.NotMovedAside + WatcherDetails.Separator).Length..]),
                "the session's end check tries again to move it aside, and says what to do if it can't"),
            "watcher" when detail is WatcherDetails.Unwatched or WatcherDetails.PartlyWatched => new(
                ProblemKind.Unwatched,
                "the proxy can't watch the whole project: the inotify instances or watches it needs have run out",
                "raise fs.inotify.max_user_instances and fs.inotify.max_user_watches on the Docker host, then start " +
                    "the session again"),
            // It clears at the watcher's next scan, which tries the directory again.
            "watcher" when detail == WatcherDetails.Refused => new(ProblemKind.Behind,
                "the proxy's watcher was refused a directory in the project whose permissions changed, and is " +
                    "looking at it again"),
            // The watcher checks its kept and waiting .git files again however many there are, rather than move the
            // user's aside, and isn't ready while there are more than it's meant to.
            "watcher" when detail.StartsWith(WatcherDetails.TooManyGitFiles, StringComparison.Ordinal) =>
                new(ProblemKind.Other, "the project holds more .git files (submodules' and linked worktrees') than " +
                    $"the proxy's watcher checks again ({WatcherDetails.MaxTracked})",
                    "start the session in a folder with fewer submodules and linked worktrees"),
            "watcher" when component.State == "starting" =>
                new(ProblemKind.Scanning, "the proxy's watcher is scanning the project"),
            "watcher" => new(ProblemKind.Behind, "the proxy's watcher is catching up with changes in the project"),
            _ when component.State == "starting" => new(ProblemKind.Starting, $"{label} is starting"),
            _ => new(ProblemKind.Other, $"{label} isn't ready: {Out.Field(component.Name)} is " +
                $"{Out.Field(component.State)}{(detail.Length > 0 ? $" ({Out.Field(detail)})" : "")}"),
        };
    }

    /// <summary>Says why a proxy that didn't answer isn't ready, from its container's status and how it last
    /// exited: the status Docker keeps until it runs again, or once it runs again, the exits since
    /// <paramref name="baseline"/> (<see cref="ReadExitStatusesBetween"/>).</summary>
    /// <param name="containers">The session's containers.</param>
    /// <param name="baseline">When the proxy's run that was ready last started, by Docker's clock.</param>
    private Problem DescribeNoAnswer(Containers containers, string? baseline)
    {
        var proxy = containers.Find(_proxy);
        var status = proxy?.Status;
        var exits = status == "running" && baseline is not null && proxy!.StartedAt != baseline
            ? ReadExitStatusesBetween(baseline, proxy.StartedAt)
            : null;
        var remount = status switch
        {
            "restarting" => IsRemount(proxy!.ExitCode),
            "running" => exits is { Statuses.Count: > 0 } && exits.Statuses.All(exit => IsRemount(exit)),
            _ => false,
        };
        var reprotect = status switch
        {
            "restarting" => proxy!.ExitCode == ProxyExitCodes.Reprotect,
            "running" => exits?.Statuses.Contains(ProxyExitCodes.Reprotect) == true,
            _ => false,
        };
        if (remount && reprotect)
        {
            return new(ProblemKind.Remount, "a path you protect was replaced, removed or moved, or is back, and the " +
                "proxy restarted to protect it again", Reprotect: true);
        }
        if (remount)
        {
            return new(ProblemKind.Remount, "host Git removed, replaced or moved a directory the git filter serves, " +
                "and the proxy restarted to mount it again");
        }
        if (proxy?.OutOfMemory == true || exits?.OutOfMemory == true)
        {
            var then = status switch
            {
                "running" => "was restarted",
                "restarting" => "is restarting",
                _ => "has stopped",
            };
            return new(ProblemKind.NoAnswer,
                $"{_label} ran out of memory (its limit is {ProxyMemoryLimit}), and {then}", OutOfMemoryHint,
                OutOfMemory: true);
        }
        return new(ProblemKind.NoAnswer, status switch
        {
            "restarting" => $"{_label} stopped, and is restarting",
            "exited" or "dead" or "created" => $"{_label} has stopped",
            null => $"{_label} was removed",
            _ => $"{_label} isn't answering",
        });
    }

    /// <summary>Pauses the agent's container and dind's, at once, then reads the session's containers to see what
    /// running one couldn't be paused, and pauses again one another unpaused.</summary>
    /// <param name="stop">The stop.</param>
    /// <param name="containers">The session's containers as read after the pauses, or null when Docker couldn't say.
    /// </param>
    /// <returns>False when one that runs couldn't be paused, which ends the session, or the agent has stopped.
    /// </returns>
    /// <remarks>A pause fails harmlessly where the container is paused already (by pen worktree add or remove) or
    /// doesn't run (dind may not). A container doesn't freeze while one of its processes waits on a git filter that
    /// doesn't answer (a proxy that's stopped or hung): so when a pause fails while the proxy doesn't answer, the proxy
    /// is restarted first, which ends the wait, and the pause tried again.</remarks>
    private bool PauseAll(Stop stop, out Containers? containers)
    {
        var failed = new List<(string Container, string Error)>();
        foreach (var container in ListPausable())
        {
            if (_paused.Contains(container, StringComparer.Ordinal))
                continue;
            if (_holds.Hold(this, container, Pause) is { } error)
                failed.Add((container, error));
            else
                _paused.Add(container);
        }
        containers = ReadContainers();
        if (containers is null)
            return true; // Docker can't say: the next look tries again
        if (containers.StatusOf(_session.Container) is not ("running" or "paused"))
            return false; // the agent has stopped: the session is ending
        // Unpaused by another since this paused it.
        foreach (var container in _paused)
        {
            if (containers.StatusOf(container) == "running" && Pause(container) is { } error)
                failed.Add((container, error));
        }
        foreach (var (container, error) in failed)
        {
            if (containers.StatusOf(container) != "running")
                continue; // paused by another, not running, or gone
            var retried = error;
            if (stop.Unanswered && stop.Restarted is null)
            {
                Restart(stop);
                retried = _paused.Contains(container, StringComparer.Ordinal)
                    ? Pause(container)
                    : _holds.Hold(this, container, Pause);
            }
            if (retried is null)
            {
                if (!_paused.Contains(container, StringComparer.Ordinal))
                    _paused.Add(container);
                continue;
            }
            var now = ReadContainers();
            if (now is null)
                continue; // the next look tries again
            if (now.StatusOf(_session.Container) is not ("running" or "paused"))
                return false;
            if (now.StatusOf(container) != "running")
                continue;
            End($"couldn't pause the agent while {_label} isn't ready, so the session is ending: {retried}");
            return false;
        }
        return true;
    }

    /// <summary>Lists the containers paused while the proxy isn't ready: the agent's, and in a docker session dind's.
    /// </summary>
    private IEnumerable<string> ListPausable()
    {
        yield return _session.Container;
        if (File.Exists(_session.DockerMarker))
            yield return _session.DindContainer;
    }

    /// <summary>Says why the agent is paused, once a stop, unless it's the proxy starting, its watcher scanning or
    /// catching up, or its git filter mounting an export again (host Git took the mount away, as a checkout can) and
    /// that hasn't lasted <see cref="ProxyLivenessTiming.QuietFor"/>; and again when the stop turns out to need the
    /// user (the watcher can't watch, keeps too many <c>.git</c> files or can't move a <c>.git</c> aside, or a part
    /// other than the watcher isn't ready).</summary>
    private void Announce(Stop stop)
    {
        var kind = stop.Problem.Kind;
        if (stop.Said.Contains(kind))
            return;
        if (stop.Said.Count > 0 ? kind is not (ProblemKind.Unwatched or ProblemKind.Other or ProblemKind.NotMovedAside)
            : kind is ProblemKind.Starting or ProblemKind.Scanning or ProblemKind.Behind or ProblemKind.Remount
                && _clock.GetElapsedTime(stop.Started) < _timing.QuietFor)
        {
            return;
        }
        var paused = stop.Said.Count > 0 ? "the agent stays paused" : "paused the agent";
        stop.Said.Add(kind);
        Out.NoteBesideAgent($"{paused} until {_label} is ready again: {stop.Problem.Text}");
    }

    /// <summary>Restarts a proxy that hasn't answered, when it's due: at once once it has exited for good, and
    /// otherwise once it hasn't answered for <see cref="ProxyLivenessTiming.RestartAfter"/> since the stop began or
    /// the last restart.</summary>
    /// <param name="stop">The stop.</param>
    /// <param name="status">The proxy container's status, or null when it's gone.</param>
    /// <returns>False when the proxy was removed, which ends the session.</returns>
    private bool RestartIfDue(Stop stop, string? status)
    {
        switch (status)
        {
            case null:
                End($"{_label} was removed, so the session is ending", "start the session again");
                return false;
            case "paused":
                RunDocker(["unpause", _proxy], _timing.DockerTimeout);
                return true;
        }
        var exited = status is "exited" or "dead" or "created";
        var since = stop.Restarted ?? stop.Started;
        var due = exited && stop.Restarted is null ? TimeSpan.Zero : _timing.RestartAfter;
        if (_clock.GetElapsedTime(since) >= due)
            Restart(stop);
        return true;
    }

    /// <summary>Restarts the proxy, at once (it's killed), noting when in <paramref name="stop"/>.</summary>
    private void Restart(Stop stop)
    {
        stop.Restarted = _clock.GetTimestamp();
        RunDocker(["restart", "-t", "0", _proxy], _timing.DockerTimeout);
    }

    /// <summary>Ends the stop under way, if any, now that the proxy is ready: counts it, then unpauses what was
    /// paused and says so, or ends the session at the limit.</summary>
    /// <returns>False when this ended the session.</returns>
    private bool Recover()
    {
        if (_stop is not { } stop)
        {
            if (_paused.Count > 0)
                UnpauseAll();
            _startedAt ??= ReadContainers()?.StartedAt(_proxy);
            return true;
        }
        _stop = null;
        var startedAt = ReadContainers()?.StartedAt(_proxy);
        // Counts reads the exits first even for a stall, which counts whatever they say, to note an out-of-memory kill
        // among them.
        var counts = Counts(stop, startedAt) || stop.Stalled;
        // In a docker session, containers the agent starts can take an export's mounts away as host Git can, from
        // a non-recursive bind, so remounts count once there have been more than the session's share. In any
        // session, the agent itself can have a protected path protected again (Reprotect): those count that way too.
        if (!counts && (stop.Reprotected || (stop.Remounted && File.Exists(_session.DockerMarker)))
            && _holds.CountRemount() > _timing.FreeRemounts)
        {
            counts = true;
        }
        _startedAt = startedAt ?? _startedAt;
        var counted = counts ? _holds.CountStop() : _holds.Stops;
        var outOfMemory = stop.OutOfMemory
            ? $" (the last time, {_label} ran out of memory: its limit is {ProxyMemoryLimit})"
            : "";
        if (counts && counted >= _timing.Stops)
        {
            End(_sharesStops
                    ? $"the session's proxy and proxy-dind stopped {_timing.Stops} times between them{outOfMemory}, " +
                        "so the session is ending"
                    : $"{_label} stopped {_timing.Stops} times{outOfMemory}, so the session is ending",
                stop.OutOfMemory ? OutOfMemoryHint : "start the session again");
            return false;
        }
        UnpauseAll();
        if (counts)
        {
            var left = _timing.Stops - counted;
            var times = $"{left} more {(left == 1 ? "time" : "times")}";
            var stopped = stop.OutOfMemory ? $"it ran out of memory (its limit is {ProxyMemoryLimit})" : "it stopped";
            Out.NoteBesideAgent($"the agent carries on: {_label} is ready again after {stopped}, and pen " +
                (_sharesStops
                    ? $"ends the session if the session's proxy and proxy-dind stop {times} between them"
                    : $"ends the session if that happens {times}"),
                stop.OutOfMemory ? $"if it keeps happening, {OutOfMemoryHint}" : null);
        }
        else if (stop.Said.Count > 0)
        {
            Out.NoteBesideAgent($"the agent carries on: {_label} is ready again");
        }
        return true;
    }

    /// <summary>Tells whether a stop in which the proxy didn't say it was held up counts: where pen-proxy ran again,
    /// by how it exited, since only exits to have an export mounted again don't count, and exits that can't be read
    /// do; and otherwise, or where that can't be told, by whether it went unanswered. Notes in
    /// <paramref name="stop"/> an out-of-memory kill its exits show.</summary>
    /// <param name="stop">The stop.</param>
    /// <param name="startedAt">When the proxy's current run started, by Docker's clock, or null when Docker couldn't
    /// say.</param>
    private bool Counts(Stop stop, string? startedAt)
    {
        if (startedAt is null || stop.Baseline is not { } baseline || startedAt == baseline)
            return stop.EverUnanswered;
        var exits = ReadExitStatusesBetween(baseline, startedAt);
        stop.OutOfMemory |= exits?.OutOfMemory == true;
        stop.Reprotected |= exits?.Statuses.Contains(ProxyExitCodes.Reprotect) == true;
        return exits is not { Statuses.Count: > 0 } || exits.Statuses.Any(status => !IsRemount(status));
    }

    /// <summary>Tells whether pen-proxy exited with <paramref name="status"/> to have start.sh mount an export or
    /// protect a path again.</summary>
    private static bool IsRemount(int? status) =>
        status is ProxyExitCodes.Remount or ProxyExitCodes.Reprotect;

    /// <summary>Unpauses what this paused, the last first, keeping any still paused for the next look.</summary>
    private void UnpauseAll()
    {
        var failed = false;
        for (var i = _paused.Count - 1; i >= 0; i--)
        {
            if (_holds.Release(this, _paused[i], Unpause))
                _paused.RemoveAt(i);
            else
                failed = true;
        }
        if (failed && ReadContainers() is { } containers)
        {
            foreach (var container in _paused.Where(container => containers.StatusOf(container) != "paused").ToList())
            {
                _holds.Drop(this, container);
                _paused.Remove(container);
            }
        }
    }

    /// <summary>Unpauses a container within <see cref="ProxyLivenessTiming.DockerTimeout"/>.</summary>
    /// <returns>Whether it's unpaused.</returns>
    private bool Unpause(string container) =>
        RunDocker(["unpause", container], _timing.DockerTimeout) is { ExitCode: 0 };

    /// <summary>Pauses a container within <see cref="ProxyLivenessTiming.DockerTimeout"/>.</summary>
    /// <returns>Null once it's paused; otherwise what docker said.</returns>
    private string? Pause(string container) =>
        RunDocker(["pause", container], _timing.DockerTimeout) switch
        {
            { ExitCode: 0 } => null,
            { } failed => Docker.DescribeFailure("pause", failed.Stderr),
            null => $"docker pause {container} didn't finish",
        };

    /// <summary>Says why the session ends, and removes the agent's container, which ends compose run and so the
    /// session: its teardown removes the rest.</summary>
    private void End(string headline, string? hint = null)
    {
        Out.ErrorBesideAgent(headline, hint);
        RunDocker(["rm", "-f", _session.Container], _timing.DockerTimeout);
    }

    /// <summary>Reads the status, start time, exit code, restart count and out-of-memory kill of the session's agent,
    /// proxy and dind containers.</summary>
    /// <returns>Them, missing those that don't exist; or null when Docker couldn't say.</returns>
    private Containers? ReadContainers()
    {
        var result = RunDocker(
            ["inspect", "--type", "container", "--format",
                "{{.Name}} {{.State.Status}} {{.State.StartedAt}} {{.State.ExitCode}} {{.RestartCount}} " +
                    "{{.State.OOMKilled}}",
                _session.Container, _proxy, _session.DindContainer],
            _timing.DockerTimeout);
        if (result is null)
            return null;
        var (exitCode, stdout, stderr) = result.Value;
        // docker inspect exits 1 when any is missing, saying so for each.
        if (exitCode != 0 && stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Any(line => !line.Contains("No such", StringComparison.Ordinal)))
        {
            return null;
        }
        return Containers.Parse(stdout);
    }

    /// <summary>Reads the statuses pen-proxy's container exited with between two of its starts, by Docker's clock, and
    /// whether it ran out of memory meanwhile: from the live stream of its run events, or, where that has failed or
    /// can't say, from Docker's replay of its events.</summary>
    /// <returns>The exits, or null when neither could say.</returns>
    /// <remarks>Docker's replay holds only its last 256 events, so on a busy host it can have lost them: then none
    /// are found, and the stop counts.</remarks>
    private ProxyExits? ReadExitStatusesBetween(string since, string until) =>
        _runEvents?.ReadExitsBetween(since, until, RunEventsCatchUp) ?? ReadReplayedExitStatuses(since, until);

    /// <summary>Reads the statuses pen-proxy's container exited with between two of its starts, by Docker's clock,
    /// and whether it ran out of memory meanwhile, from Docker's replay of its last events.</summary>
    /// <returns>The exits, or null when Docker couldn't say.</returns>
    /// <remarks>Docker's <c>container=</c> filter matches names by prefix, so the events of others whose names start
    /// with the proxy's, as its proxy-dind's do, are passed over.</remarks>
    private ProxyExits? ReadReplayedExitStatuses(string since, string until)
    {
        var result = RunDocker(
            ["events", "--since", since, "--until", until, "--filter", $"container={_proxy}",
                "--filter", "event=die", "--filter", "event=oom", "--format",
                "{{.Action}} {{.Actor.Attributes.name}} {{index .Actor.Attributes \"exitCode\"}}"],
            _timing.DockerTimeout);
        if (result is not ({ } done) || done.ExitCode != 0)
            return null;
        var statuses = new List<int>();
        var outOfMemory = false;
        const StringSplitOptions fields = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        foreach (var line in done.Stdout.Split('\n', fields))
        {
            switch (line.Split(' ', fields))
            {
                case ["oom", var name]:
                    outOfMemory |= name == _proxy;
                    break;
                case ["die", var name, var exitCode]
                    when int.TryParse(exitCode, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                        out var status):
                    if (name == _proxy)
                        statuses.Add(status);
                    break;
                default:
                    return null;
            }
        }
        return new(statuses, outOfMemory);
    }

    /// <summary>Runs docker within <paramref name="timeout"/>.</summary>
    /// <returns>Its exit code and output; or null when it couldn't be run or didn't finish in time.</returns>
    private static (int ExitCode, string Stdout, string Stderr)? RunDocker(IReadOnlyList<string> args, TimeSpan timeout)
    {
        try
        {
            var result = Proc.CaptureBytes(Proc.CreateStartInfo("docker", args), limit: OutputLimit, timeout: timeout);
            return result.End == CaptureEnd.Exited
                ? (result.ExitCode, Encoding.UTF8.GetString(result.Stdout), Encoding.UTF8.GetString(result.Stderr))
                : null;
        }
        catch (PenException)
        {
            return null;
        }
    }

    /// <summary>Words a bound: "2 minutes", "30 seconds".</summary>
    private static string Describe(TimeSpan span) => span.TotalMinutes >= 1 && span.Seconds == 0
        ? $"{span.TotalMinutes.ToString(CultureInfo.InvariantCulture)} " +
            (span.TotalMinutes == 1 ? "minute" : "minutes")
        : $"{span.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds";

    /// <summary>Words the refusal of a command that needs <paramref name="session"/>'s agent running, while its own
    /// pen holds it paused because its proxy isn't ready (<see cref="SessionDir.ProxyPausedMarker"/>).</summary>
    /// <param name="session">The session.</param>
    /// <param name="headline">What's refused, ending in "is paused".</param>
    /// <param name="clock">The clock the wait past another pen's probe of session.lock is timed by.</param>
    /// <returns>The refusal; or null when its pen holds no such pause.</returns>
    /// <remarks>A pen that was killed leaves its marker, and nothing will unpause the agent then: that pen no longer
    /// holds session.lock.</remarks>
    internal static PenException? RefusePaused(SessionDir session, string headline, TimeProvider clock)
    {
        if (!File.Exists(session.ProxyPausedMarker))
            return null;
        if (!IsPauseLeft(session, clock))
            return new PenException($"{headline} until its proxy is ready again", hint: "try again in a moment");
        return new PenException($"{headline}, and the pen that ran it has exited, so nothing will unpause it",
            hint: $"docker rm -f {session.Container} ends the session; docker unpause {session.Container} lets it " +
                "carry on without pen's checks");
    }

    /// <summary>Tells whether <paramref name="session"/>'s agent may be held paused by a pen that was killed meanwhile:
    /// its marker (<see cref="SessionDir.ProxyPausedMarker"/>) is there, and its pen no longer holds session.lock.
    /// </summary>
    /// <remarks>Waits out another pen's probe of session.lock, which holds it exclusive for a moment, and takes
    /// nothing that could wait on a holder: its callers may hold worktree-admin.lock.</remarks>
    internal static bool IsPauseLeft(SessionDir session, TimeProvider clock) =>
        File.Exists(session.ProxyPausedMarker) && !SessionRegistry.IsOwnedPastProbes(session, clock);

    /// <summary>What's wrong with the proxy, in the order of what's said first.</summary>
    internal enum ProblemKind
    {
        /// <summary>It didn't answer.</summary>
        NoAnswer,

        /// <summary>It answered, but was held up since the last look.</summary>
        Stalled,

        /// <summary>The watcher couldn't move a <c>.git</c> aside, and it's still there.</summary>
        NotMovedAside,

        /// <summary>The git filter is mounting an export again, or the proxy protecting a path again.</summary>
        Remount,

        /// <summary>The watcher can't watch the whole project.</summary>
        Unwatched,

        /// <summary>A component other than the watcher isn't ready, or the watcher keeps more <c>.git</c> files than
        /// it checks again.</summary>
        Other,

        /// <summary>The watcher is catching up.</summary>
        Behind,

        /// <summary>The watcher is scanning the whole project, as it does when it starts.</summary>
        Scanning,

        /// <summary>Another component is starting.</summary>
        Starting,
    }

    /// <summary>Why the proxy isn't ready.</summary>
    /// <param name="Kind">What's wrong.</param>
    /// <param name="Text">What to tell the user, escaped.</param>
    /// <param name="Hint">What to tell the user to do when it ends the session, if not to start it again.</param>
    /// <param name="OutOfMemory">Whether the kernel killed pen-proxy for reaching the proxy's memory limit.</param>
    /// <param name="Reprotect">Whether the proxy is protecting a path again (<see cref="ProxyExitCodes.Reprotect"/>),
    /// which the agent can bring about.</param>
    internal sealed record Problem(
        ProblemKind Kind, string Text, string? Hint = null, bool OutOfMemory = false, bool Reprotect = false);

    /// <summary>A time the proxy wasn't ready.</summary>
    /// <param name="started">When it began.</param>
    /// <param name="baseline">When the proxy's run that was ready last started, by Docker's clock.</param>
    private sealed class Stop(long started, string? baseline)
    {
        public long Started { get; } = started;

        public string? Baseline { get; } = baseline;

        public Problem Problem { get; set; } = new(ProblemKind.Starting, "");

        /// <summary>Gets or sets whether the proxy didn't answer at the latest look.</summary>
        public bool Unanswered { get; set; }

        /// <summary>Gets or sets whether the proxy didn't answer at a look that wasn't late.</summary>
        public bool EverUnanswered { get; set; }

        /// <summary>Gets or sets whether the proxy said it was held up, at a look that wasn't late.</summary>
        public bool Stalled { get; set; }

        /// <summary>Gets the kinds of problem said so far, the first one first.</summary>
        public HashSet<ProblemKind> Said { get; } = [];

        /// <summary>Gets or sets when pen last restarted the proxy in this stop.</summary>
        public long? Restarted { get; set; }

        /// <summary>Gets or sets whether the proxy was mounting an export or protecting a path again in this stop.
        /// </summary>
        public bool Remounted { get; set; }

        /// <summary>Gets or sets whether the proxy was protecting a path again in this stop.</summary>
        public bool Reprotected { get; set; }

        /// <summary>Gets or sets when a look in this stop first found the watcher unable to move a <c>.git</c> aside.
        /// </summary>
        public long? NotMovedAsideSince { get; set; }

        /// <summary>Gets or sets whether the kernel killed pen-proxy for reaching the proxy's memory limit in this
        /// stop: Docker's inspect says so until it runs again, and its events after.</summary>
        public bool OutOfMemory { get; set; }
    }

    /// <summary>A docker session's two checks, stopped together.</summary>
    private sealed class Both(ProxyLiveness proxy, ProxyLiveness dind) : IDisposable
    {
        public void Dispose()
        {
            proxy.Dispose();
            dind.Dispose();
        }
    }

    /// <summary>One of the session's containers as docker inspect showed it.</summary>
    /// <param name="Status">running, paused, restarting, exited and so on.</param>
    /// <param name="StartedAt">When it last started, by Docker's clock.</param>
    /// <param name="ExitCode">The status it last exited with, while it isn't running.</param>
    /// <param name="RestartCount">How many times Docker restarted it for its restart policy.</param>
    /// <param name="OutOfMemory">Whether the kernel killed a process in it for reaching its memory limit in its last
    /// run: Docker says so only until it runs again, which for the proxy is moments later.</param>
    private sealed record Container(
        string Status, string StartedAt, int? ExitCode, int? RestartCount, bool OutOfMemory);

    /// <summary>The session's containers as docker inspect showed them.</summary>
    private sealed class Containers
    {
        private readonly Dictionary<string, Container> _byName = new(StringComparer.Ordinal);

        /// <summary>Parses lines of "/name status started-at exit-code restart-count oom-killed".</summary>
        public static Containers Parse(string text)
        {
            var containers = new Containers();
            const StringSplitOptions lines = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
            foreach (var line in text.Split('\n', lines))
            {
                var fields = line.Split(' ');
                if (fields.Length != 6)
                    continue;
                containers._byName[fields[0].TrimStart('/')] = new(fields[1], fields[2], ParseNumber(fields[3]),
                    ParseNumber(fields[4]), fields[5] == "true");
            }
            return containers;
        }

        private static int? ParseNumber(string field) =>
            int.TryParse(field, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;

        /// <summary>Finds a container; null when it's gone.</summary>
        public Container? Find(string name) => _byName.GetValueOrDefault(name);

        /// <summary>Gets a container's status: running, paused, restarting, exited and so on; null when it's gone.
        /// </summary>
        public string? StatusOf(string name) => Find(name)?.Status;

        /// <summary>Gets when a container last started, by Docker's clock; null when it's gone.</summary>
        public string? StartedAt(string name) => Find(name)?.StartedAt;
    }
}

/// <summary>How often <see cref="ProxyLiveness"/> looks at a session's proxy, and its bounds.</summary>
/// <param name="Interval">How long between looks.</param>
/// <param name="RestartAfter">How long a proxy that doesn't answer gets before pen restarts it.</param>
/// <param name="QuietFor">How long the agent stays paused without a word while the proxy starts or the watcher scans
/// or catches up.</param>
/// <param name="PauseLimit">How long the agent may stay paused before the session ends.</param>
/// <param name="CatchUpLimit">How long the agent may stay paused while the watcher scans or catches up, which it does
/// while the agent is paused, before the session ends.</param>
/// <param name="Stops">How many stops of the proxy end the session.</param>
/// <param name="DockerTimeout">How long each docker call may take.</param>
/// <param name="FirstAnswerWithin">How long a proxy that hasn't answered yet, in its first run, is taken to be
/// starting.</param>
/// <param name="Late">How much later than <paramref name="Interval"/> a look of pen's own may come before it's taken
/// as pen, or the host, having been held up.</param>
/// <param name="LateGrace">How long after such a look neither a stall of the proxy nor a look it doesn't answer
/// counts.</param>
/// <param name="FreeRemounts">How many stops to mount an export again a docker session has before each counts, as
/// containers the agent starts there can cause them, and to protect a path again any session has, as the agent can
/// cause those.</param>
internal sealed record ProxyLivenessTiming(
    TimeSpan Interval,
    TimeSpan RestartAfter,
    TimeSpan QuietFor,
    TimeSpan PauseLimit,
    TimeSpan CatchUpLimit,
    int Stops,
    TimeSpan DockerTimeout,
    TimeSpan FirstAnswerWithin,
    TimeSpan Late,
    TimeSpan LateGrace,
    int FreeRemounts = 20)
{
    /// <summary>Gets how long between looks while the agent is paused for the proxy starting or its watcher scanning,
    /// for up to <see cref="QuietFor"/>, so a start holds the agent little longer than the proxy takes to be ready.
    /// </summary>
    public TimeSpan SoonAfterStarting { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>Gets how long the agent may stay paused while the proxy's watcher can't move a <c>.git</c> aside
    /// before the session ends, for its end check to try.</summary>
    /// <remarks>Such a <c>.git</c> stays where host Git run in it would use its config and hooks, and a move refused
    /// for want of permission (a deny delete ACL Docker Desktop for Mac leaves, a file flag) doesn't fix itself, so the
    /// session doesn't wait out <see cref="PauseLimit"/>. The agent can bring this about on purpose (a <c>.git</c>
    /// beside which every name the watcher tries for it is taken, or one in a directory the watcher can't open), and
    /// so stop its own session, as it can by killing the proxy.</remarks>
    public TimeSpan MoveAsideLimit { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the timing sessions use.</summary>
    /// <remarks>Late matches the proxy's own threshold for a stall: a look held up that long means the host was.
    /// </remarks>
    public static ProxyLivenessTiming Default { get; } = new(
        Interval: TimeSpan.FromSeconds(1),
        RestartAfter: TimeSpan.FromSeconds(3),
        QuietFor: TimeSpan.FromSeconds(3),
        PauseLimit: TimeSpan.FromMinutes(2),
        CatchUpLimit: TimeSpan.FromMinutes(10),
        Stops: 3,
        DockerTimeout: TimeSpan.FromSeconds(30),
        FirstAnswerWithin: TimeSpan.FromSeconds(15),
        Late: TimeSpan.FromMilliseconds(500),
        LateGrace: TimeSpan.FromSeconds(5));
}

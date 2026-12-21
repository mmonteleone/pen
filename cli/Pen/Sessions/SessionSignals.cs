using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>Handles the signals Pen gets while a session runs, from creation until disposed.</summary>
/// <remarks>
/// SIGINT and SIGQUIT are ignored (the terminal delivers them to the agent), though SIGINTs are counted, for a wait
/// before the agent runs. SIGHUP and SIGTERM don't stop Pen
/// either: the child is stopped, and Pen then runs the normal end path. While a pen attach holds the session's gate,
/// the first of them stops only the agent, and the session runs on until the attached processes exit; a second
/// removes the container. SIGHUPs that come together count as one stop: closing a terminal on Linux hangs up Pen's
/// process group and then the shell that ran Pen passes its own hangup on to it.
/// </remarks>
internal sealed class SessionSignals : IDisposable
{
    /// <summary>
    /// The entrypoint's path in the image. docker exec runs it by this path, since it looks a bare name up on the
    /// container's PATH, which the user's [env] can set.
    /// </summary>
    internal const string EntrypointPath = "/usr/local/bin/pen-entrypoint";

    /// <summary>How soon after a SIGHUP another counts as the same hangup rather than a second stop.</summary>
    internal static readonly TimeSpan HangupWindow = TimeSpan.FromSeconds(1);

    /// <summary>How long a stop of the agent waits for the session's pen to unpause it once its proxy is ready
    /// again: past the longest the pen keeps it paused before it ends the session, while its watcher scans or
    /// catches up.</summary>
    internal static readonly TimeSpan ProxyPauseWait =
        ProxyLivenessTiming.Default.CatchUpLimit + TimeSpan.FromMinutes(1);

    private static readonly TimeSpan ProxyPausePoll = TimeSpan.FromMilliseconds(250);

    private readonly PosixSignalRegistration[] _registrations;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private Process? _child;
    private string? _container;
    private string? _attachGate;
    private string? _adminLockDir;
    private string? _proxyPausedMarker;
    private int _stopping;
    private int _interrupts;
    private int _requested;
    private int _handled;
    private bool _agentStopped;
    private bool _escalated;
    private long? _lastHangup;

    /// <summary>
    /// Records the agent's container, its session's gate and, in a docker session, its project's runtime dir (each
    /// null when the child has none), which a stop goes by, and then its running child.
    /// </summary>
    /// <remarks>
    /// A stop requested before the child was recorded (a signal between starting the child and recording it) is
    /// acted on now. Both run under one lock, so each stop is acted on exactly once.
    /// </remarks>
    /// <param name="container">The agent's container, or null.</param>
    /// <param name="attachGate">The session's gate, or null.</param>
    /// <param name="adminLockDir"> The project's runtime dir, whose worktree-admin.lock a stop of the agent holds
    /// shared, in a docker session, which pen worktree add and remove pause; null otherwise. </param>
    /// <param name="child">The running child.</param>
    /// <param name="proxyPausedMarker">The session's <see cref="SessionDir.ProxyPausedMarker"/>, there while the
    /// session's pen holds the agent paused because its proxy isn't ready; or null.</param>
    public void Track(
        string? container, string? attachGate, string? adminLockDir, Process child, string? proxyPausedMarker = null)
    {
        lock (_lock)
        {
            _container = container;
            _attachGate = attachGate;
            _adminLockDir = adminLockDir;
            _proxyPausedMarker = proxyPausedMarker;
            _child = child;
            ActOnStops();
        }
    }

    /// <summary>
    /// Records <paramref name="wait"/>, a docker wait on the container, as the child, once compose has exited while
    /// the container runs on for attached processes. Unless a stop has already stopped the agent, this stops it.
    /// </summary>
    /// <returns>False when a stop is already removing the container, so it isn't waited for.</returns>
    /// <remarks>
    /// Closing the session's terminal hangs up compose along with Pen, and compose can exit before Pen's own handler
    /// runs. That hangup then finds the agent stopped and does nothing more, so it's still the second stop that
    /// removes the container, and the docker wait with it.
    /// </remarks>
    public bool TrackContainerWait(Process wait)
    {
        lock (_lock)
        {
            if (_escalated || _container is not { } container)
                return false;
            Interlocked.Exchange(ref _stopping, 1);
            _child = wait;
            if (!_agentStopped)
            {
                _agentStopped = true;
                StopAgent(container, _adminLockDir, _proxyPausedMarker);
            }
            return true;
        }
    }

    /// <summary>Forgets the child, so a later stop leaves it alone: it has ended, or wasn't waited on.</summary>
    public void Untrack()
    {
        lock (_lock)
            _child = null;
    }

    /// <summary>
    /// Gets whether SIGHUP or SIGTERM has asked the session to stop, or compose exited under a container kept for
    /// attached processes.
    /// </summary>
    public bool Stopping => Volatile.Read(ref _stopping) == 1;

    /// <summary>Gets how long the child gets after each step before the next, harder one.</summary>
    internal TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Starts handling the signals.</summary>
    /// <param name="clock">The clock a stop's wait for a paused session to be unpaused is measured on.</param>
    [SuppressMessage("Reliability", "CA2000", Justification = "Kept in a field that Dispose disposes")]
    public SessionSignals(TimeProvider clock)
    {
        _clock = clock;
        _registrations =
        [
            PosixSignalRegistration.Create(PosixSignal.SIGINT, Interrupt),
            PosixSignalRegistration.Create(PosixSignal.SIGQUIT, c => c.Cancel = true),
            PosixSignalRegistration.Create(PosixSignal.SIGHUP, HangUp),
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop),
        ];
    }

    /// <summary>Gets how many SIGINTs Pen has had since the signals were held. They stop nothing: the terminal sends
    /// them to the agent too. Only a wait before the agent runs (<see cref="HomeAdmission.Take"/>) goes by them.
    /// </summary>
    public int Interrupts => Volatile.Read(ref _interrupts);

    /// <summary>Handles SIGINT: keeps Pen running, and counts it.</summary>
    private void Interrupt(PosixSignalContext context)
    {
        context.Cancel = true;
        RequestInterrupt();
    }

    /// <summary>Counts a SIGINT (<see cref="Interrupts"/>).</summary>
    internal void RequestInterrupt() => Interlocked.Increment(ref _interrupts);

    /// <summary>Handles SIGTERM: keeps Pen running and stops the session.</summary>
    private void Stop(PosixSignalContext context)
    {
        context.Cancel = true;
        RequestStop();
    }

    /// <summary>Handles SIGHUP: keeps Pen running and stops the session, unless it repeats a hangup just
    /// had.</summary>
    private void HangUp(PosixSignalContext context)
    {
        context.Cancel = true;
        RequestHangup();
    }

    /// <summary>
    /// Stops the session as SIGHUP does: as <see cref="RequestStop"/>, except that a hangup within
    /// <see cref="HangupWindow"/> of the last is the same one, as when the terminal and then the shell hang up.
    /// </summary>
    internal void RequestHangup()
    {
        lock (_lock)
        {
            var now = _clock.GetTimestamp();
            // Measured from the hangup that counted, so repeated hangups still make a second stop.
            if (_lastHangup is { } last && _clock.GetElapsedTime(last, now) < HangupWindow)
                return;
            _lastHangup = now;
        }
        RequestStop();
    }

    /// <summary>Stops the session, as SIGHUP and SIGTERM do.</summary>
    internal void RequestStop()
    {
        Interlocked.Exchange(ref _stopping, 1);
        lock (_lock)
        {
            _requested++;
            ActOnStops(); // no child yet or any more: the end path runs anyway
        }
    }

    /// <summary>
    /// Acts on the stops not acted on yet, if there's a child. The first stops only the agent while a pen attach
    /// holds the session's gate, unless that's done already; otherwise a stop removes the container and then ends the
    /// child.
    /// </summary>
    /// <remarks>Runs under <see cref="_lock"/>.</remarks>
    private void ActOnStops()
    {
        if (_child is not { } child || _escalated || _handled == _requested)
            return;
        _handled = _requested;
        if (_requested == 1 && _container is { } container && _attachGate is { } gate && IsAttached(gate))
        {
            if (!_agentStopped)
            {
                _agentStopped = true;
                StopAgent(container, _adminLockDir, _proxyPausedMarker);
            }
            return;
        }
        Escalate(child, _container);
    }

    /// <summary>Checks whether a pen attach holds the session's gate.</summary>
    /// <returns>
    /// False also when the gate isn't there (a session started without one, which the probe never makes) or can't be
    /// opened, so Pen goes on as it does without attached processes.
    /// </returns>
    internal static bool IsAttached(string gate)
    {
        try
        {
            return FileLock.IsHeld(gate);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Stops the agent alone, leaving the container up for the attached processes, which end the session when the
    /// last one exits. The child, compose or the docker wait on the container, is left to exit with the container.
    /// If the agent couldn't be stopped while there's still a child, the stop escalates as one without attached
    /// processes does.
    /// </summary>
    /// <remarks>
    /// It runs off the signal thread, since it can wait for a paused session to be unpaused (see
    /// <see cref="TryStopAgent"/>); a second stop meanwhile escalates without waiting for it.
    /// </remarks>
    private void StopAgent(string container, string? adminLockDir, string? proxyPausedMarker) =>
        _ = Task.Run(() =>
        {
            if (TryStopAgent(container, adminLockDir, proxyPausedMarker))
                return;
            lock (_lock)
            {
                if (_child is { } child)
                    Escalate(child, container);
            }
        });

    /// <summary>
    /// Runs the entrypoint's --stop-agent in the container, in a docker session holding worktree-admin.lock shared
    /// meanwhile. docker exec fails in a paused container, so while pen worktree add or remove has the repo's docker
    /// sessions paused this waits for them to be unpaused, up to <see cref="SessionPause.LockWait"/>, and the lock
    /// keeps them from being paused again until the exec is done. Nothing else is taken while the lock is held. While
    /// the session's pen holds the agent paused because its proxy isn't ready (<see cref="ProxyLiveness"/>), which the
    /// lock doesn't keep off, it tries again once that's over, up to <see cref="ProxyPauseWait"/>; and it tries once
    /// more straight away when the agent runs by the time the exec has failed, as that pen may have unpaused it in
    /// between.
    /// </summary>
    /// <param name="container">The agent's container.</param>
    /// <param name="adminLockDir">
    /// The project's runtime dir, which holds worktree-admin.lock, in a docker session; null otherwise.
    /// </param>
    /// <param name="proxyPausedMarker">The session's <see cref="SessionDir.ProxyPausedMarker"/>, or null.</param>
    /// <returns>False if the agent wasn't stopped: the wait ran out, or the lock, docker or the exec failed.</returns>
    private bool TryStopAgent(string container, string? adminLockDir, string? proxyPausedMarker)
    {
        var started = _clock.GetTimestamp();
        var triedRunning = false;
        try
        {
            while (true)
            {
                using (var adminLock = adminLockDir is null ? null : SessionPause.WaitShared(adminLockDir, _clock))
                {
                    if (adminLockDir is not null && adminLock is null)
                        return false;
                    var stopped =
                        Proc.Capture("docker", ["exec", "-u", "0", container, EntrypointPath, "--stop-agent"]);
                    if (stopped.ExitStatus.ExitCode == 0)
                        return true;
                }
                // The session's own pen pauses the agent while its proxy isn't ready, and unpauses it once the proxy
                // is, or ends the session.
                if (proxyPausedMarker is null || _clock.GetElapsedTime(started) > ProxyPauseWait)
                    return false;
                if (File.Exists(proxyPausedMarker) && Docker.IsPaused(container))
                {
                    triedRunning = false;
                    Retry.Wait(ProxyPausePoll);
                    continue;
                }
                // Unpaused since the exec failed, or the exec failed for another reason: one more try tells.
                if (triedRunning || !Docker.IsRunning(container))
                    return false;
                triedRunning = true;
            }
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            return false; // docker couldn't be run, or the lock file couldn't be opened
        }
    }

    /// <summary>
    /// Stops the child, once: the container first, then compose, harder each grace.
    /// </summary>
    /// <remarks>Runs under <see cref="_lock"/>.</remarks>
    private void Escalate(Process child, string? container)
    {
        if (_escalated)
            return;
        _escalated = true;
        var grace = Grace;
        _ = Task.Run(() =>
        {
            try
            {
                // Compose forwards neither signal to the container, with a TTY or without, so the container goes
                // first (as in the end path), and compose, or the docker wait on the container, then exits on its
                // own.
                if (container is not null)
                    Proc.Capture("docker", ["rm", "-f", container]);
                if (!child.WaitForExit(grace))
                {
                    child.Signal(PosixSignal.SIGTERM);
                    if (!child.WaitForExit(grace))
                        child.Kill();
                }
            }
            catch (InvalidOperationException) { } // already exited
        });
    }

    /// <summary>Stops handling the signals.</summary>
    public void Dispose()
    {
        foreach (var registration in _registrations)
            registration.Dispose();
    }
}

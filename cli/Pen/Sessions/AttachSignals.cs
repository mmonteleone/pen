using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>Handles the signals pen attach gets, from creation until disposed, so that none of them stops it.</summary>
/// <remarks>
/// <para>
/// While a docker exec of the entrypoint's --attach is tracked, each SIGINT, SIGQUIT, SIGHUP or SIGTERM is passed on to
/// its command through the entrypoint's --signal, and recorded for that docker exec alone, whether it got through or
/// not: <see cref="AttachOutcome.Decide"/> then tells its own reaction to any of them from the command's exit. A
/// signal that comes while none is tracked is held instead, never passed on, and <see cref="IsHolding"/> says so: pen
/// attach then doesn't start the command, and recovery, which holds the signals so that one doesn't cut a teardown
/// and its Git check short and never tracks anything, stops after it.
/// </para>
/// <para>
/// --signal is tried again while the attach may still be registering its command in the container, up to
/// <see cref="RegistrationWindow"/> after its docker exec started, even once that has exited, unless the caller gives
/// up on it because the docker exec's exit shows the command has ended. Once a retry finds the attach still
/// unregistered, a note says pen attach is waiting. After a SIGHUP or SIGTERM is passed on, the docker exec gets
/// <see cref="Grace"/> to exit; then it's sent SIGTERM, on which it detaches and restores the terminal, and SIGKILL
/// <see cref="TermWait"/> later if it's still running. The command may run on in the session.
/// </para>
/// <para>
/// On a terminal, which docker exec puts in raw mode, Ctrl-C and Ctrl-\ reach the command as keys, so any signal pen
/// attach gets was sent from elsewhere. A signal sent to pen attach's process group reaches the docker exec as well,
/// which reacts to it itself and leaves the command running (see <see cref="AttachOutcome.Decide"/>).
/// </para>
/// </remarks>
internal sealed class AttachSignals : IDisposable
{
    /// <summary>The entrypoint's --signal exit code when the attach hasn't registered its command (yet).</summary>
    internal const int NotRegistered = 3;

    /// <summary>
    /// How long after its docker exec starts an attach can still register its command: the entrypoint's --attach
    /// waits up to ready_wait (proxy_wait + 30 = 90 s in image/entrypoint.sh) for the session to be ready, then up
    /// to 10 s for the registry's lock, plus a 5 s margin for starting the docker exec. Keep it above those values.
    /// </summary>
    internal static readonly TimeSpan RegistrationWindow = TimeSpan.FromSeconds(105);

    /// <summary>How long one docker exec of --signal may take before it's given up.</summary>
    private static readonly TimeSpan ExecTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RetryPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>How long the docker exec gets to exit after a SIGHUP or SIGTERM is passed on.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    /// <summary>How long the docker exec gets to exit after pen attach sends it SIGTERM, before SIGKILL.</summary>
    private static readonly TimeSpan TermWait = TimeSpan.FromSeconds(2);

    private readonly PosixSignalRegistration[] _registrations;
    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    private readonly List<PosixSignal> _held = [];
    private Exec? _tracked;
    private Exec? _last;

    /// <summary>Starts handling the signals.</summary>
    /// <param name="clock">The clock waits are measured on.</param>
    [SuppressMessage("Reliability", "CA2000", Justification = "Kept in a field that Dispose disposes")]
    public AttachSignals(TimeProvider clock)
    {
        _clock = clock;
        _registrations =
        [
            PosixSignalRegistration.Create(PosixSignal.SIGINT, Handle),
            PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Handle),
            PosixSignalRegistration.Create(PosixSignal.SIGHUP, Handle),
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, Handle),
        ];
    }

    /// <summary>Gets whether a signal came while no docker exec was tracked, and is held.</summary>
    public bool IsHolding
    {
        get
        {
            lock (_sync)
                return _held.Count > 0;
        }
    }

    /// <summary>Gets the exit code a shell gives when <paramref name="signal"/> ends a process.</summary>
    /// <returns>128 plus the signal's number.</returns>
    internal static int ExitCodeFor(PosixSignal signal) => 128 + signal switch
    {
        PosixSignal.SIGHUP => 1,
        PosixSignal.SIGINT => 2,
        PosixSignal.SIGQUIT => 3,
        _ => 15,
    };

    /// <summary>Gets the name --signal takes for <paramref name="signal"/>, as kill -s does: SIGINT's is INT.</summary>
    internal static string NameOf(PosixSignal signal) => signal switch
    {
        PosixSignal.SIGINT => "INT",
        PosixSignal.SIGQUIT => "QUIT",
        PosixSignal.SIGHUP => "HUP",
        _ => "TERM",
    };

    /// <summary>Builds docker's arguments for the exec of the entrypoint's --signal.</summary>
    /// <param name="container">The session's agent container.</param>
    /// <param name="attachId">The attach whose command gets the signal.</param>
    /// <param name="signal">The signal.</param>
    /// <remarks>
    /// As root (-u 0), since the entrypoint drops to the agent's user itself, and by its full path, since docker exec
    /// looks a bare name up on the container's PATH, which the user's [env] can set.
    /// </remarks>
    internal static IReadOnlyList<string> CreateExecArgs(string container, string attachId, PosixSignal signal) =>
        ["exec", "-u", "0", container, SessionSignals.EntrypointPath, "--signal", attachId, NameOf(signal)];

    /// <summary>
    /// Records the running docker exec of attach <paramref name="attachId"/> in <paramref name="container"/>, which
    /// signals are passed on to from now. Those held are passed on now, the first of them recorded as its first.
    /// </summary>
    /// <param name="container">The session's agent container.</param>
    /// <param name="adminLockDir">
    /// The project's runtime dir, which holds worktree-admin.lock, for a docker session, which pen worktree add and
    /// remove pause; null otherwise.
    /// </param>
    /// <param name="attachId">The attach's ID, which the entrypoint registers its command under.</param>
    /// <param name="client">The docker exec.</param>
    /// <param name="started">When it was started, on the clock.</param>
    public void Track(string container, string? adminLockDir, string attachId, Process client, long started)
    {
        lock (_sync)
        {
            _tracked = new(container, adminLockDir, attachId, client, started);
            foreach (var signal in _held)
                Receive(_tracked, signal);
            _held.Clear();
        }
    }

    /// <summary>
    /// Forgets the docker exec, which has exited with <paramref name="status"/>, so later signals are held.
    /// </summary>
    /// <returns>
    /// Each signal it got, passed on or not, once and first come first; and whether pen attach's own SIGTERM or SIGKILL
    /// ended it.
    /// </returns>
    public (IReadOnlyList<PosixSignal> Got, bool Killed) Untrack(ProcessExitStatus status)
    {
        lock (_sync)
        {
            var exec = _tracked ?? throw new InvalidOperationException("no docker exec is tracked");
            _tracked = null;
            _last = exec;
            // Only a signal can have ended a client that was still running when pen attach sent it one.
            return ([.. exec.Got], exec.StoppedClient && status.Signal is not null);
        }
    }

    /// <summary>
    /// Waits until each signal the last tracked docker exec got has been passed on, or given up on.
    /// </summary>
    /// <param name="giveUp">
    /// Whether to stop trying again: the docker exec's exit shows the command has ended, or never started.
    /// </param>
    /// <returns>Whether the first signal it got was passed on.</returns>
    public bool FinishForwarding(bool giveUp)
    {
        lock (_sync)
        {
            if (_last is not { } exec)
                return false;
            exec.GivenUp |= giveUp;
            while (exec.Forwarding > 0)
                Monitor.Wait(_sync);
            return exec.FirstPassedOn;
        }
    }

    /// <summary>Handles a signal: keeps pen attach running and passes the signal on, or holds it.</summary>
    private void Handle(PosixSignalContext context)
    {
        context.Cancel = true;
        Receive(context.Signal);
    }

    /// <summary>
    /// Passes <paramref name="signal"/> on to the tracked docker exec's command, or holds it while none is tracked.
    /// </summary>
    internal void Receive(PosixSignal signal)
    {
        lock (_sync)
        {
            if (_tracked is { } exec)
                Receive(exec, signal);
            else
                _held.Add(signal);
        }
    }

    /// <summary>Records <paramref name="signal"/> for <paramref name="exec"/> and passes it on, on a task.</summary>
    /// <remarks>Runs under <see cref="_sync"/>.</remarks>
    private void Receive(Exec exec, PosixSignal signal)
    {
        var first = exec.Got.Count == 0;
        if (!exec.Got.Contains(signal))
            exec.Got.Add(signal);
        exec.Forwarding++;
        _ = Task.Run(() =>
        {
            try
            {
                var sent = Send(exec, signal);
                if (first)
                {
                    lock (_sync)
                        exec.FirstPassedOn = sent;
                }
                if (signal is PosixSignal.SIGHUP or PosixSignal.SIGTERM)
                    StopWaiting(exec);
            }
            finally
            {
                lock (_sync)
                {
                    exec.Forwarding--;
                    Monitor.PulseAll(_sync);
                }
            }
        });
    }

    /// <summary>
    /// Runs the entrypoint's --signal in the container, in a docker session holding worktree-admin.lock shared around
    /// each try, since docker exec fails in a container pen worktree add or remove paused. While it says the attach
    /// hasn't registered, it's tried again until <see cref="RegistrationWindow"/> has passed since the docker exec
    /// started, not counting waits for the lock, during which the container is paused, or until the caller gives up. A
    /// retry that finds it still unregistered says pen attach is waiting, once for the docker exec.
    /// </summary>
    /// <returns>Whether the command got the signal.</returns>
    private bool Send(Exec exec, PosixSignal signal)
    {
        var args = CreateExecArgs(exec.Container, exec.AttachId, signal);
        var paused = TimeSpan.Zero;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (HasGivenUp(exec))
                    return false;
                var waitStarted = _clock.GetTimestamp();
                CapturedBytes sent;
                using (var adminLock =
                    exec.AdminLockDir is { } lockDir ? SessionPause.WaitShared(lockDir, _clock) : null)
                {
                    paused += _clock.GetElapsedTime(waitStarted);
                    if ((exec.AdminLockDir is not null && adminLock is null) || HasGivenUp(exec))
                        return false;
                    sent = Proc.CaptureBytes(Proc.CreateStartInfo("docker", args), limit: 4096, timeout: ExecTimeout);
                }
                if (sent is { End: CaptureEnd.Exited, ExitCode: 0 })
                    return true;
                if (sent is not { End: CaptureEnd.Exited, ExitCode: NotRegistered }
                    || _clock.GetElapsedTime(exec.Started) - paused > RegistrationWindow)
                {
                    return false;
                }
                if (attempt > 1)
                    NoteWaiting(exec, signal);
                Retry.Wait(RetryPoll);
            }
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            // Docker couldn't be run, or the lock file couldn't be opened: the signal is lost, as when docker isn't
            // there to reach the container.
            return false;
        }
    }

    /// <summary>Says, once for <paramref name="exec"/>, that <paramref name="signal"/> waits for its command.</summary>
    private void NoteWaiting(Exec exec, PosixSignal signal)
    {
        lock (_sync)
        {
            if (exec.NotedWaiting)
                return;
            exec.NotedWaiting = true;
        }
        Out.Note($"passing SIG{NameOf(signal)} on once the command starts " +
            $"(up to {RegistrationWindow.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s)");
    }

    private bool HasGivenUp(Exec exec)
    {
        lock (_sync)
            return exec.GivenUp;
    }

    /// <summary>
    /// Gives the docker exec <see cref="Grace"/> to exit once its command has had SIGHUP or SIGTERM, then sends it
    /// SIGTERM, on which it detaches and restores the terminal, and after <see cref="TermWait"/> SIGKILL, so pen
    /// attach ends as asked.
    /// </summary>
    private void StopWaiting(Exec exec)
    {
        var client = exec.Client;
        try
        {
            if (client.WaitForExit(Grace))
                return;
            // Recorded before either is sent, so a status that shows one ended the client is never read without it.
            lock (_sync)
                exec.StoppedClient = true;
            // Checked again right before the signal, so a PID the client gave up isn't signalled.
            if (client.HasExited || !Native.Terminate(client.Id) || client.WaitForExit(TermWait))
                return;
            client.Kill();
        }
        catch (InvalidOperationException) { } // already exited
    }

    /// <summary>Stops handling the signals.</summary>
    public void Dispose()
    {
        foreach (var registration in _registrations)
            registration.Dispose();
    }

    /// <summary>A tracked docker exec, where its signals go, and what became of them; guarded by
    /// <see cref="_sync"/>.</summary>
    private sealed class Exec(string container, string? adminLockDir, string attachId, Process client, long started)
    {
        public string Container { get; } = container;

        /// <summary>Gets the dir of the worktree-admin.lock each signal holds shared, or null for none.</summary>
        public string? AdminLockDir { get; } = adminLockDir;

        public string AttachId { get; } = attachId;

        public Process Client { get; } = client;

        /// <summary>Gets when the docker exec started, on the clock.</summary>
        public long Started { get; } = started;

        /// <summary>Gets each signal it got, passed on or not, once and first come first.</summary>
        public List<PosixSignal> Got { get; } = [];

        /// <summary>Gets or sets whether the first signal reached the command.</summary>
        public bool FirstPassedOn { get; set; }

        /// <summary>Gets or sets whether pen attach sent the docker exec SIGTERM, and maybe SIGKILL.</summary>
        public bool StoppedClient { get; set; }

        /// <summary>Gets or sets whether pen attach has said a signal waits for the command.</summary>
        public bool NotedWaiting { get; set; }

        /// <summary>Gets or sets whether the caller stopped further tries to pass signals on.</summary>
        public bool GivenUp { get; set; }

        /// <summary>Gets or sets how many signals are being passed on.</summary>
        public int Forwarding { get; set; }
    }
}

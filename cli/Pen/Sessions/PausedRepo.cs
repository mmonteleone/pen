using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;

namespace Pen.Sessions;

/// <summary>
/// A repo whose open docker sessions are paused, with worktree-admin.lock held exclusive (<see cref="SessionPause"/>)
/// and the files they protect checked, for host Git that reads what a running docker session could write. Disposing
/// it unpauses them and releases the lock.
/// </summary>
/// <remarks>
/// <para>
/// Only docker sessions are paused, and sessions an older Pen started without the git filter
/// (<see cref="SessionDir.NeedsFullCheck"/>): containers a docker session's agent starts in Docker-in-Docker can write
/// the repo's git dirs past the git filter, and an older session's agent writes them directly. Every other session's
/// agent reaches them only through the filter, which refuses each hazardous write as it's made, so host Git is safe
/// while it runs. With no such session open, nothing is paused.
/// </para>
/// <para>
/// Hold it only for the checks and the Git calls that need it, and dispose it before anything slow that doesn't. The
/// caller holds project.lock shared, so no pen clean runs meanwhile. A paused agent carries on where it was.
/// </para>
/// </remarks>
internal sealed class PausedRepo : IDisposable
{
    private readonly SessionPause.AdminLock _lock;
    private readonly string _runtimeDir;
    private readonly TimeProvider _clock;
    private readonly List<string> _attempted = [];
    private SessionSignals? _signals;
    private bool _wroteFile;
    private bool _disposed;

    private PausedRepo(
        SessionPause.AdminLock adminLock, string runtimeDir, TimeProvider clock, IReadOnlyList<SessionDir> sessions)
    {
        _lock = adminLock;
        _runtimeDir = runtimeDir;
        _clock = clock;
        Sessions = sessions;
    }

    /// <summary>Gets the open docker sessions, each paused.</summary>
    public IReadOnlyList<SessionDir> Sessions { get; }

    /// <summary>Gets whether signals are held: from before the first pause until the last unpause.</summary>
    internal bool HoldsSignals => _signals is not null;

    /// <summary>
    /// Ends abandoned sessions, then takes worktree-admin.lock exclusive, pauses every open docker session and checks
    /// the files they protect.
    /// </summary>
    /// <param name="project">The project, whose project.lock the caller holds shared.</param>
    /// <param name="runtimeDir">Its runtime dir, which exists.</param>
    /// <param name="clock">The clock for the wait for the lock and for recovery.</param>
    /// <param name="refusal">
    /// What to say before the reason when this refuses, such as "refusing to add the worktree".
    /// </param>
    /// <param name="beforePausing">
    /// A check to run once the lock is held and before anything is paused, which refuses by throwing, or null.
    /// </param>
    /// <returns>The paused repo, to dispose once the Git calls are done.</returns>
    /// <exception cref="PenException">
    /// <paramref name="beforePausing"/> refused; an abandoned docker session's check didn't finish; the lock is still
    /// held by others after
    /// <see cref="SessionPause.LockWait"/>; containers a Pen that exited left paused are still paused; a docker session
    /// is starting or ending; a container can't be paused; or a protected file changed or can't be checked. Nothing is
    /// left paused.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Abandoned sessions are ended first, since their end checks take the lock shared and would otherwise wait on
    /// this one. One abandoned after that is still open and paused here like the rest.
    /// </para>
    /// <para>
    /// Once the lock is held no docker session can open, or check or restore its files, since its start writes its
    /// files and its end checks Git holding it shared (a session can still close: its agent is gone). Each open docker
    /// session's agent container must be running. The paused file lists every container before the first is paused, and
    /// signals are held from then until the last is unpaused, so neither Ctrl-C nor a hangup ends Pen meanwhile. If one
    /// can't be paused, the rest are unpaused.
    /// </para>
    /// <para>
    /// Each file the open sessions saved is compared with the oldest saved copy, which catches an edit through
    /// another spelling of its name on a case-insensitive filesystem (.git/CONFIG for .git/config).
    /// </para>
    /// <para>
    /// A docker session of another project that serves the repo holds the lock shared while its start saves what its
    /// end checks the repo against, until it's open (<see cref="SessionPause.TakeSharedForServing"/>), so a look for
    /// such sessions in <paramref name="beforePausing"/> is final while the lock is held. That doesn't hold for a bare
    /// repo's worktrees: <see cref="Project.Resolve"/> keys each by its own dir, so a served one's lock isn't the one
    /// a command run from a sibling worktree takes.
    /// </para>
    /// </remarks>
    public static PausedRepo Pause(
        Project project, string runtimeDir, TimeProvider clock, string refusal, Action? beforePausing = null)
    {
        if (!SessionRecovery.FinishAbandoned(project.Key, runtimeDir, clock).EveryCheckFinished)
            throw new PenException($"{refusal}: deal with the warning above first");
        var adminLock = SessionPause.WaitExclusive(runtimeDir, clock)
            ?? throw new PenException($"{refusal}: a docker session that serves this repo is still starting or " +
                "ending, or pen sign or another pen worktree is still running in it", hint: "try again once it's done");
        PausedRepo? paused = null;
        try
        {
            beforePausing?.Invoke();
            var file = SessionPause.GetPausedFile(runtimeDir);
            if (PathChecks.ExistsOrIsLink(file))
            {
                throw new PenException($"{refusal}: {Out.Field(file)} lists containers a pen that exited left " +
                    "paused, which couldn't all be unpaused",
                    hint: "unpause what it lists with docker unpause and delete it, then try again");
            }
            var open = SessionRegistry.FindOpenFullyChecked(project.Key, runtimeDir);
            var containers = SessionPause.ListToPause(open, refusal, clock);
            paused = new(adminLock, runtimeDir, clock, open);
            paused.PauseAll(containers, refusal);
            paused.RequireUnchanged(project, refusal);
            return paused;
        }
        catch
        {
            if (paused is not null)
                paused.Dispose();
            else
                adminLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes the paused file, holds the signals and pauses <paramref name="containers"/> in order.
    /// </summary>
    /// <exception cref="PenException">One can't be paused; the ones before it stay paused for Dispose.</exception>
    private void PauseAll(IReadOnlyList<string> containers, string refusal)
    {
        if (containers.Count == 0)
            return;
        SessionPause.WritePausedFile(_runtimeDir, containers);
        _wroteFile = true;
        _signals = new SessionSignals(_clock);
        foreach (var container in containers)
        {
            _attempted.Add(container);
            if (Docker.TryPause(container) is not { } error)
                continue;
            // One that has stopped since it was listed is a session ending, not a daemon that can't pause, and one
            // paused meanwhile was paused by its own pen while its proxy isn't ready.
            if (!IsRunningOrUnknown(container))
                throw new PenException($"{refusal}: a session is starting or ending in this repo", hint: "try again");
            if (IsPausedOrUnknown(container) is true)
            {
                // Not this one's to unpause.
                _attempted.Remove(container);
                var headline = $"{refusal}: a session in this repo is paused";
                throw (Sessions.FirstOrDefault(session => session.Container == container
                        || session.DindContainer == container) is { } owner
                        ? ProxyLiveness.RefusePaused(owner, headline, _clock)
                        : null)
                    ?? new PenException(headline, hint: $"docker unpause {container} lets it carry on; then try again");
            }
            throw new PenException($"{refusal}: can't pause this repo's running sessions (rootless Docker needs " +
                "cgroup v2): exit them, or use git worktree between sessions", details: [error]);
        }
    }

    /// <summary>Tells whether <paramref name="container"/> is paused, or null when Docker can't say.</summary>
    private static bool? IsPausedOrUnknown(string container)
    {
        try
        {
            return Docker.IsPaused(container);
        }
        catch (PenException)
        {
            return null;
        }
    }

    /// <summary>Tells whether <paramref name="container"/> is running, taking a failed query as yes.</summary>
    private static bool IsRunningOrUnknown(string container)
    {
        try
        {
            return Docker.IsRunning(container) || Docker.IsPaused(container);
        }
        catch (PenException)
        {
            return true;
        }
    }

    /// <summary>
    /// Refuses when a file the open sessions saved differs from the oldest saved copy, or an open session has no
    /// record of what it saved.
    /// </summary>
    private void RequireUnchanged(Project project, string refusal)
    {
        var dir = project.Dir;
        var changed = ProtectedFiles.FindChangedSinceSaved(Sessions, project.CommonGitDir)
            ?? throw new PenException($"{refusal}: a session open in this repo has no readable record of the files " +
                "it protects, so pen can't tell whether its agent changed them: exit the repo's sessions first");
        if (changed.Count == 0)
            return;
        var listed = CappedList.FormatLines([.. changed.Order(StringComparer.Ordinal)], RepoGuard.MaxListed,
            path => PathChecks.FormatPath(dir, path));
        throw new PenException($"{refusal}: these protected files differ from what the repo's sessions saved, so " +
            "git would read a version an agent could have written:",
            details: listed,
            hint: "exit the repo's sessions (their ends put the saved versions back), then try again");
    }

    /// <summary>
    /// Unpauses what was paused, last first, then deletes the paused file and releases the signals and the lock.
    /// </summary>
    /// <remarks>
    /// A container still paused keeps the file, and the next pen command here unpauses it
    /// (<see cref="SessionPause.UnpauseLeftover"/>).
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            IReadOnlyList<string> failures = [];
            try
            {
                failures = SessionPause.Unpause(_attempted);
            }
            finally
            {
                _signals?.Dispose();
                _signals = null;
            }
            if (failures.Count > 0)
                SessionPause.ReportUnpauseFailures(failures);
            else if (_wroteFile)
                DeletePausedFile();
        }
        finally
        {
            _lock.Dispose();
        }
    }

    /// <summary>Deletes the paused file, warning if that fails, since the next pen command then reads it.</summary>
    private void DeletePausedFile()
    {
        try
        {
            File.Delete(SessionPause.GetPausedFile(_runtimeDir));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Out.WriteLine($"couldn't delete {Out.Field(SessionPause.GetPausedFile(_runtimeDir))}: " +
                $"{Out.Describe(exception)} (the next pen command here unpauses what it lists, all running again)");
        }
    }
}

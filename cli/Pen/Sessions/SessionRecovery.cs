using System.Diagnostics.CodeAnalysis;
using Pen.Platform;
using Pen.Shared.Control;
using Pen.Signing;

namespace Pen.Sessions;

/// <summary>What finishing a project's abandoned sessions found.</summary>
/// <param name="EveryCheckFinished">
/// Whether every ended session's .git check finished; when one didn't, the caller must not run git, and recovery
/// gave no signing reminders.
/// </param>
internal readonly record struct RecoveryResult(bool EveryCheckFinished);

/// <summary>
/// Ends a project's sessions whose Pen crashed or was killed, through <see cref="SessionTeardown"/>, and deletes ended
/// sessions' dirs once they're old.
/// </summary>
/// <remarks>
/// The caller holds whatever project and worktree locks its command takes; each abandoned session is ended holding
/// its own lock and its gate.
/// </remarks>
internal static class SessionRecovery
{
    /// <summary>How long an ended session's directory (and so its proxy's event log) is kept after its last activity.
    /// </summary>
    internal static readonly TimeSpan KeepEndedSessions = TimeSpan.FromDays(7);

    /// <summary>
    /// Ends every session whose Pen crashed or was killed, and deletes ended sessions' dirs after
    /// <see cref="KeepEndedSessions"/>.
    /// </summary>
    /// <param name="projectKey">The project's key.</param>
    /// <param name="runtimeDir">The project's runtime dir.</param>
    /// <param name="clock">The clock for ages and waits.</param>
    /// <param name="abandonedId">
    /// The id of a session the caller found abandoned, past other Pens' probes of its session.lock; null for none. Only
    /// that session's lock is waited for while a probe holds it: any other's is taken once, so a session whose Pen runs
    /// doesn't slow recovery down.
    /// </param>
    /// <returns>Whether every ended session's check finished: if not, neither the caller nor this runs git.</returns>
    /// <remarks>
    /// First, whatever a Pen that died left paused in the repo is unpaused
    /// (<see cref="SessionPause.UnpauseLeftover"/>). An abandoned session still has a compose.yaml, but nobody holds
    /// its lock. These sessions may share a repo, so their reminders wait until every check has finished. One whose
    /// writers can't be removed throws, keeping it for a retry, and gives no reminders. One whose check waited too
    /// long for worktree-admin.lock stays open for the next run. One with shells attached is skipped, with a warning,
    /// and counts as a check that didn't finish.
    /// </remarks>
    internal static RecoveryResult FinishAbandoned(string projectKey, string runtimeDir, TimeProvider clock,
        string? abandonedId = null)
    {
        SessionPause.UnpauseLeftover(projectKey, runtimeDir, clock);
        var sessions = Path.Combine(runtimeDir, "sessions");
        if (!Directory.Exists(sessions))
            return new(EveryCheckFinished: true);
        var ended = new List<SessionEndResult>();
        foreach (var path in Directory.EnumerateDirectories(sessions))
        {
            var session = new SessionDir(projectKey, path);
            if (session.IsOpen())
            {
                var waitOutProbes = session.Id == abandonedId;
                if (TryEndAbandoned(session, clock, waitOutProbes) is { } result)
                    ended.Add(result);
            }
            else if (clock.GetUtcNow().UtcDateTime - ReadLastActivity(path) > KeepEndedSessions)
            {
                DeleteEnded(path);
            }
        }
        if (ended.Any(result => !result.CheckFinished))
            return new(EveryCheckFinished: false);
        foreach (var result in ended)
            WriteSigningReminder(result);
        return new(EveryCheckFinished: true);
    }

    /// <summary>Writes the signing reminder for <paramref name="result"/>'s dir, if it has one.</summary>
    /// <remarks>
    /// It runs Pen's own git call (the unsigned-commit count), so only once no check it depends on has failed: this
    /// session's and, in a batch, every other's.
    /// </remarks>
    internal static void WriteSigningReminder(SessionEndResult result)
    {
        if (result.ReminderDir is null)
            return;
        var reminder = BranchSigner.FormatReminderIn(result.ReminderDir);
        if (reminder is not null)
            Out.WriteLine(reminder);
    }

    /// <summary>
    /// Ends <paramref name="session"/> if its Pen is gone and no shells are attached to it, holding its lock and its
    /// gate exclusive meanwhile.
    /// </summary>
    /// <returns>
    /// How ending it went; a check that didn't finish when shells are attached to it, so it was skipped with a
    /// warning; or null if its Pen is running or it ended while this looked.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Its container is still up while shells are attached, so its agent can still write and host Git isn't safe. The
    /// gate held exclusive keeps new pen attaches out until it has ended; a session started by a Pen that made no gate
    /// has none to take.
    /// </para>
    /// <para>
    /// Another Pen's probe of whether it's running (<see cref="SessionRegistry.IsOwned"/>) holds its lock exclusive for
    /// a moment, which a single take finds held, leaving the session to the next recovery. With
    /// <paramref name="waitOutProbes"/>, for a session already found abandoned, a failed take is retried briefly
    /// instead.
    /// </para>
    /// </remarks>
    private static SessionEndResult? TryEndAbandoned(SessionDir session, TimeProvider clock, bool waitOutProbes)
    {
        using var sessionLock = FileLock.TryTake(session.LockFile, exclusive: true)
            ?? (waitOutProbes
                ? FileLock.TryTakeExistingPastProbes(session.LockFile, exclusive: true, clock, out _)
                : null);
        if (sessionLock is null || !session.IsOpen())
            return null; // running, or ended while we looked
        using var gate = TryTakeGate(session, clock, out var noGate);
        if (gate is null && !noGate)
        {
            var attached = Math.Max(1, AttachFile.CountHeld(session));
            if (attached == 1)
            {
                Out.Warning($"session {session.Id} has 1 attached shell, so it wasn't ended",
                    hint: "exit it before using host Git here");
            }
            else
            {
                Out.Warning($"session {session.Id} has {attached} attached shells, so it wasn't ended",
                    hint: "exit them before using host Git here");
            }
            return new SessionEndResult(CheckFinished: false, ReminderDir: null);
        }
        Out.WriteLine($"ending session {session.Id}, whose pen exited without ending it");
        return SessionTeardown.End(session, clock);
    }

    /// <summary>Takes <paramref name="session"/>'s gate exclusive, if it has one.</summary>
    /// <param name="session">The session, whose session.lock this Pen holds.</param>
    /// <param name="clock">The clock a retry's wait is measured on.</param>
    /// <param name="noGate">Set when the session has no gate.</param>
    /// <returns>The gate, or null when it has none or a pen attach holds it.</returns>
    /// <remarks>
    /// With no attach file held, the take is retried briefly: another Pen's probe of whether the session is running
    /// (<see cref="SessionRegistry.HasAttached"/>) holds the gate exclusive for a moment.
    /// </remarks>
    [SuppressMessage("Reliability", "CA2000", Justification = "The gate is returned to the caller, which disposes it")]
    private static FileLock? TryTakeGate(SessionDir session, TimeProvider clock, out bool noGate)
    {
        var gate = FileLock.TryTakeExisting(session.AttachGateFile, exclusive: true, out noGate);
        if (gate is not null || noGate)
            return gate;
        if (AttachFile.CountHeld(session) > 0)
            return null;
        return FileLock.TryTakeExistingPastProbes(session.AttachGateFile, exclusive: true, clock, out noGate);
    }

    /// <summary>Deletes an ended session's directory, leaving it to the next run if that fails.</summary>
    private static void DeleteEnded(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Reads when a session's directory, or its proxy's event log, last changed.</summary>
    private static DateTime ReadLastActivity(string dir)
    {
        var latest = Directory.GetLastWriteTimeUtc(dir);
        var events = Path.Combine(dir, "events");
        foreach (var log in new[] { EventLogFiles.Current, EventLogFiles.Previous })
        {
            var path = Path.Combine(events, log);
            if (!File.Exists(path))
                continue;
            var logTime = File.GetLastWriteTimeUtc(path);
            if (logTime > latest)
                latest = logTime;
        }
        return latest;
    }
}

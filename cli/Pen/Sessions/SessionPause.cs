using System.Diagnostics.CodeAnalysis;
using Pen.Platform;
using Pen.Projects;

namespace Pen.Sessions;

/// <summary>
/// The lock that keeps a repo's host Git calls that need its docker sessions paused apart from what reads or saves the
/// repo's Git state for a docker session, and the record of what's paused that lets the next pen command unpause it.
/// </summary>
/// <remarks>
/// <para>
/// &lt;runtime dir&gt;/worktree-admin.lock is held exclusive by <see cref="PausedRepo"/> (pen worktree add and remove),
/// and shared by a docker session's start around its repo check, its planning and the writing of its files (the
/// writing holds each served repo's that's another project's too, <see cref="TakeSharedForServing"/>), by its end
/// check, by its owner's stop of the agent while processes are attached (docker exec needs the container
/// unpaused), by pen attach to a docker session around its check that the container runs and around each signal it
/// passes on, by pen sign around its check and Git calls, and by recovery's unpausing. Every taker waits for it, up to
/// <see cref="LockWait"/>. Other sessions never take it: pen worktree add and remove don't pause them.
/// </para>
/// <para>
/// Lock order: project.lock, a worktree lock, a dind lock, a session's lock, the session's gate, an attach file, then
/// this lock, and after a docker session's own, each served repo's in path order. Those six are only ever tried once,
/// never waited for. Nothing that holds this lock takes any other Pen lock, but for a docker session's start, which
/// holds it shared and waits for served repos' locks shared; it waits only on an exclusive holder, which takes and
/// waits for nothing while it holds this lock. The other locks Pen waits for (a layer build's, sandbox-dirs.lock, a
/// trust store's, a session's acl.lock) are never held while this one is taken. So no wait can close a cycle between
/// Pens. Within one Pen, flock(2) makes a
/// second take of it conflict with the first, so a take while this process holds it exclusive, or an exclusive take
/// while it holds it shared, would wait on itself: <see cref="AdminLock"/> throws instead, and a
/// <see cref="PausedRepo"/> ends abandoned sessions, whose end checks take it shared, before it takes the lock.
/// </para>
/// </remarks>
internal static class SessionPause
{
    /// <summary>How long a taker waits for the lock before it gives up.</summary>
    /// <remarks>
    /// The exclusive holder's window spans a checkout in pen worktree add, or deleting a worktree in pen worktree
    /// remove; a shared holder's, a repo scan or signing.
    /// </remarks>
    internal static readonly TimeSpan LockWait = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(200);

    /// <summary>The lock paths this process holds, each with its mode.</summary>
    private static readonly Dictionary<string, (bool Exclusive, int Count)> HeldHere = new(StringComparer.Ordinal);

    /// <summary>Gets the path of the lock in <paramref name="runtimeDir"/>.</summary>
    public static string GetAdminLockFile(string runtimeDir) => Path.Combine(runtimeDir, "worktree-admin.lock");

    /// <summary>
    /// Gets the path of the list of containers a <see cref="PausedRepo"/> pauses, one name per line, written before
    /// the first pause and deleted after the last unpause.
    /// </summary>
    public static string GetPausedFile(string runtimeDir) => Path.Combine(runtimeDir, "paused");

    /// <summary>
    /// Takes the lock shared, waiting for a <see cref="PausedRepo"/> that holds it, and saying so.
    /// </summary>
    /// <param name="runtimeDir">The project's runtime dir, which exists.</param>
    /// <param name="clock">The clock the wait is measured on.</param>
    /// <returns>The lock, or null if it's still held exclusive after <see cref="LockWait"/>.</returns>
    /// <exception cref="InvalidOperationException">This process holds it exclusive.</exception>
    public static AdminLock? WaitShared(string runtimeDir, TimeProvider clock) =>
        Wait(runtimeDir, exclusive: false, clock, "waiting for pen worktree add or remove to finish in this repo");

    /// <summary>
    /// Takes, for a docker session's start, the lock of each repo it serves that's a project of its own, shared and in
    /// path order, as <see cref="WaitShared"/> does, refusing if one is still held exclusive after
    /// <see cref="LockWait"/>.
    /// </summary>
    /// <param name="host">The host, whose state root holds the runtime dirs.</param>
    /// <param name="served">
    /// The served repos, in path order, none of them the session's own project's, each of whose runtime dirs exists.
    /// A runtime dir two of them share is taken once.
    /// </param>
    /// <param name="clock">The clock the waits are measured on.</param>
    /// <returns>The locks, which the caller holds until it has written the session's compose.yaml.</returns>
    /// <exception cref="PenException">One is still held exclusive after the wait; nothing is left held.</exception>
    /// <remarks>
    /// A pen worktree add or remove in a served repo then either finishes before the start saves what its end checks
    /// the repo against, or finds the session open (<see cref="SessionRegistry.RefuseWorktreeAdminWhileServed"/>).
    /// </remarks>
    public static AdminLocks TakeSharedForServing(HostEnv host, IReadOnlyList<Project> served, TimeProvider clock)
    {
        var locks = new AdminLocks();
        try
        {
            HashSet<string> taken = new(StringComparer.Ordinal);
            foreach (var repo in served)
            {
                var runtimeDir = host.GetRuntimeDir(repo.Key);
                if (!taken.Add(runtimeDir))
                    continue;
                var dir = Out.Field(host.Display(repo.Dir));
                locks.Add(Wait(runtimeDir, exclusive: false, clock,
                        $"waiting for pen worktree add or remove to finish in the repo of {dir}, which this session " +
                        "would serve")
                    ?? throw new PenException($"not starting: a pen worktree add or remove is still running in the " +
                        $"repo of {dir}, which this session would serve", hint: "try again once it's done"));
            }
            return locks;
        }
        catch
        {
            locks.Dispose();
            throw;
        }
    }

    /// <summary>Takes the lock shared, as <see cref="WaitShared"/> does, refusing if it can't.</summary>
    /// <param name="runtimeDir">The project's runtime dir, which exists.</param>
    /// <param name="clock">The clock the wait is measured on.</param>
    /// <param name="refusal">What to say then, before the reason.</param>
    /// <exception cref="PenException">It's still held exclusive after <see cref="LockWait"/>.</exception>
    public static AdminLock TakeShared(string runtimeDir, TimeProvider clock, string refusal) =>
        WaitShared(runtimeDir, clock) ?? throw new PenException($"{refusal}: a pen worktree add or remove is " +
            "still running in this repo", hint: "try again once it's done");

    /// <summary>Takes the lock exclusive, waiting for its shared holders, and saying so.</summary>
    /// <returns>The lock, or null if it's still held after <see cref="LockWait"/>.</returns>
    /// <exception cref="InvalidOperationException">This process holds it already.</exception>
    internal static AdminLock? WaitExclusive(string runtimeDir, TimeProvider clock) =>
        Wait(runtimeDir, exclusive: true, clock,
            "waiting for docker sessions that serve this repo to finish starting or ending, and for pen sign or " +
            "pen worktree");

    [SuppressMessage("Reliability", "CA2000", Justification = "The lock is returned to the caller, which disposes it")]
    private static AdminLock? Wait(string runtimeDir, bool exclusive, TimeProvider clock, string waiting)
    {
        var path = GetAdminLockFile(runtimeDir);
        lock (HeldHere)
        {
            // flock(2) locks belong to the open file, so this process's own hold would make the take wait on itself.
            if (HeldHere.TryGetValue(path, out var held) && (exclusive || held.Exclusive))
                throw new InvalidOperationException($"{path} is held here already, so taking it would wait on itself");
        }
        var taken = FileLock.TryTake(path, exclusive);
        if (taken is null)
        {
            Out.WriteLine(waiting);
            taken = Retry.Poll(() => FileLock.TryTake(path, exclusive), LockPoll, LockWait, clock);
            if (taken is null)
                return null;
        }
        return new(taken, exclusive);
    }

    /// <summary>
    /// Unpauses what a leftover paused file lists, left by a Pen that died while it had the repo's sessions paused,
    /// and deletes the file once nothing it names is paused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It holds the lock shared meanwhile, so the file it reads isn't a live <see cref="PausedRepo"/>'s, and gives up,
    /// leaving the file, if that's still held after <see cref="LockWait"/>: its holder unpauses.
    /// </para>
    /// <para>
    /// Only names of this project's own session containers are unpaused: the agent or dind container of a session
    /// that has a dir here. Anything else in the file is ignored, with a warning. Any container that can't be unpaused
    /// keeps the file for the next pen command, with a warning.
    /// </para>
    /// </remarks>
    internal static void UnpauseLeftover(string projectKey, string runtimeDir, TimeProvider clock)
    {
        var file = GetPausedFile(runtimeDir);
        if (!PathChecks.ExistsOrIsLink(file))
            return;
        using var adminLock = WaitShared(runtimeDir, clock);
        if (adminLock is null || !PathChecks.ExistsOrIsLink(file))
            return;

        if (ReadNames(file) is not { } names)
        {
            Out.WriteLine($"can't read {Out.Field(file)}, which lists containers a pen that exited may have left " +
                "paused: unpause them with docker unpause, then delete it");
            return;
        }
        var own = ListOwnContainers(projectKey, runtimeDir);
        var ignored = names.Where(name => !own.Contains(name)).ToList();
        if (ignored.Count > 0)
        {
            Out.WriteLine($"ignoring names in {Out.Field(file)} that aren't this project's session containers: " +
                string.Join(", ", ignored.Select(Out.Field)));
        }
        var failures = Unpause([.. names.Where(own.Contains)]);
        if (failures.Count > 0)
        {
            ReportUnpauseFailures(failures);
            return;
        }
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Out.WriteLine($"couldn't delete {Out.Field(file)}: {Out.Describe(exception)}");
        }
    }

    /// <summary>Reads the container names in a paused file.</summary>
    /// <returns>The names, distinct; null when it isn't a regular file that can be read.</returns>
    internal static IReadOnlyList<string>? ReadNames(string file) =>
        Native.ReadRegularFileOrNull(file) is { } text
            ? [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)]
            : null;

    /// <summary>
    /// Lists the names of the agent and dind containers of every session that has a dir in
    /// <paramref name="runtimeDir"/>, ended or not.
    /// </summary>
    private static HashSet<string> ListOwnContainers(string projectKey, string runtimeDir)
    {
        var own = new HashSet<string>(StringComparer.Ordinal);
        var sessions = Path.Combine(runtimeDir, "sessions");
        if (!Directory.Exists(sessions))
            return own;
        foreach (var path in Directory.EnumerateDirectories(sessions))
        {
            var session = new SessionDir(projectKey, path);
            own.Add(session.Container);
            own.Add(session.DindContainer);
        }
        return own;
    }

    /// <summary>
    /// Lists what to pause for <paramref name="open"/> docker sessions: each one's agent container, and its dind
    /// container if dind is running.
    /// </summary>
    /// <remarks>
    /// Never a proxy container: it doesn't write the repo, and paused while its agent runs it would hang the agent's
    /// network, and the control channel pen allow and pen deny use, until it's unpaused.
    /// </remarks>
    /// <param name="open">The project's open docker sessions.</param>
    /// <param name="refusal">What to say before the reason, when the sessions can't all be paused.</param>
    /// <param name="clock">The clock a paused session's check of its pen is timed by.</param>
    /// <returns>The names, agents before their dind.</returns>
    /// <exception cref="PenException">
    /// An open session's agent container isn't running (it's starting or ending, or paused while its proxy isn't
    /// ready), or docker ps failed.
    /// </exception>
    internal static IReadOnlyList<string> ListToPause(
        IReadOnlyList<SessionDir> open, string refusal, TimeProvider clock)
    {
        var containers = new List<string>();
        foreach (var session in open)
        {
            if (!Docker.IsRunning(session.Container))
            {
                // Its own pen pauses it while its proxy isn't ready, and unpauses it once it is.
                throw ProxyLiveness.RefusePaused(session, $"{refusal}: a session in this repo is paused", clock)
                    ?? new PenException($"{refusal}: a session is starting or ending in this repo", hint: "try again");
            }
            containers.Add(session.Container);
            if (session.IsDocker && Docker.IsRunning(session.DindContainer))
                containers.Add(session.DindContainer);
        }
        return containers;
    }

    /// <summary>Writes the paused file, through a rename, so it's whole whenever it's there.</summary>
    internal static void WritePausedFile(string runtimeDir, IReadOnlyList<string> containers)
    {
        var file = GetPausedFile(runtimeDir);
        var temporary = file + ".tmp";
        File.Delete(temporary);
        File.WriteAllText(temporary, string.Concat(containers.Select(name => name + "\n")));
        File.Move(temporary, file, overwrite: true);
    }

    /// <summary>
    /// Unpauses each of <paramref name="containers"/>, the last first. One that won't unpause counts only if it's
    /// still paused: one that's gone or was never paused is fine.
    /// </summary>
    /// <returns>A line for each that's still paused, or whose state docker can't tell.</returns>
    internal static IReadOnlyList<string> Unpause(IReadOnlyList<string> containers)
    {
        var failures = new List<string>();
        for (var i = containers.Count - 1; i >= 0; i--)
        {
            var container = containers[i];
            if (Docker.TryUnpause(container) is not { } error)
                continue;
            try
            {
                if (!Docker.IsPaused(container))
                    continue;
            }
            catch (PenException query)
            {
                error += $" ({query.Message})";
            }
            failures.Add($"couldn't unpause {container}: {error} (docker unpause {container} lets it carry on)");
        }
        return failures;
    }

    /// <summary>
    /// Warns of each container <see cref="Unpause"/> left paused, and that the next pen command tries again.
    /// </summary>
    internal static void ReportUnpauseFailures(IReadOnlyList<string> failures)
    {
        for (var i = 0; i < failures.Count; i++)
            Out.Warning(failures[i], hint: i == failures.Count - 1 ? "the next pen command here tries again" : null);
    }

    /// <summary>Several repos' worktree-admin.lock, released in reverse order.</summary>
    internal sealed class AdminLocks : IDisposable
    {
        private readonly List<AdminLock> _held = [];

        public void Add(AdminLock adminLock) => _held.Add(adminLock);

        /// <summary>Releases the locks, the last taken first.</summary>
        public void Dispose()
        {
            for (var i = _held.Count - 1; i >= 0; i--)
                _held[i].Dispose();
            _held.Clear();
        }
    }

    /// <summary>
    /// worktree-admin.lock, held shared or exclusive by this process until disposed; see <see cref="SessionPause"/>.
    /// </summary>
    internal sealed class AdminLock : IDisposable
    {
        private FileLock? _lock;

        internal AdminLock(FileLock taken, bool exclusive)
        {
            _lock = taken;
            lock (HeldHere)
            {
                var count = HeldHere.TryGetValue(taken.Path, out var held) ? held.Count : 0;
                HeldHere[taken.Path] = (exclusive, count + 1);
            }
        }

        /// <summary>Releases the lock; again does nothing.</summary>
        public void Dispose()
        {
            if (_lock is not { } taken)
                return;
            _lock = null;
            lock (HeldHere)
            {
                var held = HeldHere[taken.Path];
                if (held.Count == 1)
                    HeldHere.Remove(taken.Path);
                else
                    HeldHere[taken.Path] = held with { Count = held.Count - 1 };
            }
            taken.Dispose();
        }
    }
}

using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;

namespace Pen.Sessions;

/// <summary>Finds a project's sessions, and takes the locks sessions, pen sign and pen clean hold.</summary>
/// <remarks>
/// Lock order: project.lock, the dir's worktree lock, its dind lock, then each repo a session serves that's a project
/// of its own (<see cref="TakeForServing"/>): its project.lock and its dir's worktree lock, in path order; then a
/// session's session.lock, the session's gate (<see cref="SessionDir.AttachGateFile"/>), an attach file
/// (<see cref="AttachFile"/>), then worktree-admin.lock (<see cref="SessionPause"/>), and after a docker session's own,
/// each served repo's, in path order.
/// </remarks>
internal static class SessionRegistry
{
    /// <summary>Finds the project's running sessions.</summary>
    /// <returns>
    /// The sessions that are open (compose.yaml still there) and running (<see cref="IsRunning"/>), by ID.
    /// </returns>
    public static IReadOnlyList<SessionDir> FindRunning(string projectKey, string runtimeDir) =>
        [.. FindOpen(projectKey, runtimeDir).Where(IsRunning)];

    /// <summary>
    /// Tells whether an open session is still running: its Pen holds session.lock, or a pen attach holds its gate.
    /// </summary>
    /// <remarks>
    /// A session whose Pen died keeps running while shells are attached to it: its agent's container is still up, so
    /// its proxy, which shares the agent's PID namespace and goes with it, still serves it, and its agent can still
    /// write.
    /// </remarks>
    public static bool IsRunning(SessionDir session) => IsOwned(session) || HasAttached(session);

    /// <summary>Tells whether an open session's own Pen is still running: its session.lock is held.</summary>
    public static bool IsOwned(SessionDir session)
    {
        using var probe = FileLock.TryTake(session.LockFile, exclusive: true);
        return probe is null;
    }

    /// <summary>
    /// Tells whether an open session's own Pen is still running, like <see cref="IsOwned"/>, but waiting out another
    /// Pen's probe of session.lock, which holds it exclusive for a moment.
    /// </summary>
    /// <remarks>Takes up to <see cref="FileLock.ProbeWait"/> when it's owned.</remarks>
    public static bool IsOwnedPastProbes(SessionDir session, TimeProvider clock)
    {
        using var probe = FileLock.TryTakeExistingPastProbes(session.LockFile, exclusive: true, clock, out var missing);
        return probe is null && !missing;
    }

    /// <summary>
    /// Tells whether the session's gate is held: shared by a pen attach, or exclusive by a Pen ending the session.
    /// </summary>
    /// <remarks>False for a session started by a Pen that made no gate.</remarks>
    public static bool HasAttached(SessionDir session) => FileLock.IsHeld(session.AttachGateFile);

    /// <summary>Finds the project's open sessions, whether or not their Pen is still running.</summary>
    /// <returns>The sessions whose compose.yaml is there, by ID.</returns>
    /// <remarks>
    /// One whose Pen died is open until the next run ends it, and its agent's container may still be running, so
    /// whatever has to allow for what other sessions' agents could write goes by this.
    /// </remarks>
    public static IReadOnlyList<SessionDir> FindOpen(string projectKey, string runtimeDir)
    {
        var open = new List<SessionDir>();
        var sessions = Path.Combine(runtimeDir, "sessions");
        if (!Directory.Exists(sessions))
            return open;
        foreach (var path in Directory.EnumerateDirectories(sessions).Order(StringComparer.Ordinal))
        {
            var session = new SessionDir(projectKey, path);
            if (session.IsOpen())
                open.Add(session);
        }
        return open;
    }

    /// <summary>
    /// Finds the project's open sessions whose end checks .git in full (<see cref="FindOpen"/>,
    /// <see cref="SessionDir.NeedsFullCheck"/>): docker sessions, and sessions an older Pen started.
    /// </summary>
    /// <remarks>
    /// Only their agents can write the repo's git dirs past the git filter, through containers in Docker-in-Docker or
    /// without a filter at all, so only they're paused for host Git and taken into account by a docker session's saved
    /// files and module repos.
    /// </remarks>
    public static IReadOnlyList<SessionDir> FindOpenFullyChecked(string projectKey, string runtimeDir) =>
        [.. FindOpen(projectKey, runtimeDir).Where(session => session.NeedsFullCheck)];

    /// <summary>Finds every project's running sessions, for pen attach and pen allow --global.</summary>
    public static IReadOnlyList<SessionDir> FindRunningEverywhere(HostEnv host) =>
        [.. FindOpenEverywhere(host).Where(IsRunning)];

    /// <summary>
    /// Tells whether an open session's end check is under way or left pending
    /// (<see cref="SessionDir.EndCheckRunningMarker"/>, <see cref="SessionDir.EndCheckPendingMarker"/>).
    /// </summary>
    public static bool IsEndCheckUnsettled(SessionDir session) =>
        File.Exists(session.EndCheckPendingMarker) || File.Exists(session.EndCheckRunningMarker);

    /// <summary>
    /// Finds other projects' open sessions started in a directory that holds <paramref name="dir"/> or is inside it
    /// (by their PROJECT_DIR), whose end check is under way or left pending (<see cref="IsEndCheckUnsettled"/>): a
    /// repo their sandbox planted where that check couldn't look may be in <paramref name="dir"/>'s tree, and a
    /// session there would serve it as a clone of the user's.
    /// </summary>
    /// <param name="host">The host, whose state root holds every project's runtime dir.</param>
    /// <param name="projectKey">The project's key, whose own sessions its recovery and start check instead.</param>
    /// <param name="dir">The project dir.</param>
    /// <returns>The sessions, by project key, then by ID.</returns>
    /// <remarks>
    /// A session holds <paramref name="dir"/> when it started there or in a directory holding it, by path, or when its
    /// pinned project dir is <paramref name="dir"/> or one of its ancestors (<see cref="Holds"/>), so a folder renamed
    /// since its session started still counts. One inside <paramref name="dir"/> is found by path alone: finding a
    /// renamed directory below would take a walk of the tree. Other projects' sessions don't take this project's locks,
    /// so an end that begins in an overlapping project after this has looked isn't kept out; its marker, written before
    /// its containers go, narrows that to the time before the end starts. Only those projects' commands end their
    /// sessions, which this doesn't do: that takes their locks.
    /// </remarks>
    public static IReadOnlyList<SessionDir> FindEndCheckOverlapping(HostEnv host, string projectKey, string dir)
    {
        var lineage = new DirLineage(dir);
        return [.. FindOpenEverywhere(host).Where(session => session.ProjectKey != projectKey
            && IsEndCheckUnsettled(session)
            && (Holds(session, lineage) || (session.ReadEnv().TryGetValue("PROJECT_DIR", out var started)
                && PathChecks.IsInside(dir, started))))];
    }

    /// <summary>
    /// Finds other projects' open sessions started in <paramref name="dir"/> or a directory holding it (by their
    /// PROJECT_DIR, or the project dir they pinned, <see cref="Holds"/>): their agents can write in
    /// <paramref name="dir"/>'s tree, so what a session there runs by path can be raced by them.
    /// </summary>
    /// <param name="host">The host, whose state root holds every project's runtime dir.</param>
    /// <param name="projectKey">The project's key, whose own sessions don't count.</param>
    /// <param name="dir">The project dir, a real path.</param>
    /// <returns>The sessions, by project key, then by ID.</returns>
    /// <remarks>
    /// A session at <paramref name="dir"/> itself counts: another project's key means another home, whose agent writes
    /// here too. One whose folder, or a folder above it, was renamed while it ran is still found by the folder it
    /// pinned. A session whose records go while this reads them is past its end's removal of its containers (only
    /// then are its files deleted), so it doesn't count. One that starts after this has looked isn't found.
    /// </remarks>
    public static IReadOnlyList<SessionDir> FindEnclosing(HostEnv host, string projectKey, string dir)
    {
        var lineage = new DirLineage(dir);
        return [.. FindOpenEverywhere(host).Where(session => session.ProjectKey != projectKey
            && HoldsUnlessGone(session, lineage))];
    }

    /// <summary>
    /// Finds every project's open sessions (<see cref="FindOpen"/>), by project key, then by ID, for pen ps and the
    /// looks that sessions whose Pen died hold no lock against.
    /// </summary>
    public static IEnumerable<SessionDir> FindOpenEverywhere(HostEnv host)
    {
        if (!Directory.Exists(host.StateRoot))
            yield break;
        foreach (var dir in Directory.EnumerateDirectories(host.StateRoot).Order(StringComparer.Ordinal))
        {
            foreach (var session in FindOpen(Path.GetFileName(dir), dir))
                yield return session;
        }
    }

    /// <summary>
    /// Finds the project's running sessions started in <paramref name="dir"/> (by their PROJECT_DIR).
    /// </summary>
    /// <returns>The sessions; for a linked worktree, only that worktree's.</returns>
    public static IReadOnlyList<SessionDir> FindRunningIn(string projectKey, string runtimeDir, string dir) =>
        [.. FindRunning(projectKey, runtimeDir)
            .Where(session => session.ReadEnv().TryGetValue("PROJECT_DIR", out var started) && started == dir)];

    public static string GetProjectLockFile(string runtimeDir) => Path.Combine(runtimeDir, "project.lock");

    /// <summary>
    /// Gets the path of the lock for one dir (the main checkout or a linked worktree) of the project.
    /// </summary>
    public static string GetWorktreeLockFile(string runtimeDir, string dir) =>
        Path.Combine(runtimeDir, $"worktree-{Project.HashPath(dir)}.lock");

    /// <summary>
    /// Gets the path of the lock a docker session holds exclusive for one dir of the project, whose dind volume
    /// (<see cref="SessionRunner.GetDindVolumeName"/>) only one daemon at a time may use.
    /// </summary>
    public static string GetDindLockFile(string runtimeDir, string dir) =>
        Path.Combine(runtimeDir, $"dind-{Project.HashPath(dir)}.lock");

    /// <summary>Takes what a session holds for its whole run.</summary>
    /// <returns>project.lock shared, then its dir's worktree lock shared.</returns>
    /// <remarks>pen clean takes project.lock exclusive, and pen sign in the same dir the worktree lock.</remarks>
    public static Locks TakeForSession(string runtimeDir, Project project) => TakeForSession(runtimeDir, project.Dir);

    /// <summary>
    /// Takes what a session started in <paramref name="dir"/> holds for its whole run, as pen attach does for the
    /// session it attaches to.
    /// </summary>
    /// <param name="runtimeDir">The project's runtime dir, which exists.</param>
    /// <param name="dir">The dir the session started in (its PROJECT_DIR).</param>
    /// <returns>project.lock shared, then the dir's worktree lock shared.</returns>
    public static Locks TakeForSession(string runtimeDir, string dir)
    {
        var locks = new Locks();
        try
        {
            locks.Add(FileLock.TryTake(GetProjectLockFile(runtimeDir), exclusive: false)
                ?? throw new PenException("a pen clean or pen home reset is running in this project",
                    hint: "try again once it's done"));
            locks.Add(FileLock.TryTake(GetWorktreeLockFile(runtimeDir, dir), exclusive: false)
                ?? throw new PenException("a pen sign is running in this directory, or pen worktree remove is " +
                    "removing it", hint: "try again once it's done"));
            return locks;
        }
        catch
        {
            locks.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Takes, for a session, what a session started in each repo it serves that's a project of its own would take:
    /// that project's project.lock shared, then the repo dir's worktree lock shared.
    /// </summary>
    /// <param name="host">The host, whose state root holds the runtime dirs.</param>
    /// <param name="served">
    /// The served repos, in path order, none of them the session's own project's, each of whose runtime dirs exists.
    /// </param>
    /// <returns>The locks, which the session holds until its end has finished.</returns>
    /// <exception cref="PenException">
    /// A pen clean holds one of those project.locks, or a pen sign or pen worktree remove one of those worktree locks;
    /// nothing is left held.
    /// </exception>
    /// <remarks>
    /// So pen sign in a served repo, pen worktree remove of a served linked worktree and pen clean in a served repo's
    /// project are refused while the session runs, as they would be by a session started there, and the session
    /// doesn't start while one of them runs. Every take is a try, so a session waits on none of them. A session whose
    /// Pen died holds none, which <see cref="RefuseSignWhileRunning"/>, <see cref="RefuseWorktreeAdminWhileServed"/>
    /// and <see cref="TakeForClean"/> still catch by looking once.
    /// </remarks>
    public static Locks TakeForServing(HostEnv host, IReadOnlyList<Project> served)
    {
        var locks = new Locks();
        try
        {
            foreach (var repo in served)
            {
                var runtimeDir = host.GetRuntimeDir(repo.Key);
                var dir = Out.Field(host.Display(repo.Dir));
                locks.Add(FileLock.TryTake(GetProjectLockFile(runtimeDir), exclusive: false)
                    ?? throw new PenException($"not starting: a pen clean or pen home reset is running in the repo " +
                        $"of {dir}, which this session would serve", hint: "try again once it's done"));
                locks.Add(FileLock.TryTake(GetWorktreeLockFile(runtimeDir, repo.Dir), exclusive: false)
                    ?? throw new PenException($"not starting: a pen sign is running in {dir}, which this session " +
                        "would serve, or pen worktree remove is removing it", hint: "try again once it's done"));
            }
            return locks;
        }
        catch
        {
            locks.Dispose();
            throw;
        }
    }

    /// <summary>Takes what pen sign holds for its whole run.</summary>
    /// <returns>project.lock shared (so no pen clean runs), then its dir's worktree lock exclusive.</returns>
    /// <remarks>
    /// It refuses while a session runs in this dir, or a session of another project serves it
    /// (<see cref="TakeForServing"/>); sessions in the project's other worktrees carry on.
    /// </remarks>
    public static Locks TakeForSign(HostEnv host, Project project) =>
        TakeWithDirExclusive(host, host.GetRuntimeDir(project.Key), project.Key, project.Dir,
            new("sign", "this directory", "in a directory holding this one",
                "another pen sign is running in this directory, or a session of another project serves it"));

    /// <summary>
    /// Refuses pen sign while a session runs in <paramref name="project"/>'s dir that its worktree lock didn't keep
    /// out: one whose Pen was killed, which recovery skipped as shells are attached to it; or while a session is open
    /// in a directory holding the dir (a folder of clones or of linked worktrees), whose agent works in it too.
    /// </summary>
    /// <exception cref="PenException">One runs there.</exception>
    /// <remarks>
    /// A docker session skipped so already makes recovery report an unfinished check; any other runs on, its agent
    /// still writing the dir, so pen sign refuses it here. A session serving only the repo's common git dir, from
    /// another worktree, isn't refused, as one in another of the project's worktrees isn't: pen sign's Git ignores
    /// repo config (signing programs and keys come from global config, hooks, fsmonitor and the pager are off, no
    /// lazy fetch, GIT_* is scrubbed) and the git dir is checked first, so a concurrent writer can only change which
    /// commits get signed.
    /// </remarks>
    public static void RefuseSignWhileRunning(HostEnv host, Project project)
    {
        var running = FindRunningIn(project.Key, host.GetRuntimeDir(project.Key), project.Dir);
        if (running.Count > 0)
            throw CreateRefusal("sign", running, "this directory");
        var holding = FindOpenHolding(host, project.Dir);
        if (holding.Count > 0)
            throw CreateHoldingRefusal(host, "refusing to sign", holding, "in a directory holding this one");
    }

    /// <summary>
    /// Refuses pen worktree add or remove while a session of another project that checks .git in full
    /// (<see cref="SessionDir.NeedsFullCheck"/>) serves the repo: one started in a directory holding its main checkout,
    /// or one serving its common git dir for linked worktrees in the session's project.
    /// </summary>
    /// <param name="host">The host, whose state root holds every project's runtime dir.</param>
    /// <param name="project">The repo, from its main checkout or a linked worktree.</param>
    /// <param name="refusal">What to say before the reason.</param>
    /// <exception cref="PenException">One is open.</exception>
    /// <remarks>
    /// Containers such a session's agent starts in Docker-in-Docker can write the repo's git dir past the git filter
    /// while host Git runs there, and only the repo's own sessions are paused for it.
    /// </remarks>
    public static void RefuseWorktreeAdminWhileServed(HostEnv host, Project project, string refusal)
    {
        if (project.CommonGitDir is not { } common)
            return;
        var lineage = new DirLineage(project.RepoDir);
        var serving = FindOpenEverywhere(host)
            .Where(session => session.ProjectKey != project.Key && session.NeedsFullCheck
                && (Holds(session, lineage) || session.ReadTrustedRoots()?.ContainsKey(common) == true))
            .ToList();
        if (serving.Count > 0)
            throw CreateHoldingRefusal(host, refusal, serving, "in another project that serves this repo");
    }

    /// <summary>
    /// Finds every project's open sessions started in <paramref name="dir"/> or a directory holding it (by their
    /// PROJECT_DIR), whose agents write it: a folder of clones holding a repo, say.
    /// </summary>
    /// <remarks>
    /// Open, not just running: one whose Pen died may still have its agent's container running, and only that
    /// project's commands end it. A session that serves <paramref name="dir"/>'s repo holds its locks
    /// (<see cref="TakeForServing"/>), so one that starts after this has looked is kept out by them; one whose Pen died
    /// holds none, and this look is all that catches it.
    /// </remarks>
    private static IReadOnlyList<SessionDir> FindOpenHolding(HostEnv host, string dir)
    {
        var lineage = new DirLineage(dir);
        return [.. FindOpenEverywhere(host).Where(session => Holds(session, lineage))];
    }

    /// <summary>
    /// Tells whether <paramref name="session"/> started in the directory <paramref name="lineage"/> is of, or a folder
    /// holding it: by its PROJECT_DIR's path, or by its pinned project dir
    /// (<see cref="SessionDir.ReadTrustedRoots"/>), which is still that directory or one of its ancestors once it's
    /// been renamed (<see cref="PinnedDir.IsSameRoot(FileStatus)"/>).
    /// </summary>
    /// <remarks>A session an older Pen started, which pinned nothing, is matched by path alone.</remarks>
    private static bool Holds(SessionDir session, DirLineage lineage)
    {
        if (!session.ReadEnv().TryGetValue("PROJECT_DIR", out var started))
            return false;
        if (PathChecks.IsInside(started, lineage.Dir))
            return true;
        return session.ReadTrustedRoots()?.GetValueOrDefault(started) is { } pinned
            && lineage.Statuses.Any(status => pinned.IsSameRoot(status));
    }

    /// <summary>
    /// Tells whether <paramref name="session"/> <see cref="Holds"/> <paramref name="lineage"/>'s directory, taking a
    /// session whose env or trusted-roots file is deleted while this reads it as not holding it.
    /// </summary>
    private static bool HoldsUnlessGone(SessionDir session, DirLineage lineage)
    {
        try
        {
            return Holds(session, lineage);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>A directory, and what's at it and at each of its ancestors now, read once when first needed.</summary>
    /// <param name="dir">The directory, a real path.</param>
    private sealed class DirLineage(string dir)
    {
        public string Dir { get; } = dir;

        /// <summary>Gets the directory's status and each ancestor's, leaving out what can't be read.</summary>
        public IReadOnlyList<FileStatus> Statuses => field ??= Read();

        private List<FileStatus> Read()
        {
            List<FileStatus> statuses = [];
            for (var path = Dir; path is not null; path = Path.GetDirectoryName(path))
            {
                if (Native.Stat(path, follow: false) is { IsDirectory: true } status)
                    statuses.Add(status);
            }
            return statuses;
        }
    }

    /// <summary>Takes what pen worktree remove holds for its whole run.</summary>
    /// <param name="host">The host, whose state root holds every project's runtime dir.</param>
    /// <param name="runtimeDir">The project's runtime dir, which exists.</param>
    /// <param name="projectKey">The project's key.</param>
    /// <param name="worktree">The real path of the linked worktree to remove.</param>
    /// <returns>project.lock shared (so no pen clean runs), then the worktree's lock exclusive.</returns>
    /// <remarks>
    /// It refuses while a session starts or runs, or pen sign runs, in the worktree, or a session of another project
    /// serves it (<see cref="TakeForServing"/>); sessions in the project's other dirs carry on.
    /// </remarks>
    public static Locks TakeForWorktreeRemove(HostEnv host, string runtimeDir, string projectKey, string worktree) =>
        TakeWithDirExclusive(host, runtimeDir, projectKey, worktree,
            new("remove the worktree", "it", "in a directory holding it",
                "a session is starting or running in it, or a session of another project serves it, or a pen sign " +
                "or another pen worktree remove is running in it"));

    /// <summary>Takes project.lock shared, then <paramref name="dir"/>'s worktree lock exclusive.</summary>
    /// <exception cref="PenException">A pen clean holds the first, or anything else the second.</exception>
    private static Locks TakeWithDirExclusive(
        HostEnv host, string runtimeDir, string projectKey, string dir, DirRefusal refusal)
    {
        var locks = new Locks();
        try
        {
            locks.Add(FileLock.TryTake(GetProjectLockFile(runtimeDir), exclusive: false)
                ?? throw new PenException($"refusing to {refusal.What}: a pen clean or pen home reset " +
                    "is running in this project", hint: "try again once it's done"));
            var worktreeLock = FileLock.TryTake(GetWorktreeLockFile(runtimeDir, dir), exclusive: true);
            if (worktreeLock is null)
            {
                var running = FindRunningIn(projectKey, runtimeDir, dir);
                if (running.Count > 0)
                    throw CreateRefusal(refusal.What, running, refusal.Where);
                var serving = FindOtherProjectsHolding(host, projectKey, [dir]);
                throw serving.Count == 0
                    ? new PenException(
                        $"refusing to {refusal.What}: {refusal.OtherHolder}", hint: "try again once it's done")
                    : CreateHoldingRefusal(host, $"refusing to {refusal.What}", serving, refusal.HoldingWhere);
            }
            locks.Add(worktreeLock);
            return locks;
        }
        catch
        {
            locks.Dispose();
            throw;
        }
    }

    /// <summary>How a command that takes a dir's worktree lock exclusive words its refusals.</summary>
    /// <param name="What">What it refuses to do, after "refusing to".</param>
    /// <param name="Where">The dir, after "running in".</param>
    /// <param name="HoldingWhere">
    /// Where a session of another project that serves the dir started, after "ended".
    /// </param>
    /// <param name="OtherHolder">Who holds the lock when no session runs there or serves it.</param>
    private sealed record DirRefusal(string What, string Where, string HoldingWhere, string OtherHolder);

    /// <summary>
    /// Takes project.lock shared, for pen worktree add, so no pen clean runs meanwhile; sessions can still start and
    /// end.
    /// </summary>
    /// <param name="runtimeDir">The project's runtime dir, which exists.</param>
    /// <param name="refusal">What to say before the reason when it's held exclusive.</param>
    /// <exception cref="PenException">A pen clean holds it.</exception>
    public static FileLock TakeForWorktreeAdmin(string runtimeDir, string refusal) =>
        FileLock.TryTake(GetProjectLockFile(runtimeDir), exclusive: false)
            ?? throw new PenException(
                $"{refusal}: a pen clean or pen home reset is running in this project",
                hint: "try again once it's done");

    /// <summary>Takes project.lock exclusive, for the whole of pen clean or pen home reset.</summary>
    /// <param name="host">The host.</param>
    /// <param name="project">The project.</param>
    /// <param name="what">The command's verb, for its refusals: "clean", or "reset" for pen home reset.</param>
    /// <remarks>
    /// <para>
    /// It refuses while any session (or pen sign, or pen worktree add or remove) runs in any of the project's dirs, or
    /// a session of another project serves one (<see cref="TakeForServing"/>), and none starts until it's released.
    /// </para>
    /// <para>
    /// A session of another project whose Pen died holds none of this project's locks, though its containers may still
    /// serve the repo, so once project.lock is held this looks once for other projects' open sessions that hold or
    /// serve the project's dirs (<see cref="FindOtherProjectsServing"/>), as pen sign does
    /// (<see cref="RefuseSignWhileRunning"/>), and refuses while there are any. One that starts after the look is kept
    /// out by project.lock. This project's own sessions whose Pen died are the caller's to end, under the lock.
    /// </para>
    /// </remarks>
    public static FileLock TakeForClean(HostEnv host, Project project, string what = "clean")
    {
        var runtimeDir = host.GetRuntimeDir(project.Key);
        var projectLock = FileLock.TryTake(GetProjectLockFile(runtimeDir), exclusive: true);
        if (projectLock is null)
        {
            var running = FindRunning(project.Key, runtimeDir);
            if (running.Count > 0)
                throw CreateRefusal(what, running, "this project");
            var holders = FindOtherProjectsServing(host, project);
            if (holders.Count == 0)
            {
                throw new PenException($"refusing to {what}: {OtherCleanHolders} is running in this project, or a " +
                    "session of another project serves it", hint: "try again once it's done");
            }
            // An owned session usually holds project.lock shared (not one in a superproject whose submodule checkout
            // this is, or one an older Pen started, which took none through TakeForServing), so with none owned among
            // them, something else holds it too: one of those, or a session starting or ending, which the look misses.
            var alsoHeld = holders.Any(IsOwned)
                ? null
                : $"something else holds this project too: {OtherCleanHolders} is running in it, or a session of it, " +
                    "or of another project that serves it, is starting or ending";
            throw CreateHoldingRefusal(host, $"refusing to {what}", holders, CleanHoldingWhere, alsoHeld);
        }

        IReadOnlyList<SessionDir> serving;
        try
        {
            serving = FindOtherProjectsServing(host, project);
        }
        catch
        {
            projectLock.Dispose();
            throw;
        }

        if (serving.Count == 0)
            return projectLock;
        projectLock.Dispose();
        throw CreateHoldingRefusal(host, $"refusing to {what}", serving, CleanHoldingWhere);
    }

    /// <summary>Where pen clean's refusal says other projects' open sessions started, after "ended".</summary>
    private const string CleanHoldingWhere = "in another project that holds or serves this one";

    /// <summary>What other than a session holds project.lock, which pen clean and pen home reset take exclusive.
    /// </summary>
    private const string OtherCleanHolders = "a pen sign, pen clean, pen home reset, or pen worktree add or remove";

    /// <summary>
    /// Finds other projects' open sessions that hold or serve <paramref name="project"/>'s dirs: those started in its
    /// dir or its main checkout or a directory holding either, and those serving its common git dir for linked
    /// worktrees in their own project, which they pinned (<see cref="SessionDir.ReadTrustedRoots"/>).
    /// </summary>
    /// <remarks>
    /// That's every session whose start takes the project's project.lock (<see cref="TakeForServing"/>): a nested
    /// clone or a linked worktree it serves is inside its project, and a linked worktree's common dir is its main
    /// checkout's. A session an older Pen started, which pinned nothing, is matched by path alone.
    /// </remarks>
    private static IReadOnlyList<SessionDir> FindOtherProjectsServing(HostEnv host, Project project)
    {
        var lineages = new[] { project.Dir, project.RepoDir }.Distinct(StringComparer.Ordinal)
            .Select(dir => new DirLineage(dir)).ToList();
        return [.. FindOpenEverywhere(host).Where(session => session.ProjectKey != project.Key
            && (lineages.Any(lineage => Holds(session, lineage))
                || (project.CommonGitDir is { } common && session.ReadTrustedRoots()?.ContainsKey(common) == true)))];
    }

    /// <summary>
    /// Finds other projects' open sessions started in one of <paramref name="dirs"/> or a directory holding one, which
    /// serve it and so hold its locks (<see cref="TakeForServing"/>), for naming them when a lock is held.
    /// </summary>
    private static IReadOnlyList<SessionDir> FindOtherProjectsHolding(
        HostEnv host, string projectKey, IReadOnlyList<string> dirs)
    {
        var lineages = dirs.Distinct(StringComparer.Ordinal).Select(dir => new DirLineage(dir)).ToList();
        return [.. FindOpenEverywhere(host).Where(session => session.ProjectKey != projectKey
            && lineages.Any(lineage => Holds(session, lineage)))];
    }

    /// <summary>Makes the refusal of <paramref name="what"/> while <paramref name="running"/> run.</summary>
    /// <remarks>
    /// A session whose Pen has exited runs only while shells are attached to it, and the last pen attach to exit
    /// ends it.
    /// </remarks>
    private static PenException CreateRefusal(string what, IReadOnlyList<SessionDir> running, string where)
    {
        var details = new List<string>();
        var anyOwnerless = false;
        foreach (var session in running)
        {
            if (IsOwned(session))
            {
                details.Add(session.Container);
                continue;
            }
            anyOwnerless = true;
            details.Add($"{session.Container} (its pen has exited, and shells are attached to it)");
        }
        return new($"refusing to {what} while " +
                $"{(running.Count == 1 ? "a session is" : $"{running.Count} sessions are")} running in {where}:",
            details: details, hint: DescribeExit(anyOwnerless));
    }

    /// <summary>
    /// Makes the refusal while <paramref name="sessions"/>, open sessions started in other directories, haven't ended,
    /// naming each with the directory it started in. A session is open until its end has finished, so one whose Pen
    /// has exited, or whose tree check is pending, counts.
    /// </summary>
    /// <param name="host">The host, for showing paths.</param>
    /// <param name="refusal">What to say before the reason ("refusing to sign").</param>
    /// <param name="sessions">The sessions, open.</param>
    /// <param name="where">Where they started, after "ended".</param>
    /// <param name="alsoHeld">A last detail saying what else holds the project, or null.</param>
    private static PenException CreateHoldingRefusal(
        HostEnv host, string refusal, IReadOnlyList<SessionDir> sessions, string where, string? alsoHeld = null)
    {
        var details = new List<string>();
        var anyRunning = false;
        var anyOwnerless = false;
        var anyEnding = false;
        foreach (var session in sessions)
        {
            var started = session.ReadEnv().GetValueOrDefault("PROJECT_DIR") ?? "";
            var line = $"{session.Container} in {Out.Field(host.Display(started))}";
            if (IsOwned(session))
            {
                anyRunning = true;
                details.Add(line);
            }
            else if (HasAttached(session))
            {
                anyRunning = true;
                anyOwnerless = true;
                details.Add($"{line} (its pen has exited, and shells are attached to it)");
            }
            else
            {
                anyEnding = true;
                var (state, wayOut) = DescribeEnding(host, session, started);
                details.Add($"{line} ({state}): {wayOut}");
            }
        }
        if (alsoHeld is not null)
            details.Add(alsoHeld);
        var subject = sessions.Count == 1 ? "a session hasn't" : $"{sessions.Count} sessions haven't";
        var hint = !anyEnding ? DescribeExit(anyOwnerless)
            : anyRunning ? "end them first: exit those still running, and end each of the others as its line says"
            : "end them first, as each line says";
        if (alsoHeld is not null)
            hint += "; then try again once the rest is done";
        return new($"{refusal} while {subject} ended {where}:", details: details, hint: hint);
    }

    /// <summary>
    /// Says what's left of <paramref name="session"/>, open with no pen owning it or attached to it, and how to end it:
    /// a check its end couldn't finish, copies of protected files its end kept, or, with no end yet, its containers,
    /// which may still be running.
    /// </summary>
    /// <param name="host">The host, for showing paths.</param>
    /// <param name="session">The session.</param>
    /// <param name="started">The project dir it started in, or empty if its record doesn't name one.</param>
    /// <remarks>
    /// Only a session whose end has removed its containers is ended by deleting its files: deleting those of one
    /// whose Pen has exited would leave its containers running, with no end check to come.
    /// </remarks>
    private static (string State, string WayOut) DescribeEnding(HostEnv host, SessionDir session, string started)
    {
        if (File.Exists(session.EndCheckPendingMarker))
        {
            return ("its end check couldn't finish",
                GitCheckWording.GoneProjectWayOut(session, started.Length == 0 ? null : started)
                    ?? $"run {GitCheckWording.RetryCommand} in {Out.Field(host.Display(started))} to check it again");
        }
        return session.ReadKeptForCopies() is { Count: > 0 }
            ? ("kept open for the copies of its protected files", GitCheckWording.KeptCopiesWayOut(session))
            : ("its pen has exited", GitCheckWording.ExitedWayOut(host, session));
    }

    /// <summary>Says how to end running sessions, some of whose Pens may have exited.</summary>
    private static string DescribeExit(bool anyOwnerless) => anyOwnerless
        ? "exit them and their attached shells first (or, for one you can't reach, docker rm -f <name>: " +
            "its pen then ends the session, or its last pen attach if its pen has exited)"
        : "exit them first (or, for one you can't reach, docker rm -f <name>: its pen then ends the session)";

    /// <summary>Several locks held together, released in reverse order.</summary>
    internal sealed class Locks : IDisposable
    {
        private readonly List<FileLock> _held = [];

        /// <summary>Gets the locks held, in the order they were taken.</summary>
        public IReadOnlyList<FileLock> Held => _held;

        public void Add(FileLock fileLock) => _held.Add(fileLock);

        /// <summary>Releases the locks, the last taken first.</summary>
        public void Dispose()
        {
            for (var i = _held.Count - 1; i >= 0; i--)
                _held[i].Dispose();
            _held.Clear();
        }
    }
}

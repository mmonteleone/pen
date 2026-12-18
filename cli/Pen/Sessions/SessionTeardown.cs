using Pen.Egress;
using Pen.GitProtection;
using Pen.Masking;
using Pen.Platform;
using Pen.Shared.Egress;

namespace Pen.Sessions;

/// <summary>
/// Ends a live or abandoned session: stops what could write, checks Git, stops the stack, reports what the proxy
/// blocked and deletes the session's files unless they must stay for a retry.
/// </summary>
/// <remarks>
/// <para>
/// A docker session's end checks .git in full: containers the agent starts in Docker-in-Docker can reach the git dirs
/// in the project past the git filter; so does the end of a session an older Pen started without the filter
/// (<see cref="SessionDir.NeedsFullCheck"/>). Every other session's git dirs are served by the filter, which refused
/// each hazardous write as it was made, so its end checks only the working tree, for a repo the agent made there while
/// the watcher that moves those aside wasn't running (<see cref="GitCheck.RunOnTreeAtSessionEnd"/>).
/// </para>
/// <para>
/// Either check changes things only in the directories the session pinned at its start, while each is still that
/// directory (<see cref="SessionDir.TrustedRootsFile"/>): another session's agent can move one inside its own project
/// and put a symlink in its place.
/// </para>
/// <para>
/// It never runs git itself, not even for the signing reminder: whether that's safe can depend on other sessions'
/// checks in the same repo, so the caller decides from the result.
/// </para>
/// </remarks>
internal static class SessionTeardown
{
    /// <summary>
    /// How the session-end .git check went, and whether the session's files stay for a retry because putting files
    /// back didn't finish.
    /// </summary>
    private sealed record EndCheck(SessionEndResult Result, bool KeepFiles);

    /// <summary>
    /// Ends a live or abandoned session: stops what could write, checks Git, stops the stack and cleans up.
    /// </summary>
    /// <returns>
    /// Whether the check finished (always, but for a full check, <see cref="SessionDir.NeedsFullCheck"/>), and the dir
    /// for the signing reminder.
    /// </returns>
    /// <remarks>
    /// <para>The agent container goes first (after a hangup compose may have left it running), and in a docker
    /// session dind with it, since containers inside dind can write to the project until it's gone, then the proxy.
    /// If that fails, the session's files are kept for a retry and this throws, before Git is checked. Then the Git
    /// check (a docker session's .git check, or any other's check of the working tree), then the repos the proxy's
    /// watcher moved aside, then the sandbox home's repo tripwire, then the stack, then the session's files except the
    /// proxy's event log. The report of the protected paths (<see cref="ReportProtected"/>) comes right after the Git
    /// check.</para>
    /// <para>The caller holds the session's lock and releases it after. A check that can't finish doesn't stop
    /// any of this: it warns, and where it couldn't look somewhere, it keeps the session's files and marks the check
    /// pending (<see cref="SessionDir.EndCheckPendingMarker"/>), so the next pen command checks again and no session
    /// starts meanwhile (<see cref="CheckGit"/>, <see cref="CheckTree"/>). A full check still waiting for
    /// worktree-admin.lock after <see cref="SessionPause.LockWait"/> isn't run, and is pending too.</para>
    /// <para>An end that checks again, after one that couldn't finish, doesn't repeat the sandbox home's tripwire, the
    /// repos the proxy moved aside or the blocked hosts: the end before it, whose files stayed for the check alone,
    /// said them. It reports the protected paths only where no end before it did
    /// (<see cref="SessionDir.ProtectReportedMarker"/>): one killed after it marked its check pending didn't.</para>
    /// <para>Every end marks its check running (<see cref="SessionDir.EndCheckRunningMarker"/>) before anything else,
    /// so a session start in a project that check covers refuses from before the agent's container goes until the
    /// check is over. If removing the containers fails, the marker stays with the session for the next end, which
    /// deletes it.</para>
    /// </remarks>
    /// <param name="session">The session.</param>
    /// <param name="clock">The clock the wait for worktree-admin.lock is measured on.</param>
    internal static SessionEndResult End(SessionDir session, TimeProvider clock)
    {
        var env = session.ReadEnv();
        var fullCheck = session.NeedsFullCheck;
        // An end that only checks again has said all the rest already. One whose Pen was killed mid-check left only
        // the running marker, so it says it all.
        var rerun = File.Exists(session.EndCheckPendingMarker);
        // From before the agent's container goes until the check is over, a start in a project it covers refuses.
        MarkEndCheckRunning(session);
        RemoveWriters(session, fullCheck);
        // Now that the agent, dind and the proxies are gone, and before anything runs git.
        var check = fullCheck ? CheckGit(session, env, clock) : CheckTree(session, env);
        // An end killed after it marked its check pending, before it reported them, leaves them to the next.
        if (!rerun || !File.Exists(session.ProtectReportedMarker))
            ReportProtected(session, env);
        if (!rerun)
        {
            ReportMovedAside(session);
            WarnOfHomeRepos(env);
        }
        // What the session ended up allowing and denying (pen allow may have changed it), so the blocked line doesn't
        // suggest a domain that's allowed by now, and says which hosts deny blocked.
        var egress = session.ReadEgress();
        StopStack(session, env, check.KeepFiles);
        if (!rerun)
            ReportBlocked(session, egress);
        return check.Result;
    }

    /// <summary>Removes the agent's container, in a docker session dind's and proxy-dind's, and then the proxy's.
    /// </summary>
    /// <remarks>
    /// <para>The proxy shares the agent's PID namespace, so it dies with the agent's container, but Docker may restart
    /// it meanwhile, and compose down has been seen to leave it after a restart, so it's removed by name and its
    /// absence confirmed like the others'; and so is proxy-dind, which shares dind's and binds the project.</para>
    /// <para>Any failure throws once all were tried: the session is kept for a retry, and Git isn't checked where the
    /// session's end checks it in full (<paramref name="fullCheck"/>).</para>
    /// </remarks>
    private static void RemoveWriters(SessionDir session, bool fullCheck)
    {
        var containers = new List<string> { session.Container };
        if (session.IsDocker)
            containers.AddRange([session.DindContainer, session.ProxyDindContainer]);
        var failures = new List<string>();
        foreach (var container in containers)
            RemoveWriter(container, failures);
        // While the agent's container may run, Docker may restart the proxy after any time read now.
        if (failures.Count > 0)
            ForgetProxyLastStart(session);
        else if (File.Exists(session.ProtectedFilesRecord) || session.ReadProtectsPaths())
            RecordProxyLastStart(session);
        RemoveWriter(session.ProxyContainer, failures);
        if (failures.Count > 0)
        {
            throw new PenException(failures[0], details:
            [
                .. failures.Skip(1),
                fullCheck
                    ? $"session {session.Id} is retained for retry by the next pen command here; Git has not been " +
                        "checked"
                    : $"session {session.Id} is retained for retry by the next pen command here",
            ]);
        }
    }

    /// <summary>Removes <paramref name="container"/>, adding why it couldn't to <paramref name="failures"/>.</summary>
    private static void RemoveWriter(string container, List<string> failures)
    {
        try
        {
            Docker.RemoveWriter(container);
        }
        catch (PenException error)
        {
            failures.Add(error.Message);
        }
    }

    /// <summary>
    /// Records when the session's proxy container last started (<see cref="SessionDir.ProxyLastStartFile"/>), for the
    /// report of the protected paths to tell a record its last run didn't write.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Read once the agent's container is gone, before the proxy's is removed: Docker's restart of a proxy whose PID
    /// namespace went with the agent's container fails without changing its StartedAt, so the time is its last run's,
    /// and nothing can start it again. A Pen killed during the session leaves the containers to the next pen command's
    /// end of it, which reads it the same way.
    /// </para>
    /// <para>
    /// A container that's gone already leaves what an earlier end of the session read before it removed it; one that
    /// Docker can't say anything about leaves no time, so the report says it can't tell which paths were lost.
    /// </para>
    /// </remarks>
    private static void RecordProxyLastStart(SessionDir session)
    {
        try
        {
            var inspected = Proc.Capture("docker",
                ["inspect", "--type", "container", "--format", "{{.State.StartedAt}}", session.ProxyContainer]);
            if (inspected.ExitStatus.ExitCode == 0)
                session.WriteProxyLastStart(inspected.StandardOutput.Trim());
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            // Unrecorded: the report can't tell which paths were lost.
        }
    }

    /// <summary>
    /// Deletes what an earlier end recorded of when the session's proxy last started, as this end couldn't remove the
    /// agent's container (or dind's or proxy-dind's): one still there may run, and the proxy may run again in it, so
    /// the next end can't take a record it doesn't read itself as its last run's, and the report says it can't tell.
    /// </summary>
    private static void ForgetProxyLastStart(SessionDir session)
    {
        try
        {
            File.Delete(session.ProxyLastStartFile);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Warns of what the session's protected paths went through that their mounts couldn't keep out
    /// (<see cref="ProtectReport"/>): the paths that aren't what they were, the files made, and the paths that lost
    /// their protection, or that which did can't be told; then marks them reported.
    /// </summary>
    /// <remarks>
    /// It only reads, so it adds no pending state, and runs once a session's containers are gone, after its Git
    /// check, which may have opened a project dir the agent shut. A session that protected nothing, as one an older
    /// Pen started, gets none.
    /// </remarks>
    private static void ReportProtected(SessionDir session, Dictionary<string, string> env)
    {
        ProtectReport? report = null;
        try
        {
            report = ProtectReport.Make(session, env.GetValueOrDefault("PROJECT_DIR"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Out.Warning(GitCheckWording.ProtectNotReported(error));
        }
        if (report is { IsEmpty: false })
        {
            foreach (var warning in GitCheckWording.ProtectWarnings(report))
                Out.Warning(warning);
        }
        MarkProtectReported(session);
    }

    /// <summary>Writes <see cref="SessionDir.ProtectReportedMarker"/>.</summary>
    /// <remarks>One that can't be written leaves an end that only checks again to report them a second time.
    /// </remarks>
    private static void MarkProtectReported(SessionDir session)
    {
        try
        {
            File.WriteAllText(session.ProtectReportedMarker, "");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Runs the session-end .git check of a docker session, or of one an older Pen started
    /// (<see cref="SessionDir.NeedsFullCheck"/>), in the project dir that PROJECT_DIR in <paramref name="env"/>,
    /// the env the session started with, names, and reports it.
    /// </summary>
    /// <returns>
    /// The end result (no reminder unless the check finished, moved nothing and put nothing back), and whether the
    /// session's files must stay.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The check holds worktree-admin.lock shared, so it never runs while pen worktree add or remove changes the
    /// repo's worktree entries. If that's still held after <see cref="SessionPause.LockWait"/>, the check isn't run.
    /// </para>
    /// <para>
    /// A check that couldn't look somewhere (a directory it can't enter, a file it couldn't move, the lock above) is
    /// pending: the session's files stay, with <see cref="SessionDir.EndCheckPendingMarker"/>, so the next pen command
    /// here ends it again, which checks again, and no session starts in a project it covers until a check finishes.
    /// A project dir that isn't the directory the session started in any more only warns and ends the session: the
    /// directory the agent could write is elsewhere now, and a check here would never finish. So does a git dir outside
    /// the project that isn't the one it started with any more, though the project's tree is still checked, and
    /// anything else that check couldn't finish is pending. If the session saved protected files that nothing could
    /// put back through such a directory, it keeps its files and stays open, not pending, marked so for pen ps
    /// (<see cref="SessionDir.KeptForCopiesMarker"/>), and says to end it with rm -r once the user has dealt with the
    /// copies. Repos outside the
    /// project that it reports are what it found, not where it couldn't look: they leave the check unfinished, so no
    /// reminder runs git, but a check again would only report them again, so they don't keep the session.
    /// </para>
    /// <para>
    /// Without a project dir there's nothing to check, unless the session saved protected files: then its record
    /// is damaged, so they weren't compared, and the check is pending until the user deletes the session's files, as
    /// the advice it prints says.
    /// </para>
    /// <para>
    /// It deletes <see cref="SessionDir.EndCheckRunningMarker"/> once it's over, after writing the pending marker when
    /// the check is pending, as <see cref="CheckTree"/> does. A check that finishes deletes the pending marker an
    /// earlier end left.
    /// </para>
    /// </remarks>
    private static EndCheck CheckGit(SessionDir session, Dictionary<string, string> env, TimeProvider clock)
    {
        if (env.TryGetValue("PROJECT_DIR", out var projectDir))
        {
            using var adminLock = SessionPause.WaitShared(session.RuntimeDir, clock);
            if (adminLock is null)
            {
                Out.Warning(GitCheckWording.NotCheckedWarning(projectDir, "a pen worktree add or remove in this " +
                    "repo held its lock too long"));
                return SettleFullCheck(session, new(false, null), pending: true, keepFiles: true);
            }
            var check = GitCheck.RunAtSessionEnd(projectDir, session);
            GitCheckReport.Print(projectDir, check, afterSession: true);
            var pending = check.ChecksAgain;
            // What's left in a repo outside the project leaves the check unfinished too, though it never pends: the
            // project's worktrees of that repo run it. That includes CheckOutsideRepo's findings that it couldn't
            // finish checking one or that it isn't the directory pinned any more.
            var finished = check.Failure is null && check.OutsideRepos.Count == 0;
            var isClean = finished && check.Moved.Count == 0 && check.Restored.Count == 0;
            if (check.RestoreLostWithReplacedRoots)
                Out.Note(GitCheckWording.KeptCopiesGoneAdvice(session, check.RootsReplaced));
            else if (check.RestoreIncomplete)
                Out.Note(GitCheckWording.KeptCopiesAdvice(session, check.RestoreBlocked));
            MarkKeptForCopies(session, !pending && check.RestoreLostWithReplacedRoots ? check.RootsReplaced : null);
            return SettleFullCheck(session, new(finished, isClean ? projectDir : null), pending,
                keepFiles: pending || check.RestoreIncomplete);
        }

        if (File.Exists(session.ProtectedManifest))
        {
            Out.Warning(GitCheckWording.NotCheckedWarning(session.Path, "the session's record " +
                "of its project is damaged, so its protected files weren't compared"));
            Out.Note(GitCheckWording.KeptCopiesDamagedAdvice(session));
            // No pen command can check it again without its project: it pends until the user deletes its files.
            return SettleFullCheck(session, new(false, null), pending: true, keepFiles: true, rechecks: false);
        }
        return SettleFullCheck(session, new(true, null), pending: false, keepFiles: false);
    }

    /// <summary>
    /// Settles the markers of a full check that's over: writes <see cref="SessionDir.EndCheckPendingMarker"/> and says
    /// the session stays if <paramref name="pending"/>, or deletes one an earlier end left if not, then deletes
    /// <see cref="SessionDir.EndCheckRunningMarker"/>.
    /// </summary>
    /// <remarks>
    /// <paramref name="rechecks"/> says whether the next pen command checks a pending session again, so the user is
    /// told it does: false where the session's record can't name what to check.
    /// </remarks>
    /// <returns>The end check, pending as <paramref name="pending"/> says.</returns>
    private static EndCheck SettleFullCheck(
        SessionDir session, SessionEndResult result, bool pending, bool keepFiles, bool rechecks = true)
    {
        // The running marker stands in for a pending one that couldn't be written.
        var marked = !pending || MarkEndCheckPending(session);
        if (pending && rechecks)
        {
            var outsideHooks = session.ReadServedCommonDirs().Count > 0
                ? " " + GitCheckWording.RecheckMovesOutsideHooks
                : "";
            Out.WriteLine($"session {session.Id} is retained, and the next pen command here checks Git again; no " +
                $"session starts here until that check finishes.{outsideHooks}");
        }
        // A check that finished settles a pending marker an earlier end left, even if the files stay for a retry.
        if (!pending)
            UnmarkEndCheckPending(session);
        if (marked)
            UnmarkEndCheckRunning(session);
        return new(result with { EndCheckPending = pending }, keepFiles);
    }

    /// <summary>
    /// Runs the check of the working tree alone that ends a session without Docker-in-Docker, in the project dir that
    /// PROJECT_DIR in <paramref name="env"/> names (<see cref="GitCheck.RunOnTreeAtSessionEnd"/>), and reports it.
    /// </summary>
    /// <returns>
    /// A finished check, with the project dir for the signing reminder only if it moved nothing and could look
    /// everywhere, and whether the session's files stay for the check to run again.
    /// </returns>
    /// <remarks>
    /// <para>
    /// It takes no lock and pauses nothing: it only reads the tree and renames what it finds, and the git dirs pen
    /// worktree add and remove change aren't in it.
    /// </para>
    /// <para>
    /// The git dirs were served by the git filter throughout, so a check that couldn't finish still counts as
    /// finished: Pen's own git and pen commands that run it don't refuse for it. But a repo the sandbox planted where
    /// it couldn't look (a directory it can't enter or list, a name that isn't UTF-8, a repo it couldn't move) could be
    /// taken by the next session's start for a clone of the user's and served, so the check warns, naming where, and
    /// keeps the session open (<see cref="SessionDir.EndCheckPendingMarker"/>): the next pen command here ends it
    /// again, which checks the tree again, and a session start refuses while that doesn't finish. Once the user fixes
    /// what it names, the check finishes and the session closes. A project dir that isn't the directory the session
    /// started in any more only warns: the directory the agent could write is elsewhere now, and a check here would
    /// never finish.
    /// </para>
    /// <para>
    /// It deletes <see cref="SessionDir.EndCheckRunningMarker"/> once it's over, after writing
    /// <see cref="SessionDir.EndCheckPendingMarker"/> when the check is pending, so a session start never finds
    /// neither while the check is unsettled. A check that finishes deletes the pending marker an earlier end left.
    /// </para>
    /// </remarks>
    private static EndCheck CheckTree(SessionDir session, Dictionary<string, string> env)
    {
        if (!env.TryGetValue("PROJECT_DIR", out var projectDir))
        {
            UnmarkEndCheckRunning(session);
            return new(new(CheckFinished: true, ReminderDir: null), KeepFiles: false);
        }
        var check = GitCheck.RunOnTreeAtSessionEnd(projectDir, session);
        if (check.Moved.Count > 0)
            Out.Warning(GitCheckWording.TreeWarning(projectDir, check.Moved));
        GitCheckReport.PrintModeChanges(projectDir, check);
        if (check.ProjectThroughLink)
            Out.Warning(GitCheckWording.ProjectThroughLinkWarning(projectDir));
        var pending = check.ChecksAgain;
        if (check.Failure is not null)
            Out.Warning(GitCheckWording.TreeNotCheckedWarning(projectDir, check.Failure, pending));
        // The running marker stands in for a pending one that couldn't be written.
        var marked = !pending || MarkEndCheckPending(session);
        if (pending)
        {
            Out.WriteLine($"session {session.Id} is retained, and the next pen command here checks its working " +
                "tree again");
        }
        // A check that finished settles a pending marker an earlier end left, even if the files stay for a retry.
        if (!pending)
            UnmarkEndCheckPending(session);
        if (marked)
            UnmarkEndCheckRunning(session);
        var isClean = check.Failure is null && check.Moved.Count == 0 && !check.ProjectThroughLink;
        var result = new SessionEndResult(CheckFinished: true, isClean ? projectDir : null)
        {
            EndCheckPending = pending,
        };
        return new(result, KeepFiles: pending);
    }

    /// <summary>
    /// Writes <see cref="SessionDir.EndCheckRunningMarker"/>, warning if it can't: then a session start can't be
    /// refused for it.
    /// </summary>
    private static void MarkEndCheckRunning(SessionDir session)
    {
        string? failure;
        try
        {
            File.WriteAllText(session.EndCheckRunningMarker, "");
            return;
        }
        catch (IOException error)
        {
            failure = error.Message;
        }
        catch (UnauthorizedAccessException error)
        {
            failure = error.Message;
        }
        Out.Warning($"couldn't mark session {session.Id}'s end check as running: {failure}",
            ["a session started in this project, or a folder holding it or inside it, before the check is over " +
                "isn't kept out"]);
    }

    /// <summary>Deletes <see cref="SessionDir.EndCheckRunningMarker"/>.</summary>
    /// <remarks>
    /// One that can't be deleted stays with the session: once the session's files are deleted, it goes with them;
    /// while the session stays open, the next end deletes it.
    /// </remarks>
    private static void UnmarkEndCheckRunning(SessionDir session)
    {
        try
        {
            File.Delete(session.EndCheckRunningMarker);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Deletes <see cref="SessionDir.EndCheckPendingMarker"/>, if there is one.</summary>
    /// <remarks>One that can't be deleted stays with the session until its files are deleted.</remarks>
    private static void UnmarkEndCheckPending(SessionDir session)
    {
        try
        {
            File.Delete(session.EndCheckPendingMarker);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Writes <see cref="SessionDir.EndCheckPendingMarker"/>, which words the next end's output and keeps session
    /// starts out until a check finishes.
    /// </summary>
    /// <returns>Whether it was written.</returns>
    private static bool MarkEndCheckPending(SessionDir session)
    {
        try
        {
            File.WriteAllText(session.EndCheckPendingMarker, "");
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes <see cref="SessionDir.KeptForCopiesMarker"/> listing <paramref name="replaced"/>, the dirs that kept the
    /// session's protected files from going back, or deletes one an earlier end left when null.
    /// </summary>
    /// <remarks>
    /// It only words pen ps's listing: one that can't be written shows the session as one whose Pen has exited, whose
    /// next end prints the advice again.
    /// </remarks>
    private static void MarkKeptForCopies(SessionDir session, IReadOnlyList<string>? replaced)
    {
        try
        {
            if (replaced is null)
                File.Delete(session.KeptForCopiesMarker);
            else
                session.WriteKeptForCopies(replaced);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Warns of the repos the proxy's watcher moved aside while the session ran, or couldn't, as its event log records
    /// them (<see cref="ProxyEvents.FindMovedAside"/>), if any.
    /// </summary>
    /// <remarks>The log is streamed, as <see cref="ReportBlocked"/> streams it again: it can be 32 MiB.</remarks>
    private static void ReportMovedAside(SessionDir session)
    {
        var moves = ProxyEvents.FindMovedAside(session.ReadEventLines());
        if (moves.Count > 0)
            Out.Warning(GitCheckWording.WatcherWarning(moves, session.HasRotatedEventLog()));
    }

    /// <summary>
    /// Warns of Git repos in the session's sandbox home, the PEN_HOME in <paramref name="env"/>
    /// (<see cref="HomeRepoScan"/>).
    /// </summary>
    /// <remarks>
    /// It only reads, and never runs git. A session whose record has no PEN_HOME has no home of its own to scan.
    /// Other sessions may still be writing in the home, so this is a tripwire: what it finds is left where it is, and
    /// a scan that fails only warns, so the session still ends.
    /// </remarks>
    private static void WarnOfHomeRepos(Dictionary<string, string> env)
    {
        if (env.TryGetValue("PEN_HOME", out var home) && Path.IsPathFullyQualified(home))
            HomeRepoScan.Warn(home);
    }

    /// <summary>Stops the session's stack, then deletes its files unless <paramref name="keepFiles"/>.</summary>
    /// <remarks>
    /// <para>compose down removes the stack's own volumes too (a docker session's shared /tmp and /var/tmp), and leaves
    /// the external dind volume alone. A stack that won't stop, or whose compose down can't start, keeps the files,
    /// for a retry by the next pen command.</para>
    /// <para>An open session without an env has no stack to stop: the env is written before compose.yaml, which comes
    /// before the stack starts, and is deleted only once the stack has stopped.</para>
    /// </remarks>
    private static void StopStack(SessionDir session, Dictionary<string, string> env, bool keepFiles)
    {
        if (env.Count == 0)
        {
            if (!keepFiles)
                SessionFiles.Delete(session);
            return;
        }

        string? failure;
        try
        {
            var down = new ComposeClient(session, env).Capture("down", "-t", "1", "--remove-orphans", "-v");
            failure = down.ExitStatus.ExitCode != 0 ? Docker.DescribeError(down.StandardError) : null;
        }
        catch (PenException error)
        {
            failure = error.Message;
        }
        if (failure is not null)
        {
            Out.WriteLine($"stopping session {session.Id}'s stack failed: " +
                $"{failure} (it will be retried by the next pen command here)");
        }
        else if (!keepFiles)
        {
            SessionFiles.Delete(session);
        }
    }

    /// <summary>
    /// Writes the lines about what the proxy blocked, as its event log records it, and <paramref name="egress"/>
    /// doesn't allow, if anything, with the hosts its deny covers apart (<see cref="Allowlist.FormatBlockedLines"/>).
    /// </summary>
    private static void ReportBlocked(SessionDir session, EgressPolicy egress)
    {
        var blocked = ProxyEvents.FindBlockedHosts(session.ReadEventLines());
        foreach (var line in Allowlist.FormatBlockedLines(blocked, egress))
            Out.WriteLine(line);
    }
}

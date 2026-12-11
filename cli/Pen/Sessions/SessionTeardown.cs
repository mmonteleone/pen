using Pen.Egress;
using Pen.GitProtection;
using Pen.Platform;
using Pen.Shared.Egress;

namespace Pen.Sessions;

/// <summary>
/// Ends a live or abandoned session: stops what could write, checks .git, stops the stack, reports what the proxy
/// blocked and deletes the session's files unless they must stay for a retry.
/// </summary>
/// <remarks>
/// It never runs git itself, not even for the signing reminder: whether that's safe can depend on other sessions'
/// checks in the same repo, so the caller decides from the result.
/// </remarks>
internal static class SessionTeardown
{
    /// <summary>
    /// How the session-end .git check went, and whether the session's files stay for a retry because putting files
    /// back didn't finish.
    /// </summary>
    private sealed record EndCheck(SessionEndResult Result, bool KeepFiles);

    /// <summary>
    /// Ends a live or abandoned session: stops what could write, checks .git, stops the stack and cleans up.
    /// </summary>
    /// <returns>Whether the check finished, and the dir for the signing reminder.</returns>
    /// <remarks>
    /// <para>The agent container goes first (after a hangup compose may have left it running), and in a docker
    /// session dind with it, since containers inside dind can write to the project until it's gone. If that fails,
    /// the session's files are kept for a retry and this throws, before Git is checked. Then the .git check, then
    /// the sandbox home's repo tripwire, then the stack, then the session's files except the proxy's event log.</para>
    /// <para>The caller holds the session's lock and releases it after. A check that can't finish doesn't stop
    /// any of this: it warns, and the session ends. A check still waiting for worktree-admin.lock after
    /// <see cref="SessionPause.LockWait"/> isn't run: it warns, and the session's files stay for the next pen command
    /// to end it, as when its stack won't stop.</para>
    /// </remarks>
    /// <param name="session">The session.</param>
    /// <param name="clock">The clock the wait for worktree-admin.lock is measured on.</param>
    internal static SessionEndResult End(SessionDir session, TimeProvider clock)
    {
        var env = session.ReadEnv();
        RemoveWriters(session);
        // The .git check, now that the agent is gone and before anything runs git.
        var check = CheckGit(session, env, clock);
        WarnOfHomeRepos(env);
        // What the session ended up allowing and denying (pen allow may have changed it), so the blocked line doesn't
        // suggest a domain that's allowed by now, and says which hosts deny blocked.
        var egress = session.ReadEgress();
        StopStack(session, env, check.KeepFiles);
        ReportBlocked(session, egress);
        return check.Result;
    }

    /// <summary>Removes the agent's container, in a docker session dind's and proxy-dind's, and then the proxy's.
    /// </summary>
    /// <remarks>
    /// <para>The proxy shares the agent's PID namespace, so it dies with the agent's container, but Docker may restart
    /// it meanwhile, and compose down has been seen to leave it after a restart, so it's removed by name and its
    /// absence confirmed like the others'; and so is proxy-dind, which shares dind's and binds the project.</para>
    /// <para>Any failure throws once all were tried: the session is kept for a retry, and Git isn't checked.</para>
    /// </remarks>
    private static void RemoveWriters(SessionDir session)
    {
        var containers = new List<string> { session.Container };
        if (File.Exists(session.DockerMarker))
            containers.AddRange([session.DindContainer, session.ProxyDindContainer]);
        containers.Add(session.ProxyContainer);
        var failures = new List<string>();
        foreach (var container in containers)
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
        if (failures.Count > 0)
        {
            throw new PenException(failures[0], details:
            [
                .. failures.Skip(1),
                $"session {session.Id} is retained for retry by the next pen command here; Git has not been checked",
            ]);
        }
    }

    /// <summary>
    /// Runs the session-end .git check in the project dir that PROJECT_DIR in <paramref name="env"/>, the env the
    /// session started with, names, and reports it.
    /// </summary>
    /// <returns>
    /// The end result (no reminder unless the check finished, moved nothing and put nothing back), and whether the
    /// session's files must stay.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The check holds worktree-admin.lock shared, so it never runs while pen worktree add or remove changes the
    /// repo's worktree entries. If that's still held after <see cref="SessionPause.LockWait"/>, the check isn't run
    /// and the session's files stay, so the next pen command here ends it.
    /// </para>
    /// <para>
    /// Without a project dir there's nothing to check, unless the session saved protected files: then its record
    /// is damaged, so they weren't compared, and its files stay.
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
                Out.WriteLine($"session {session.Id} is retained, and the next pen command here checks Git");
                return new(new(false, null), KeepFiles: true);
            }
            var check = GitCheck.RunAtSessionEnd(projectDir, session);
            GitCheckReport.Print(projectDir, check, afterSession: true);
            // What's left in a repo outside the project leaves the check unfinished too: the project's worktrees of
            // that repo run it.
            var finished = check.Failure is null && check.OutsideRepos.Count == 0;
            var isClean = finished && check.Moved.Count == 0 && check.Restored.Count == 0;
            var result = new SessionEndResult(finished, isClean ? projectDir : null);
            if (check.RestoreIncomplete)
                Out.Note(GitCheckWording.KeptCopiesAdvice(session, check.RestoreBlocked));
            return new(result, check.RestoreIncomplete);
        }

        if (File.Exists(session.ProtectedManifest))
        {
            Out.Warning(GitCheckWording.NotCheckedWarning(session.Path, "the session's record " +
                "of its project is damaged, so its protected files weren't compared"));
            Out.Note(GitCheckWording.KeptCopiesAdvice(session, null));
            return new(new(false, null), KeepFiles: true);
        }
        return new(new(true, null), KeepFiles: false);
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

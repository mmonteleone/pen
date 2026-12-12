using Pen.CommandLine;
using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;
using Pen.Signing;

namespace Pen.Commands;

/// <summary>
/// Runs pen worktree add: makes a linked worktree of the repo with host Git, while the repo's docker sessions are
/// paused.
/// </summary>
/// <remarks>
/// <para>
/// Containers a running docker session's agent starts in Docker-in-Docker can write the repo's .git past the git
/// filter, and a checkout reads it, so the order matters: the path is checked, then project.lock is taken shared (so
/// pen clean can't run), dead sessions are ended, worktree-admin.lock is taken exclusive, and before anything is paused
/// it refuses while a docker session of another project serves the repo, which it can't pause
/// (<see cref="SessionRegistry.RefuseWorktreeAdminWhileServed"/>); then every open docker session is paused with its
/// protected files checked (<see cref="PausedRepo"/>), the common git dir is checked
/// (<see cref="GitCheck.RunOnCommonGitDir"/>) if any was, and the path is checked again, as it may have been taken
/// meanwhile. Other sessions aren't paused: their agents reach .git only through the filter. Only then does Git run,
/// through <see cref="HostGit"/> with every filter driver off (<see cref="HostGit.WithoutFilters"/>), as every hook is
/// in every HostGit call:
/// <c>git worktree add --no-checkout</c> from the main checkout, then <c>git reset --hard</c> in the new worktree,
/// which is the checkout git worktree add runs itself.
/// The vouching record for Git's config.worktree is written before the sessions are unpaused, while nothing else can
/// write the new entry.
/// </para>
/// <para>
/// It doesn't read the user or project config, so it works with either broken.
/// </para>
/// </remarks>
internal sealed class WorktreeAddCommand(HostEnv host, Project project, string startDir, TimeProvider clock)
{
    private const string Refusal = "refusing to add the worktree";

    /// <summary>Gets extra environment for every Git call, or null for none: tests give Git their own config.</summary>
    internal IReadOnlyDictionary<string, string>? GitEnv { get; init; }

    /// <summary>Gets what tests run once the sessions are paused, to change things as a concurrent run would.</summary>
    internal Action? AfterPaused { get; init; }

    /// <summary>Makes the worktree <paramref name="request"/> asks for, and says where it is.</summary>
    /// <returns>0 once it's made; failures throw.</returns>
    /// <exception cref="PenException">
    /// It's refused, with nothing made; or Git failed, saying whether a half-made worktree is left and how to remove
    /// it.
    /// </exception>
    public int Run(WorktreeAddInvocation request)
    {
        var common = RequireRepo();
        var path = NewWorktreePath.Check(request.Path, startDir, host, SandboxTrees.Find(host));
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var runtimeDir = host.GetRuntimeDir(project.Key);
        using var projectLock = SessionRegistry.TakeForWorktreeAdmin(runtimeDir, Refusal);
        Finished finished;
        using (var paused = PausedRepo.Pause(project, runtimeDir, clock, Refusal,
            () => SessionRegistry.RefuseWorktreeAdminWhileServed(host, project, Refusal)))
        {
            AfterPaused?.Invoke();
            CheckCommonGitDir(common, paused.Sessions.Count > 0);
            CheckPathAgain(path, request);
            Add(path, request);
            finished = Finish(path, common, runtimeDir, paused.Sessions.Count > 0);
        }
        Report(path, finished);
        return 0;
    }

    /// <summary>What finishing the new worktree turned off and couldn't vouch for.</summary>
    /// <param name="FilterDrivers">The filter drivers that were off for the checkout.</param>
    /// <param name="NotVouched">
    /// Why the config.worktree Git copied isn't vouched for, while docker sessions whose ends would quarantine it run;
    /// or null.
    /// </param>
    private sealed record Finished(IReadOnlyList<string> FilterDrivers, string? NotVouched);

    /// <summary>
    /// Checks the path again, now the sessions are paused: until then another pen worktree add to it, or a session
    /// started in a directory enclosing it, could have taken it.
    /// </summary>
    /// <exception cref="PenException">The path is refused now, or resolves to somewhere else.</exception>
    private void CheckPathAgain(string path, WorktreeAddInvocation request)
    {
        const string Changed = "this changed after pen first checked it, while it paused the sessions";
        string again;
        try
        {
            again = NewWorktreePath.Check(request.Path, startDir, host, SandboxTrees.Find(host));
        }
        catch (PenException exception)
        {
            throw exception.WithHeadline($"{exception.Message} ({Changed})");
        }
        if (again != path)
        {
            throw new PenException($"refusing to add the worktree {Out.Field(path)}: it now resolves to " +
                $"{Out.Field(again)} ({Changed})");
        }
    }

    /// <summary>Requires a repo with a main checkout, and gets its common git dir.</summary>
    private string RequireRepo()
    {
        var common = WorktreeListCommand.RequireRepo(project);
        if (!RepoGuard.IsMainCheckoutGitDir(common))
        {
            throw new PenException($"{Out.Field(common)} isn't a main checkout's git dir " +
                "(core.bare is set), which pen doesn't support");
        }
        return common;
    }

    /// <summary>
    /// Refuses unless worktrees/ in the common git dir is missing or a real directory, and, while docker sessions are
    /// paused (<paramref name="dockerSessions"/>), runs the session-end check of the common git dir, reports what it
    /// found, and refuses unless it found nothing to move.
    /// </summary>
    /// <exception cref="PenException">It moved something, couldn't finish, or worktrees/ is anything else.</exception>
    private void CheckCommonGitDir(string common, bool dockerSessions)
    {
        if (dockerSessions)
        {
            var check = GitCheck.RunOnCommonGitDir(project.RepoDir, common);
            GitCheckReport.Print(project.RepoDir, check, afterSession: false);
            if (check.Moved.Count > 0 || check.Failure is not null)
                throw new PenException($"{Refusal}: deal with the files above first");
        }
        // The check doesn't flag a symlink there, which would make Git write the new entry somewhere else.
        var worktrees = Path.Combine(common, "worktrees");
        var status = Native.Stat(worktrees, follow: false, out var missing);
        if (status is null ? !missing : !status.Value.IsDirectory)
        {
            throw new PenException($"{Refusal}: {Out.Field(worktrees)} isn't a directory (a symlink, say) or " +
                "can't be looked up", hint: "inspect it, then try again");
        }
    }

    /// <summary>
    /// Runs <c>git worktree add --no-checkout</c> from the main checkout, with every filter driver its config names
    /// off.
    /// </summary>
    /// <exception cref="PenException">Git failed; the message says whether it left the path behind.</exception>
    /// <remarks>
    /// --no-track goes only with -b: Git refuses it when no branch is created. branch.autoSetupMerge=false
    /// (<see cref="HostGit.CheckoutSettings"/>) keeps a branch Git makes from a remote one untracked either way, so
    /// .git/config isn't changed, which would make every running session's end put it back and report it.
    /// </remarks>
    private void Add(string path, WorktreeAddInvocation request)
    {
        var git = new HostGit(project.RepoDir, [], GitEnv);
        List<string> args = ["worktree", "add", "--no-checkout"];
        if (request.Branch is { } branch)
            args.AddRange(["--no-track", "-b", branch]);
        else if (request.Detach)
            args.Add("--detach");
        args.AddRange(["--end-of-options", path]);
        if (request.CommitIsh is { } commitIsh)
            args.Add(commitIsh);
        var result = git.WithoutFilters(git.FindFilterDrivers()).Run(args);
        if (result.Ok)
            return;
        var details = FormatGitError(result.Stderr);
        if (!PathChecks.ExistsOrIsLink(path))
            throw new PenException("git worktree add failed:", details: details);
        throw new PenException("git worktree add failed:", details: [.. details, DescribeHalfMade(path)],
            hint: DescribeRemoval(path));
    }

    /// <summary>
    /// Checks the entry Git made, checks the worktree out and writes the vouching record, saying how to remove the
    /// worktree if any of that fails.
    /// </summary>
    /// <param name="path">The new worktree.</param>
    /// <param name="common">The common git dir.</param>
    /// <param name="runtimeDir">The project's runtime dir, which holds the vouching records.</param>
    /// <param name="dockerSessions">Whether docker sessions are paused, whose ends go by the vouching record.</param>
    /// <exception cref="PenException">A step failed, leaving a half-made worktree.</exception>
    private Finished Finish(string path, string common, string runtimeDir, bool dockerSessions)
    {
        try
        {
            var entry = RequireEntry(path, common);
            var drivers = CheckOut(path);
            var notVouched = new WorktreeRecords(runtimeDir).Write(entry, path, clock.GetUtcNow());
            return new(drivers, dockerSessions ? notVouched : null);
        }
        catch (Exception exception) when (exception is PenException or IOException or UnauthorizedAccessException)
        {
            // What the step said comes first, its own hint among the details; the hint is how to remove what's left.
            List<string> details = [];
            if (exception is PenException { Details: var stepDetails, Hint: var stepHint })
            {
                details.AddRange(stepDetails ?? []);
                if (stepHint is not null)
                    details.Add(stepHint);
            }
            details.Add(DescribeHalfMade(path));
            var headline = exception is PenException ? exception.Message : Out.Describe(exception);
            throw new PenException(headline, details: details, hint: DescribeRemoval(path));
        }
    }

    /// <summary>
    /// Reads the new worktree's entry from its .git file, requiring a valid worktree of this repo whose entry is
    /// directly in &lt;common&gt;/worktrees.
    /// </summary>
    /// <returns>The entry's path.</returns>
    /// <exception cref="PenException">It's anything else.</exception>
    internal static string RequireEntry(string path, string common)
    {
        var gitFile = Path.Combine(path, ".git");
        var entry = RepoScan.ResolveWorktree(gitFile) == common ? RepoScan.ReadWorktreeEntry(gitFile) : null;
        if (entry is null || Path.GetDirectoryName(entry) != Path.Combine(common, "worktrees")
            || Native.Stat(entry, follow: false) is not { IsDirectory: true })
        {
            throw new PenException($"{Out.Field(gitFile)} isn't the .git file of a worktree of this repo whose " +
                $"entry is in {Out.Field(Path.Combine(common, "worktrees"))}, as git worktree add makes one");
        }
        return entry;
    }

    /// <summary>
    /// Checks the new worktree out with <c>git reset --hard --no-recurse-submodules</c>, with every filter driver its
    /// own config names off.
    /// </summary>
    /// <returns>The filter drivers that were off.</returns>
    /// <exception cref="PenException">Git failed.</exception>
    /// <remarks>
    /// The drivers are looked up in the new worktree, since that's the config the checkout reads: its config.worktree
    /// and includeIf "onbranch:" for its branch.
    /// </remarks>
    private IReadOnlyList<string> CheckOut(string path)
    {
        var git = new HostGit(path, [], GitEnv);
        var drivers = git.FindFilterDrivers();
        var result = git.WithoutFilters(drivers).Run("reset", "--hard", "--no-recurse-submodules");
        if (result.Ok)
            return drivers;
        List<string> details = [.. FormatGitError(result.Stderr)];
        if (result.Stderr.Contains("promisor remote", StringComparison.Ordinal)
            || result.Stderr.Contains("lazy fetching disabled", StringComparison.Ordinal))
        {
            details.Add("this is a partial (blobless) clone that lacks objects the checkout needs, and pen's Git " +
                "never fetches on the host (GIT_NO_LAZY_FETCH), since a promisor remote's settings could run a " +
                "program: fetch them between sessions, or use git worktree add between sessions");
        }
        throw new PenException("checking it out failed (git reset --hard):", details: details);
    }

    /// <summary>Says what was made and how to start there, and what was off for its checkout.</summary>
    private static void Report(string path, Finished finished)
    {
        if (finished.FilterDrivers.Count > 0)
        {
            var drivers = string.Join(", ", finished.FilterDrivers.Select(Out.Field));
            Out.WriteLine($"filters were off for the checkout ({drivers}), so the files they'd convert are as " +
                "committed: LFS files are pointers, so run git lfs pull in a session there if you need them");
        }
        if (finished.NotVouched is { } why)
        {
            Out.WriteLine($"the config.worktree Git copied into the new worktree's entry isn't vouched for ({why}), " +
                "so the end of each docker session running now quarantines it");
        }
        Out.WriteLine($"created the worktree {Out.Field(path)}; to start a session there: " +
            $"cd {Shell.Quote(path)} && pen claude");
    }

    /// <summary>Says that a half-made worktree is left at <paramref name="path"/>.</summary>
    private static string DescribeHalfMade(string path) => $"a half-made worktree is left at {Out.Field(path)}";

    /// <summary>Says how to remove the half-made worktree at <paramref name="path"/>.</summary>
    private static string DescribeRemoval(string path) =>
        $"remove it with pen worktree remove --force {Shell.Quote(path)}";

    /// <summary>Formats Git's error output as lines, each escaped: it can name refs and files an agent made.</summary>
    internal static IReadOnlyList<string> FormatGitError(string stderr) =>
        [.. stderr.Trim().Split('\n').Select(line => Out.Field(line.TrimEnd('\r')))];
}

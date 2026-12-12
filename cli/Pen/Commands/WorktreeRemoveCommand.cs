using Pen.CommandLine;
using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;
using Pen.Signing;
using Pen.Trust;

namespace Pen.Commands;

/// <summary>
/// Runs pen worktree remove: removes a linked worktree of the repo with host Git, while the repo's docker sessions are
/// paused, then what Pen kept for it.
/// </summary>
/// <remarks>
/// <para>
/// The worktree is found and checked first (<see cref="WorktreeToRemove"/>): a linked worktree of this repo, never the
/// main checkout, with no other checkout of the repo or directory a sandbox writes inside it, and not inside a
/// directory another repo's sandbox writes. Then the order matters: project.lock is taken shared (so pen clean can't
/// run) and the worktree's own lock exclusive (so no session runs there or starts, nor one that would serve it), dead
/// sessions are ended, worktree-admin.lock is taken exclusive, and before anything is paused it refuses while a docker
/// session of another project serves the repo (<see cref="SessionRegistry.RefuseWorktreeAdminWhileServed"/>); then
/// every open docker session is paused with its protected files checked (<see cref="PausedRepo"/>), the worktree is
/// checked again, as an agent may have changed its entry meanwhile, and, if any docker session was paused,
/// so is its .git with the session-end check (<see cref="GitCheck.RunWithoutSession"/>): containers a docker session's
/// agent starts in Docker-in-Docker can write it past the git filter. Other sessions aren't paused, as their agents
/// reach the repo's git dirs only through the filter. Only then does Git run: <c>git worktree remove</c> from the main
/// checkout, through <see cref="HostGit"/> with every filter driver and hook off that the config of the main
/// checkout or of the worktree names, since Git's git status runs in the worktree.
/// </para>
/// <para>
/// Git still removes the entry when it can't delete the whole tree (an agent made a directory read-only, say). What's
/// left is then removed with <see cref="TreeRemover"/> before the sessions are unpaused: a session in a checkout that
/// holds the worktree could write there otherwise. Its vouching record goes then too, as Git reuses a freed entry's
/// name for the next worktree added. The worktree's Docker-in-Docker volume and approvals go once the docker sessions
/// are running again. Lock files stay, and so does the branch. Pen never runs <c>git worktree prune</c>, which acts on
/// every entry, those of worktrees on unmounted drives included.
/// </para>
/// <para>
/// It doesn't read the user or project config, so it works with either broken.
/// </para>
/// </remarks>
internal sealed class WorktreeRemoveCommand(HostEnv host, Project project, string startDir, TimeProvider clock)
{
    private const string Refusal = "refusing to remove the worktree";

    /// <summary>The setting that has Git look the worktree up by the bytes of the path Pen passes.</summary>
    private static readonly IReadOnlyList<string> ExactPaths = ["-c", "core.precomposeunicode=false"];

    /// <summary>Gets extra environment for every Git call, or null for none: tests give Git their own config.</summary>
    internal IReadOnlyDictionary<string, string>? GitEnv { get; init; }

    /// <summary>Gets what tests run once the sessions are paused, to change things as a concurrent run would.</summary>
    internal Action? AfterPaused { get; init; }

    /// <summary>Removes the worktree <paramref name="request"/> names, and says what became of it.</summary>
    /// <returns>0 once it's all gone; 1 when Git removed the worktree but some of it is left, as reported.</returns>
    /// <exception cref="PenException">It's refused, or Git failed and the worktree is still one.</exception>
    public int Run(WorktreeRemoveInvocation request)
    {
        var common = RequireRepo();
        var worktree = Check(request.Path);
        var shellInside = Native.RealPath(startDir) is { } start && PathChecks.IsInside(worktree.Dir, start);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        var runtimeDir = host.GetRuntimeDir(project.Key);
        using var locks = SessionRegistry.TakeForWorktreeRemove(host, runtimeDir, project.Key, worktree.Dir);
        string branch;
        Removal removal;
        string? recordLeft;
        using (var paused = PausedRepo.Pause(project, runtimeDir, clock, Refusal,
            () => SessionRegistry.RefuseWorktreeAdminWhileServed(host, project, Refusal)))
        {
            AfterPaused?.Invoke();
            CheckAgain(worktree, request.Path);
            if (paused.Sessions.Count > 0)
                CheckGitDir(worktree, common);
            branch = WorktreeListing.ReadHead(Path.Combine(worktree.Entry, "HEAD"));
            removal = Remove(worktree, request.Force);
            // Git reuses a freed entry's name: once the sessions run, a pen worktree add could make a new record there.
            recordLeft = DeleteKept(new WorktreeRecords(runtimeDir).GetFile(worktree.Entry));
        }
        List<string> left = [];
        if (recordLeft is not null)
            left.Add(recordLeft);
        left.AddRange(CleanUp(worktree, runtimeDir));
        return Report(worktree, branch, removal, left, shellInside);
    }

    /// <summary>What Git and Pen did to the worktree's tree.</summary>
    /// <param name="GitError">
    /// What Git said, a line at a time, if it failed, though it removed the entry; null if it succeeded.
    /// </param>
    /// <param name="LeftByGit">Whether Git left part of the tree, which Pen then removed or tried to.</param>
    /// <param name="Failures">What Pen couldn't remove of what Git left.</param>
    /// <param name="NotRemoved">Why Pen didn't try to remove what Git left, or null.</param>
    private sealed record Removal(
        IReadOnlyList<string>? GitError,
        bool LeftByGit,
        IReadOnlyList<TreeRemovalFailure> Failures,
        string? NotRemoved);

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
    /// Finds the worktree <paramref name="given"/> names and checks it may be removed: what's inside it, and what
    /// holds it.
    /// </summary>
    /// <exception cref="PenException">It's refused.</exception>
    private WorktreeToRemove Check(string given)
    {
        var worktree = WorktreeToRemove.Find(given, startDir, host, project);
        worktree.RequireNothingInside(project, SandboxTrees.Find(host));
        worktree.RequireOutsideOtherSandboxes(SandboxTrees.FindOthers(host, project.Key));
        return worktree;
    }

    /// <summary>
    /// Checks the worktree again, now the sessions are paused: until then an agent could write its entry, if the
    /// worktree was made after its session started, and a session could start in a directory inside it.
    /// </summary>
    /// <exception cref="PenException">It's refused now, or it's another worktree or entry than before.</exception>
    private void CheckAgain(WorktreeToRemove worktree, string given)
    {
        const string Changed = "this changed after pen first checked it, while it paused the sessions";
        WorktreeToRemove again;
        try
        {
            again = Check(given);
        }
        catch (PenException exception)
        {
            throw exception.WithHeadline($"{exception.Message} ({Changed})");
        }
        if (again != worktree)
        {
            throw new PenException($"refusing to remove the worktree {Out.Field(worktree.Dir)}: it's now " +
                $"{Out.Field(again.Dir)}, with the entry {Out.Field(again.Entry)} ({Changed})");
        }
    }

    /// <summary>
    /// Runs the session-end check of the worktree, its .git included, reports what it found, and refuses unless it
    /// found nothing to move: while docker sessions are paused, whose containers in Docker-in-Docker could have written
    /// it past the git filter.
    /// </summary>
    /// <exception cref="PenException">It moved something or couldn't finish.</exception>
    /// <remarks>
    /// For a worktree that's gone, Git only deletes its entry, from the main checkout, so the repo's common git dir
    /// is checked as pen worktree add checks it.
    /// </remarks>
    private void CheckGitDir(WorktreeToRemove worktree, string common)
    {
        var dir = worktree.IsGone ? project.RepoDir : worktree.Dir;
        var check = worktree.IsGone
            ? GitCheck.RunOnCommonGitDir(project.RepoDir, common)
            : GitCheck.RunWithoutSession(worktree.Dir, startedWithGit: true, common, modulesAtStart: null,
                NestedExports.ChooseIn(worktree.Dir, gitDir: null));
        GitCheckReport.Print(dir, check, afterSession: false);
        if (check.Moved.Count > 0 || check.Failure is not null)
            throw new PenException($"{Refusal}: deal with the files above first");
    }

    /// <summary>
    /// Runs <c>git worktree remove</c>, and removes with <see cref="TreeRemover"/> what Git leaves of the tree once it
    /// has removed the entry.
    /// </summary>
    /// <exception cref="PenException">Git failed and left the entry, so it's still a worktree.</exception>
    private Removal Remove(WorktreeToRemove worktree, bool force)
    {
        List<string> args = ["worktree", "remove"];
        if (force)
            args.Add("--force");
        args.AddRange(["--end-of-options", worktree.Dir]);
        var result = CreateGit(worktree).Run(args);
        var gitError = result.Ok ? null : WorktreeAddCommand.FormatGitError(result.Stderr);
        if (PathChecks.ExistsOrIsLink(worktree.Entry))
            throw CreateFailure(worktree, gitError);
        if (worktree.IsGone || !PathChecks.ExistsOrIsLink(worktree.Dir))
            return new(gitError, LeftByGit: false, [], NotRemoved: null);
        try
        {
            // Only ever the validated worktree, from inside its own parent.
            var failures = TreeRemover.Remove(worktree.Dir, Paths.GetParent(worktree.Dir), host.Home);
            return new(gitError, LeftByGit: true, failures, NotRemoved: null);
        }
        catch (ArgumentException refused)
        {
            return new(gitError, LeftByGit: true, [], TreeRemover.DescribeRefusal(refused));
        }
    }

    /// <summary>
    /// Creates the HostGit for <c>git worktree remove</c>, run from the main checkout with every filter driver and
    /// hook named in the config of the main checkout or of the worktree off, with core.precomposeunicode off, and with
    /// LC_ALL=C.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without --force, Git checks the worktree with a git status run there, which reads that worktree's own config
    /// (its config.worktree, includeIf conditions) and may convert files with a filter driver or update the index,
    /// running post-index-change. Each HostGit call lists the hooks only of the dir it runs in.
    /// </para>
    /// <para>
    /// On macOS, with core.precomposeunicode on (as git init sets it there), Git converts its arguments to
    /// normalization form C before it looks the worktree up, so the path Pen checked would reach the lookup as another
    /// text, which another entry's gitdir could end with. Off, Git compares the bytes Pen passes. As a -c setting it
    /// reaches the git status Git runs too, through GIT_CONFIG_PARAMETERS.
    /// </para>
    /// <para>
    /// With core.ignorecase on (as git init sets it on macOS), Git compares paths with strcasecmp, which in a UTF-8
    /// locale on macOS folds bytes as Latin-1 too, so a gitdir with bytes that aren't UTF-8 could match the path Pen
    /// passes. With LC_ALL=C it folds ASCII letters only, as Pen does at least. The git status Git runs inherits it.
    /// The listings of hooks and filter drivers run with it too, so they read the config as the calls do.
    /// </para>
    /// </remarks>
    internal HostGit CreateGit(WorktreeToRemove worktree)
    {
        var env = new Dictionary<string, string>(GitEnv ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            ["LC_ALL"] = "C",
        };
        var git = new HostGit(project.RepoDir, [], env);
        var inMain = git.FindFilterDrivers();
        if (worktree.IsGone)
            return git.WithoutFilters(inMain).WithConfig(ExactPaths);
        var inWorktree = new HostGit(worktree.Dir, [], env).FindPrograms();
        IReadOnlyList<string> drivers =
            [.. inMain, .. inWorktree.FilterDrivers.Except(inMain, StringComparer.Ordinal)];
        return git.WithoutFilters(drivers).WithHooksOff(inWorktree.Hooks).WithConfig(ExactPaths);
    }

    /// <summary>Says why Git didn't remove the worktree, and what it left if it deleted part of it.</summary>
    private static PenException CreateFailure(WorktreeToRemove worktree, IReadOnlyList<string>? gitError)
    {
        var headline = gitError is null
            ? $"git worktree remove succeeded, but the entry {Out.Field(worktree.Entry)} is still there"
            : "git worktree remove failed:";
        var details = gitError ?? [];
        if (worktree.IsGone || PathChecks.ExistsOrIsLink(Path.Combine(worktree.Dir, ".git")))
            return new(headline, details: details);
        return new(headline,
            details:
            [
                .. details,
                $"Git deleted part of {Out.Field(worktree.Dir)}, its .git file included, but not the entry " +
                    Out.Field(worktree.Entry),
            ],
            hint: "look at what's left, then run git worktree prune once every session in the repo has ended");
    }

    /// <summary>
    /// Removes what Pen kept for the worktree, once the sessions run again: its Docker-in-Docker volume and its
    /// approvals.
    /// </summary>
    /// <param name="worktree">The worktree removed.</param>
    /// <param name="runtimeDir">The project's runtime dir.</param>
    /// <returns>What couldn't be removed, each with what to do; the volume removed is said at once.</returns>
    /// <remarks>
    /// Their names come from the worktree's real path, as sessions there had it (<see cref="Project.Dir"/>), so the
    /// volume is found by <see cref="SessionRunner.GetDindVolumeName"/> for the project in that dir. Lock files stay:
    /// another Pen may be waiting on one.
    /// </remarks>
    private List<string> CleanUp(WorktreeToRemove worktree, string runtimeDir)
    {
        List<string> left = [];
        var volume = SessionRunner.GetDindVolumeName(project with { Dir = worktree.Dir });
        try
        {
            if (Docker.RemoveVolumeIfPresent(volume))
                Out.WriteLine($"removed its Docker-in-Docker volume {volume}");
        }
        catch (PenException exception)
        {
            left.Add($"its Docker-in-Docker volume {volume}, if it has one ({exception.Message}): once nothing " +
                $"uses it, docker volume rm {volume}");
        }
        if (DeleteKept(TrustStore.GetPath(runtimeDir, worktree.Dir)) is { } approvalsLeft)
            left.Add(approvalsLeft);
        return left;
    }

    /// <summary>Deletes <paramref name="file"/>, one of Pen's records of the worktree, if it's there.</summary>
    /// <param name="file">The record.</param>
    /// <returns>The file, with what to do, if it couldn't be deleted; null if it's gone or wasn't there.</returns>
    private string? DeleteKept(string file)
    {
        try
        {
            if (PathChecks.ExistsOrIsLink(file))
                File.Delete(file);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"{Out.Field(host.Display(file))} ({Out.Describe(exception)}): delete it";
        }
    }

    /// <summary>Says what was removed and what's left.</summary>
    /// <returns>0 if nothing is left, otherwise 1.</returns>
    private static int Report(
        WorktreeToRemove worktree, string branch, Removal removal, List<string> left, bool shellInside)
    {
        var dir = Out.Field(worktree.Dir);
        if (removal.GitError is { } gitError)
            Out.Warning("git worktree remove failed, though it removed the worktree's entry:", gitError);
        if (removal.NotRemoved is { } why)
        {
            Out.Error($"pen didn't remove what Git left of {dir}: {why}",
                hint: "Look at what's left, then remove it yourself");
        }
        else if (removal.Failures.Count > 0)
        {
            Out.Error($"pen couldn't remove all of what Git left of {dir}:",
                [.. removal.Failures.Select(failure => $"{Out.Field(failure.Path)}: {Out.Describe(failure.Error)}")]);
        }
        else if (removal.LeftByGit)
        {
            Out.WriteLine($"removed what Git left of {dir}");
        }

        var whole = removal.NotRemoved is null && removal.Failures.Count == 0;
        var kept = branch is WorktreeListing.Detached or WorktreeListing.UnknownHead
            ? ""
            : $"; its branch {Out.Field(branch)} is kept";
        if (worktree.IsGone)
            Out.WriteLine($"removed the entry of the worktree {dir}, whose directory was already gone{kept}");
        else if (whole)
            Out.WriteLine($"removed the worktree {dir}{kept}");
        else
            Out.WriteLine($"{dir} is no longer a worktree, but part of it is left, as above{kept}");
        foreach (var item in left)
            Out.Error($"couldn't remove what pen kept for it: {item}");
        if (shellInside && !worktree.IsGone)
            Out.WriteLine($"your shell was in {dir}: cd out of it");
        return whole && left.Count == 0 ? 0 : 1;
    }
}

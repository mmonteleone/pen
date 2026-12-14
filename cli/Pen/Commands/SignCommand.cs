using System.Diagnostics;
using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;
using Pen.Signing;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>Runs pen sign: re-creates the branch's unpushed commits on the host with the same trees, signed.</summary>
/// <remarks>
/// It never reads the project's .pen/config.toml. The order matters: the locks (project.lock shared, so pen clean can't
/// run, and this dir's worktree lock exclusive, so no session runs here), then finishing dead sessions (refusing while
/// one recovery skipped still runs here), then worktree-admin.lock shared (so pen worktree add or remove isn't changing
/// the repo's worktree entries meanwhile), then the session-end check of <c>.git</c>, and only then any host git, all
/// of it through <see cref="HostGit"/>'s overrides. It refuses while a session runs in its dir or a folder holding it,
/// Docker-in-Docker or not: that session's agent works on the branch being signed.
/// </remarks>
internal sealed class SignCommand(HostEnv host, Project project, TimeProvider clock)
{
    /// <summary>Checks the repo, signs the checked-out branch's commits after the base, and says how it went.</summary>
    /// <param name="baseArg">The base named on the command line, or null for the upstream or origin/HEAD.</param>
    /// <returns>0 once signed or when there's nothing to sign; failures throw.</returns>
    /// <exception cref="PenException">
    /// It isn't a repo, it's locked, the repo fails its check, or signing fails; nothing was changed.
    /// </exception>
    public int Run(string? baseArg)
    {
        if (!project.IsRepo)
            throw new PenException($"{Out.Field(project.Dir)} isn't a git repo");
        ProjectRuntime.EnsureRuntimeDir(host, project);
        using var locks = SessionRegistry.TakeForSign(host, project);
        // This command's own check below takes the module repos there now, so it can't stand in for an ended session's
        // that didn't finish.
        if (!SessionRecovery.FinishAbandoned(project.Key, host.GetRuntimeDir(project.Key), clock).EveryCheckFinished)
            throw new PenException("not signing: deal with the warning above first");
        SessionRegistry.RefuseSignWhileRunning(host, project);
        using var adminLock = SessionPause.TakeShared(host.GetRuntimeDir(project.Key), clock, "refusing to sign");
        CheckGitDir();
        var git = new HostGit(project.Dir);
        Report(new BranchSigner(git).Sign(baseArg), git);
        return 0;
    }

    /// <summary>Says what signing did, and how to fix the user's setup if what it just signed doesn't verify.</summary>
    internal static void Report(SignOutcome outcome, HostGit git)
    {
        switch (outcome)
        {
            case SignOutcome.NoCommits none:
                Out.WriteLine($"nothing to sign: no commits in {Out.Field(none.BaseName)}..HEAD");
                break;
            case SignOutcome.AllSigned all:
                Out.WriteLine(
                    $"nothing to sign: all {all.Count} commits in {Out.Field(all.BaseName)}..HEAD are signed");
                break;
            case SignOutcome.Signed signed:
                Out.WriteLine($"signed: {Out.Field(signed.BranchRef["refs/heads/".Length..])} is now " +
                    $"{signed.NewHead[..12]} (was {signed.OldHead[..12]}; the old commits stay in the reflog)");
                if (new SignatureVerifier(git).FormatWarning(signed.Created) is { } warning)
                    Out.Warning(warning);
                break;
            default:
                throw new UnreachableException();
        }
    }

    /// <summary>Runs the session-end check of <c>.git</c> before any host git, and reports what it found.</summary>
    /// <exception cref="PenException">It moved anything aside or couldn't finish.</exception>
    private void CheckGitDir()
    {
        var check = GitCheck.RunWithoutSession(project.Dir, startedWithGit: true, project.CommonGitDir,
            modulesAtStart: null,
            NestedExports.ChooseIn(project.Dir, project.IsWorktree ? null : project.GitDir));
        if (check.Moved.Count > 0 || check.Failure is not null)
        {
            GitCheckReport.Print(project.Dir, check, afterSession: false);
            throw new PenException("not signing: deal with the files above first");
        }
        // Paused operations it reports aren't a reason to refuse: signing doesn't continue them.
        GitCheckReport.Print(project.Dir, check, afterSession: false);
    }
}

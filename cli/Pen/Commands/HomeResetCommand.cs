using Pen.Homes;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>Runs pen home reset: puts back one path Pen manages in the project's sandbox home, discarding what the
/// home has of its own there.</summary>
/// <remarks>
/// <para>
/// It holds project.lock exclusive throughout, as pen clean does (<see cref="SessionRegistry.TakeForClean"/>), so it
/// refuses while any session, pen attach or pen sign runs in the repo, and no session starts until it's done. Sessions
/// whose Pen died are ended first; it then refuses while any session of the repo is still open (one whose end check is
/// pending, say), and while Docker shows any of its agent, dind or proxy containers, or can't say. Only then are the
/// sources staged, in the runtime dir, which no sandbox mounts, and the path reset from them
/// (<see cref="HomeRefresher.Reset"/>).
/// </para>
/// <para>
/// Where a source can't be read in full at the path, or the home can't be looked at there, the reset is refused and
/// the home's version kept. It never removes a directory with something in it, nor anything Pen doesn't manage.
/// </para>
/// </remarks>
/// <param name="host">The host.</param>
/// <param name="project">The project, whose key names the home its worktrees share.</param>
/// <param name="inherit">The paths [home].inherit in user config selects.</param>
/// <param name="clock">The clock, for ending abandoned sessions.</param>
internal sealed class HomeResetCommand(
    HostEnv host,
    Project project,
    IReadOnlyList<HomeSelection> inherit,
    TimeProvider clock)
{
    /// <summary>The most changes listed; the last line counts any more.</summary>
    internal const int MaxListed = 20;

    /// <summary>Gets what lists the repo's containers that could write its home (<see cref="Docker.ListHomeWriters"/>).
    /// </summary>
    internal Func<string, IReadOnlyList<string>> ListWriters { get; init; } = Docker.ListHomeWriters;

    /// <summary>Gets what's called with each action just before it's made (<see cref="HomeRefresher.Looked"/>), for
    /// tests.</summary>
    internal Action<HomeAction>? Looked { get; init; }

    /// <summary>Gets what ends the repo's abandoned sessions (<see cref="SessionRecovery.FinishAbandoned"/>), for
    /// tests that leave one open.</summary>
    internal Action? Recover { get; init; }

    private string RuntimeDir => host.GetRuntimeDir(project.Key);

    /// <summary>Resets <paramref name="given"/>.</summary>
    /// <param name="given">The path as given: relative to the home, a directory's with or without a trailing slash.
    /// </param>
    /// <returns>0 once it's reset; a refusal or a reset that couldn't finish throws.</returns>
    /// <exception cref="PenException">It was refused, or not all of it could be done.</exception>
    public int Run(string given)
    {
        var path = given.Length > 1 && given.EndsWith('/') ? given[..^1] : given;
        if (!HomePath.IsValid(path))
        {
            throw new PenException($"refusing to reset {Out.Field(given)}: it isn't a path in the sandbox home",
                hint: "give it relative to the home, as pen home --explain shows it: .claude/settings.json, say");
        }
        var home = host.GetSandboxHomeDir(project.Key);
        if (!PathChecks.ExistsOrIsLink(home))
        {
            throw new PenException(
                $"refusing to reset: the sandbox home {Out.Field(host.Display(home))} doesn't exist yet",
                hint: "a session here creates it");
        }

        using var projectLock = SessionRegistry.TakeForClean(host, project, "reset");
        // Pen's own git isn't run, so a check that didn't finish only leaves its session open, refused below.
        if (Recover is { } recover)
            recover();
        else
            _ = SessionRecovery.FinishAbandoned(project.Key, RuntimeDir, clock);
        RefuseWhileOpen();
        RefuseWhileWritersRemain();

        HomeAdmission.RemoveLeftoverStaging(host, RuntimeDir);
        string staging;
        try
        {
            staging = HomeAdmission.MakeStagingDir(RuntimeDir);
        }
        catch (IOException exception)
        {
            throw new PenException(
                $"refusing to reset: Pen couldn't make a directory to stage the home's sources in: " +
                    Out.Describe(exception),
                hint: "fix the permissions of the directory holding the home, then try again");
        }
        HomeUpdateResult result;
        try
        {
            IReadOnlyList<StagedLayer> layers;
            try
            {
                layers = HomeAdmission.Stage(host, inherit, staging);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new PenException($"refusing to reset: Pen couldn't stage the home's sources: " +
                    Out.Describe(exception), hint: "try again");
            }
            result = new HomeRefresher(host, project.Key) { Looked = Looked }.Reset(layers, path);
        }
        finally
        {
            HomeAdmission.RemoveStaging(host, staging, host.StateRoot);
        }
        return Report(result, path);
    }

    /// <summary>Refuses while any session of the repo is open once its abandoned ones were ended.</summary>
    /// <remarks>project.lock keeps out every session that's running, or attached to; one left open is one whose end
    /// couldn't finish, which may still have containers or an end check to run.</remarks>
    private void RefuseWhileOpen()
    {
        var open = SessionRegistry.FindOpen(project.Key, RuntimeDir);
        if (open.Count == 0)
            return;
        throw new PenException(
            $"refusing to reset while {(open.Count == 1 ? "a session" : $"{open.Count} sessions")} of this repo " +
                $"{(open.Count == 1 ? "hasn't" : "haven't")} ended:",
            details: [.. open.Select(session => session.Container)],
            hint: "pen ps shows them; try again once they've ended");
    }

    /// <summary>Refuses while any of the repo's agent, dind or proxy containers is left, or Docker can't say.
    /// </summary>
    private void RefuseWhileWritersRemain()
    {
        IReadOnlyList<string> writers;
        try
        {
            writers = ListWriters(project.Key);
        }
        catch (PenException exception)
        {
            throw exception.WithHeadline($"refusing to reset: {exception.Message}");
        }
        if (writers.Count == 0)
            return;
        throw new PenException($"refusing to reset: {Docker.DescribeWriting(writers, "the")}",
            hint: $"remove {(writers.Count == 1 ? "it" : "them")} with docker rm -f {string.Join(' ', writers)}, " +
                "then try again");
    }

    /// <summary>Says what the reset did, or throws why it didn't.</summary>
    private static int Report(HomeUpdateResult result, string path)
    {
        if (result.Recovered)
            Out.WriteLine("finished recording an interrupted update of the sandbox home");
        var shown = HomeWording.Show(path);
        if (result.ResetRefused is { } refused)
            throw Refusal(refused, shown);
        if (result.Skipped is { } skipped)
            throw new PenException($"refusing to reset {shown}: {skipped}");
        List<string> done = [.. result.Done.Take(MaxListed).Select(DescribeDone)];
        if (result.Done.Count > MaxListed)
            done.Add($"… and {result.Done.Count - MaxListed} more");
        if (!result.Complete)
        {
            throw new PenException($"couldn't reset all of {shown}:",
                details: [.. done, .. HomeWording.List(result.Warnings)],
                hint: "fix what stopped it, then try again");
        }
        if (done.Count == 0)
            Out.WriteLine($"reset {shown}: Pen's record of it now matches what the home has");
        else
            Out.Note($"reset {shown}:", done);
        WarnOfKept(result.Warnings);
        return 0;
    }

    /// <summary>Warns of each path the reset kept as the home's own, or otherwise left as it was.</summary>
    /// <remarks>The manifest records such a path as the home's own from now on, so no refresh warns of it again.
    /// </remarks>
    private static void WarnOfKept(IReadOnlyList<HomeWarning> warnings)
    {
        var messages = HomeWording.List(warnings);
        foreach (var message in messages.Take(MaxListed))
            Out.Warning(message);
        if (messages.Count > MaxListed)
            Out.Warning($"… and {messages.Count - MaxListed} more left as they were in the sandbox home");
    }

    private static string DescribeDone(HomeAction action)
    {
        var source = action.Source is { } layer ? HomeWording.Name(layer) : "";
        return action.Kind switch
        {
            HomeActionKind.CreateDirectory => $"{HomeWording.Show(action.Path, directory: true)} made, from {source}",
            HomeActionKind.InstallFile => $"{HomeWording.Show(action.Path)} installed from {source}",
            HomeActionKind.ReplaceFile => $"{HomeWording.Show(action.Path)} replaced with the one from {source}",
            HomeActionKind.RemoveDirectory => $"{HomeWording.Show(action.Path, directory: true)} removed",
            _ => $"{HomeWording.Show(action.Path)} removed",
        };
    }

    /// <summary>Makes the error for a refused reset: the home's version is kept.</summary>
    private static PenException Refusal(HomeResetResult.Refused refused, string shown)
    {
        var at = HomeWording.Show(refused.Path);
        var problems = HomeWording.List(refused.Problems);
        return refused.Reason switch
        {
            HomeResetRefusal.InvalidPath => new($"refusing to reset {shown}: it isn't a path in the sandbox home",
                hint: "give it relative to the home, as pen home --explain shows it"),
            HomeResetRefusal.NotManaged => new($"refusing to reset {shown}: Pen doesn't manage it in the sandbox home",
                hint: "pen home --explain lists the paths it manages; what the home has of its own is never reset"),
            HomeResetRefusal.MaskedByAncestor => new(
                $"refusing to reset {shown}: {HomeWording.Show(refused.Path, directory: true)} above it is the " +
                    "home's own, which masks it", hint: $"reset {at} first"),
            HomeResetRefusal.SourceUncertain => new(
                $"refusing to reset {shown}: Pen couldn't read all of its sources, so the home's version stays:",
                details: problems, hint: "fix what stops Pen reading them, then try again"),
            HomeResetRefusal.ParentMissing => new(
                $"refusing to reset {shown}: the directory that holds it is gone from the home",
                hint: "reset that directory first, or make it again"),
            HomeResetRefusal.Populated => new(
                $"refusing to reset {shown}: it's a directory with something in it, which Pen doesn't remove",
                hint: "move what's in it aside, then try again"),
            _ => new(
                $"refusing to reset {shown}: Pen couldn't look at all of it in the home, so the home's version stays:",
                details: problems, hint: "fix the permissions there, then try again"),
        };
    }
}

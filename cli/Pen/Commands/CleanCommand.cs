using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>Runs pen clean: removes the project's sandbox home, with Pen's records of it, and volumes, after asking.
/// </summary>
/// <remarks>
/// It holds project.lock exclusive throughout, so it refuses while any session or pen sign runs in the project,
/// and none starts until it's done. Sessions whose Pen died are ended first, which removes their containers, and
/// the home is removed only once Docker shows none of the project's agent or dind containers is left, so nothing
/// writes in it meanwhile.
/// </remarks>
internal sealed partial class CleanCommand(HostEnv host, Project project, Answers answers, TimeProvider clock)
{
    /// <summary>What a project's leftover volume names end in, after its key and an underscore.</summary>
    /// <remarks>
    /// Nothing creates a home or nuget volume any more (the sandbox home is a host dir, and the NuGet cache one that
    /// every project shares), but a leftover one is still removed here and by pen clean --stale, which skips volumes
    /// whose names it doesn't recognize. Dind volumes, one per dir, are recognized by <see cref="IsDindVolumeOf"/>.
    /// </remarks>
    public static readonly string[] LegacyVolumeSuffixes = ["home", "nuget"];

    /// <summary>Removes the project's sandbox home and volumes if the user agrees.</summary>
    /// <returns>0 once removed, or when there are none; 1 when the user declines; a failure throws.</returns>
    public int Run()
    {
        ProjectRuntime.EnsureRuntimeDir(host, project);
        using var projectLock = SessionRegistry.TakeForClean(host, project);
        // pen clean runs no git, and a session kept for a retry needs nothing it removes (only containers use the
        // volumes and the home, and one whose writers couldn't be removed throws here), so a check that didn't
        // finish only warns.
        _ = SessionRecovery.FinishAbandoned(project.Key, host.GetRuntimeDir(project.Key), clock);

        var home = host.GetSandboxHomeDir(project.Key);
        var hasHome = PathChecks.ExistsOrIsLink(home);
        // What Pen keeps about the home beside it goes after it, even when the home couldn't be removed in full: a
        // manifest of a home missing some of its paths would mask them at the next refresh, while with none the next
        // start adopts what's left. Records left without a home go too: they're of a home that's gone.
        var records = HomeAdmission.ListRecords(host.GetRuntimeDir(project.Key));
        var volumes = FindVolumes();
        if (!hasHome && records.Count == 0 && volumes.Count == 0)
        {
            Out.WriteLine($"nothing to clean: {project.Key} has no sandbox home or volumes");
            return 0;
        }
        if (hasHome)
            RefuseWhileWritersRemain();

        List<string> removing = hasHome
            ? [host.Display(home), .. volumes]
            : [.. records.Select(host.Display), .. volumes];
        Out.Note($"this removes {string.Join(", ", removing)}:",
        [
            DescribeRemoving(hasHome, records.Count > 0, volumes),
            "The project's files, your ~/.config/pen, this project's approvals (pen trust) and blocked-domain logs " +
                "(pen allow), and the NuGet cache all projects share are kept.",
        ]);
        if (!Out.Confirm("remove them?", answers))
        {
            Out.WriteLine("nothing removed");
            return 1;
        }

        var homeFailures = hasHome ? RemoveHome(home) : [];
        var recordFailures = HomeAdmission.RemoveRecords(host, records);
        if (homeFailures.Count > 0 || recordFailures.Count > 0)
            throw DescribeFailures(home, records.Count > 0, volumes.Count > 0, homeFailures, recordFailures);
        if (volumes.Count > 0)
        {
            var result = Proc.Capture("docker", ["volume", "rm", .. volumes]);
            if (result.ExitStatus.ExitCode != 0)
                throw new PenException(Docker.DescribeFailure("volume rm", result.StandardError));
        }
        Out.WriteLine($"removed {string.Join(", ", removing)}");
        return 0;
    }

    /// <summary>
    /// Says what removing the home, if <paramref name="hasHome"/>, and <paramref name="volumes"/>, the project's
    /// volumes as <see cref="FindVolumes"/> found them, loses.
    /// </summary>
    /// <returns>A sentence naming only what's removed: its first part says "the project's", later ones "its".</returns>
    private string DescribeRemoving(bool hasHome, bool hasRecords, IReadOnlyList<string> volumes)
    {
        List<string> parts = [];
        string Whose() => parts.Count == 0 ? "the project's" : "its";
        if (hasHome || volumes.Contains($"{project.Key}_home"))
            parts.Add($"{Whose()} sandbox home (agent logins and config, shell history)");
        else if (hasRecords)
            parts.Add($"Pen's records of {Whose()} removed sandbox home");
        if (volumes.Contains($"{project.Key}_nuget"))
            parts.Add($"{Whose()} old NuGet cache");
        if (volumes.Any(volume => IsDindVolumeOf(project.Key, volume)))
            parts.Add($"{Whose()} Docker images");
        if (volumes.Any(volume => TryParseTempVolume(volume, out _, out _)))
            parts.Add("empty temp volumes left by earlier docker sessions");
        return parts.Count == 1 ? $"{parts[0]}." : $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}.";
    }

    /// <summary>
    /// Finds the project's volumes that exist: any leftover ones, every dir's dind volume, then the temp volumes
    /// that ended sessions left.
    /// </summary>
    /// <exception cref="PenException">docker volume ls failed.</exception>
    private List<string> FindVolumes()
    {
        var legacy = LegacyVolumeSuffixes.Select(suffix => $"{project.Key}_{suffix}")
            .Where(volume => Proc.Capture("docker", ["volume", "inspect", volume]).ExitStatus.ExitCode == 0);
        var dind = ListVolumes($"^{project.Key}_dind").Where(volume => IsDindVolumeOf(project.Key, volume));
        var temp = ListVolumes($"^{project.Key}-").Where(IsLeftoverTempVolume);
        return [.. legacy, .. dind, .. temp];
    }

    /// <summary>Lists the volumes whose names match <paramref name="filter"/>, in order.</summary>
    /// <exception cref="PenException">docker volume ls failed.</exception>
    /// <remarks>The daemon's name filter only narrows the listing: callers check what it returns exactly.</remarks>
    private static IEnumerable<string> ListVolumes(string filter)
    {
        var listed = Proc.Capture("docker", ["volume", "ls", "-q", "--filter", $"name={filter}"]);
        if (listed.ExitStatus.ExitCode != 0)
            throw new PenException(Docker.DescribeFailure("volume ls", listed.StandardError, daemonQuery: true));
        return listed.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    /// <summary>Tells whether <paramref name="volume"/> is a temp volume an ended session left.</summary>
    /// <remarks>
    /// Only a session that's still open, one kept for a retry, has a teardown left to run: its down -v removes its
    /// volumes (and tolerates their being gone) and its containers may still hold them, so they're left to it. An
    /// ended session's dir outlives it with its proxy's event log, but nothing removes its volumes. No session opens
    /// meanwhile: project.lock is held exclusive.
    /// </remarks>
    private bool IsLeftoverTempVolume(string volume) =>
        TryParseTempVolume(volume, out var key, out var sessionId)
        && key == project.Key
        && !new SessionDir(key, Path.Combine(host.GetRuntimeDir(key), "sessions", sessionId)).IsOpen();

    /// <summary>
    /// Splits a docker session's temp volume, &lt;key&gt;-&lt;session ID&gt;_tmp or &lt;key&gt;-&lt;session
    /// ID&gt;_var-tmp, into its project key and session ID.
    /// </summary>
    /// <returns>Whether <paramref name="volume"/> has that form; its key isn't checked.</returns>
    /// <remarks>
    /// Compose names the volumes after the session's compose project, &lt;key&gt;-&lt;session ID&gt;. A session ID is
    /// 8 hex digits and the suffix is fixed, so a name splits one way only, and another key's volume never matches,
    /// even one whose key starts with this one.
    /// </remarks>
    internal static bool TryParseTempVolume(
        string volume,
        [NotNullWhen(true)] out string? key,
        [NotNullWhen(true)] out string? sessionId)
    {
        var match = TempVolume().Match(volume);
        key = match.Success ? match.Groups["key"].Value : null;
        sessionId = match.Success ? match.Groups["id"].Value : null;
        return match.Success;
    }

    /// <summary>
    /// Tells whether <paramref name="volume"/> is the dind volume of one of <paramref name="key"/>'s dirs.
    /// </summary>
    /// <remarks>
    /// That's &lt;key&gt;_dind, or &lt;key&gt;_dind-&lt;hash&gt; for a linked worktree
    /// (<see cref="SessionRunner.GetDindVolumeName"/>). Another key's volume never matches: the suffix's only
    /// underscore is its first character, so a name splits into key and suffix at its last underscore or not at all.
    /// </remarks>
    internal static bool IsDindVolumeOf(string key, string volume) =>
        volume.StartsWith(key, StringComparison.Ordinal) && DindSuffix().IsMatch(volume[key.Length..]);

    /// <summary>
    /// Refuses while any of the project's agent, dind or proxy containers is left: an agent or dind container could
    /// write the home, and a proxy container its event log in the runtime dir.
    /// </summary>
    /// <exception cref="PenException">One is, or Docker can't say.</exception>
    /// <remarks>
    /// Every session that could have one is excluded by project.lock or was ended just before, so one left here
    /// outlived its session, as when compose left it after a hangup and its record was removed by hand.
    /// </remarks>
    private void RefuseWhileWritersRemain()
    {
        var writers = Docker.ListHomeWriters(project.Key);
        if (writers.Count == 0)
            return;
        throw new PenException($"refusing to clean: {Docker.DescribeWriting(writers, "the")}",
            hint: $"remove {(writers.Count == 1 ? "it" : "them")} with docker rm -f {string.Join(' ', writers)}, " +
                "then try again");
    }

    /// <summary>Removes the sandbox home <paramref name="home"/> with <see cref="TreeRemover"/>.</summary>
    /// <returns>What couldn't be removed, and why.</returns>
    /// <exception cref="PenException">The remover refused it, so none of it was removed.</exception>
    /// <remarks>The home holds what the agent wrote, so a link in it is removed, never followed.</remarks>
    private IReadOnlyList<TreeRemovalFailure> RemoveHome(string home)
    {
        try
        {
            return TreeRemover.Remove(home, host.StateRoot, host.Home);
        }
        catch (ArgumentException refused)
        {
            throw new PenException($"can't remove the sandbox home: {TreeRemover.DescribeRefusal(refused)}");
        }
    }

    /// <summary>
    /// Says what of the sandbox home <paramref name="home"/> and Pen's records of it couldn't be removed, and what
    /// that left: the records went unless <paramref name="recordFailures"/> says otherwise, and the volumes, if
    /// <paramref name="hasVolumes"/>, weren't removed.
    /// </summary>
    private PenException DescribeFailures(
        string home,
        bool hasRecords,
        bool hasVolumes,
        IReadOnlyList<TreeRemovalFailure> homeFailures,
        IReadOnlyList<TreeRemovalFailure> recordFailures)
    {
        var whatFailed = (homeFailures.Count > 0, recordFailures.Count > 0) switch
        {
            (true, true) => $"the sandbox home {Out.Field(host.Display(home))} or of Pen's records of it",
            (true, false) => $"the sandbox home {Out.Field(host.Display(home))}",
            _ => "Pen's records of the sandbox home",
        };
        List<string> outcomes = [];
        if (homeFailures.Count > 0 && hasRecords && recordFailures.Count == 0)
            outcomes.Add("Pen's records of it were removed, so the next session fills in what's missing from it");
        if (hasVolumes)
            outcomes.Add("no volumes were removed");
        var outcome = outcomes.Count == 0 ? "" : $"; {string.Join("; ", outcomes)}";
        return new PenException($"couldn't remove all of {whatFailed}{outcome}:",
            details:
            [
                .. homeFailures.Concat(recordFailures).Select(failure =>
                    $"{Out.Field(host.Display(failure.Path))}: {Out.Describe(failure.Error)}"),
            ]);
    }

    /// <summary>What follows a key in a dind volume's name: _dind, and a linked worktree's hash if any.</summary>
    [GeneratedRegex(@"^_dind(-[0-9a-f]{8})?\z")]
    private static partial Regex DindSuffix();

    /// <summary>
    /// A docker session's temp volume: its compose project, &lt;key&gt;-&lt;session ID&gt;, then _tmp or _var-tmp.
    /// </summary>
    [GeneratedRegex(@"^(?<key>.+)-(?<id>[0-9a-f]{8})_(tmp|var-tmp)\z")]
    private static partial Regex TempVolume();
}

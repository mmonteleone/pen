using System.Text.RegularExpressions;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>Runs pen clean: removes the project's sandbox home and volumes, after asking.</summary>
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
        var volumes = FindVolumes();
        if (!hasHome && volumes.Count == 0)
        {
            Out.WriteLine($"nothing to clean: {project.Key} has no sandbox home or volumes");
            return 0;
        }
        if (hasHome)
            RefuseWhileWritersRemain();

        List<string> removing = hasHome ? [host.Display(home), .. volumes] : [.. volumes];
        var images = volumes.Any(volume => IsDindVolumeOf(project.Key, volume))
            ? " and its Docker images"
            : "";
        Out.Note($"this removes {string.Join(", ", removing)}:",
        [
            $"the project's sandbox home (agent logins and config, shell history){images}.",
            "The project's files, your ~/.config/pen, this project's approvals (pen trust) and blocked-domain logs " +
                "(pen allow), and the NuGet cache all projects share are kept.",
        ]);
        if (!Out.Confirm("remove them?", answers))
        {
            Out.WriteLine("nothing removed");
            return 1;
        }

        if (hasHome)
            RemoveHome(home);
        if (volumes.Count > 0)
        {
            var result = Proc.Capture("docker", ["volume", "rm", .. volumes]);
            if (result.ExitStatus.ExitCode != 0)
                throw new PenException(Docker.DescribeFailure("volume rm", result.StandardError));
        }
        Out.WriteLine($"removed {string.Join(", ", removing)}");
        return 0;
    }

    /// <summary>Finds the project's volumes that exist: any leftover ones, then every dir's dind volume.</summary>
    /// <exception cref="PenException">docker volume ls failed.</exception>
    private List<string> FindVolumes()
    {
        var legacy = LegacyVolumeSuffixes.Select(suffix => $"{project.Key}_{suffix}")
            .Where(volume => Proc.Capture("docker", ["volume", "inspect", volume]).ExitStatus.ExitCode == 0);
        // The daemon's name filter only narrows the listing: what it returns is checked exactly.
        var listed = Proc.Capture("docker", ["volume", "ls", "-q", "--filter", $"name=^{project.Key}_dind"]);
        if (listed.ExitStatus.ExitCode != 0)
            throw new PenException(Docker.DescribeFailure("volume ls", listed.StandardError, daemonQuery: true));
        var dind = listed.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(volume => IsDindVolumeOf(project.Key, volume))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        return [.. legacy, .. dind];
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

    /// <summary>Refuses while any of the project's agent or dind containers is left: it could write the home.</summary>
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
        throw new PenException($"refusing to clean: {string.Join(", ", writers)} can still write to the sandbox " +
            "home",
            hint: $"remove {(writers.Count == 1 ? "it" : "them")} with docker rm -f {string.Join(' ', writers)}, " +
                "then try again");
    }

    /// <summary>Removes the sandbox home <paramref name="home"/> with <see cref="TreeRemover"/>.</summary>
    /// <exception cref="PenException">Some of it couldn't be removed, or the remover refused it.</exception>
    /// <remarks>The home holds what the agent wrote, so a link in it is removed, never followed.</remarks>
    private void RemoveHome(string home)
    {
        IReadOnlyList<TreeRemovalFailure> failures;
        try
        {
            failures = TreeRemover.Remove(home, host.StateRoot, host.Home);
        }
        catch (ArgumentException refused)
        {
            throw new PenException($"can't remove the sandbox home: {TreeRemover.DescribeRefusal(refused)}");
        }
        if (failures.Count == 0)
            return;
        throw new PenException($"couldn't remove all of the sandbox home {Out.Field(host.Display(home))}; nothing " +
            "else was removed:",
            details:
            [
                .. failures.Select(failure =>
                    $"{Out.Field(host.Display(failure.Path))}: {Out.Describe(failure.Error)}"),
            ]);
    }

    /// <summary>What follows a key in a dind volume's name: _dind, and a linked worktree's hash if any.</summary>
    [GeneratedRegex(@"^_dind(-[0-9a-f]{8})?\z")]
    private static partial Regex DindSuffix();
}

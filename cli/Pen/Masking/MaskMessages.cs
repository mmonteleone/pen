using Pen.Platform;

namespace Pen.Masking;

/// <summary>Formats what a session says at its start about what it hides, replaces and protects.</summary>
internal static class MaskMessages
{
    /// <summary>
    /// The most hidden paths, the most replaced ones and the most protected ones the summary names; the rest are
    /// counted.
    /// </summary>
    public const int MaxNamed = 5;

    /// <summary>
    /// The warning given where a hidden or replaced file may be reached under another spelling: the probe found the
    /// filesystem ignores case, or couldn't tell.
    /// </summary>
    internal const string CaseWarning = "this project's filesystem isn't known to be case-sensitive: the " +
        "agent may read a hidden or replaced file under another spelling (.ENV for .env); hide its directory to " +
        "keep it out of reach";

    /// <summary>
    /// The warning given on macOS where a hidden or replaced file's name isn't ASCII: another Unicode spelling (NFC
    /// or NFD) of it reaches the file past its mount on any APFS volume, and the case probe can't see that.
    /// </summary>
    internal const string UnicodeWarning = "on macOS, another Unicode spelling of a hidden or replaced " +
        "file's name reaches the file: hide its directory to keep it out of reach";

    /// <summary>The warning given in a docker session that hides or replaces anything.</summary>
    internal const string DockerWarning = "hidden and replaced files aren't enforced with --docker: " +
        "the agent can use the privileged Docker daemon to undo their mounts";

    /// <summary>
    /// The warning given where a protected file may be written under another spelling: the probe found the
    /// filesystem ignores case, or couldn't tell.
    /// </summary>
    internal const string ProtectCaseWarning = "this project's filesystem isn't known to be case-sensitive: the " +
        "agent may write a protected file under another spelling (.ENVRC for .envrc), which the session's end " +
        "checks for; protect its directory to block it";

    /// <summary>
    /// The warning given on macOS where a protected file's name isn't ASCII: another Unicode spelling (NFC or NFD) of
    /// it reaches the file past its mount on any APFS volume, and the case probe can't see that.
    /// </summary>
    internal const string ProtectUnicodeWarning = "on macOS, another Unicode spelling of a protected file's name " +
        "reaches the file, which the session's end checks for: protect its directory to block it";

    /// <summary>
    /// The warning given in a docker session that protects anything: dind gets none of protect's mounts, which the
    /// proxy makes in the agent's container alone.
    /// </summary>
    internal const string ProtectDockerWarning = "protected files and directories aren't read-only with --docker in " +
        "the containers the agent starts in Docker-in-Docker, which can change them";

    /// <summary>
    /// Formats the line saying what the agent doesn't see, what it sees replaced and what it can't change.
    /// </summary>
    /// <returns>
    /// The line, e.g. "hidden from the agent: .env, secrets/ and 3 more; replaced: .env; protected: .vscode/", or
    /// null for a plan that mounts nothing.
    /// </returns>
    /// <remarks>
    /// Hidden files and directories are named together, sorted, each directory with a trailing /, and so are protected
    /// ones; protected files that don't exist aren't named, since they're warned about. Names come from the disk, so
    /// each goes through <see cref="Out.Field"/>.
    /// </remarks>
    public static string? FormatSummary(MaskPlan plan)
    {
        var parts = new List<string>();
        var hidden = ListNames(plan.HiddenFiles, plan.HiddenDirs);
        if (hidden.Count > 0)
            parts.Add("hidden from the agent: " + CappedList.Join(hidden, MaxNamed));
        if (plan.Replacements.Count > 0)
        {
            var replaced = plan.Replacements.Select(replacement => Out.Field(replacement.Target.RelativePath));
            parts.Add("replaced: " + CappedList.Join([.. replaced], MaxNamed));
        }
        var protectedPaths = ListNames(plan.ProtectedFiles, plan.ProtectedDirs);
        if (protectedPaths.Count > 0)
            parts.Add("protected: " + CappedList.Join(protectedPaths, MaxNamed));
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>
    /// Names files and directories together, sorted by their paths, each directory with a trailing /, safe to print.
    /// </summary>
    private static List<string> ListNames(IReadOnlyList<MaskedPath> files, IReadOnlyList<MaskedPath> dirs) =>
        [
            .. files.Select(file => (file.RelativePath, Name: Out.Field(file.RelativePath)))
                .Concat(dirs.Select(dir => (dir.RelativePath, Name: Out.Field(dir.RelativePath) + "/")))
                .OrderBy(path => path.RelativePath, StringComparer.Ordinal)
                .Select(path => path.Name),
        ];

    /// <summary>
    /// Lists the warnings about what a session hides, replaces and protects. <paramref name="isMacOS"/> is
    /// <see cref="OperatingSystem.IsMacOS"/> and <paramref name="probe"/> is
    /// <see cref="PathChecks.MayFoldCase(string)"/> in production; the probe goes in <paramref name="penDir"/>.
    /// </summary>
    /// <returns>
    /// <see cref="CaseWarning"/> if a file is hidden or replaced and <paramref name="penDir"/> may fold case, or else
    /// <see cref="UnicodeWarning"/> on macOS for a non-ASCII name; the same for protected files
    /// (<see cref="ProtectCaseWarning"/>, <see cref="ProtectUnicodeWarning"/>); then the plan's own warnings, then
    /// <see cref="DockerWarning"/> in a docker session that hides or replaces anything and
    /// <see cref="ProtectDockerWarning"/> in one that protects anything.
    /// </returns>
    /// <remarks>
    /// The probe runs once, and only when a file is hidden, replaced or protected: another spelling of a hidden or
    /// protected directory's name reaches the same mount. .pen is Pen's own dir, which always exists by now, so
    /// probing it adds nothing to the user's tree.
    /// </remarks>
    public static IReadOnlyList<string> ListWarnings(MaskPlan plan, string penDir, bool docker, bool isMacOS,
        Func<string, bool> probe)
    {
        var warnings = new List<string>();
        var masked = plan.HiddenFiles.Select(file => file.RelativePath)
            .Concat(plan.Replacements.Select(replacement => replacement.Target.RelativePath))
            .ToList();
        var protectedFiles = plan.ProtectedFiles.Select(file => file.RelativePath).ToList();
        var folds = masked.Count + protectedFiles.Count > 0 && probe(penDir);
        AddSpellingWarning(warnings, masked, folds, isMacOS, CaseWarning, UnicodeWarning);
        AddSpellingWarning(warnings, protectedFiles, folds, isMacOS, ProtectCaseWarning, ProtectUnicodeWarning);
        warnings.AddRange(plan.Warnings);
        if (docker && plan.HiddenFiles.Count + plan.HiddenDirs.Count + plan.Replacements.Count > 0)
            warnings.Add(DockerWarning);
        if (docker && plan.ProtectedFiles.Count + plan.ProtectedDirs.Count > 0)
            warnings.Add(ProtectDockerWarning);
        return warnings;
    }

    /// <summary>
    /// Adds <paramref name="caseWarning"/> where <paramref name="paths"/>, files mounted over one by one, are on a file
    /// system that may fold case, or else <paramref name="unicodeWarning"/> on macOS where one's name isn't ASCII.
    /// </summary>
    private static void AddSpellingWarning(List<string> warnings, List<string> paths, bool folds, bool isMacOS,
        string caseWarning, string unicodeWarning)
    {
        if (paths.Count == 0)
            return;
        if (folds)
            warnings.Add(caseWarning);
        else if (isMacOS && paths.Any(path => path.Any(character => character > 127)))
            warnings.Add(unicodeWarning);
    }
}

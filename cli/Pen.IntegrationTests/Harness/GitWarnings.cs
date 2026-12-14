using Pen.GitProtection;
using Pen.Platform;

namespace Pen.IntegrationTests.Harness;

/// <summary>
/// The headlines of Pen's Git protection warnings: files moved out of git's way, paused operations, a check that
/// couldn't finish, and repos in the sandbox home.
/// </summary>
/// <remarks>
/// Each comes from the formatter Pen prints it with, so rewording a warning can't leave a check here that passes
/// because it no longer looks for the right text.
/// </remarks>
internal static class GitWarnings
{
    /// <summary>Stands in for the path in a headline that names one; the headline is cut where it starts.</summary>
    private const string Marker = "/pen-integration-marker";

    /// <summary>
    /// The start of each warning's first line, label included. The first is the warning about files a session left.
    /// </summary>
    public static readonly IReadOnlyList<string> Headlines =
    [
        Label(GitCheckWording.Warning(Marker, [], afterSession: true).Headline),
        Label(GitCheckWording.Warning(Marker, [], afterSession: false).Headline),
        Label(PausedGit.Warning(Marker, []).Headline),
        Label(GitCheckWording.NotCheckedWarning(Marker, "why").Headline),
        Label(GitCheckWording.TreeNotCheckedWarning(Marker, "why", rerun: true).Headline),
        .. HomeRepoScan.FormatWarnings(Marker, new([Marker + "/.claude/repo"], [Marker + "/.config"], Capped: true))
            .Select(warning => Label(warning.Headline)),
    ];

    /// <summary>Whether <paramref name="output"/> has any of the warnings in it.</summary>
    public static bool In(string output) =>
        Headlines.Any(headline => output.Contains(headline, StringComparison.Ordinal));

    /// <summary>
    /// Labels <paramref name="headline"/> as a warning, cut before <see cref="Marker"/> if it has it.
    /// </summary>
    private static string Label(string headline)
    {
        var marker = headline.IndexOf(Marker, StringComparison.Ordinal);
        var start = marker < 0 ? headline : headline[..marker];
        return OutputStyle.FormatMessage(MessageLevel.Warning, start, details: null, hint: null, color: false);
    }
}

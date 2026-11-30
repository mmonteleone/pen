using Pen.Platform;

namespace Pen.CommandLine;

/// <summary>Rewrites the help System.CommandLine renders, before it's written out.</summary>
/// <remarks>
/// The rewrite is kept to a few changes and leaves everything else as System.CommandLine wrote it, so an update to it
/// can't make Pen's help say something different. It relies on <see cref="SectionTitles"/>, which a test checks
/// against what System.CommandLine renders.
/// </remarks>
internal static class HelpText
{
    /// <summary>The heading System.CommandLine puts over a command's description.</summary>
    internal const string DescriptionTitle = "Description:";

    /// <summary>The section titles System.CommandLine writes, each on a line of its own.</summary>
    internal static readonly IReadOnlyList<string> SectionTitles =
        [DescriptionTitle, "Usage:", "Arguments:", "Options:", "Commands:"];

    /// <summary>
    /// Rewrites <paramref name="help"/>: drops the root command's "Description:" heading, strips trailing
    /// whitespace from every line, and styles the section titles when <paramref name="color"/> is on.
    /// </summary>
    /// <param name="help">The help System.CommandLine rendered, without the longer help that follows it.</param>
    /// <param name="isRoot">Whether it's pen's own help, whose description shows how to run it.</param>
    /// <param name="color">Whether the help goes to a stdout that's styled.</param>
    public static string Rewrite(string help, bool isRoot, bool color)
    {
        var lines = help.Split('\n').Select(line => line.TrimEnd()).ToList();
        if (isRoot && lines.FirstOrDefault() == DescriptionTitle)
            lines.RemoveAt(0);
        return string.Join('\n', lines.Select(line =>
            SectionTitles.Contains(line) ? OutputStyle.FormatHeading(line, color) : line));
    }
}

using Pen.Homes;
using Pen.Platform;

namespace Pen.Commands;

/// <summary>Words what pen home --explain and pen home reset say about the paths Pen manages in a sandbox home.
/// </summary>
/// <remarks>Paths come from the sources and the home, which the agent writes, so each is escaped
/// (<see cref="Out.Field"/>). They're shown relative to the home, as pen home reset takes them: with ~/ in front, a
/// shell would make one a path in the host's home. Nothing here names what's in a file.</remarks>
internal static class HomeWording
{
    /// <summary>What a path that stands for the whole home is shown as.</summary>
    private const string WholeHome = "(the whole home)";

    /// <summary>Names a source.</summary>
    public static string Name(HomeLayer layer) => layer switch
    {
        HomeLayer.Defaults => "Pen's defaults",
        HomeLayer.Inherited => "your home",
        HomeLayer.Seed => "the seed",
        _ => "a source",
    };

    /// <summary>Shows a home-relative path, escaped, a directory's with a trailing slash.</summary>
    public static string Show(string path, bool directory = false) =>
        path.Length == 0 ? WholeHome : Out.Field(path) + (directory ? "/" : "");

    /// <summary>Says why a source couldn't be read at a path.</summary>
    public static string Describe(SourceProblem problem) => problem switch
    {
        SourceProblem.Unreadable => "it couldn't be read",
        SourceProblem.IncompleteListing => "its directory couldn't be listed in full",
        SourceProblem.ChangedDuringCopy => "it changed while Pen copied it",
        SourceProblem.StagingLimit => "it's past the limits of what Pen copies",
        SourceProblem.Collision => "its name differs from another's only in case or Unicode form",
        SourceProblem.UnsafeLink => "it's a broken link, or one Pen doesn't follow",
        _ => "it couldn't be read",
    };

    /// <summary>Says what a refresh or reset left as it was at a path, and why, in a few words after the path.
    /// </summary>
    public static string Describe(HomeWarning warning) => warning.Kind switch
    {
        HomeWarningKind.NotARegularFile => "isn't a regular file in the home, so it's kept as the home's own",
        HomeWarningKind.NotADirectory =>
            "isn't a directory in the home, so it's kept as the home's own, with nothing below it updated",
        HomeWarningKind.DirectoryInPlaceOfFile =>
            "is a directory in the home where a source has a file, so it's kept as the home's own",
        HomeWarningKind.Inaccessible =>
            "couldn't be looked at in the home, so it's left as it is, with what's below it",
        HomeWarningKind.NameCollision => "may be another file in the home under a name that differs in case or " +
            "Unicode form, so it's left as it is, with what's below it",
        HomeWarningKind.SourceUnknown => $"couldn't be read in full from {Name(warning.Layer ?? HomeLayer.Defaults)}" +
            $" ({Describe(warning.Problem ?? SourceProblem.Unreadable)}), so it's left as it is, with what's below it",
        HomeWarningKind.ChangeFailed => "couldn't be changed, so it's left as it is, with what's below it",
        _ => "was left as it is",
    };

    /// <summary>Lists <paramref name="warnings"/>, one line each, the path first.</summary>
    public static IReadOnlyList<string> List(IEnumerable<HomeWarning> warnings) =>
        [.. warnings.Select(warning => $"{Show(warning.Path)} {Describe(warning)}")];
}

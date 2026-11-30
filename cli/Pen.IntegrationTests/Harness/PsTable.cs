using System.Text.RegularExpressions;

namespace Pen.IntegrationTests.Harness;

/// <summary>Builds the parts of pen ps lines that the checks match.</summary>
internal static class PsTable
{
    /// <summary>Builds the regex for a session's TOOLS cell, from the tools its session dir recorded.</summary>
    /// <param name="sessionDir">The session's dir.</param>
    /// <returns>The tools joined by commas, or nothing if it recorded none.</returns>
    public static string BuildToolsCell(string sessionDir)
    {
        var file = Path.Combine(sessionDir, "tools");
        return File.Exists(file) ? Regex.Escape(string.Join(',', File.ReadAllLines(file))) : "";
    }

    /// <summary>Formats a project dir under the real HOME as pen ps shows it, with ~ for the HOME.</summary>
    /// <param name="dir">The project's real path, under the real HOME.</param>
    /// <returns>~ and the rest of the path.</returns>
    public static string FormatProjectDir(string dir) => "~" + dir[IntegrationEnvironment.RealHome.Length..];
}

using System.Diagnostics;
using System.Globalization;
using Xunit;

namespace Pen.TestSupport;

/// <summary>Skips tests that need a newer Git than the one on the PATH, which is read once per process.</summary>
internal static class GitFeatures
{
    private static readonly Lazy<(Version Number, string Text)> Installed = new(ReadVersion);

    /// <summary>
    /// Skips the calling test unless the Git on the PATH is <paramref name="major"/>.<paramref name="minor"/> or later.
    /// </summary>
    /// <param name="major">The major version of the first Git that has the feature.</param>
    /// <param name="minor">The minor version of the first Git that has the feature.</param>
    /// <param name="what">What an older Git doesn't do, after "doesn't", such as "run hooks named in config".</param>
    public static void SkipUnlessGit(int major, int minor, string what)
    {
        var (number, text) = Installed.Value;
        Assert.SkipWhen(number < new Version(major, minor), $"this Git ({text}) doesn't {what} ({major}.{minor}+)");
    }

    /// <summary>Runs git version with no user or system config, as the Git helper runs Git.</summary>
    /// <returns>The major and minor version, and the version as Git prints it, such as "2.39.5".</returns>
    /// <exception cref="InvalidOperationException">Git failed or printed a version this can't read.</exception>
    private static (Version Number, string Text) ReadVersion()
    {
        var startInfo = new ProcessStartInfo("git", ["version"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        var result = Process.RunAndCaptureText(startInfo);
        if (result.ExitStatus.ExitCode != 0)
            throw new InvalidOperationException($"git version failed: {result.StandardError}");
        // "git version 2.56.1", or with a suffix such as " (Apple Git-154)" or ".windows.1".
        const string Prefix = "git version ";
        var output = result.StandardOutput.Trim();
        var text = output.StartsWith(Prefix, StringComparison.Ordinal) ? output[Prefix.Length..].Split(' ')[0] : "";
        var parts = text.Split('.');
        if (parts.Length < 2 || !TryParse(parts[0], out var major) || !TryParse(parts[1], out var minor))
            throw new InvalidOperationException($"can't read Git's version from \"{output}\"");
        return (new Version(major, minor), text);
    }

    private static bool TryParse(string digits, out int number) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number);
}

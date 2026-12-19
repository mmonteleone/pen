using System.Text.RegularExpressions;

namespace Pen.Tests;

public class SourceStyleTests
{
    private const int MaxLineLength = 120;

    // The project whose lines may hold nothing but a long string literal.
    private const string LoneLiteralProject = "Pen.IntegrationTests";

    // A run of three or more quotes, with any $ in front: opens a raw string literal, or closes one.
    private static readonly Regex RawDelimiter = new("\\$*(\"{3,})", RegexOptions.Compiled);

    // A line that holds nothing but one regular string literal, and the brackets, comma or semicolon that close
    // it: an integration check's description is one literal, and some are longer than a line. Only the integration
    // tests' sources may have one.
    private static readonly Regex LoneStringLiteral =
        new("^\\s*\"(?:[^\"\\\\]|\\\\.)*\"[)\\]]*[,;]?$", RegexOptions.Compiled);

    // The projects held to the code style in CONTRIBUTING.md (Pen.Tests isn't).
    private static readonly string[] StyledProjects =
        [
            "Pen", "Pen.IntegrationTests", "Pen.TestSupport", "Pen.Proxy", "Pen.Proxy.Tests", "Pen.Proxy.Benchmarks",
            "Pen.Shared",
        ];

    [Fact]
    public void NoLineInTheCliSourcesIsOverMaxLength()
    {
        var cli = FindCliDir();

        var offenders = new List<string>();
        var files = StyledProjects
            .SelectMany(project => Directory
                .EnumerateFiles(Path.Combine(cli, project), "*.cs", SearchOption.AllDirectories)
                .Where(f => !IsBuildOutput(Path.GetRelativePath(Path.Combine(cli, project), f)))
                .Select(f => (Project: project, File: f)))
            .OrderBy(entry => entry.File, StringComparer.Ordinal);
        foreach (var (project, file) in files)
        {
            var loneLiteralAllowed = project == LoneLiteralProject;
            var lines = File.ReadAllLines(file);
            // The closing quotes of the raw string the line starts in, or null outside one.
            string? closing = null;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                // Lines that start inside a raw string (its text and closing line) are exempt.
                if (closing == null && line.Length > MaxLineLength
                    && !(loneLiteralAllowed && LoneStringLiteral.IsMatch(line)))
                    offenders.Add($"{Path.GetRelativePath(cli, file)}:{i + 1}");
                closing = FindClosingAfter(line, closing);
            }
        }

        Assert.True(offenders.Count == 0,
            $"lines over {MaxLineLength} characters in cli/:\n" + string.Join("\n", offenders));
    }

    // string.Normalize and IsNormalized, which do nothing under the invariant globalization pen is built with.
    private static readonly Regex StringNormalization =
        new("\\bIsNormalized\\s*\\(|\\.Normalize\\s*\\(|\\bNormalizationForm\\b", RegexOptions.Compiled);

    [Fact]
    public void PenNeverNormalizesThroughString_ItDoesNothingUnderInvariantGlobalization()
    {
        var pen = Path.Combine(FindCliDir(), "Pen");

        var offenders = new List<string>();
        var files = Directory.EnumerateFiles(pen, "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(Path.GetRelativePath(pen, f)))
            .OrderBy(f => f, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal)
                    && StringNormalization.IsMatch(lines[i]))
                    offenders.Add($"{Path.GetRelativePath(pen, file)}:{i + 1}");
            }
        }

        Assert.True(offenders.Count == 0,
            "string normalization in cli/Pen (use Native.NormalizeFormC):\n" + string.Join("\n", offenders));
    }

    // A global using alias elsewhere (for example, aliasing NativeLibrary) isn't caught.
    private static readonly Regex NativeImport =
        new("\\b(?:DllImport|LibraryImport|NativeLibrary)\\b|delegate\\s*\\*\\s*unmanaged", RegexOptions.Compiled);

    [Fact]
    public void OnlyNativeDeclaresNativeCalls()
    {
        var offenders = FindCodeLines(NativeImport)
            .Where(found => found.File != Path.Combine("Platform", "Native.cs"))
            .Select(found => $"{found.File}:{found.Line}")
            .ToList();

        Assert.True(offenders.Count == 0,
            "native calls outside cli/Pen/Platform/Native.cs:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void OnlyNativeDeclaresPenProxysNativeCalls()
    {
        // pen-proxy's one Native class may live in any folder.
        var offenders = FindCodeLines(NativeImport, "Pen.Proxy")
            .Where(found => Path.GetFileName(found.File) != "Native.cs")
            .Select(found => $"{found.File}:{found.Line}")
            .ToList();

        Assert.True(offenders.Count == 0,
            "native calls outside pen-proxy's Native.cs:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void PenSharedMakesNoNativeCalls()
    {
        // Pure code both pen and pen-proxy use: neither one's Native belongs in it.
        var offenders = FindCodeLines(NativeImport, "Pen.Shared")
            .Select(found => $"{found.File}:{found.Line}")
            .ToList();

        Assert.True(offenders.Count == 0, "native calls in cli/Pen.Shared:\n" + string.Join("\n", offenders));
    }

    // GitProtection and Masking run at session start and end, when the agent may have planted git config and hooks,
    // so they read files directly and never run git or any other process. None of their files needs to: Pen's own
    // host git calls are in Signing (HostGit), and the session end runs them only after GitCheck returns.
    private static readonly Regex ProcOrHostGit = new("\\b(?:HostGit|Proc)\\b", RegexOptions.Compiled);

    private static readonly string[] NoProcessFolders = ["GitProtection", "Masking"];

    [Fact]
    public void GitProtectionAndMaskingNeverRunGit()
    {
        var pen = Path.Combine(FindCliDir(), "Pen");
        var scanned = 0;
        foreach (var folder in NoProcessFolders)
        {
            Assert.True(Directory.Exists(Path.Combine(pen, folder)),
                $"cli/Pen/{folder} moved: update this test to follow it");
            scanned += Directory.EnumerateFiles(Path.Combine(pen, folder), "*.cs", SearchOption.AllDirectories).Count();
        }
        Assert.True(File.Exists(Path.Combine(pen, "GitProtection", "RepoGuard.cs")),
            "cli/Pen/GitProtection/RepoGuard.cs moved: update this test to follow it");
        Assert.True(scanned > 0, "no sources found in " + string.Join(", ", NoProcessFolders));

        var offenders = FindCodeLines(ProcOrHostGit)
            .Where(found => NoProcessFolders.Any(
                folder => found.File.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            .Select(found => $"{found.File}:{found.Line}")
            .ToList();

        Assert.True(offenders.Count == 0,
            "GitProtection or Masking refers to HostGit or Proc:\n" + string.Join("\n", offenders));
    }

    /// <summary>Finds the lines of a project's sources, outside line comments, that match <paramref name="pattern"/>.
    /// </summary>
    /// <param name="pattern">What to look for.</param>
    /// <param name="project">The project's folder under cli/.</param>
    /// <returns>Each file relative to the project's folder, with its line number.</returns>
    private static List<(string File, int Line)> FindCodeLines(Regex pattern, string project = "Pen")
    {
        var pen = Path.Combine(FindCliDir(), project);
        var found = new List<(string File, int Line)>();
        var files = Directory.EnumerateFiles(pen, "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(Path.GetRelativePath(pen, f)))
            .OrderBy(f => f, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal) && pattern.IsMatch(lines[i]))
                    found.Add((Path.GetRelativePath(pen, file), i + 1));
            }
        }
        return found;
    }

    /// <summary>Finds the raw string literal a line ends inside, given the one it starts inside.</summary>
    /// <param name="line">The line.</param>
    /// <param name="closing">The closing quotes of the raw string the line starts inside, or null if none.</param>
    /// <returns>The closing quotes of the raw string the line ends inside, or null if it ends outside one.</returns>
    private static string? FindClosingAfter(string line, string? closing)
    {
        var position = 0;
        while (position < line.Length)
        {
            if (closing != null)
            {
                var end = line.IndexOf(closing, position, StringComparison.Ordinal);
                if (end < 0)
                    return closing;
                position = end + closing.Length;
                closing = null;
                continue;
            }
            var open = RawDelimiter.Match(line, position);
            if (!open.Success)
                return null;
            closing = open.Groups[1].Value;
            position = open.Index + open.Length;
        }
        return closing;
    }

    private static bool IsBuildOutput(string relative)
    {
        var first = relative.Split(Path.DirectorySeparatorChar)[0];
        return first is "bin" or "obj";
    }

    /// <summary>Finds cli/ by walking up from the test assembly (cli/Pen.Tests/bin/…).</summary>
    internal static string FindCliDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Pen", "Pen.csproj")))
                return dir.FullName;
        }
        throw new InvalidOperationException($"no Pen/Pen.csproj above {AppContext.BaseDirectory}");
    }
}

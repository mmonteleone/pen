using System.Diagnostics.CodeAnalysis;

namespace Pen.Masking;

/// <summary>One protect entry: a literal path in the project that a session mounts read-only.</summary>
/// <param name="Text">The entry as written, for messages.</param>
/// <param name="Path">
/// The path relative to the project dir, /-separated, with no leading or trailing /, as written: never empty, with no
/// wildcard or control character, no empty, . or .. segment, no .git segment in any case, and not .pen (any case) or
/// in it.
/// </param>
/// <param name="IsDirectory">
/// Whether the entry ends in /, so it names a directory: a file there refuses the start, and a missing one is made.
/// Without it, an existing path is protected as what it is, and a missing one is taken as a file.
/// </param>
/// <remarks>
/// The path isn't normalized: it's looked up as written, which on a file system that folds names finds the entry in
/// whatever case or form it has on disk.
/// </remarks>
internal sealed record ProtectEntry(string Text, string Path, bool IsDirectory)
{
    /// <summary>
    /// Parses <paramref name="text"/> into <paramref name="entry"/>, or says in <paramref name="error"/> what's wrong
    /// with it.
    /// </summary>
    public static bool TryParse(
        string text,
        [NotNullWhen(true)] out ProtectEntry? entry,
        [NotNullWhen(false)] out string? error)
    {
        entry = null;
        error = FindProblem(text, out var path, out var isDirectory);
        if (error is not null)
            return false;
        entry = new(text, path, isDirectory);
        return true;
    }

    /// <summary>
    /// Merges the user's entries and the project's, in that order, keeping the first of each that names the same path
    /// the same way.
    /// </summary>
    public static IReadOnlyList<ProtectEntry> Merge(
        IEnumerable<ProtectEntry> user,
        IEnumerable<ProtectEntry> project) =>
        [.. user.Concat(project).DistinctBy(entry => (entry.Path, entry.IsDirectory))];

    /// <summary>Says what's wrong with an entry, or gives null if it's accepted.</summary>
    /// <param name="text">The entry as written.</param>
    /// <param name="path">Its path, without a leading or trailing /; meaningful only when this returns null.</param>
    /// <param name="isDirectory">Whether it ends in /; meaningful only when this returns null.</param>
    private static string? FindProblem(string text, out string path, out bool isDirectory)
    {
        path = text;
        isDirectory = text.EndsWith('/');
        // pen-mount takes each path on a line of its own, and the mount table escapes some control characters.
        if (text.Any(char.IsControl))
            return "a path can't contain a control character";
        if (text.AsSpan().IndexOfAny("*?[]\\") >= 0)
            return "*, ?, [, ] and \\ aren't supported: protect takes literal paths, without wildcards";
        if (text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])))
            return "a path can't start or end with a space";
        if (text.Length > HidePattern.MaxLength)
            return $"a path can't be longer than {HidePattern.MaxLength} characters";
        if (text.Length == 0)
            return "a path can't be empty";
        if (isDirectory)
            path = path[..^1];
        if (path.StartsWith('/'))
            path = path[1..];
        if (path.Length == 0)
            return "the project dir itself can't be protected";
        var parts = path.Split('/');
        if (parts.Any(part => part.Length == 0))
            return "a path can't have an empty segment (//)";
        if (parts.Any(part => part is "." or ".."))
            return "a path can't have . or .. segments";
        if (parts.Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            return "a path can't reach into .git, which pen's git filter protects";
        if (parts[0].Equals(".pen", StringComparison.OrdinalIgnoreCase))
            return "a path can't be .pen or in it, Pen's own directory, which is read-only in the sandbox already";
        return null;
    }
}

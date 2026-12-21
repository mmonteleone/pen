using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Pen.Homes;

/// <summary>One <c>[home].inherit</c> entry in user config: a literal path under the user's home whose file or
/// directory every sandbox home inherits, at the same path.</summary>
/// <param name="Text">The entry as written, for messages.</param>
/// <param name="Path">The home-relative path, without a trailing <c>/</c> (<see cref="HomePath.IsValid"/>), as
/// written: no wildcard, control character or leading <c>~</c>, and not excluded (<see cref="HomeExclusions"/>).
/// </param>
/// <param name="IsDirectory">Whether the entry ends in <c>/</c>, so it names a directory.</param>
/// <remarks>
/// Only user config may hold one, never a project's. Nothing in it is expanded or remapped: a path is looked up as
/// written, under the home, so a file system that folds names finds it in whatever case or form it has there.
/// </remarks>
internal sealed record HomeSelection(string Text, string Path, bool IsDirectory)
{
    /// <summary>Parses <paramref name="text"/> into <paramref name="selection"/>, or says in
    /// <paramref name="problem"/> what's wrong with it.</summary>
    public static bool TryParse(
        string text,
        [NotNullWhen(true)] out HomeSelection? selection,
        [NotNullWhen(false)] out string? problem)
    {
        selection = null;
        problem = FindProblem(text, out var path, out var isDirectory);
        if (problem is not null)
            return false;
        selection = new(text, path, isDirectory);
        return true;
    }

    /// <summary>Folds the case of <paramref name="path"/> for comparing paths as a file system that folds names
    /// might: each character upper-cased, then lower-cased, the long s (<c>ſ</c>) as <c>s</c>, and each full
    /// folding to ASCII letters (<c>ß</c> as <c>ss</c>, <c>ﬁ</c> as <c>fi</c>) spelled out.</summary>
    /// <remarks>
    /// <para>
    /// Both cases, so a character whose lower case is an ASCII letter (the Kelvin sign, <c>k</c>) compares as that
    /// letter; .NET keeps <c>ſ</c> apart from <c>S</c>, which Unicode's case folding doesn't. Of Unicode's full
    /// foldings (status F) only <c>ß</c>, <c>ẞ</c> and the Latin ligatures U+FB00 to U+FB06 give ASCII alone, and
    /// APFS folds names with them, so <c>.ßh</c> is <c>.ssh</c> there; the others keep a non-ASCII character.
    /// </para>
    /// <para>
    /// There's no Unicode normalization, which Pen's invariant globalization doesn't have, and the comparison with
    /// the excluded paths, all ASCII, doesn't need it: no combining sequence composes to an ASCII character, and the
    /// only characters that decompose to one alone are the Kelvin sign (folded above), U+037E (<c>;</c>) and U+1FEF
    /// (<c>`</c>), which no excluded path holds. Aliases beyond these are for the check of what a path resolves to.
    /// </para>
    /// </remarks>
    public static string FoldCase(string path)
    {
        var folded = new StringBuilder(path.Length);
        foreach (var character in path)
        {
            var simple = character == '\u017F' ? 's' : char.ToLowerInvariant(char.ToUpperInvariant(character));
            if (FoldFully(simple) is { } full)
                folded.Append(full);
            else
                folded.Append(simple);
        }
        return folded.ToString();
    }

    /// <summary>Gives a character's full case folding where it's ASCII alone and not the character itself.</summary>
    private static string? FoldFully(char character) => character switch
    {
        '\u00DF' or '\u1E9E' => "ss",
        '\uFB00' => "ff",
        '\uFB01' => "fi",
        '\uFB02' => "fl",
        '\uFB03' => "ffi",
        '\uFB04' => "ffl",
        '\uFB05' or '\uFB06' => "st",
        _ => null,
    };

    /// <summary>Tells whether <paramref name="path"/> is <paramref name="other"/> or inside it, by component,
    /// ignoring case (<see cref="FoldCase"/>).</summary>
    /// <param name="path">A home-relative path.</param>
    /// <param name="other">Another home-relative path.</param>
    public static bool IsSameOrInside(string path, string other)
    {
        var folded = FoldCase(path);
        var outer = FoldCase(other);
        return folded == outer || folded.StartsWith(outer + "/", StringComparison.Ordinal);
    }

    /// <summary>Says what's wrong with an entry, or gives null if it's accepted.</summary>
    /// <param name="text">The entry as written.</param>
    /// <param name="path">Its path, without a trailing /; meaningful only when this returns null.</param>
    /// <param name="isDirectory">Whether it ends in /; meaningful only when this returns null.</param>
    private static string? FindProblem(string text, out string path, out bool isDirectory)
    {
        path = text;
        isDirectory = text.EndsWith('/');
        if (text.Any(char.IsControl))
            return "a path can't contain a control character";
        if (text.AsSpan().IndexOfAny("*?[]\\") >= 0)
            return "*, ?, [, ] and \\ aren't supported: inherit takes literal paths, without wildcards";
        if (text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])))
            return "a path can't start or end with a space";
        if (text.Length > HomePath.MaxLength)
            return $"a path can't be longer than {HomePath.MaxLength} characters";
        if (text.Length == 0)
            return "a path can't be empty";
        if (text.StartsWith('/'))
            return "a path must be relative to your home, not absolute";
        if (text.StartsWith('~'))
            return "a path is relative to your home already, so leave out the ~ (Pen doesn't expand it)";
        if (isDirectory)
            path = path[..^1];
        var parts = path.Split('/');
        if (parts.Any(part => part.Length == 0))
            return "a path can't have an empty segment (//)";
        if (parts.Any(part => part is "." or ".."))
            return "a path can't have . or .. segments";
        if (!HomePath.IsValid(path))
            return "a path can't hold an unpaired surrogate";
        if (HomeExclusions.Find(path) is { } excluded)
            return $"{excluded.Shown} {excluded.Reason}, so Pen never copies it into a sandbox home";
        return null;
    }
}

using System.Buffers;
using System.Text;

namespace Pen.Proxy.GitFilter;

/// <summary>Tells whether a file name is one Git treats as .git and refuses to check out.</summary>
/// <remarks>
/// <para>
/// It's Git's own test (verify_path with core.protectHFS and core.protectNTFS, as is_hfs_dotgit and is_ntfs_dotgit
/// apply them), so a name passes only if Git would check it out. That's ".git" in any ASCII case with the code points
/// HFS+ ignores anywhere in it, and ".git" or the short name "git~1" in any ASCII case followed only by dots and
/// spaces, which NTFS trims, or by an alternate data stream. Like Git, it doesn't match other short names NTFS may
/// give .git.
/// </para>
/// <para>
/// It reads names as text, so callers must refuse names that aren't valid UTF-8 rather than decode them lossily. Git
/// ends a name at malformed UTF-8 and so refuses ".git" followed by an invalid byte, which as U+FFFD matches nothing
/// here.
/// </para>
/// </remarks>
internal static class DotGit
{
    /// <summary>Tells whether one component of a path is a spelling of .git.</summary>
    /// <remarks>Like Git, it reads only up to a NUL.</remarks>
    public static bool IsDotGit(ReadOnlySpan<char> name)
    {
        var nul = name.IndexOf('\0');
        if (nul >= 0)
            name = name[..nul];
        if (IsHfsDotGit(name) || IsNtfsDotGit(name))
            return true;

        // NTFS takes a backslash as a separator, so Git also checks what follows each one.
        for (var at = name.IndexOf('\\'); at >= 0; at = name.IndexOf('\\'))
        {
            name = name[(at + 1)..];
            if (IsNtfsDotGit(name))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Tells whether HFS+ opens a name as .git: "." and "git" in any ASCII case, with the code points it ignores
    /// anywhere.
    /// </summary>
    /// <remarks>
    /// As in Git, malformed text ends the name where it starts, so ".git" followed by a lone surrogate counts.
    /// </remarks>
    private static bool IsHfsDotGit(ReadOnlySpan<char> name)
    {
        if (NextHfsChar(ref name) != '.')
            return false;
        foreach (var expected in "git")
        {
            var c = NextHfsChar(ref name);
            if (c > 127 || char.ToLowerInvariant((char)c) != expected)
                return false;
        }
        return NextHfsChar(ref name) is 0 or '/';
    }

    /// <summary>Reads the next code point HFS+ doesn't ignore.</summary>
    /// <returns>The code point, or 0 at the end of the name or at malformed text.</returns>
    private static int NextHfsChar(ref ReadOnlySpan<char> rest)
    {
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var used) is not OperationStatus.Done)
                return 0;
            rest = rest[used..];
            if (!IsHfsIgnored(rune.Value))
                return rune.Value;
        }
        return 0;
    }

    /// <summary>Tells whether HFS+ ignores a code point in names: joiners, direction marks and the BOM.</summary>
    internal static bool IsHfsIgnored(int codePoint) =>
        codePoint is >= 0x200C and <= 0x200F or >= 0x202A and <= 0x202E or >= 0x206A and <= 0x206F or 0xFEFF;

    /// <summary>
    /// Tells whether NTFS opens a name as .git: ".git" or its short name "git~1" in any ASCII case, then only dots
    /// and spaces, up to the end, a separator, or a ':' that starts an alternate data stream.
    /// </summary>
    private static bool IsNtfsDotGit(ReadOnlySpan<char> name)
    {
        ReadOnlySpan<char> rest;
        if (name is ['.', 'g' or 'G', 'i' or 'I', 't' or 'T', ..])
            rest = name[4..];
        else if (name is ['g' or 'G', 'i' or 'I', 't' or 'T', '~', '1', ..])
            rest = name[5..];
        else
            return false;

        foreach (var c in rest)
        {
            if (c is '/' or '\\' or ':')
                return true;
            if (c is not ('.' or ' '))
                return false;
        }
        return true;
    }
}

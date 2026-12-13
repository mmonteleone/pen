using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Pen.Shared.Git;

namespace Pen.Proxy.Watching;

/// <summary>Paths in a working tree as the bytes its file system holds, which on Linux needn't be UTF-8.</summary>
/// <remarks>A path is relative to the tree, with '/' between names, no empty name, and no "." or ".."; the tree
/// itself is the empty path. A path that is UTF-8 is the same bytes as its text.</remarks>
internal static class TreePaths
{
    /// <summary>Compares paths by their bytes, for dictionaries keyed by path, which it lets look a path up by a span
    /// of bytes too (<see cref="Dictionary{TKey, TValue}.GetAlternateLookup{TAlternateKey}"/>).</summary>
    public static IEqualityComparer<byte[]> Comparer { get; } = new BytesComparer();

    /// <summary>Gets the path that names <paramref name="relative"/>'s text.</summary>
    public static byte[] FromText(string relative) => Encoding.UTF8.GetBytes(relative);

    /// <summary>Joins a directory and a name in it.</summary>
    public static byte[] Join(ReadOnlySpan<byte> directory, ReadOnlySpan<byte> name)
    {
        if (directory.IsEmpty)
            return name.ToArray();
        var joined = new byte[directory.Length + 1 + name.Length];
        directory.CopyTo(joined);
        joined[directory.Length] = (byte)'/';
        name.CopyTo(joined.AsSpan(directory.Length + 1));
        return joined;
    }

    /// <summary>Splits a path into its directory (empty for the tree) and its last name.</summary>
    public static (byte[] Directory, byte[] Name) Split(ReadOnlySpan<byte> relative)
    {
        var slash = relative.LastIndexOf((byte)'/');
        return slash < 0 ? ([], relative.ToArray()) : (relative[..slash].ToArray(), relative[(slash + 1)..].ToArray());
    }

    /// <summary>Splits a path into its names, none for the tree.</summary>
    public static IReadOnlyList<byte[]> Names(ReadOnlySpan<byte> relative)
    {
        List<byte[]> names = [];
        foreach (var range in relative.Split((byte)'/'))
        {
            if (!relative[range].IsEmpty)
                names.Add(relative[range].ToArray());
        }
        return names;
    }

    /// <summary>Gets the path of <paramref name="absolute"/> relative to <paramref name="root"/>, both absolute paths
    /// as the kernel gives them, when it's <paramref name="root"/> or under it.</summary>
    /// <returns>False when it's neither, or either isn't absolute.</returns>
    public static bool TryRelativeTo(ReadOnlySpan<byte> root, ReadOnlySpan<byte> absolute, out byte[] relative)
    {
        relative = [];
        if (root.IsEmpty || root[0] != '/' || absolute.IsEmpty || absolute[0] != '/')
            return false;
        var trimmed = root.Length > 1 && root[^1] == '/' ? root[..^1] : root;
        if (absolute.SequenceEqual(trimmed))
            return true;
        // Past the root's own slash, or past the root itself when it's "/".
        var start = trimmed.Length == 1 ? 1 : trimmed.Length + 1;
        if (absolute.Length <= start || !absolute.StartsWith(trimmed) || absolute[start - 1] != '/')
            return false;
        relative = absolute[start..].ToArray();
        return true;
    }

    /// <summary>Tells whether a name is one Git treats as <c>.git</c> (<see cref="DotGit"/>), reading it as Git does:
    /// up to its first byte that isn't UTF-8, so <c>.git</c> followed by such a byte is one too.</summary>
    public static bool IsDotGit(ReadOnlySpan<byte> name)
    {
        var text = name.Length <= 256 ? stackalloc char[name.Length] : new char[name.Length];
        Utf8.ToUtf16(name, text, out _, out var written, replaceInvalidSequences: false);
        return DotGit.IsDotGit(text[..written]);
    }

    /// <summary>Tells whether a name, in any case, is one Git looks for in a directory to take it for a git dir:
    /// <c>HEAD</c>, <c>objects</c>, <c>refs</c> or <c>commondir</c>.</summary>
    public static bool IsGitDirLayoutName(ReadOnlySpan<byte> name) =>
        Ascii.EqualsIgnoreCase(name, "HEAD"u8)
        || Ascii.EqualsIgnoreCase(name, "objects"u8)
        || Ascii.EqualsIgnoreCase(name, "refs"u8)
        || Ascii.EqualsIgnoreCase(name, "commondir"u8);

    /// <summary>Finds where the first name on <paramref name="relative"/> that's a <c>.git</c> ends.</summary>
    /// <returns>The index just past it, or -1 when there's none.</returns>
    public static int FirstDotGitEnd(ReadOnlySpan<byte> relative)
    {
        var start = 0;
        while (start < relative.Length)
        {
            var slash = relative[start..].IndexOf((byte)'/');
            var end = slash < 0 ? relative.Length : start + slash;
            if (IsDotGit(relative[start..end]))
                return end;
            start = end + 1;
        }
        return -1;
    }

    /// <summary>Formats a path for events and logs, so each path has one spelling and one path's can't be another's.
    /// </summary>
    /// <returns>
    /// The path's text when it's UTF-8 and doesn't start with a double quote. Otherwise, as Git quotes a path, the
    /// path between double quotes, with each byte that isn't UTF-8 and each control character as a backslash and three
    /// octal digits, and a backslash or double quote after a backslash.
    /// </returns>
    /// <remarks>Control characters in a path that needn't be quoted are left for whatever shows it to escape.
    /// </remarks>
    public static string Display(ReadOnlySpan<byte> relative)
    {
        if (Utf8.IsValid(relative) && (relative.IsEmpty || relative[0] != (byte)'"'))
            return Encoding.UTF8.GetString(relative);
        var quoted = new StringBuilder(relative.Length + 8).Append('"');
        while (!relative.IsEmpty)
        {
            var status = Rune.DecodeFromUtf8(relative, out var rune, out var used);
            if (status is not OperationStatus.Done)
            {
                foreach (var invalid in relative[..used])
                    AppendOctal(quoted, invalid);
            }
            else if (rune.Value is '"' or '\\')
            {
                quoted.Append('\\').Append((char)rune.Value);
            }
            else if (rune.Value is < 0x20 or 0x7F)
            {
                AppendOctal(quoted, (byte)rune.Value);
            }
            else
            {
                quoted.Append(rune.ToString());
            }
            relative = relative[used..];
        }
        return quoted.Append('"').ToString();
    }

    private static void AppendOctal(StringBuilder builder, byte value) =>
        builder.Append('\\').Append(Convert.ToString(value, 8).PadLeft(3, '0'));

    private sealed class BytesComparer
        : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
    {
        public bool Equals(byte[]? x, byte[]? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.AsSpan().SequenceEqual(y));

        public int GetHashCode(byte[] obj) => GetHashCode(obj.AsSpan());

        public bool Equals(ReadOnlySpan<byte> alternate, byte[] other) => alternate.SequenceEqual(other);

        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = default(HashCode);
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }

        public byte[] Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();
    }
}

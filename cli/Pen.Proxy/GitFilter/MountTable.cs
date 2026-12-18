using System.Globalization;
using System.Text;

namespace Pen.Proxy.GitFilter;

/// <summary>A mount namespace's mounts, as <c>/proc/&lt;pid&gt;/mountinfo</c> lists them.</summary>
internal sealed class MountTable
{
    /// <summary>The file system type of the git filter's mounts, as pen-mount makes them.</summary>
    public const string FilterType = "fuse.pen-git-filter";

    private readonly List<Entry> _entries;

    private MountTable(List<Entry> entries) => _entries = entries;

    /// <summary>Gets the mounts, in the order the table lists them.</summary>
    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>Parses <paramref name="text"/>, a mountinfo table.</summary>
    /// <returns>The table; lines that aren't a mount (none should be) are left out.</returns>
    public static MountTable Parse(string text)
    {
        List<Entry> entries = [];
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (ParseLine(line) is { } entry)
                entries.Add(entry);
        }
        return new(entries);
    }

    /// <summary>Finds the mount with the ID <paramref name="id"/>.</summary>
    /// <returns>The mount, or null when the table doesn't list it.</returns>
    public Entry? Find(int id)
    {
        foreach (var entry in _entries)
        {
            if (entry.Id == id)
                return entry;
        }
        return null;
    }

    /// <summary>Finds the mount on top at <paramref name="path"/>: the one there that a lookup of the path reaches.
    /// </summary>
    /// <param name="path">An absolute path in normal form.</param>
    /// <returns>The mount, or null when none there is reached, or several are, which no table of a single namespace
    /// shows.</returns>
    /// <remarks>A mount at the path is hidden by another mounted on it at the same path, and by one mounted at a
    /// directory on the way to it (a directory bound over itself hides what was mounted below it before).</remarks>
    public Entry? TopAt(string path)
    {
        Entry? top = null;
        foreach (var entry in _entries)
        {
            if (entry.MountPoint != path || IsCoveredAt(entry, path) || !IsReached(entry, depth: 0))
                continue;
            if (top is not null)
                return null;
            top = entry;
        }
        return top;
    }

    /// <summary>Tells whether a lookup of <paramref name="entry"/>'s mount point gets as far as it, mounted over
    /// or not: nothing is mounted on its parent mount between the two mount points, and its parent mount is reached
    /// too, and is on top at its own mount point unless <paramref name="entry"/> is mounted on it there.</summary>
    private bool IsReached(Entry entry, int depth)
    {
        if (depth > _entries.Count)
            return false; // a cycle, which no table shows
        if (FindParent(entry) is not { } parent)
            return true; // the namespace's root, or a mount whose parent the table doesn't show
        if (parent.MountPoint == entry.MountPoint)
            return IsReached(parent, depth + 1);
        foreach (var child in _entries)
        {
            if (child.ParentId == parent.Id && child.Id != entry.Id
                && IsBetween(parent.MountPoint, child.MountPoint, entry.MountPoint))
            {
                return false;
            }
        }
        return !IsCoveredAt(parent, parent.MountPoint) && IsReached(parent, depth + 1);
    }

    private Entry? FindParent(Entry entry)
    {
        if (entry.ParentId == entry.Id)
            return null;
        foreach (var candidate in _entries)
        {
            if (candidate.Id == entry.ParentId)
                return candidate;
        }
        return null;
    }

    /// <summary>Tells whether a mount other than <paramref name="below"/> is mounted on it at
    /// <paramref name="path"/>.</summary>
    private bool IsCoveredAt(Entry below, string path)
    {
        foreach (var entry in _entries)
        {
            if (entry.ParentId == below.Id && entry.Id != below.Id && entry.MountPoint == path)
                return true;
        }
        return false;
    }

    /// <summary>Tells whether <paramref name="middle"/> is a directory strictly inside <paramref name="outer"/> and
    /// on the way to <paramref name="inner"/>, or <paramref name="inner"/> itself is under it.</summary>
    private static bool IsBetween(string outer, string middle, string inner) =>
        IsInside(outer, middle) && middle != inner && IsInside(middle, inner);

    /// <summary>Tells whether <paramref name="path"/> is strictly inside <paramref name="directory"/>.</summary>
    private static bool IsInside(string directory, string path) =>
        directory == "/"
            ? path.Length > 1 && path[0] == '/'
            : path.Length > directory.Length + 1 && path.StartsWith(directory, StringComparison.Ordinal)
                && path[directory.Length] == '/';

    /// <summary>Parses one line: "36 35 98:0 /root /mount/point options [optional fields] - type source super".
    /// </summary>
    private static Entry? ParseLine(string line)
    {
        var fields = line.Split(' ');
        var separator = fields.Length > 6 ? Array.IndexOf(fields, "-", 6) : -1;
        if (separator < 0 || separator + 1 >= fields.Length
            || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent))
        {
            return null;
        }
        return new(id, parent, fields[2], Unescape(fields[4]), Unescape(fields[separator + 1]),
            IsReadOnly(fields[5]));
    }

    /// <summary>Tells whether a mount's own options, the line's sixth field, make it read-only: they start with "ro"
    /// or "rw".</summary>
    private static bool IsReadOnly(string options) =>
        options == "ro" || options.StartsWith("ro,", StringComparison.Ordinal);

    /// <summary>Undoes the kernel's escaping of a field: a space, tab, newline or backslash as a backslash and three
    /// octal digits.</summary>
    internal static string Unescape(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
            return field;
        var bytes = new List<byte>(field.Length);
        var raw = Encoding.UTF8.GetBytes(field);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'\\' && IsOctal(raw, i + 1))
            {
                bytes.Add((byte)(((raw[i + 1] - '0') << 6) | ((raw[i + 2] - '0') << 3) | (raw[i + 3] - '0')));
                i += 3;
                continue;
            }
            bytes.Add(raw[i]);
        }
        return Encoding.UTF8.GetString([.. bytes]);
    }

    private static bool IsOctal(byte[] raw, int start)
    {
        if (start + 2 >= raw.Length)
            return false;
        for (var i = start; i < start + 3; i++)
        {
            if (raw[i] is < (byte)'0' or > (byte)'7')
                return false;
        }
        return raw[start] <= (byte)'3';
    }

    /// <summary>One mount.</summary>
    /// <param name="Id">Its mount ID.</param>
    /// <param name="ParentId">The ID of the mount it's mounted on (its own, for the namespace's root).</param>
    /// <param name="Device">Its file system's device, major:minor.</param>
    /// <param name="MountPoint">Where it's mounted, relative to the process's root.</param>
    /// <param name="FileSystemType">Its file system's type, with any subtype: fuse.pen-git-filter.</param>
    /// <param name="ReadOnly">Whether the mount itself is read-only (its own options, not its file system's).
    /// </param>
    public sealed record Entry(
        int Id, int ParentId, string Device, string MountPoint, string FileSystemType, bool ReadOnly = false);
}

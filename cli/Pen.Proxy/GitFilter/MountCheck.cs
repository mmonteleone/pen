using System.Text;

namespace Pen.Proxy.GitFilter;

/// <summary>Checks, from its target's mount table, that each mounted export's root has the git filter's own mount on
/// top: the one first found there.</summary>
/// <remarks>
/// The table is read about once a second for as long as the session runs, so a table whose bytes are those of the last
/// one checked and found right isn't parsed again: the same bytes are the same mounts, with the same IDs and devices,
/// so the check would find the same. A table that differs in any byte is parsed and checked in full. Only a table that
/// passed is remembered, so one that didn't is parsed again at the next check.
/// </remarks>
/// <param name="roots">The mounted exports' roots.</param>
internal sealed class MountCheck(IReadOnlyList<string> roots)
{
    private readonly Dictionary<string, string> _devices = new(StringComparer.Ordinal);

    /// <summary>The bytes of the last table that passed, in the first <see cref="_passedLength"/> bytes.</summary>
    private byte[] _passed = [];

    /// <summary>How many bytes of <see cref="_passed"/> are the table; -1 while none has passed.</summary>
    private int _passedLength = -1;

    /// <summary>Gets how many tables were parsed.</summary>
    internal int Parsed { get; private set; }

    /// <summary>Finds a root whose mount on top in <paramref name="table"/> isn't the filter's own.</summary>
    /// <param name="table">The target's mountinfo, as read.</param>
    /// <returns>The root, or null when each has its own.</returns>
    public string? FindMoved(ReadOnlySpan<byte> table)
    {
        if (_passedLength >= 0 && table.SequenceEqual(_passed.AsSpan(0, _passedLength)))
            return null;

        _passedLength = -1;
        Parsed++;
        if (FindMoved(MountTable.Parse(Encoding.UTF8.GetString(table))) is { } moved)
            return moved;

        if (_passed.Length < table.Length)
            _passed = new byte[table.Length];
        table.CopyTo(_passed);
        _passedLength = table.Length;
        return null;
    }

    /// <summary>Finds a root whose mount on top in <paramref name="table"/> isn't the filter's own, noting the device
    /// of each found for the first time.</summary>
    private string? FindMoved(MountTable table)
    {
        foreach (var root in roots)
        {
            if (table.TopAt(root) is not { FileSystemType: MountTable.FilterType } top)
                return root;
            if (_devices.TryGetValue(root, out var device))
            {
                if (!string.Equals(device, top.Device, StringComparison.Ordinal))
                    return root;
            }
            else
            {
                _devices[root] = top.Device;
            }
        }
        return null;
    }
}

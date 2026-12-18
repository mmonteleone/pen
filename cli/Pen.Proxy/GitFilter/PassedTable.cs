namespace Pen.Proxy.GitFilter;

/// <summary>The bytes of the last mount table a check passed, so a table with the same bytes, which lists the same
/// mounts with the same IDs and devices, isn't parsed again.</summary>
/// <remarks>The buffer is kept from one table to the next, so a table read about once a second makes no garbage.
/// </remarks>
internal sealed class PassedTable
{
    /// <summary>The bytes of the last table that passed, in the first <see cref="_length"/> bytes.</summary>
    private byte[] _passed = [];

    /// <summary>How many bytes of <see cref="_passed"/> are the table; -1 while none has passed.</summary>
    private int _length = -1;

    /// <summary>Tells whether <paramref name="table"/> has the bytes of the last table that passed.</summary>
    public bool Matches(ReadOnlySpan<byte> table) => _length >= 0 && table.SequenceEqual(_passed.AsSpan(0, _length));

    /// <summary>Forgets the last table that passed, until <see cref="Remember"/>.</summary>
    public void Forget() => _length = -1;

    /// <summary>Keeps <paramref name="table"/> as the last that passed.</summary>
    public void Remember(ReadOnlySpan<byte> table)
    {
        if (_passed.Length < table.Length)
            _passed = new byte[table.Length];
        table.CopyTo(_passed);
        _length = table.Length;
    }
}

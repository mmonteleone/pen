namespace Pen.Proxy.Egress;

/// <summary>Enumerates the header fields of a block of lines that <see cref="RequestHead"/> has checked.</summary>
/// <remarks>Allocates nothing. Each field's ranges are into the block.</remarks>
/// <param name="block">Header lines, each a name, a colon and a value ending in CRLF.</param>
internal ref struct HeaderFields(ReadOnlySpan<byte> block)
{
    private readonly ReadOnlySpan<byte> _block = block;
    private int _position;

    /// <summary>Gets the field <see cref="MoveNext"/> moved to.</summary>
    public HeaderField Current { get; private set; }

    public readonly HeaderFields GetEnumerator() => this;

    /// <summary>Moves to the next field.</summary>
    /// <returns>Whether there was one: false at the end of the block, or at a line that isn't a field.</returns>
    public bool MoveNext()
    {
        var start = _position;
        if (start >= _block.Length)
            return false;
        var length = _block[start..].IndexOf("\r\n"u8);
        if (length < 0)
            return false;
        var colon = _block.Slice(start, length).IndexOf((byte)':');
        if (colon <= 0)
            return false;

        var valueStart = start + colon + 1;
        var valueEnd = start + length;
        while (valueStart < valueEnd && HttpFields.IsWhitespace(_block[valueStart]))
            valueStart++;
        while (valueEnd > valueStart && HttpFields.IsWhitespace(_block[valueEnd - 1]))
            valueEnd--;
        _position = start + length + 2;
        Current = new HeaderField(
            new Range(start, _position), new Range(start, start + colon), new Range(valueStart, valueEnd));
        return true;
    }
}

/// <summary>One header field, as ranges into its block.</summary>
/// <param name="Line">The whole line, with its CRLF.</param>
/// <param name="Name">The name.</param>
/// <param name="Value">The value, without the whitespace around it.</param>
internal readonly record struct HeaderField(Range Line, Range Name, Range Value);

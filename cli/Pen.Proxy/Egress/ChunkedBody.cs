using System.Buffers;

namespace Pen.Proxy.Egress;

/// <summary>Reads a chunked body as it arrives, strictly enough that it ends in exactly one place.</summary>
/// <remarks>
/// <para>Each chunk is a size in hexadecimal (at most 16 digits, within a <see cref="long"/>), optionally followed by
/// whitespace and extensions after a semicolon, then CRLF, the data and CRLF. A zero size starts the trailer: header
/// lines and a blank line. Every line ends in CRLF, never a bare LF. Anything else (a sign, a <c>0x</c> prefix, a
/// space inside the size, a chunk whose data isn't followed by CRLF) is malformed.</para>
/// <para>The state carries over between reads, so a body can arrive in any pieces. Allocates nothing.</para>
/// </remarks>
/// <param name="maxTrailerBytes">The most the trailer's lines may hold together.</param>
internal struct ChunkedBody(int maxTrailerBytes)
{
    /// <summary>The longest chunk-size or trailer line, without its CRLF.</summary>
    public const int MaxLineLength = 4096;

    private const int MaxSizeDigits = 16;

    private State _state;
    private long _remaining;
    private int _trailerBytes;

    private enum State
    {
        Size,
        Data,
        DataEnd,
        Trailer,
        Done,
    }

    /// <summary>Gets whether the body has ended.</summary>
    public readonly bool IsDone => _state == State.Done;

    /// <summary>Reads from <paramref name="reader"/> up to the next piece of chunk data, the body's end, or as far as
    /// it can.</summary>
    /// <param name="reader">The bytes received and not yet read; advanced past what was read, and left at the start
    /// of what's malformed.</param>
    /// <param name="maxData">The most data to return, at least 1.</param>
    /// <param name="data">The data, for <see cref="ChunkStep.Data"/>: in <paramref name="reader"/>'s sequence.
    /// </param>
    /// <returns><see cref="ChunkStep.Data"/> with a piece of data; <see cref="ChunkStep.End"/> once the trailer's
    /// blank line has been read; <see cref="ChunkStep.NeedMore"/> when more bytes are needed; or
    /// <see cref="ChunkStep.Malformed"/>.</returns>
    public ChunkStep Read(ref SequenceReader<byte> reader, long maxData, out ReadOnlySequence<byte> data)
    {
        data = default;
        while (true)
        {
            var before = reader.Consumed;
            // Null: the state moved on, and the next one reads on.
            var step = _state switch
            {
                State.Size => ReadSize(ref reader),
                State.Data => ReadData(ref reader, maxData, out data),
                State.DataEnd => ReadDataEnd(ref reader),
                State.Trailer => ReadTrailerLine(ref reader),
                _ => ChunkStep.End,
            };
            if (step == ChunkStep.Malformed)
                reader.Rewind(reader.Consumed - before);
            if (step is { } found)
                return found;
        }
    }

    private ChunkStep? ReadSize(ref SequenceReader<byte> reader)
    {
        var line = ReadLine(ref reader, out var lineStep);
        if (lineStep != ChunkStep.Data)
            return lineStep;
        if (!TryParseSize(line, out var size))
            return ChunkStep.Malformed;
        _remaining = size;
        _state = size == 0 ? State.Trailer : State.Data;
        return null;
    }

    private ChunkStep? ReadData(ref SequenceReader<byte> reader, long maxData, out ReadOnlySequence<byte> data)
    {
        data = default;
        if (reader.End)
            return ChunkStep.NeedMore;
        var take = Math.Min(Math.Min(_remaining, reader.Remaining), maxData);
        data = reader.UnreadSequence.Slice(0, take);
        reader.Advance(take);
        _remaining -= take;
        if (_remaining == 0)
            _state = State.DataEnd;
        return ChunkStep.Data;
    }

    private ChunkStep? ReadDataEnd(ref SequenceReader<byte> reader)
    {
        if (reader.Remaining < 2)
            return reader.End || reader.IsNext((byte)'\r') ? ChunkStep.NeedMore : ChunkStep.Malformed;
        if (!reader.IsNext("\r\n"u8, advancePast: true))
            return ChunkStep.Malformed;
        _state = State.Size;
        return null;
    }

    private ChunkStep? ReadTrailerLine(ref SequenceReader<byte> reader)
    {
        var line = ReadLine(ref reader, out var lineStep);
        if (lineStep != ChunkStep.Data)
            return lineStep;
        if (line.IsEmpty)
        {
            _state = State.Done;
            return ChunkStep.End;
        }
        _trailerBytes += (int)line.Length + 2;
        if (_trailerBytes > maxTrailerBytes || !IsValidField(line))
            return ChunkStep.Malformed;
        return null;
    }

    /// <summary>Reads one line ending in CRLF.</summary>
    /// <param name="reader">The bytes; advanced past the line when it's all there.</param>
    /// <param name="step"><see cref="ChunkStep.Data"/> with the line; <see cref="ChunkStep.NeedMore"/> when its end
    /// hasn't arrived; or <see cref="ChunkStep.Malformed"/> when it's too long, or ends in a bare LF.</param>
    /// <returns>The line, without its CRLF.</returns>
    private static ReadOnlySequence<byte> ReadLine(ref SequenceReader<byte> reader, out ChunkStep step)
    {
        if (!reader.TryReadTo(out ReadOnlySequence<byte> line, (byte)'\n'))
        {
            step = reader.Remaining > MaxLineLength + 1 ? ChunkStep.Malformed : ChunkStep.NeedMore;
            return default;
        }
        if (line.Length > MaxLineLength + 1 || line.IsEmpty || !EndsWithCarriageReturn(line))
        {
            step = ChunkStep.Malformed;
            return default;
        }
        step = ChunkStep.Data;
        return line.Slice(0, line.Length - 1);
    }

    private static bool EndsWithCarriageReturn(in ReadOnlySequence<byte> line)
    {
        var last = line.Slice(line.Length - 1);
        return last.FirstSpan[0] == (byte)'\r';
    }

    private static bool TryParseSize(in ReadOnlySequence<byte> line, out long size)
    {
        if (line.IsSingleSegment)
            return TryParseSize(line.FirstSpan, out size);
        Span<byte> copy = stackalloc byte[MaxLineLength];
        line.CopyTo(copy);
        return TryParseSize(copy[..(int)line.Length], out size);
    }

    /// <summary>Parses a chunk-size line: hexadecimal digits, then nothing or extensions.</summary>
    private static bool TryParseSize(ReadOnlySpan<byte> line, out long size)
    {
        size = 0;
        var digits = line.IndexOfAnyExcept("0123456789abcdefABCDEF"u8);
        if (digits < 0)
            digits = line.Length;
        if (digits == 0 || digits > MaxSizeDigits)
            return false;
        var value = 0UL;
        foreach (var digit in line[..digits])
            value = (value << 4) | (uint)HexValue(digit);
        if (value > long.MaxValue)
            return false;
        size = (long)value;

        var rest = line[digits..];
        while (!rest.IsEmpty && HttpFields.IsWhitespace(rest[0]))
            rest = rest[1..];
        if (rest.IsEmpty)
            return digits == line.Length;
        return rest[0] == (byte)';' && !rest.ContainsAnyExcept(RequestHead.FieldValueBytes);
    }

    private static int HexValue(byte digit) => digit switch
    {
        >= (byte)'0' and <= (byte)'9' => digit - '0',
        >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10,
        _ => digit - 'A' + 10,
    };

    private static bool IsValidField(in ReadOnlySequence<byte> line)
    {
        if (line.IsSingleSegment)
            return RequestHead.IsValidField(line.FirstSpan);
        Span<byte> copy = stackalloc byte[MaxLineLength];
        line.CopyTo(copy);
        return RequestHead.IsValidField(copy[..(int)line.Length]);
    }
}

/// <summary>What <see cref="ChunkedBody.Read"/> found.</summary>
internal enum ChunkStep
{
    /// <summary>A piece of chunk data.</summary>
    Data,

    /// <summary>The body's end.</summary>
    End,

    /// <summary>Nothing more until more bytes arrive.</summary>
    NeedMore,

    /// <summary>The body isn't well formed.</summary>
    Malformed,
}

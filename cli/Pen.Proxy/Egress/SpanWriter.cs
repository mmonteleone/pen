using System.Buffers;
using System.Text;

namespace Pen.Proxy.Egress;

/// <summary>Writes bytes into a buffer, noting when it runs out of room rather than throwing.</summary>
/// <param name="destination">The buffer.</param>
internal ref struct SpanWriter(Span<byte> destination)
{
    private readonly Span<byte> _destination = destination;

    /// <summary>Gets how many bytes have been written.</summary>
    public int Written { get; private set; }

    /// <summary>Gets whether everything written fit.</summary>
    public bool Fits { get; private set; } = true;

    public void Write(scoped ReadOnlySpan<byte> bytes)
    {
        if (!Fits || !bytes.TryCopyTo(_destination[Written..]))
        {
            Fits = false;
            return;
        }
        Written += bytes.Length;
    }

    public void Write(byte value) => Write([value]);

    /// <summary>Writes <paramref name="text"/>, which is ASCII.</summary>
    public void WriteAscii(scoped ReadOnlySpan<char> text)
    {
        if (!Fits || Ascii.FromUtf16(text, _destination[Written..], out var written) != OperationStatus.Done)
        {
            Fits = false;
            return;
        }
        Written += written;
    }

    /// <summary>Writes <paramref name="value"/> in decimal.</summary>
    public void WriteDecimal(long value)
    {
        if (!Fits || !value.TryFormat(_destination[Written..], out var written, provider: null))
        {
            Fits = false;
            return;
        }
        Written += written;
    }

    /// <summary>Writes <paramref name="value"/> in lowercase hexadecimal.</summary>
    public void WriteHex(long value)
    {
        if (!Fits || !value.TryFormat(_destination[Written..], out var written, "x", provider: null))
        {
            Fits = false;
            return;
        }
        Written += written;
    }
}

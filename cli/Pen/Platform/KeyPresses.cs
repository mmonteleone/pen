namespace Pen.Platform;

/// <summary>A terminal read one key at a time, each key press a line of its own, so a one-letter answer needs no
/// Enter.</summary>
/// <remarks>
/// <para>Enter reads as an empty line and Ctrl-D as the end of the input, as they would at the start of a line typed.
/// Keys with no character of their own (arrows, function keys, Escape and other controls) are skipped. Keys aren't
/// echoed: what an answer does is said as it's applied.</para>
/// <para>Only <c>Program</c> touches the console, so it supplies <paramref name="readKey"/>, which reads one key
/// without echoing it and blocks until there is one.</para>
/// </remarks>
/// <param name="readKey">Reads the next key press.</param>
internal sealed class KeyPresses(Func<ConsoleKeyInfo> readKey) : TextReader
{
    private const char EndOfTransmission = '\u0004';

    /// <summary>Reads the next key press that answers anything.</summary>
    /// <returns>"" for Enter, the key's character for a printable one, or null once the input has ended (Ctrl-D, or
    /// the terminal is gone).</returns>
    public override string? ReadLine()
    {
        while (true)
        {
            ConsoleKeyInfo key;
            try
            {
                key = readKey();
            }
            catch (InvalidOperationException)
            {
                // The console can't be read as a terminal any more.
                return null;
            }
            if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n')
                return "";
            if (key.KeyChar == EndOfTransmission)
                return null;
            if (!char.IsControl(key.KeyChar))
                return key.KeyChar.ToString();
        }
    }
}

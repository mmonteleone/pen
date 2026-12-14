using System.Text;
using Pen.Shared.Control;

namespace Pen.Sessions;

/// <summary>Reads a file of pen-proxy's event log line by line, within limits.</summary>
/// <remarks>
/// pen-proxy writes the file, and a compromised one could ignore its rotation and write a huge file or line. Each
/// session's log is kept for days, and the session-end report and the blocked-host listings read every one, so no file
/// is read further than <see cref="MaxFileBytes"/>, no line is held past <see cref="MaxLineBytes"/>, and neither is
/// ever read whole into memory.
/// </remarks>
internal static class EventLogReader
{
    /// <summary>The most read of each file: twice the size pen-proxy rotates the log at.</summary>
    public const long MaxFileBytes = 2L * EventLogFiles.DefaultMaxFileBytes;

    /// <summary>The longest line kept, in bytes; a longer one is skipped. pen-proxy writes each line as a control
    /// reply, which is never longer.</summary>
    public const int MaxLineBytes = ControlProtocol.MaxLineBytes;

    private const int BlockBytes = 64 * 1024;

    /// <summary>Reads <paramref name="stream"/>'s lines, each without its newline.</summary>
    /// <param name="stream">The file, read from its current position.</param>
    /// <param name="maxBytes">The most bytes read. A line the limit cuts short is dropped.</param>
    /// <param name="maxLineBytes">The longest line returned; longer ones are skipped, and the lines after them still
    /// read.</param>
    /// <returns>The lines, read as they're enumerated. A last line without a newline is one too.</returns>
    public static IEnumerable<string> ReadLines(
        Stream stream, long maxBytes = MaxFileBytes, int maxLineBytes = MaxLineBytes)
    {
        var block = new byte[BlockBytes];
        using var line = new MemoryStream();
        // Whether the line being read has grown past maxLineBytes, so the rest of it is passed over.
        var skipping = false;
        var left = maxBytes;
        while (left > 0)
        {
            var read = stream.Read(block, 0, (int)Math.Min(block.Length, left));
            if (read == 0)
            {
                if (!skipping && line.Length > 0)
                    yield return Decode(line);
                yield break;
            }
            left -= read;

            var start = 0;
            while (start < read)
            {
                var newline = Array.IndexOf(block, (byte)'\n', start, read - start);
                var end = newline < 0 ? read : newline;
                if (!skipping && line.Length + (end - start) > maxLineBytes)
                {
                    skipping = true;
                    line.SetLength(0);
                }
                if (!skipping)
                    line.Write(block, start, end - start);
                if (newline < 0)
                    break;

                if (!skipping)
                    yield return Decode(line);
                line.SetLength(0);
                skipping = false;
                start = newline + 1;
            }
        }
    }

    private static string Decode(MemoryStream line) => Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
}

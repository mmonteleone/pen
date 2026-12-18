namespace Pen.Platform;

/// <summary>The lines a person types on stdin, read on a thread of their own, each with when it was read.</summary>
/// <remarks>
/// <para>For a command that answers while it does other work: it takes lines without blocking, and tells by each
/// line's time whether it was typed before or after what it answers was shown, so a line typed for one question never
/// answers the next.</para>
/// <para>The thread is a background one, blocked in a read most of the time, so it never keeps Pen running; once
/// disposed, what it reads is dropped. Only <c>Program</c> touches the console: it hands stdin over as
/// <see cref="Answers"/>.</para>
/// </remarks>
internal sealed class InputLines : IDisposable
{
    /// <summary>The most lines held; more are dropped until some are taken.</summary>
    private const int Capacity = 256;

    private readonly Queue<InputLine> _lines = new();
    private readonly Lock _gate = new();
    private bool _ended;
    private bool _disposed;

    /// <summary>Starts reading <paramref name="input"/>'s lines.</summary>
    /// <param name="input">Where the lines come from; its reads may block.</param>
    /// <param name="clock">The clock each line's time is read from.</param>
    /// <returns>The lines; the caller disposes them.</returns>
    public static InputLines Start(TextReader input, TimeProvider clock)
    {
        var lines = new InputLines();
        var thread = new Thread(() => lines.Read(input, clock)) { IsBackground = true, Name = "pen stdin" };
        thread.Start();
        return lines;
    }

    /// <summary>Tells whether the input has ended (end of file, or a failed read) and every line has been taken.
    /// </summary>
    public bool HasEnded()
    {
        lock (_gate)
            return _ended && _lines.Count == 0;
    }

    /// <summary>Takes the oldest line not taken yet, without waiting.</summary>
    /// <returns>Whether there was one.</returns>
    public bool TryTake([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out InputLine? line)
    {
        lock (_gate)
            return _lines.TryDequeue(out line);
    }

    /// <summary>Drops whatever is read from now on.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _lines.Clear();
        }
    }

    private void Read(TextReader input, TimeProvider clock)
    {
        try
        {
            while (input.ReadLine() is { } text)
            {
                var line = new InputLine(text, clock.GetTimestamp());
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    if (_lines.Count < Capacity)
                        _lines.Enqueue(line);
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The input is gone: it has ended.
        }
        finally
        {
            lock (_gate)
                _ended = true;
        }
    }
}

/// <summary>One line <see cref="InputLines"/> read.</summary>
/// <param name="Text">The line, without its newline.</param>
/// <param name="ReadAt">When it was read, as a timestamp of the clock <see cref="InputLines"/> was given.</param>
internal sealed record InputLine(string Text, long ReadAt);

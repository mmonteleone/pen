using System.Diagnostics;
using System.Text;

namespace Pen.Platform;

/// <summary>A running child that Pen talks to in lines: written to its stdin, read from its stdout.</summary>
/// <remarks>
/// Made by <see cref="Proc.StartLink"/>. Its stdout is read on a thread of its own into a bounded queue, its stdin
/// written on another, and its stderr kept (the first <see cref="StderrLimit"/> bytes) by a third, so a child that
/// stops reading or writing never blocks Pen past the timeout it gives each <see cref="Read"/>. Killing the child
/// closes its pipes, which ends those threads.
/// </remarks>
internal sealed class ProcLink : IDisposable
{
    /// <summary>The most bytes of stderr kept.</summary>
    private const int StderrLimit = 16 * 1024;

    /// <summary>The most lines read ahead of Pen; past this the child's stdout fills and it waits.</summary>
    private const int ReadAhead = 1024;

    private readonly Process _process;
    private readonly int _maxLineBytes;
    private readonly LineQueue _incoming = new(ReadAhead);
    private readonly LineQueue _outgoing = new(int.MaxValue);
    private readonly Thread _errorReader;
    private readonly Lock _stderrGate = new();
    private readonly MemoryStream _stderr = new();
    private volatile bool _overLimit;

    /// <summary>Starts reading and writing <paramref name="process"/>'s redirected streams.</summary>
    /// <param name="process">The child, with stdin, stdout and stderr redirected; this disposes it.</param>
    /// <param name="maxLineBytes">The longest line read, without its newline. A longer one kills the child.</param>
    internal ProcLink(Process process, int maxLineBytes)
    {
        _process = process;
        _maxLineBytes = maxLineBytes;
        // Taken here, before the threads start, as Proc.CaptureBytes does.
        var output = process.StandardOutput.BaseStream;
        var error = process.StandardError.BaseStream;
        var input = process.StandardInput.BaseStream;
        StartThread(() => ReadLines(output), "pen link stdout");
        StartThread(() => WriteLines(input), "pen link stdin");
        _errorReader = StartThread(() => KeepStderr(error), "pen link stderr");
    }

    /// <summary>Queues <paramref name="line"/>, without its newline, to be written to the child's stdin.</summary>
    /// <remarks>Never blocks. Lines sent after <see cref="CloseInput"/>, or after the child stopped reading, are
    /// dropped: the reply that doesn't come says so.</remarks>
    public void Send(ReadOnlySpan<byte> line) => _outgoing.TryAdd([.. line, (byte)'\n']);

    /// <summary>Closes the child's stdin once the lines sent so far are written.</summary>
    public void CloseInput() => _outgoing.Complete();

    /// <summary>Waits up to <paramref name="timeout"/> for the child's next line.</summary>
    /// <returns>The line; or that the child closed its stdout (and exited), wrote a line over the limit (and was
    /// killed), or neither in time (and lives on).</returns>
    public LinkRead Read(TimeSpan timeout)
    {
        var started = Stopwatch.GetTimestamp();
        switch (_incoming.Take(timeout, out var line))
        {
            case LineQueue.Taken.Line when line is not null:
                return new LinkRead.Line(line);
            case LineQueue.Taken.TimedOut:
                return new LinkRead.TimedOut();
        }
        if (_overLimit)
            return new LinkRead.OverLimit();
        var left = timeout - Stopwatch.GetElapsedTime(started);
        if (left < TimeSpan.Zero)
            left = TimeSpan.Zero;
        if (!_process.TryWaitForExitStatus(left, out var status))
        {
            // Its stdout closed, but it lingers: it's no use any more.
            Kill();
            return new LinkRead.Ended(-1, ReadStderr());
        }
        _errorReader.Join(left);
        return new LinkRead.Ended(status.ExitCode, ReadStderr());
    }

    /// <summary>Kills the child and its process tree, unless it has exited.</summary>
    public void Kill() => Proc.KillTree(_process);

    /// <summary>Closes the child's stdin and gives it <paramref name="grace"/> to exit, then kills it.</summary>
    public void Close(TimeSpan grace)
    {
        CloseInput();
        if (!_process.TryWaitForExitStatus(grace, out _))
            Kill();
    }

    /// <summary>Kills the child if it's still running.</summary>
    public void Dispose()
    {
        // Completing both queues frees a thread waiting to add to either.
        _outgoing.Complete();
        _incoming.Complete();
        Kill();
        _process.Dispose();
        lock (_stderrGate)
            _stderr.Dispose();
    }

    private static Thread StartThread(ThreadStart work, string name)
    {
        // Background, so a thread blocked on a pipe that a lingering descendant holds open never keeps Pen running.
        var thread = new Thread(work) { IsBackground = true, Name = name };
        thread.Start();
        return thread;
    }

    /// <summary>Splits the child's stdout into lines for <see cref="Read"/> until it closes.</summary>
    /// <remarks>A last line without a newline was cut off, so it's dropped.</remarks>
    private void ReadLines(Stream output)
    {
        try
        {
            using (output)
            {
                var pending = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int count;
                while ((count = output.Read(chunk)) > 0)
                {
                    var data = chunk.AsSpan(0, count);
                    int newline;
                    while ((newline = data.IndexOf((byte)'\n')) >= 0)
                    {
                        if (!TryAppend(pending, data[..newline]))
                            return;
                        if (!_incoming.TryAdd(pending.ToArray()))
                            return;
                        pending.SetLength(0);
                        data = data[(newline + 1)..];
                    }
                    if (!TryAppend(pending, data))
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The pipe broke: the child is gone.
        }
        finally
        {
            _incoming.Complete();
        }
    }

    /// <summary>Appends to a partial line, unless that makes it longer than the limit.</summary>
    /// <returns>Whether it fit; if not, the child is killed.</returns>
    private bool TryAppend(MemoryStream pending, ReadOnlySpan<byte> data)
    {
        if (pending.Length + data.Length > _maxLineBytes)
        {
            _overLimit = true;
            Kill();
            return false;
        }
        pending.Write(data);
        return true;
    }

    /// <summary>Writes each line sent to the child's stdin, then closes it.</summary>
    private void WriteLines(Stream input)
    {
        try
        {
            using (input)
            {
                while (_outgoing.Take(Timeout.InfiniteTimeSpan, out var line) is LineQueue.Taken.Line
                    && line is not null)
                {
                    input.Write(line);
                    input.Flush();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The child stopped reading; the reply that doesn't come says so.
        }
        finally
        {
            _outgoing.Complete();
        }
    }

    /// <summary>Keeps the start of the child's stderr, reading the rest so it never blocks on a full pipe.</summary>
    private void KeepStderr(Stream error)
    {
        try
        {
            using (error)
            {
                var chunk = new byte[4096];
                int count;
                while ((count = error.Read(chunk)) > 0)
                {
                    lock (_stderrGate)
                    {
                        var room = (int)Math.Max(0, StderrLimit - _stderr.Length);
                        if (room > 0)
                            _stderr.Write(chunk, 0, Math.Min(room, count));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The child is gone.
        }
    }

    private string ReadStderr()
    {
        lock (_stderrGate)
            return Encoding.UTF8.GetString(_stderr.GetBuffer(), 0, (int)_stderr.Length);
    }

    /// <summary>A queue of lines between a pipe's thread and Pen, bounded, that one side completes.</summary>
    /// <param name="capacity">The most lines it holds; adding waits for room.</param>
    private sealed class LineQueue(int capacity)
    {
        private readonly Queue<byte[]> _lines = new();

        // Monitor's, for Wait and PulseAll: not a Lock.
        private readonly object _gate = new();
        private bool _completed;

        /// <summary>How <see cref="Take"/> ended.</summary>
        public enum Taken
        {
            /// <summary>It took a line.</summary>
            Line,

            /// <summary>The queue is empty and complete: no more lines will come.</summary>
            Completed,

            /// <summary>No line came in time.</summary>
            TimedOut,
        }

        /// <summary>Adds <paramref name="line"/>, waiting while the queue is full.</summary>
        /// <returns>Whether it was added: false once the queue is complete.</returns>
        public bool TryAdd(byte[] line)
        {
            lock (_gate)
            {
                while (_lines.Count >= capacity && !_completed)
                    Monitor.Wait(_gate);
                if (_completed)
                    return false;
                _lines.Enqueue(line);
                Monitor.PulseAll(_gate);
                return true;
            }
        }

        /// <summary>Takes the next line, waiting up to <paramref name="timeout"/> (or forever, if infinite).</summary>
        /// <returns>How it ended; <paramref name="line"/> is set only for <see cref="Taken.Line"/>.</returns>
        public Taken Take(TimeSpan timeout, out byte[]? line)
        {
            var started = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                while (_lines.Count == 0)
                {
                    line = null;
                    if (_completed)
                        return Taken.Completed;
                    if (timeout == Timeout.InfiniteTimeSpan)
                    {
                        Monitor.Wait(_gate);
                        continue;
                    }
                    var left = timeout - Stopwatch.GetElapsedTime(started);
                    if (left <= TimeSpan.Zero || !Monitor.Wait(_gate, left))
                    {
                        if (_lines.Count == 0 && !_completed)
                            return Taken.TimedOut;
                    }
                }
                line = _lines.Dequeue();
                Monitor.PulseAll(_gate);
                return Taken.Line;
            }
        }

        /// <summary>Lets no more lines in; those already in can still be taken.</summary>
        public void Complete()
        {
            lock (_gate)
            {
                _completed = true;
                Monitor.PulseAll(_gate);
            }
        }
    }
}

/// <summary>What <see cref="ProcLink.Read"/> got.</summary>
internal abstract record LinkRead
{
    private LinkRead()
    {
    }

    /// <summary>A line the child wrote.</summary>
    /// <param name="Bytes">The line, without its newline.</param>
    public sealed record Line(byte[] Bytes) : LinkRead;

    /// <summary>No line came in time; the child lives on.</summary>
    public sealed record TimedOut : LinkRead;

    /// <summary>The child closed its stdout and exited (or lingered, and was killed).</summary>
    /// <param name="ExitCode">Its exit code, as <see cref="Proc.ToExitCode"/> gives it, or -1 when it was killed.
    /// </param>
    /// <param name="StandardError">The start of what it wrote to stderr.</param>
    public sealed record Ended(int ExitCode, string StandardError) : LinkRead;

    /// <summary>The child wrote a line over the limit, so it was killed.</summary>
    public sealed record OverLimit : LinkRead;
}

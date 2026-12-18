using Pen.Proxy.Platform;
using Pen.Proxy.Protection;
using Pen.Shared.Control;

namespace Pen.Proxy.GitFilter;

/// <summary>The mount target as <c>/proc</c> shows it, by its PID.</summary>
/// <param name="pid">The target's PID, from start.sh. A PID namespace's init, so it's never reused while pen-proxy,
/// which the kernel ends with it, runs.</param>
/// <param name="initialBufferSize">The size of the buffer its mount table is first read into; a test reads into a
/// small one.</param>
/// <remarks>The target is gone only once each of its threads is: its main thread may exit (a zombie with no namespaces
/// to show) while another runs on in the same mount namespace.</remarks>
internal sealed class ProcessMountTarget(int pid, int initialBufferSize = ProcessMountTarget.InitialBufferSize)
    : IProtectTarget
{
    /// <summary>The size of the buffer the mount table is first read into, which doubles while a table fills it: a
    /// session's table takes about 200 bytes a mount, and an export three or four mounts.</summary>
    internal const int InitialBufferSize = 64 * 1024;

    private const int ENOENT = 2;

    private readonly string _mountInfo = $"/proc/{pid}/mountinfo";

    /// <summary>What the last table was read into, kept from one read to the next.</summary>
    private byte[] _buffer = new byte[initialBufferSize];

    public bool IsGone()
    {
        string[] tasks;
        try
        {
            tasks = Directory.GetDirectories($"/proc/{pid}/task");
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        foreach (var task in tasks)
        {
            if (!IsTaskGone(task))
                return false;
        }
        return true;
    }

    /// <remarks>Anyone may read a process's mountinfo: it needs no privilege, nor the target's being dumpable. Called
    /// from one thread at a time.</remarks>
    public ReadOnlySpan<byte> ReadMounts()
    {
        using var handle = File.OpenHandle(_mountInfo, FileMode.Open, FileAccess.Read);
        var length = 0;
        while (true)
        {
            if (length == _buffer.Length)
                Array.Resize(ref _buffer, _buffer.Length * 2);
            // Read in order from the start, as the kernel makes the table one record after another.
            var read = RandomAccess.Read(handle, _buffer.AsSpan(length), length);
            if (read == 0)
                return _buffer.AsSpan(0, length);
            length += read;
        }
    }

    /// <remarks>Through <c>/proc/&lt;pid&gt;/root</c>, which pen-proxy may open as the target's user while the target
    /// holds no capability pen-proxy lacks and is dumpable, as start.sh's pen-mount needs too.</remarks>
    public ProtectMountIdentity? IdentifyMountAt(string path) => Native.IdentifyMountAt(pid, path);

    /// <summary>Tells whether the thread at <paramref name="task"/>, a <c>/proc/&lt;pid&gt;/task/&lt;tid&gt;</c>
    /// directory, has ended or is ending.</summary>
    private static bool IsTaskGone(string task)
    {
        string stat;
        try
        {
            stat = File.ReadAllText($"{task}/stat");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        // "pid (comm) state ...": the name may hold anything, so the state is found after its last ')'.
        var close = stat.LastIndexOf(')');
        if (close >= 0 && close + 2 < stat.Length && stat[close + 2] is 'Z' or 'X' or 'x')
            return true;
        // A thread lets go of its namespaces early in exiting, and then has none to show here.
        return Native.ReadLinkError($"{task}/ns/mnt") == ENOENT;
    }
}

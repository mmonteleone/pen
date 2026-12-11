using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>The mount target as <c>/proc</c> shows it, by its PID.</summary>
/// <param name="pid">The target's PID, from start.sh. A PID namespace's init, so it's never reused while pen-proxy,
/// which the kernel ends with it, runs.</param>
/// <remarks>The target is gone only once each of its threads is: its main thread may exit (a zombie with no namespaces
/// to show) while another runs on in the same mount namespace.</remarks>
internal sealed class ProcessMountTarget(int pid) : IMountTarget
{
    private const int ENOENT = 2;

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

    /// <remarks>Anyone may read a process's mountinfo: it needs no privilege, nor the target's being dumpable.
    /// </remarks>
    public string ReadMounts() => File.ReadAllText($"/proc/{pid}/mountinfo");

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

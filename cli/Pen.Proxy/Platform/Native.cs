using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pen.Proxy.Platform;

/// <summary>pen-proxy's calls into libc, which .NET doesn't offer.</summary>
/// <remarks>pen-proxy runs on Linux; its tests also run on macOS, so flags that differ are given for both.</remarks>
internal static partial class Native
{
    private const string Libc = "libc";

    // open(2) is variadic: O_CREAT is never passed, so the mode is never read.
    [LibraryImport(Libc, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenNative(string path, int flags);

    private const int O_RDONLY = 0, EPERM = 1, ENOENT = 2, EACCES = 13, ENOTDIR = 20;
    private static int O_CLOEXEC => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    private static int O_NONBLOCK => OperatingSystem.IsMacOS() ? 0x4 : 0x800;

    /// <summary>Gets O_NOFOLLOW, which differs by architecture on Linux.</summary>
    /// <exception cref="PlatformNotSupportedException">The architecture's value isn't known.</exception>
    private static int O_NOFOLLOW
    {
        get
        {
            if (OperatingSystem.IsMacOS())
                return 0x100;
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => 0x20000,
                Architecture.Arm64 => 0x8000,
                _ => throw new PlatformNotSupportedException("O_NOFOLLOW isn't known on this architecture"),
            };
        }
    }

    // prctl(2) is variadic; every argument it reads is passed, as an unsigned long, which Linux's calling conventions
    // pass the same way for a variadic call.
    [LibraryImport(Libc, EntryPoint = "prctl", SetLastError = true)]
    private static partial int PrctlNative(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [LibraryImport(Libc, EntryPoint = "fchmod", SetLastError = true)]
    private static partial int FchmodNative(SafeHandle fd, uint mode);

    private const int PR_GET_DUMPABLE = 3, PR_SET_DUMPABLE = 4;

    /// <summary>Marks the process dumpable or not. Non-dumpable, only a process with CAP_SYS_PTRACE in its user
    /// namespace can trace it or open its <c>/proc/&lt;pid&gt;</c> <c>root</c>, <c>cwd</c>, <c>fd</c>, <c>mem</c>
    /// or <c>environ</c>, even one running as the same user.</summary>
    /// <remarks>Linux only. Every thread shares it, and it lasts until the process execs.</remarks>
    /// <exception cref="IOException">prctl failed; the message names the errno.</exception>
    public static void SetDumpable(bool dumpable)
    {
        if (PrctlNative(PR_SET_DUMPABLE, dumpable ? 1u : 0u, 0, 0, 0) != 0)
            throw new IOException($"prctl(PR_SET_DUMPABLE) failed: errno {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Tells whether the process is dumpable (Linux only).</summary>
    /// <exception cref="IOException">prctl failed; the message names the errno.</exception>
    public static bool IsDumpable()
    {
        var dumpable = PrctlNative(PR_GET_DUMPABLE, 0, 0, 0, 0);
        if (dumpable < 0)
            throw new IOException($"prctl(PR_GET_DUMPABLE) failed: errno {Marshal.GetLastPInvokeError()}");
        return dumpable != 0;
    }

    /// <summary>Sets the mode of the open file <paramref name="handle"/>.</summary>
    /// <remarks>On Linux, a Unix socket's file is created by bind with its descriptor's mode less the umask, so
    /// setting the mode before binding means the file is never more open than that.</remarks>
    /// <exception cref="IOException">fchmod failed; the message names the errno.</exception>
    public static void SetMode(SafeHandle handle, UnixFileMode mode)
    {
        if (FchmodNative(handle, (uint)mode) != 0)
            throw new IOException($"fchmod failed: errno {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>
    /// Opens the regular file at <paramref name="path"/> for reading, never through a symlink at that name, and
    /// without blocking on a FIFO.
    /// </summary>
    /// <returns>
    /// The handle, or null if a symlink or anything but a regular file is there, or it can't be opened.
    /// </returns>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <remarks>
    /// The type is checked on the descriptor that's read, so swapping the file after the check changes nothing.
    /// </remarks>
    public static SafeFileHandle? OpenRegularNoFollow(string path)
    {
        var fd = OpenNative(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is EACCES or EPERM)
                throw new UnauthorizedAccessException($"permission denied: {path}");
            if (errno is ENOENT or ENOTDIR)
                throw new FileNotFoundException(null, path);
            return null;
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (handle.Type == FileHandleType.RegularFile)
            return handle;
        handle.Dispose();
        return null;
    }
}

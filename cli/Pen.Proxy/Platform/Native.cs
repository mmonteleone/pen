using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pen.Shared.Control;

namespace Pen.Proxy.Platform;

/// <summary>pen-proxy's calls into libc, which .NET doesn't offer.</summary>
/// <remarks>pen-proxy runs on Linux; its tests also run on macOS, so flags that differ are given for both.</remarks>
internal static partial class Native
{
    private const string Libc = "libc";

    // open(2) is variadic: O_CREAT is never passed, so the mode is never read.
    [LibraryImport(Libc, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenNative(string path, int flags);

    // open(2) with its mode argument, for Linux, where variadic arguments are passed like any other. Apple's arm64
    // convention passes them on the stack, so macOS creates a file another way.
    [LibraryImport(Libc, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenCreateNative(string path, int flags, uint mode);

    [LibraryImport(Libc, EntryPoint = "fstat", SetLastError = true)]
    private static partial int FstatNative(SafeHandle fd, Span<byte> stat);

    [LibraryImport(Libc, EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LstatNative(string path, Span<byte> stat);

    [LibraryImport(Libc, EntryPoint = "pread", SetLastError = true)]
    private static partial nint PreadNative(SafeHandle fd, Span<byte> buffer, nuint count, long offset);

    [LibraryImport(Libc, EntryPoint = "fstatat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int FstatatNative(SafeHandle directory, string name, Span<byte> stat, int flags);

    [LibraryImport(Libc, EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int StatxNative(int directory, string path, int flags, uint mask, Span<byte> statx);

    [LibraryImport(Libc, EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int FstatxNative(SafeHandle fd, string path, int flags, uint mask, Span<byte> statx);

    // statx(2) is Linux's own, so these are its values. Each libc Pen runs on (glibc 2.28 and later, musl 1.2.5 and
    // later) falls back to fstatat, without a birth time, on a kernel without it.
    private const int AT_FDCWD = -100, AT_EMPTY_PATH = 0x1000;
    private const uint STATX_BASIC_STATS = 0x7FF, STATX_BTIME = 0x800;

    // A mount's ID (Linux 5.8), the one the mount table lists, and its ID that's never reused (Linux 6.8); either is
    // given at stx_mnt_id.
    private const uint STATX_TYPE = 0x1, STATX_INO = 0x100, STATX_MNT_ID = 0x1000, STATX_MNT_ID_UNIQUE = 0x4000;
    private const int StatxMountIdAt = 144;

    [LibraryImport(Libc, EntryPoint = "renameat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameatNative(SafeHandle fromDirectory, string fromName, SafeHandle toDirectory,
        string toName);

    // The calls below that take a name as bytes are for names that may not be UTF-8, as a Linux file system allows;
    // each name is passed with a NUL after it (TryTerminate).

    [LibraryImport(Libc, EntryPoint = "openat", SetLastError = true)]
    private static partial int OpenatNative(SafeHandle directory, ReadOnlySpan<byte> name, int flags);

    [LibraryImport(Libc, EntryPoint = "fstatat", SetLastError = true)]
    private static partial int FstatatBytesNative(
        SafeHandle directory, ReadOnlySpan<byte> name, Span<byte> stat, int flags);

    [LibraryImport(Libc, EntryPoint = "statx", SetLastError = true)]
    private static partial int StatxBytesNative(
        SafeHandle directory, ReadOnlySpan<byte> name, int flags, uint mask, Span<byte> statx);

    [LibraryImport(Libc, EntryPoint = "renameat", SetLastError = true)]
    private static partial int RenameatBytesNative(
        SafeHandle fromDirectory, ReadOnlySpan<byte> fromName, SafeHandle toDirectory, ReadOnlySpan<byte> toName);

    // Linux's renameat2 (glibc 2.28 and later, musl 1.2.5 and later) and macOS's renameatx_np: renameat with flags.
    [LibraryImport(Libc, EntryPoint = "renameat2", SetLastError = true)]
    private static partial int Renameat2Native(SafeHandle fromDirectory, ReadOnlySpan<byte> fromName,
        SafeHandle toDirectory, ReadOnlySpan<byte> toName, uint flags);

    [LibraryImport(Libc, EntryPoint = "renameatx_np", SetLastError = true)]
    private static partial int RenameatxNpNative(SafeHandle fromDirectory, ReadOnlySpan<byte> fromName,
        SafeHandle toDirectory, ReadOnlySpan<byte> toName, uint flags);

    // Linux's RENAME_NOREPLACE and macOS's RENAME_EXCL: fail with EEXIST rather than replace the target.
    private static uint RenameNoReplaceFlag => OperatingSystem.IsMacOS() ? 0x4u : 0x1u;

    [LibraryImport(Libc, EntryPoint = "fchmodat", SetLastError = true)]
    private static partial int FchmodatNative(SafeHandle directory, ReadOnlySpan<byte> name, uint mode, int flags);

    [LibraryImport(Libc, EntryPoint = "chmod", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int ChmodNative(string path, uint mode);

    [LibraryImport(Libc, EntryPoint = "dup", SetLastError = true)]
    private static partial int DupNative(SafeHandle fd);

    [LibraryImport(Libc, EntryPoint = "lseek", SetLastError = true)]
    private static partial long LseekNative(SafeHandle fd, long offset, int whence);

    // x86-64 macOS's plain fdopendir and readdir are the ones with 32-bit inodes and another struct dirent.
    [LibraryImport(Libc, EntryPoint = "fdopendir", SetLastError = true)]
    private static partial nint FdopendirNative(SafeHandle fd);

    [LibraryImport(Libc, EntryPoint = "fdopendir$INODE64", SetLastError = true)]
    private static partial nint FdopendirInode64Native(SafeHandle fd);

    [LibraryImport(Libc, EntryPoint = "readdir", SetLastError = true)]
    private static partial nint ReaddirNative(nint directory);

    [LibraryImport(Libc, EntryPoint = "readdir$INODE64", SetLastError = true)]
    private static partial nint ReaddirInode64Native(nint directory);

    [LibraryImport(Libc, EntryPoint = "closedir", SetLastError = true)]
    private static partial int ClosedirNative(nint directory);

    private const byte DT_FIFO = 1, DT_CHR = 2, DT_DIR = 4, DT_BLK = 6, DT_REG = 8, DT_LNK = 10, DT_SOCK = 12;

    private const int O_RDONLY = 0, O_RDWR = 2, EPERM = 1, ENOENT = 2, EINTR = 4, EACCES = 13, ENOTDIR = 20;
    private const int EEXIST = 17, EXDEV = 18, EISDIR = 21, EINVAL = 22, ENFILE = 23, EMFILE = 24;
    private static int ENOTEMPTY => OperatingSystem.IsMacOS() ? 66 : 39;
    private static int ENAMETOOLONG => OperatingSystem.IsMacOS() ? 63 : 36;
    private const int ENXIO = 6;
    private static int ELOOP => OperatingSystem.IsMacOS() ? 62 : 40;
    private static int EOPNOTSUPP => OperatingSystem.IsMacOS() ? 102 : 95;
    private static int AT_SYMLINK_NOFOLLOW => OperatingSystem.IsMacOS() ? 0x20 : 0x100;
    private const int StatBufferBytes = 256;
    private static int O_CREAT => OperatingSystem.IsMacOS() ? 0x200 : 0x40;
    private static int O_EXCL => OperatingSystem.IsMacOS() ? 0x800 : 0x80;
    private static int O_CLOEXEC => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    private const int O_PATH = 0x200000; // the same on x86-64 and arm64 Linux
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

    /// <summary>Gets O_DIRECTORY, which differs by architecture on Linux.</summary>
    /// <exception cref="PlatformNotSupportedException">The architecture's value isn't known.</exception>
    private static int O_DIRECTORY
    {
        get
        {
            if (OperatingSystem.IsMacOS())
                return 0x100000;
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => 0x10000,
                Architecture.Arm64 => 0x4000,
                _ => throw new PlatformNotSupportedException("O_DIRECTORY isn't known on this architecture"),
            };
        }
    }

    // prctl(2) is variadic; every argument it reads is passed, as an unsigned long, which Linux's calling conventions
    // pass the same way for a variadic call.
    [LibraryImport(Libc, EntryPoint = "prctl", SetLastError = true)]
    private static partial int PrctlNative(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [LibraryImport(Libc, EntryPoint = "fsync", SetLastError = true)]
    private static partial int FsyncNative(SafeHandle fd);

    [LibraryImport(Libc, EntryPoint = "fchmod", SetLastError = true)]
    private static partial int FchmodNative(SafeHandle fd, uint mode);

    private const int PR_GET_DUMPABLE = 3, PR_SET_DUMPABLE = 4, PR_SET_THP_DISABLE = 41, PR_GET_THP_DISABLE = 42;

    [LibraryImport(Libc, EntryPoint = "statfs", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int StatfsNative(string path, Span<byte> buffer);

    // ioctl(2) is variadic; the one argument it reads is a pointer, which Linux's calling conventions pass the same
    // way for a variadic call.
    [LibraryImport(Libc, EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlNative(SafeHandle fd, nuint request, out int value);

    // FS_IOC_GETFLAGS is _IOR('f', 1, long) on 64-bit Linux, though the kernel reads and writes an int.
    private const nuint FS_IOC_GETFLAGS = 0x80086601;
    private const int FS_CASEFOLD_FL = 0x40000000;

    [LibraryImport(Libc, EntryPoint = "getrlimit", SetLastError = true)]
    private static partial int GetrlimitNative(int resource, out ResourceLimit limit);

    [LibraryImport(Libc, EntryPoint = "setrlimit", SetLastError = true)]
    private static partial int SetrlimitNative(int resource, in ResourceLimit limit);

    private static int RLIMIT_NOFILE => OperatingSystem.IsMacOS() ? 8 : 7;

    /// <summary>struct rlimit on 64-bit Linux and macOS: the soft limit, then the hard one.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceLimit
    {
        public ulong Current;
        public ulong Maximum;
    }

    /// <summary>Gets the soft and hard limits on the process's open descriptors (RLIMIT_NOFILE).</summary>
    /// <exception cref="IOException">getrlimit failed; the message names the errno.</exception>
    public static (ulong Soft, ulong Hard) OpenFileLimits()
    {
        if (GetrlimitNative(RLIMIT_NOFILE, out var limit) != 0)
            throw new IOException($"getrlimit(RLIMIT_NOFILE) failed: errno {Marshal.GetLastPInvokeError()}");
        return (limit.Current, limit.Maximum);
    }

    /// <summary>Raises the soft limit on the process's open descriptors to its hard limit (Linux only), which needs
    /// no privilege.</summary>
    /// <returns>The soft limit in force afterwards.</returns>
    /// <exception cref="IOException">getrlimit or setrlimit failed; the message names the errno.</exception>
    /// <exception cref="PlatformNotSupportedException">This isn't Linux, where macOS's hard limit can be more than
    /// setrlimit takes.</exception>
    public static ulong RaiseOpenFileLimit()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("the descriptor limit is raised only on Linux");
        var (soft, hard) = OpenFileLimits();
        if (soft >= hard)
            return soft;
        var raised = new ResourceLimit { Current = hard, Maximum = hard };
        if (SetrlimitNative(RLIMIT_NOFILE, in raised) != 0)
            throw new IOException($"setrlimit(RLIMIT_NOFILE) failed: errno {Marshal.GetLastPInvokeError()}");
        return raised.Current;
    }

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

    /// <summary>Keeps the kernel from backing the process's memory with transparent huge pages, or lets it again.
    /// </summary>
    /// <remarks>Linux 3.15 and later. It lasts across fork and execve.</remarks>
    /// <exception cref="IOException">prctl failed; the message names the errno.</exception>
    public static void SetTransparentHugePagesDisabled(bool disabled)
    {
        if (PrctlNative(PR_SET_THP_DISABLE, disabled ? 1u : 0u, 0, 0, 0) != 0)
            throw new IOException($"prctl(PR_SET_THP_DISABLE) failed: errno {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Tells whether transparent huge pages are disabled for the process (Linux only).</summary>
    /// <exception cref="IOException">prctl failed; the message names the errno.</exception>
    public static bool AreTransparentHugePagesDisabled()
    {
        var disabled = PrctlNative(PR_GET_THP_DISABLE, 0, 0, 0, 0);
        if (disabled < 0)
            throw new IOException($"prctl(PR_GET_THP_DISABLE) failed: errno {Marshal.GetLastPInvokeError()}");
        return disabled != 0;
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

    /// <summary>Creates the regular file at <paramref name="path"/>, which must not exist, for reading and writing,
    /// with <paramref name="mode"/> from the start.</summary>
    /// <remarks>Nothing at the name is followed or replaced, a symlink included. On Linux the mode is the one
    /// <c>open</c> creates the file with, less the umask, so the file is never more open than that; elsewhere it's set
    /// right after creation.</remarks>
    /// <exception cref="IOException">The file exists, or it can't be created.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    public static SafeFileHandle CreateNew(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsLinux())
        {
            var created = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            try
            {
                SetMode(created, mode);
                return created;
            }
            catch
            {
                created.Dispose();
                throw;
            }
        }
        var fd = OpenCreateNative(path, O_RDWR | O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW, (uint)mode);
        if (fd >= 0)
            return new SafeFileHandle(fd, ownsHandle: true);
        var errno = Marshal.GetLastPInvokeError();
        throw errno switch
        {
            EACCES or EPERM => new UnauthorizedAccessException($"permission denied: {path}"),
            ENOENT or ENOTDIR => new DirectoryNotFoundException($"no such directory for {path}"),
            EMFILE or ENFILE => new TooManyOpenFilesException($"open({path}) failed: errno {errno}"),
            _ => new IOException($"open({path}) failed: errno {errno}"),
        };
    }

    /// <summary>Flushes the open file or directory <paramref name="handle"/> to its storage, with fsync.</summary>
    /// <exception cref="IOException">fsync failed; the message names the errno.</exception>
    public static void Sync(SafeHandle handle)
    {
        while (FsyncNative(handle) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno != EINTR)
                throw new IOException($"fsync failed: errno {errno}");
        }
    }

    /// <summary>Gets how many hard links the open file <paramref name="handle"/> has.</summary>
    /// <exception cref="IOException">fstat failed; the message names the errno.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>stat</c> layout isn't known.</exception>
    public static long LinkCount(SafeHandle handle)
    {
        Span<byte> stat = stackalloc byte[StatBufferBytes];
        if (FstatNative(handle, stat) != 0)
            throw new IOException($"fstat failed: errno {Marshal.GetLastPInvokeError()}");
        // st_nlink's place in struct stat: after st_dev, st_ino and, on arm64 Linux, st_mode.
        if (OperatingSystem.IsMacOS())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => BitConverter.ToUInt16(stat[6..]),
                Architecture.X64 => BitConverter.ToUInt16(stat[10..]),
                _ => throw new PlatformNotSupportedException("struct stat isn't known on this architecture"),
            };
        }
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => (long)BitConverter.ToUInt64(stat[16..]),
            Architecture.Arm64 => BitConverter.ToUInt32(stat[20..]),
            _ => throw new PlatformNotSupportedException("struct stat isn't known on this architecture"),
        };
    }

    /// <summary>Reads from the open file <paramref name="handle"/> at <paramref name="offset"/>, with pread.</summary>
    /// <returns>How many bytes were read: 0 at or past the end.</returns>
    /// <exception cref="IOException">pread failed; the message names the errno.</exception>
    /// <remarks>
    /// For a descriptor opened non-blocking, which .NET reads at its current position whatever offset it's given.
    /// </remarks>
    public static int ReadAt(SafeHandle handle, Span<byte> buffer, long offset)
    {
        while (true)
        {
            var read = PreadNative(handle, buffer, (nuint)buffer.Length, offset);
            if (read >= 0)
                return (int)read;
            var errno = Marshal.GetLastPInvokeError();
            if (errno != EINTR)
                throw new IOException($"pread failed: errno {errno}");
        }
    }

    /// <summary>Gets the device and inode of the open file <paramref name="handle"/>.</summary>
    /// <exception cref="IOException">fstat failed; the message names the errno.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>stat</c> layout isn't known.</exception>
    public static FileId FileIdOf(SafeHandle handle)
    {
        Span<byte> stat = stackalloc byte[StatBufferBytes];
        if (FstatNative(handle, stat) != 0)
            throw new IOException($"fstat failed: errno {Marshal.GetLastPInvokeError()}");
        return FileIdIn(stat);
    }

    /// <summary>Gets the device and inode of what is at <paramref name="path"/>, without following a symlink there.
    /// </summary>
    /// <returns>False if nothing is there or it can't be stat'ed.</returns>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>stat</c> layout isn't known.</exception>
    public static bool TryGetFileId(string path, out FileId id)
    {
        Span<byte> stat = stackalloc byte[StatBufferBytes];
        if (LstatNative(path, stat) != 0)
        {
            id = default;
            return false;
        }
        id = FileIdIn(stat);
        return true;
    }

    /// <summary>Stats the open file <paramref name="handle"/>.</summary>
    /// <exception cref="IOException">fstat failed; the message names the errno.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>stat</c> layout isn't known.</exception>
    public static FileStat StatOf(SafeHandle handle)
    {
        Span<byte> stat = stackalloc byte[StatBufferBytes];
        if (OperatingSystem.IsLinux())
        {
            if (FstatxNative(handle, "", AT_EMPTY_PATH, STATX_BASIC_STATS | STATX_BTIME, stat) != 0)
                throw new IOException($"statx failed: errno {Marshal.GetLastPInvokeError()}");
            return FileStatInStatx(stat);
        }
        if (FstatNative(handle, stat) != 0)
            throw new IOException($"fstat failed: errno {Marshal.GetLastPInvokeError()}");
        return FileStatIn(stat);
    }

    /// <summary>Stats what is at <paramref name="path"/>, without following a symlink there.</summary>
    /// <returns>False if nothing is there or it can't be stat'ed.</returns>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>stat</c> layout isn't known.</exception>
    public static bool TryStat(string path, out FileStat stat)
    {
        Span<byte> buffer = stackalloc byte[StatBufferBytes];
        if (OperatingSystem.IsLinux())
        {
            var found = StatxNative(AT_FDCWD, path, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS | STATX_BTIME, buffer) == 0;
            stat = found ? FileStatInStatx(buffer) : default;
            return found;
        }
        if (LstatNative(path, buffer) != 0)
        {
            stat = default;
            return false;
        }
        stat = FileStatIn(buffer);
        return true;
    }

    /// <summary>Gets the device and inode of what is at <paramref name="name"/> in the open directory
    /// <paramref name="directory"/>, without following a symlink there.</summary>
    /// <returns>False if nothing is there or it can't be stat'ed.</returns>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>stat</c> layout isn't known.</exception>
    public static bool TryGetFileIdAt(SafeHandle directory, string name, out FileId id)
    {
        Span<byte> stat = stackalloc byte[StatBufferBytes];
        if (FstatatNative(directory, name, stat, AT_SYMLINK_NOFOLLOW) != 0)
        {
            id = default;
            return false;
        }
        id = FileIdIn(stat);
        return true;
    }

    /// <summary>Renames <paramref name="fromName"/> in the open directory <paramref name="fromDirectory"/> to
    /// <paramref name="toName"/> in <paramref name="toDirectory"/>, replacing what's there, with renameat.</summary>
    /// <returns>How it ended.</returns>
    /// <remarks>Neither name is followed if it's a symlink, and the directories are the ones the descriptors were
    /// opened on, wherever they are now.</remarks>
    public static RenameOutcome RenameAt(
        SafeHandle fromDirectory, string fromName, SafeHandle toDirectory, string toName) =>
        RenameatNative(fromDirectory, fromName, toDirectory, toName) == 0
            ? RenameOutcome.Done
            : RenameFailure(Marshal.GetLastPInvokeError());

    /// <summary>Renames the name <paramref name="fromName"/>, as bytes, to <paramref name="toName"/>, both in the
    /// open directory <paramref name="directory"/>, replacing what's there, with renameat.</summary>
    /// <returns>How it ended.</returns>
    /// <remarks>Neither name is followed if it's a symlink, and the directory is the one the descriptor was opened on,
    /// wherever it is now.</remarks>
    public static RenameOutcome RenameAt(SafeHandle directory, ReadOnlySpan<byte> fromName, ReadOnlySpan<byte> toName)
    {
        if (!TryTerminate(fromName, out var from) || !TryTerminate(toName, out var to))
            return RenameOutcome.NotFound;
        return RenameatBytesNative(directory, from, directory, to) == 0
            ? RenameOutcome.Done
            : RenameFailure(Marshal.GetLastPInvokeError());
    }

    /// <summary>Renames the name <paramref name="fromName"/>, as bytes, to <paramref name="toName"/>, both in the
    /// open directory <paramref name="directory"/>, only if nothing has the new name: renameat2 with RENAME_NOREPLACE
    /// on Linux, renameatx_np with RENAME_EXCL on macOS.</summary>
    /// <returns>How it ended: <see cref="RenameOutcome.Exists"/> when something has the new name, and
    /// <see cref="RenameOutcome.Invalid"/> where the file system doesn't take the flag.</returns>
    /// <remarks>Neither name is followed if it's a symlink, and the directory is the one the descriptor was opened on,
    /// wherever it is now.</remarks>
    public static RenameOutcome RenameNoReplaceAt(
        SafeHandle directory, ReadOnlySpan<byte> fromName, ReadOnlySpan<byte> toName)
    {
        if (!TryTerminate(fromName, out var from) || !TryTerminate(toName, out var to))
            return RenameOutcome.NotFound;
        var result = OperatingSystem.IsMacOS()
            ? RenameatxNpNative(directory, from, directory, to, RenameNoReplaceFlag)
            : Renameat2Native(directory, from, directory, to, RenameNoReplaceFlag);
        if (result == 0)
            return RenameOutcome.Done;
        var errno = Marshal.GetLastPInvokeError();
        return errno == EEXIST || errno == ENOTEMPTY ? RenameOutcome.Exists : RenameFailure(errno);
    }

    /// <summary>Gets how a rename that failed with <paramref name="errno"/> ended.</summary>
    private static RenameOutcome RenameFailure(int errno)
    {
        if (errno == ENOTEMPTY || errno == EEXIST)
            return RenameOutcome.NotEmpty;
        if (errno == ENAMETOOLONG)
            return RenameOutcome.NameTooLong;
        return errno switch
        {
            ENOENT => RenameOutcome.NotFound,
            EACCES or EPERM => RenameOutcome.AccessDenied,
            EISDIR => RenameOutcome.IsDirectory,
            ENOTDIR => RenameOutcome.NotDirectory,
            EINVAL => RenameOutcome.Invalid,
            EXDEV => RenameOutcome.CrossDevice,
            _ => RenameOutcome.Failed,
        };
    }

    /// <summary>Stats what is at the name <paramref name="name"/>, as bytes, in the open directory
    /// <paramref name="directory"/>, without following a symlink there.</summary>
    /// <param name="directory">The directory.</param>
    /// <param name="name">A name in it.</param>
    /// <param name="entry">What stat reports.</param>
    /// <returns>False if nothing is there or it can't be stat'ed.</returns>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>stat</c> layout isn't known.</exception>
    public static bool TryStatAt(SafeHandle directory, ReadOnlySpan<byte> name, out EntryStat entry)
    {
        entry = default;
        if (!TryTerminate(name, out var terminated))
            return false;
        Span<byte> buffer = stackalloc byte[StatBufferBytes];
        if (OperatingSystem.IsLinux())
        {
            if (StatxBytesNative(
                    directory, terminated, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS | STATX_BTIME, buffer) != 0)
            {
                return false;
            }
            entry = EntryStatInStatx(buffer);
            return true;
        }
        if (FstatatBytesNative(directory, terminated, buffer, AT_SYMLINK_NOFOLLOW) != 0)
            return false;
        entry = EntryStatIn(buffer);
        return true;
    }

    /// <summary>Stats what is at <paramref name="path"/>, without following a symlink there.</summary>
    /// <param name="path">The path.</param>
    /// <param name="entry">What stat reports.</param>
    /// <returns>False if nothing is there or it can't be stat'ed.</returns>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>stat</c> layout isn't known.</exception>
    public static bool TryStatEntry(string path, out EntryStat entry)
    {
        entry = default;
        Span<byte> buffer = stackalloc byte[StatBufferBytes];
        if (OperatingSystem.IsLinux())
        {
            if (StatxNative(AT_FDCWD, path, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS | STATX_BTIME, buffer) != 0)
                return false;
            entry = EntryStatInStatx(buffer);
            return true;
        }
        if (LstatNative(path, buffer) != 0)
            return false;
        entry = EntryStatIn(buffer);
        return true;
    }

    /// <summary>Reads an <see cref="EntryStat"/> from a struct statx.</summary>
    private static EntryStat EntryStatInStatx(ReadOnlySpan<byte> buffer) =>
        // stx_nlink and stx_mode's places in struct statx.
        new(FileStatInStatx(buffer), TypeOf(BitConverter.ToUInt16(buffer[28..])), BitConverter.ToUInt32(buffer[16..]));

    /// <summary>Reads an <see cref="EntryStat"/> from a macOS struct stat.</summary>
    private static EntryStat EntryStatIn(ReadOnlySpan<byte> buffer)
    {
        // st_mode and st_nlink's places in a macOS struct stat (FileStatIn, LinkCount).
        var modeAt = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 ? 4 : 8;
        return new(FileStatIn(buffer), TypeOf(BitConverter.ToUInt16(buffer[modeAt..])),
            BitConverter.ToUInt16(buffer[(modeAt + 2)..]));
    }

    /// <summary>Gets the kind of file a <c>st_mode</c> names.</summary>
    private static FileHandleType TypeOf(int mode) => (mode & 0xF000) switch
    {
        0x4000 => FileHandleType.Directory,
        0x8000 => FileHandleType.RegularFile,
        0xA000 => FileHandleType.SymbolicLink,
        0x1000 => FileHandleType.Pipe,
        0x2000 => FileHandleType.CharacterDevice,
        0x6000 => FileHandleType.BlockDevice,
        0xC000 => FileHandleType.Socket,
        _ => FileHandleType.Unknown,
    };

    /// <summary>Gives the directory at the name <paramref name="name"/>, as bytes, in the open directory
    /// <paramref name="directory"/> the mode bits <paramref name="wanted"/> it lacks, never through a symlink at the
    /// name.</summary>
    /// <returns>Its new mode, or null when it had them all or no directory is there: nothing, a symlink, or another
    /// kind of file.</returns>
    /// <remarks>
    /// <para>On Linux the directory is opened O_PATH with O_NOFOLLOW and O_DIRECTORY, which needs no permission on it
    /// and opens nothing but a directory, and its mode is read from that descriptor and set through
    /// <c>/proc/self/fd</c>, so the mode changed is that directory's, whatever has the name by then.</para>
    /// <para>macOS has no O_PATH: there it's set by name with fchmodat and AT_SYMLINK_NOFOLLOW once a stat finds a
    /// directory, so what's put at the name in between has its own mode changed, a symlink's included, never what a
    /// symlink points at.</para>
    /// </remarks>
    /// <exception cref="IOException">Setting the mode failed; the message names the errno.</exception>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    public static UnixFileMode? AddDirectoryModeAt(SafeHandle directory, ReadOnlySpan<byte> name, UnixFileMode wanted)
    {
        if (!TryTerminate(name, out var terminated))
            return null;
        if (!OperatingSystem.IsLinux())
        {
            if (!TryStatAt(directory, name, out var entry) || entry.Type is not FileHandleType.Directory)
                return null;
            var had = (UnixFileMode)entry.Stat.Mode;
            if ((had & wanted) == wanted)
                return null;
            if (FchmodatNative(directory, terminated, (uint)(had | wanted), AT_SYMLINK_NOFOLLOW) != 0)
                throw new IOException($"fchmodat failed: errno {Marshal.GetLastPInvokeError()}");
            return had | wanted;
        }
        var fd = OpenatNative(directory, terminated, O_PATH | O_NOFOLLOW | O_DIRECTORY | O_CLOEXEC);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is EMFILE or ENFILE)
                throw new TooManyOpenFilesException($"openat failed: errno {errno}");
            return null;
        }
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (handle.Type is not FileHandleType.Directory)
            return null;
        var mode = (UnixFileMode)StatOf(handle).Mode;
        if ((mode & wanted) == wanted)
            return null;
        if (ChmodNative($"/proc/self/fd/{fd}", (uint)(mode | wanted)) != 0)
            throw new IOException($"chmod through /proc/self/fd failed: errno {Marshal.GetLastPInvokeError()}");
        return mode | wanted;
    }

    /// <summary>Lists the open directory <paramref name="directory"/> through its descriptor, with each name as the
    /// bytes the file system holds, whether they're UTF-8 or not.</summary>
    /// <returns>Each name but "." and "..", with the kind of file the directory says it is:
    /// <see cref="FileHandleType.Unknown"/> where the file system doesn't say.</returns>
    /// <remarks>The listing reads a duplicate of the descriptor from its start, so it needs no permission beyond the
    /// read the descriptor was opened with.</remarks>
    /// <exception cref="IOException">The directory can't be read; the message names the errno.</exception>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform's <c>struct dirent</c> isn't known.</exception>
    public static IReadOnlyList<(byte[] Name, FileHandleType Type)> ListDirectory(SafeHandle directory)
    {
        var inode64 = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture is Architecture.X64;
        // d_reclen, d_type and d_name's places in struct dirent; macOS also has d_namlen, before d_type.
        var (typeAt, nameAt) = OperatingSystem.IsMacOS() ? (20, 21) : (18, 19);
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new PlatformNotSupportedException("struct dirent isn't known on this architecture");

        var fd = DupNative(directory);
        if (fd < 0)
            throw DirectoryFailure("dup", Marshal.GetLastPInvokeError());
        nint stream = 0;
        using (var duplicate = new SafeFileHandle(fd, ownsHandle: true))
        {
            // A duplicate shares the original's offset, which an earlier listing may have moved.
            if (LseekNative(duplicate, 0, 0) < 0)
                throw DirectoryFailure("lseek", Marshal.GetLastPInvokeError());
            stream = inode64 ? FdopendirInode64Native(duplicate) : FdopendirNative(duplicate);
            if (stream == 0)
                throw DirectoryFailure("fdopendir", Marshal.GetLastPInvokeError());
            // The stream owns the descriptor now, and closedir closes it.
            duplicate.SetHandleAsInvalid();
        }
        try
        {
            List<(byte[] Name, FileHandleType Type)> entries = [];
            while (true)
            {
                var entry = inode64 ? ReaddirInode64Native(stream) : ReaddirNative(stream);
                if (entry == 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    return errno == 0 ? entries : throw DirectoryFailure("readdir", errno);
                }
                var length = OperatingSystem.IsMacOS()
                    ? (ushort)Marshal.ReadInt16(entry, 18)
                    : (ushort)Marshal.ReadInt16(entry, 16) - nameAt;
                var name = new byte[length];
                Marshal.Copy(entry + nameAt, name, 0, length);
                var end = Array.IndexOf(name, (byte)0);
                if (end >= 0)
                    name = name[..end];
                if (name is [(byte)'.'] or [(byte)'.', (byte)'.'])
                    continue;
                entries.Add((name, Marshal.ReadByte(entry, typeAt) switch
                {
                    DT_DIR => FileHandleType.Directory,
                    DT_REG => FileHandleType.RegularFile,
                    DT_LNK => FileHandleType.SymbolicLink,
                    DT_FIFO => FileHandleType.Pipe,
                    DT_CHR => FileHandleType.CharacterDevice,
                    DT_BLK => FileHandleType.BlockDevice,
                    DT_SOCK => FileHandleType.Socket,
                    _ => FileHandleType.Unknown,
                }));
            }
        }
        finally
        {
            ClosedirNative(stream);
        }
    }

    private static IOException DirectoryFailure(string call, int errno) => errno is EMFILE or ENFILE
        ? new TooManyOpenFilesException($"{call} failed: errno {errno}")
        : new IOException($"{call} failed: errno {errno}");

    /// <summary>Copies a name given as bytes with a NUL after it, for a call that takes a C string.</summary>
    /// <returns>False for a name no file has: empty, or with a NUL in it.</returns>
    private static bool TryTerminate(ReadOnlySpan<byte> name, out byte[] terminated)
    {
        terminated = [];
        if (name.IsEmpty || name.Contains((byte)0))
            return false;
        terminated = new byte[name.Length + 1];
        name.CopyTo(terminated);
        return true;
    }

    /// <summary>Reads st_dev and st_ino from a <c>struct stat</c> that fstat, lstat or fstatat filled in.</summary>
    private static FileId FileIdIn(ReadOnlySpan<byte> stat)
    {
        if (OperatingSystem.IsMacOS())
        {
            // A 32-bit st_dev; then on arm64 st_mode and st_nlink before a 64-bit st_ino, and on x64, whose plain
            // fstat and lstat are the 32-bit inode ones, a 32-bit st_ino.
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => new(BitConverter.ToUInt32(stat), BitConverter.ToUInt64(stat[8..])),
                Architecture.X64 => new(BitConverter.ToUInt32(stat), BitConverter.ToUInt32(stat[4..])),
                _ => throw new PlatformNotSupportedException("struct stat isn't known on this architecture"),
            };
        }
        // 64-bit Linux, glibc and musl: st_dev then st_ino, both 64 bits.
        return RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64
            ? new(BitConverter.ToUInt64(stat), BitConverter.ToUInt64(stat[8..]))
            : throw new PlatformNotSupportedException("struct stat isn't known on this architecture");
    }

    /// <summary>Reads the fields of <see cref="FileStat"/> from a macOS <c>struct stat</c> that fstat or lstat filled
    /// in.</summary>
    private static FileStat FileStatIn(ReadOnlySpan<byte> stat)
    {
        // st_mode, then after st_rdev the access, modification, change and (on arm64, whose plain stat is the 64-bit
        // inode one) birth times, each a 64-bit tv_sec then tv_nsec, then st_size.
        var (mode, size, times, hasBirthTime) = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => (4, 96, 32, true),
            Architecture.X64 => (8, 72, 24, false),
            _ => throw new PlatformNotSupportedException("struct stat isn't known on this architecture"),
        };
        return new FileStat(
            FileIdIn(stat),
            BitConverter.ToUInt16(stat[mode..]) & 0xFFFu,
            BitConverter.ToInt64(stat[size..]),
            TimeIn(stat[times..]),
            TimeIn(stat[(times + 16)..]),
            TimeIn(stat[(times + 32)..]),
            hasBirthTime ? TimeIn(stat[(times + 48)..]) : null);
    }

    /// <summary>Reads the fields of <see cref="FileStat"/> from a <c>struct statx</c>, whose layout is the same on
    /// every Linux architecture.</summary>
    /// <remarks>
    /// The device is put together from its major and minor numbers as glibc's and musl's <c>makedev</c> do, so it's
    /// the st_dev that fstat and lstat report (<see cref="FileIdIn"/>).
    /// </remarks>
    private static FileStat FileStatInStatx(ReadOnlySpan<byte> statx)
    {
        var mask = BitConverter.ToUInt32(statx);
        ulong major = BitConverter.ToUInt32(statx[136..]);
        ulong minor = BitConverter.ToUInt32(statx[140..]);
        var device = ((major & 0xFFFFF000) << 32) | ((major & 0xFFF) << 8)
            | ((minor & 0xFFFFFF00) << 12) | (minor & 0xFF);
        return new FileStat(
            new FileId(device, BitConverter.ToUInt64(statx[32..])),
            BitConverter.ToUInt16(statx[28..]) & 0xFFFu,
            BitConverter.ToInt64(statx[40..]),
            StatxTimeIn(statx[64..]),
            StatxTimeIn(statx[112..]),
            StatxTimeIn(statx[96..]),
            (mask & STATX_BTIME) != 0 ? StatxTimeIn(statx[80..]) : null);
    }

    /// <summary>Reads a <c>struct statx_timestamp</c> of a 64-bit tv_sec and a 32-bit tv_nsec as a UTC time.
    /// </summary>
    private static DateTime StatxTimeIn(ReadOnlySpan<byte> timestamp) =>
        DateTime.UnixEpoch.AddTicks(
            (BitConverter.ToInt64(timestamp) * TimeSpan.TicksPerSecond)
            + (BitConverter.ToUInt32(timestamp[8..]) / 100));

    /// <summary>Reads a <c>struct timespec</c> of a 64-bit tv_sec and tv_nsec as a UTC time.</summary>
    private static DateTime TimeIn(ReadOnlySpan<byte> timespec) =>
        DateTime.UnixEpoch.AddTicks(
            (BitConverter.ToInt64(timespec) * TimeSpan.TicksPerSecond) + (BitConverter.ToInt64(timespec[8..]) / 100));

    /// <summary>Gets the type of the file system holding <paramref name="path"/>, the magic number <c>statfs</c>
    /// reports (Linux only).</summary>
    /// <exception cref="IOException">statfs failed; the message names the errno.</exception>
    /// <exception cref="PlatformNotSupportedException">This isn't Linux, where the layout of <c>struct statfs</c> is
    /// known.</exception>
    public static uint FileSystemType(string path)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("struct statfs is known only on Linux");
        Span<byte> buffer = stackalloc byte[StatBufferBytes];
        if (StatfsNative(path, buffer) != 0)
            throw new IOException($"statfs failed: errno {Marshal.GetLastPInvokeError()}");
        // f_type is the first field, a long on 64-bit Linux with glibc and musl; the magic numbers are 32 bits.
        return (uint)(BitConverter.ToUInt64(buffer) & uint.MaxValue);
    }

    [LibraryImport(Libc, EntryPoint = "readlink", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint ReadLinkNative(string path, Span<byte> buffer, nuint size);

    [LibraryImport(Libc, EntryPoint = "readlinkat", SetLastError = true)]
    private static partial nint ReadLinkAtNative(SafeHandle directory, ReadOnlySpan<byte> name, Span<byte> buffer,
        nuint size);

    /// <summary>The longest symlink target <see cref="ReadLinkAt"/> reads: PATH_MAX on Linux.</summary>
    private const int MaxLinkTarget = 4096;

    /// <summary>Reads what the symlink at the name <paramref name="name"/>, as bytes, in the open directory
    /// <paramref name="directory"/> holds.</summary>
    /// <returns>Its target's bytes, or null if what's there isn't a symlink or holds more than
    /// <see cref="MaxLinkTarget"/> bytes.</returns>
    /// <exception cref="FileNotFoundException">Nothing has the name.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    public static byte[]? ReadLinkAt(SafeHandle directory, ReadOnlySpan<byte> name)
    {
        if (!TryTerminate(name, out var terminated))
            throw new FileNotFoundException("no file has an empty name or one with a NUL in it");
        var buffer = new byte[MaxLinkTarget + 1];
        var length = ReadLinkAtNative(directory, terminated, buffer, (nuint)buffer.Length);
        if (length < 0)
        {
            return Marshal.GetLastPInvokeError() switch
            {
                ENOENT or ENOTDIR => throw new FileNotFoundException("readlinkat failed: nothing has the name"),
                EACCES or EPERM => throw new UnauthorizedAccessException("readlinkat failed: permission denied"),
                _ => null,
            };
        }
        return length > MaxLinkTarget ? null : buffer[..(int)length];
    }

    [LibraryImport(Libc, EntryPoint = "readlink", SetLastError = true)]
    private static partial nint ReadLinkBytesNative(ReadOnlySpan<byte> path, Span<byte> buffer, nuint size);

    /// <summary>Reads the path the kernel has now for the open file <paramref name="handle"/>, through
    /// <c>/proc/self/fd</c> (Linux only), as this process's mount namespace sees it.</summary>
    /// <returns>The path's bytes, or null when this isn't Linux, or it can't be read or is longer than
    /// <see cref="MaxLinkTarget"/> bytes.</returns>
    /// <remarks>The kernel's path for a file that's been removed ends in <c>" (deleted)"</c>, and one it can't name
    /// from this process's root isn't absolute: whoever uses it checks it leads to the file.</remarks>
    public static byte[]? PathOf(SafeHandle handle)
    {
        if (!OperatingSystem.IsLinux())
            return null;
        Span<byte> path = stackalloc byte[48];
        var buffer = new byte[MaxLinkTarget + 1];
        var added = false;
        nint length;
        try
        {
            handle.DangerousAddRef(ref added);
            var pathLength = DescriptorPath((int)handle.DangerousGetHandle(), parent: false, path);
            length = ReadLinkBytesNative(path[..pathLength], buffer, (nuint)buffer.Length);
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
        return length is < 0 or > MaxLinkTarget ? null : buffer[..(int)length];
    }

    /// <summary>Reads the symlink at <paramref name="path"/>, as a check that it can be read.</summary>
    /// <returns>0 when it can, or the errno <c>readlink</c> failed with.</returns>
    public static int ReadLinkError(string path)
    {
        Span<byte> buffer = stackalloc byte[256];
        return ReadLinkNative(path, buffer, (nuint)buffer.Length) >= 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    /// <summary>Identifies the mount on top at <paramref name="path"/> in the mount namespace of process
    /// <paramref name="pid"/>, and the file or directory at its root, as a lookup of the path from that process's root
    /// reaches them, never following a symlink (Linux only).</summary>
    /// <param name="pid">The process, in this PID namespace: its root is opened through <c>/proc/&lt;pid&gt;/root</c>,
    /// which Linux allows only where this process may read it as a tracer would (the same user, no capability this
    /// one lacks, and dumpable).</param>
    /// <param name="path">An absolute path in normal form.</param>
    /// <returns>The mount, or null where the path can't be reached that way, ends in a symlink, or the kernel can't
    /// say which mount it's on (STATX_MNT_ID, Linux 5.8).</returns>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    public static ProtectMountIdentity? IdentifyMountAt(int pid, string path)
    {
        if (!OperatingSystem.IsLinux())
            return null;
        var fd = OpenNative($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/root",
            O_PATH | O_DIRECTORY | O_CLOEXEC);
        if (fd < 0)
            return FailedOpen();
        var current = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            // A name at a time, each looked up from the descriptor of the directory before it, so each lookup
            // crosses the mounts there in that namespace, and none follows a symlink: O_NOFOLLOW with O_PATH opens
            // the symlink itself, which O_DIRECTORY refuses on the way and the type check below at the end.
            var names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < names.Length; i++)
            {
                if (!TryTerminate(System.Text.Encoding.UTF8.GetBytes(names[i]), out var name))
                    return null;
                var flags = O_PATH | O_NOFOLLOW | O_CLOEXEC | (i < names.Length - 1 ? O_DIRECTORY : 0);
                var next = OpenatNative(current, name, flags);
                if (next < 0)
                    return FailedOpen();
                current.Dispose();
                current = new SafeFileHandle(next, ownsHandle: true);
            }

            Span<byte> buffer = stackalloc byte[StatBufferBytes];
            if (FstatxNative(current, "", AT_EMPTY_PATH, STATX_TYPE | STATX_INO | STATX_BTIME | STATX_MNT_ID, buffer)
                    != 0
                || (BitConverter.ToUInt32(buffer) & STATX_MNT_ID) == 0)
            {
                return null;
            }
            var entry = EntryStatInStatx(buffer);
            if (entry.Type is FileHandleType.SymbolicLink)
                return null;
            var id = (long)BitConverter.ToUInt64(buffer[StatxMountIdAt..]);
            var device = string.Create(CultureInfo.InvariantCulture,
                $"{BitConverter.ToUInt32(buffer[136..])}:{BitConverter.ToUInt32(buffer[140..])}");
            var birth = (BitConverter.ToUInt32(buffer) & STATX_BTIME) != 0
                ? string.Create(CultureInfo.InvariantCulture,
                    $"{BitConverter.ToInt64(buffer[80..])}.{BitConverter.ToUInt32(buffer[88..]):D9}")
                : null;
            // Asked apart: given STATX_MNT_ID_UNIQUE, the kernel puts the unique ID where the other would be.
            ulong? unique = null;
            if (FstatxNative(current, "", AT_EMPTY_PATH, STATX_MNT_ID_UNIQUE, buffer) == 0
                && (BitConverter.ToUInt32(buffer) & STATX_MNT_ID_UNIQUE) != 0)
            {
                unique = BitConverter.ToUInt64(buffer[StatxMountIdAt..]);
            }
            return new(unique, id, device, entry.Stat.File.Inode, birth);
        }
        finally
        {
            current.Dispose();
        }

        static ProtectMountIdentity? FailedOpen()
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is EMFILE or ENFILE)
                throw new TooManyOpenFilesException($"open failed: errno {errno}");
            return null;
        }
    }

    /// <summary>Tells whether the directory at <paramref name="path"/> has Linux's casefold flag, under which the
    /// names in it ignore case (Linux only).</summary>
    /// <returns>Null if it can't be told: nothing but a directory is opened, never through a symlink at the name,
    /// and a file system that keeps no such flags has none to report.</returns>
    /// <exception cref="PlatformNotSupportedException">This isn't Linux.</exception>
    public static bool? IsCaseFolded(string path)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("the casefold flag exists only on Linux");
        var fd = OpenNative(path, O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK);
        if (fd < 0)
            return null;
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (handle.Type != FileHandleType.Directory || IoctlNative(handle, FS_IOC_GETFLAGS, out var flags) != 0)
            return null;
        return (flags & FS_CASEFOLD_FL) != 0;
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
    public static SafeFileHandle? OpenRegularNoFollow(string path) => OpenRegularNoFollow(path, O_RDONLY | O_NONBLOCK);

    /// <summary>
    /// Opens the regular file at <paramref name="path"/> only to hold it and stat it, never through a symlink at that
    /// name.
    /// </summary>
    /// <returns>
    /// The handle, or null if a symlink or anything but a regular file is there, or it can't be opened.
    /// </returns>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied (not on Linux).</exception>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    /// <remarks>
    /// On Linux the descriptor is O_PATH, which needs no permission on the file and still pins its inode, so a file
    /// its owner can't read can be held. Nothing can be read or written through it, only stat'ed. Elsewhere it's
    /// opened for reading.
    /// </remarks>
    public static SafeFileHandle? OpenRegularNoFollowToHold(string path) =>
        OpenRegularNoFollow(path, OperatingSystem.IsLinux() ? O_PATH : O_RDONLY | O_NONBLOCK);

    /// <summary>
    /// Opens the existing regular file at <paramref name="path"/> for reading and writing, never through a symlink at
    /// that name.
    /// </summary>
    /// <remarks>
    /// Opened read-write, a FIFO doesn't block the open on Linux, so the descriptor stays blocking: .NET treats a
    /// non-blocking one as unseekable, and would read and write it at its current position, not the offsets asked for.
    /// The type is checked on the descriptor that's written.
    /// </remarks>
    /// <returns>
    /// The handle, or null if a symlink or anything but a regular file is there, or it can't be opened.
    /// </returns>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    public static SafeFileHandle? OpenRegularNoFollowForWriting(string path) => OpenRegularNoFollow(path, O_RDWR);

    /// <summary>
    /// Opens the directory at <paramref name="path"/> for reading, never through a symlink at that name, to change its
    /// mode and times through the descriptor.
    /// </summary>
    /// <returns>
    /// The handle, or null if a symlink or anything but a directory is there, or it can't be opened.
    /// </returns>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    public static SafeFileHandle? OpenDirectoryNoFollow(string path) =>
        OpenNoFollow(path, O_RDONLY | O_NONBLOCK, FileHandleType.Directory);

    /// <summary>
    /// Opens the directory at the name <paramref name="name"/>, as bytes, in the open directory
    /// <paramref name="directory"/> for reading, never through a symlink at that name.
    /// </summary>
    /// <returns>
    /// The handle, or null if a symlink or anything but a directory is there (<see cref="OpenAtFailure"/>).
    /// </returns>
    /// <exception cref="FileNotFoundException">Nothing is at the name.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    /// <exception cref="IOException">It failed some other way, as on an I/O error.</exception>
    public static SafeFileHandle? OpenDirectoryAt(SafeHandle directory, ReadOnlySpan<byte> name) =>
        OpenAtNoFollow(directory, name, O_DIRECTORY, FileHandleType.Directory);

    /// <summary>
    /// Opens the regular file at the name <paramref name="name"/>, as bytes, in the open directory
    /// <paramref name="directory"/> for reading, never through a symlink at that name, and without blocking on a FIFO.
    /// </summary>
    /// <returns>
    /// The handle, or null if a symlink or anything but a regular file is there (<see cref="OpenAtFailure"/>).
    /// </returns>
    /// <exception cref="FileNotFoundException">Nothing is at the name.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    /// <exception cref="IOException">It failed some other way, as on an I/O error.</exception>
    /// <remarks>
    /// The type is checked on the descriptor that's read, so swapping the file after the check changes nothing.
    /// </remarks>
    public static SafeFileHandle? OpenRegularAt(SafeHandle directory, ReadOnlySpan<byte> name) =>
        OpenAtNoFollow(directory, name, 0, FileHandleType.RegularFile);

    /// <summary>Gets what an open that never follows a symlink throws for an errno.</summary>
    /// <returns>
    /// Null for one that means a symlink or the wrong type of file is there (ELOOP, ENXIO and the like), or anything
    /// else the caller takes as the path not holding the file it wants.
    /// </returns>
    /// <remarks>
    /// Running out of descriptors (EMFILE, ENFILE) is <see cref="TooManyOpenFilesException"/>, so a reader can be told
    /// to close files and try again rather than that the file is gone or broken.
    /// </remarks>
    internal static Exception? OpenFailure(int errno, string path) => errno switch
    {
        EACCES or EPERM => new UnauthorizedAccessException($"permission denied: {path}"),
        ENOENT or ENOTDIR => new FileNotFoundException(null, path),
        EMFILE or ENFILE => new TooManyOpenFilesException($"open({path}) failed: errno {errno}"),
        _ => null,
    };

    /// <summary>Gets what an open of a single name in an open directory that never follows a symlink throws for an
    /// errno.</summary>
    /// <returns>Null for one that means a symlink or another kind of file is at the name (ELOOP; ENOTDIR, which
    /// O_DIRECTORY gives for anything but a directory; ENXIO, ENODEV and EOPNOTSUPP for a socket or a device), or that
    /// nothing can have it (ENAMETOOLONG).</returns>
    /// <remarks>Any other errno (EIO, ENOMEM and the like) is an <see cref="IOException"/>: what's there may be what
    /// the caller wants, so one that has to see it tries again rather than take it as gone or as another kind.
    /// </remarks>
    internal static Exception? OpenAtFailure(int errno)
    {
        if (errno is EACCES or EPERM)
            return new UnauthorizedAccessException("openat failed: permission denied");
        if (errno is ENOENT)
            return new FileNotFoundException("openat failed: nothing has the name");
        if (errno is EMFILE or ENFILE)
            return new TooManyOpenFilesException($"openat failed: errno {errno}");
        if (errno is ENOTDIR or ENXIO or ENODEV || errno == ELOOP || errno == EOPNOTSUPP || errno == ENAMETOOLONG)
            return null;
        return new IOException($"openat failed: errno {errno}");
    }

    private static SafeFileHandle? OpenAtNoFollow(
        SafeHandle directory, ReadOnlySpan<byte> name, int flags, FileHandleType type)
    {
        if (!TryTerminate(name, out var terminated))
            throw new FileNotFoundException("no file has an empty name or one with a NUL in it");
        var fd = OpenatNative(directory, terminated, O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW | flags);
        if (fd < 0)
            return OpenAtFailure(Marshal.GetLastPInvokeError()) is { } failure ? throw failure : null;
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (handle.Type == type)
            return handle;
        handle.Dispose();
        return null;
    }

    private static SafeFileHandle? OpenRegularNoFollow(string path, int flags) =>
        OpenNoFollow(path, flags, FileHandleType.RegularFile);

    private static SafeFileHandle? OpenNoFollow(string path, int flags, FileHandleType type)
    {
        var fd = OpenNative(path, flags | O_CLOEXEC | O_NOFOLLOW);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            return OpenFailure(errno, path) is { } failure ? throw failure : null;
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (handle.Type == type)
            return handle;
        handle.Dispose();
        return null;
    }

    // inotify(7), with eventfd(2) and poll(2) to wake its reader: Linux's own, for the working-tree watcher. Each libc
    // Pen runs on (glibc and musl) has them.

    [LibraryImport(Libc, EntryPoint = "inotify_init1", SetLastError = true)]
    private static partial int InotifyInit1Native(int flags);

    [LibraryImport(Libc, EntryPoint = "inotify_add_watch", SetLastError = true)]
    private static partial int InotifyAddWatchNative(SafeHandle inotify, ReadOnlySpan<byte> path, uint mask);

    [LibraryImport(Libc, EntryPoint = "inotify_rm_watch", SetLastError = true)]
    private static partial int InotifyRmWatchNative(SafeHandle inotify, int watch);

    [LibraryImport(Libc, EntryPoint = "eventfd", SetLastError = true)]
    private static partial int EventfdNative(uint initial, int flags);

    [LibraryImport(Libc, EntryPoint = "read", SetLastError = true)]
    private static partial nint ReadNative(SafeHandle fd, Span<byte> buffer, nuint count);

    [LibraryImport(Libc, EntryPoint = "write", SetLastError = true)]
    private static partial nint WriteNative(SafeHandle fd, ReadOnlySpan<byte> buffer, nuint count);

    [LibraryImport(Libc, EntryPoint = "poll", SetLastError = true)]
    private static partial int PollNative(Span<PollDescriptor> descriptors, nuint count, int timeout);

    // inotify_init1's and eventfd's flags are O_NONBLOCK's and O_CLOEXEC's, on every Linux architecture.
    private const int LinuxNonBlocking = 0x800, LinuxCloseOnExec = 0x80000;
    private const int EAGAIN = 11, ENOMEM = 12, ENOSPC = 28;
    private const short POLLIN = 0x1;

    /// <summary>struct pollfd.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int Descriptor;
        public short Events;
        public short ReturnedEvents;
    }

    /// <summary>Opens a new inotify instance, non-blocking (Linux only).</summary>
    /// <exception cref="IOException">It couldn't be opened: past the user's limit on instances or the process's or
    /// system's on descriptors, among others; the message says which.</exception>
    public static SafeFileHandle OpenInotify()
    {
        var fd = InotifyInit1Native(LinuxNonBlocking | LinuxCloseOnExec);
        if (fd >= 0)
            return new SafeFileHandle(fd, ownsHandle: true);
        var errno = Marshal.GetLastPInvokeError();
        throw new IOException(errno switch
        {
            EMFILE => "inotify_init1 failed: the user's limit on inotify instances, or the process's on descriptors, "
                + "is reached",
            ENFILE => "inotify_init1 failed: the system's limit on open files is reached",
            _ => $"inotify_init1 failed: errno {errno}",
        });
    }

    /// <summary>Watches the directory at <paramref name="path"/>, never through a symlink there, in the inotify
    /// instance <paramref name="inotify"/>.</summary>
    /// <param name="inotify">The instance.</param>
    /// <param name="path">The directory.</param>
    /// <param name="mask">What to report; <see cref="InotifyMask.OnlyDirectory"/> and
    /// <see cref="InotifyMask.DontFollow"/> are added.</param>
    /// <param name="watch">The watch descriptor, once watched: the one it already had, if it had one.</param>
    public static AddWatchOutcome AddWatch(SafeHandle inotify, string path, InotifyMask mask, out int watch)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(path + "\0");
        watch = InotifyAddWatchNative(
            inotify, bytes, (uint)(mask | InotifyMask.OnlyDirectory | InotifyMask.DontFollow));
        return watch >= 0 ? AddWatchOutcome.Added : WatchFailure(Marshal.GetLastPInvokeError());
    }

    /// <summary>Watches the open directory <paramref name="directory"/>, or the directory it's in now, in the inotify
    /// instance <paramref name="inotify"/>.</summary>
    /// <param name="inotify">The instance.</param>
    /// <param name="directory">The directory, open.</param>
    /// <param name="parent">Whether to watch the directory it's in now (its "..") rather than it.</param>
    /// <param name="mask">What to report; <see cref="InotifyMask.OnlyDirectory"/> is added.</param>
    /// <param name="watch">The watch descriptor, once watched: the one it already had, if it had one.</param>
    /// <remarks>inotify takes only a path, so this names the descriptor through <c>/proc/self/fd</c>, whose link the
    /// kernel follows to the very directory open there, whatever has its path now: the watch lands on the directory
    /// opened, never on one swapped in under its name. That link is a symlink by its own lights, so it's followed
    /// (<see cref="InotifyMask.DontFollow"/> would watch the link itself, which isn't a directory).</remarks>
    public static AddWatchOutcome AddWatchThrough(
        SafeHandle inotify, SafeHandle directory, bool parent, InotifyMask mask, out int watch)
    {
        Span<byte> path = stackalloc byte[48];
        var added = false;
        try
        {
            directory.DangerousAddRef(ref added);
            var length = DescriptorPath((int)directory.DangerousGetHandle(), parent, path);
            watch = InotifyAddWatchNative(inotify, path[..length], (uint)(mask | InotifyMask.OnlyDirectory));
        }
        finally
        {
            if (added)
                directory.DangerousRelease();
        }
        return watch >= 0 ? AddWatchOutcome.Added : WatchFailure(Marshal.GetLastPInvokeError());
    }

    /// <summary>Stops watch <paramref name="watch"/> of the inotify instance <paramref name="inotify"/>, if it's
    /// still there; its <see cref="InotifyMask.Ignored"/> event follows.</summary>
    public static void RemoveWatch(SafeHandle inotify, int watch) => _ = InotifyRmWatchNative(inotify, watch);

    /// <summary>Opens a new eventfd, non-blocking, to wake a thread waiting in
    /// <see cref="WaitReadable(SafeHandle, SafeHandle)"/> (Linux only).</summary>
    /// <exception cref="IOException">It couldn't be opened; the message names the errno.</exception>
    public static SafeFileHandle OpenEventFd()
    {
        var fd = EventfdNative(0, LinuxNonBlocking | LinuxCloseOnExec);
        if (fd < 0)
            throw new IOException($"eventfd failed: errno {Marshal.GetLastPInvokeError()}");
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    /// <summary>Adds one to the eventfd <paramref name="eventFd"/>, making it readable.</summary>
    public static void Signal(SafeHandle eventFd)
    {
        Span<byte> one = stackalloc byte[sizeof(ulong)];
        BitConverter.TryWriteBytes(one, 1UL);
        while (WriteNative(eventFd, one, (nuint)one.Length) < 0 && Marshal.GetLastPInvokeError() == EINTR)
        {
        }
    }

    /// <summary>Waits until <paramref name="first"/> or <paramref name="second"/> can be read, or has failed.
    /// </summary>
    /// <returns>Whether each can be read, or has failed, which the read that follows tells.</returns>
    /// <exception cref="IOException">poll failed; the message names the errno.</exception>
    public static (bool First, bool Second) WaitReadable(SafeHandle first, SafeHandle second)
    {
        var addedFirst = false;
        var addedSecond = false;
        try
        {
            first.DangerousAddRef(ref addedFirst);
            second.DangerousAddRef(ref addedSecond);
            Span<PollDescriptor> descriptors =
            [
                new() { Descriptor = (int)first.DangerousGetHandle(), Events = POLLIN },
                new() { Descriptor = (int)second.DangerousGetHandle(), Events = POLLIN },
            ];
            while (PollNative(descriptors, (nuint)descriptors.Length, -1) < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno != EINTR)
                    throw new IOException($"poll failed: errno {errno}");
            }
            return (descriptors[0].ReturnedEvents != 0, descriptors[1].ReturnedEvents != 0);
        }
        finally
        {
            if (addedFirst)
                first.DangerousRelease();
            if (addedSecond)
                second.DangerousRelease();
        }
    }

    /// <summary>Reads what the non-blocking descriptor <paramref name="fd"/> has to read now.</summary>
    /// <returns>How many bytes were read: 0 when there was nothing to read, or the read was interrupted.</returns>
    /// <exception cref="IOException">read failed; the message names the errno.</exception>
    public static int ReadAvailable(SafeHandle fd, Span<byte> buffer)
    {
        var read = ReadNative(fd, buffer, (nuint)buffer.Length);
        if (read >= 0)
            return (int)read;
        var errno = Marshal.GetLastPInvokeError();
        return errno is EAGAIN or EINTR ? 0 : throw new IOException($"read failed: errno {errno}");
    }

    /// <summary>Writes <c>/proc/self/fd/</c> and <paramref name="fd"/>, then <c>/..</c> when
    /// <paramref name="parent"/>, then a NUL, to <paramref name="path"/>.</summary>
    /// <returns>Its length, the NUL included.</returns>
    private static int DescriptorPath(int fd, bool parent, Span<byte> path)
    {
        var prefix = "/proc/self/fd/"u8;
        prefix.CopyTo(path);
        fd.TryFormat(path[prefix.Length..], out var digits, provider: CultureInfo.InvariantCulture);
        var length = prefix.Length + digits;
        if (parent)
        {
            "/.."u8.CopyTo(path[length..]);
            length += 3;
        }
        path[length] = 0;
        return length + 1;
    }

    private static AddWatchOutcome WatchFailure(int errno) => errno switch
    {
        EACCES or EPERM => AddWatchOutcome.Denied,
        ENOENT or ENOTDIR => AddWatchOutcome.Gone,
        ENOSPC or ENOMEM => AddWatchOutcome.NoRoom,
        _ => AddWatchOutcome.Failed,
    };

    // The FUSE device: the descriptor start.sh opened /dev/fuse on and mounted the git filter with (Linux only).

    // fcntl(2) is variadic; the one argument it reads is an int, which Linux's calling conventions pass the same way
    // for a variadic call.
    [LibraryImport(Libc, EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlNative(SafeHandle fd, int command, int argument);

    private const int F_GETFD = 1, F_SETFD = 2, F_GETFL = 3, F_SETFL = 4, FD_CLOEXEC = 1;
    private const int ENODEV = 19;
    private const uint FileTypeMask = 0xF000, CharacterDevice = 0x2000;

    /// <summary>/dev/fuse's major and minor device numbers.</summary>
    private const uint FuseMajor = 10, FuseMinor = 229;

    /// <summary>Tells whether <paramref name="fd"/> is open on /dev/fuse, to read and write (Linux only).</summary>
    /// <exception cref="IOException">It can't be stat'ed; the message names the errno.</exception>
    public static bool IsFuseDevice(SafeHandle fd)
    {
        Span<byte> statx = stackalloc byte[StatBufferBytes];
        if (FstatxNative(fd, "", AT_EMPTY_PATH, STATX_BASIC_STATS, statx) != 0)
            throw new IOException($"statx failed: errno {Marshal.GetLastPInvokeError()}");
        // stx_mode at 28, and stx_rdev_major and stx_rdev_minor at 128 and 132.
        var mode = BitConverter.ToUInt16(statx[28..]);
        var isFuse = (mode & FileTypeMask) == CharacterDevice
            && BitConverter.ToUInt32(statx[128..]) == FuseMajor
            && BitConverter.ToUInt32(statx[132..]) == FuseMinor;
        return isFuse && (FcntlNative(fd, F_GETFL, 0) & 3) == O_RDWR;
    }

    /// <summary>Makes <paramref name="fd"/> non-blocking and closed on exec (Linux only).</summary>
    /// <exception cref="IOException">fcntl failed; the message names the errno.</exception>
    public static void MakeNonBlockingAndCloseOnExec(SafeHandle fd)
    {
        var status = FcntlNative(fd, F_GETFL, 0);
        if (status < 0 || FcntlNative(fd, F_SETFL, status | LinuxNonBlocking) != 0)
            throw new IOException($"fcntl(F_SETFL) failed: errno {Marshal.GetLastPInvokeError()}");
        var descriptorFlags = FcntlNative(fd, F_GETFD, 0);
        if (descriptorFlags < 0 || FcntlNative(fd, F_SETFD, descriptorFlags | FD_CLOEXEC) != 0)
            throw new IOException($"fcntl(F_SETFD) failed: errno {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Reads once from the non-blocking descriptor <paramref name="fd"/>, as the FUSE device takes reads:
    /// one whole request a read.</summary>
    /// <returns>How it went, and the bytes read when it read some.</returns>
    /// <exception cref="IOException">read failed otherwise; the message names the errno.</exception>
    public static DeviceRead ReadDevice(SafeHandle fd, Span<byte> buffer, out int count)
    {
        while (true)
        {
            var read = ReadNative(fd, buffer, (nuint)buffer.Length);
            count = (int)Math.Max(read, 0);
            if (read > 0)
                return DeviceRead.Read;
            if (read == 0)
                return DeviceRead.Ended;
            switch (Marshal.GetLastPInvokeError())
            {
                case EINTR:
                    continue;
                case EAGAIN:
                    return DeviceRead.Empty;
                // The connection is gone: the file system was unmounted, or its mount namespace went with its
                // processes.
                case ENODEV:
                    return DeviceRead.Ended;
                case var errno:
                    throw new IOException($"read from /dev/fuse failed: errno {errno}");
            }
        }
    }

    /// <summary>Writes <paramref name="reply"/> whole to the FUSE device <paramref name="fd"/>.</summary>
    /// <returns>False if the kernel no longer waits for the reply: its request was interrupted, or the connection
    /// is gone.</returns>
    /// <exception cref="IOException">write failed otherwise, or wrote less; the message says which.</exception>
    public static bool WriteDevice(SafeHandle fd, ReadOnlySpan<byte> reply)
    {
        while (true)
        {
            var written = WriteNative(fd, reply, (nuint)reply.Length);
            if (written == reply.Length)
                return true;
            if (written >= 0)
                throw new IOException($"a write to /dev/fuse took {written} of {reply.Length} bytes");
            switch (Marshal.GetLastPInvokeError())
            {
                case EINTR:
                    continue;
                case ENOENT or ENODEV:
                    return false;
                case var errno:
                    throw new IOException($"write to /dev/fuse failed: errno {errno}");
            }
        }
    }

    /// <summary>Waits until <paramref name="fd"/> can be read, or has failed.</summary>
    /// <exception cref="IOException">poll failed; the message names the errno.</exception>
    public static void WaitReadable(SafeHandle fd) => _ = WaitReadable(fd, fd);
}

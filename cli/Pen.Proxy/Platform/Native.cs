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

    [LibraryImport(Libc, EntryPoint = "renameat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameatNative(SafeHandle fromDirectory, string fromName, SafeHandle toDirectory,
        string toName);

    private const int O_RDONLY = 0, O_RDWR = 2, EPERM = 1, ENOENT = 2, EINTR = 4, EACCES = 13, ENOTDIR = 20;
    private const int EEXIST = 17, EXDEV = 18, EISDIR = 21, EINVAL = 22, ENFILE = 23, EMFILE = 24;
    private static int ENOTEMPTY => OperatingSystem.IsMacOS() ? 66 : 39;
    private static int ENAMETOOLONG => OperatingSystem.IsMacOS() ? 63 : 36;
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

    // prctl(2) is variadic; every argument it reads is passed, as an unsigned long, which Linux's calling conventions
    // pass the same way for a variadic call.
    [LibraryImport(Libc, EntryPoint = "prctl", SetLastError = true)]
    private static partial int PrctlNative(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [LibraryImport(Libc, EntryPoint = "fsync", SetLastError = true)]
    private static partial int FsyncNative(SafeHandle fd);

    [LibraryImport(Libc, EntryPoint = "fchmod", SetLastError = true)]
    private static partial int FchmodNative(SafeHandle fd, uint mode);

    private const int PR_GET_DUMPABLE = 3, PR_SET_DUMPABLE = 4;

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
        SafeHandle fromDirectory, string fromName, SafeHandle toDirectory, string toName)
    {
        if (RenameatNative(fromDirectory, fromName, toDirectory, toName) == 0)
            return RenameOutcome.Done;
        var errno = Marshal.GetLastPInvokeError();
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
}

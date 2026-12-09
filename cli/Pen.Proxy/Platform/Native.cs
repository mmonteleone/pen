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

    [LibraryImport(Libc, EntryPoint = "renameat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameatNative(SafeHandle fromDirectory, string fromName, SafeHandle toDirectory,
        string toName);

    private const int O_RDONLY = 0, O_RDWR = 2, EPERM = 1, ENOENT = 2, EINTR = 4, EACCES = 13, ENOTDIR = 20;
    private const int EEXIST = 17, EXDEV = 18, EISDIR = 21, EINVAL = 22;
    private static int ENOTEMPTY => OperatingSystem.IsMacOS() ? 66 : 39;
    private static int ENAMETOOLONG => OperatingSystem.IsMacOS() ? 63 : 36;
    private static int AT_SYMLINK_NOFOLLOW => OperatingSystem.IsMacOS() ? 0x20 : 0x100;
    private const int StatBufferBytes = 256;
    private static int O_CREAT => OperatingSystem.IsMacOS() ? 0x200 : 0x40;
    private static int O_EXCL => OperatingSystem.IsMacOS() ? 0x800 : 0x80;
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

    [LibraryImport(Libc, EntryPoint = "statfs", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int StatfsNative(string path, Span<byte> buffer);

    // ioctl(2) is variadic; the one argument it reads is a pointer, which Linux's calling conventions pass the same
    // way for a variadic call.
    [LibraryImport(Libc, EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlNative(SafeHandle fd, nuint request, out int value);

    // FS_IOC_GETFLAGS is _IOR('f', 1, long) on 64-bit Linux, though the kernel reads and writes an int.
    private const nuint FS_IOC_GETFLAGS = 0x80086601;
    private const int FS_CASEFOLD_FL = 0x40000000;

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
            _ => new IOException($"open({path}) failed: errno {errno}"),
        };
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

    /// <summary>Reads the fields of <see cref="FileStat"/> from a <c>struct stat</c> that fstat or lstat filled in.
    /// </summary>
    private static FileStat FileStatIn(ReadOnlySpan<byte> stat)
    {
        // Where st_mode, st_size and the access, modification and change times are, each time a 64-bit tv_sec then
        // tv_nsec: on 64-bit Linux (glibc and musl) after st_blocks, and on macOS after st_rdev, ahead of st_size.
        var (mode, size, times) = (OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture) switch
        {
            (false, Architecture.X64) => (24, 48, 72),
            (false, Architecture.Arm64) => (16, 48, 72),
            (true, Architecture.Arm64) => (4, 96, 32),
            (true, Architecture.X64) => (8, 72, 24),
            _ => throw new PlatformNotSupportedException("struct stat isn't known on this architecture"),
        };
        var modeBits = OperatingSystem.IsMacOS()
            ? BitConverter.ToUInt16(stat[mode..])
            : BitConverter.ToUInt32(stat[mode..]);
        return new FileStat(
            FileIdIn(stat),
            modeBits & 0xFFF,
            BitConverter.ToInt64(stat[size..]),
            TimeIn(stat[times..]),
            TimeIn(stat[(times + 16)..]),
            TimeIn(stat[(times + 32)..]));
    }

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

    private static SafeFileHandle? OpenRegularNoFollow(string path, int flags) =>
        OpenNoFollow(path, flags, FileHandleType.RegularFile);

    private static SafeFileHandle? OpenNoFollow(string path, int flags, FileHandleType type)
    {
        var fd = OpenNative(path, flags | O_CLOEXEC | O_NOFOLLOW);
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
        if (handle.Type == type)
            return handle;
        handle.Dispose();
        return null;
    }
}

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Microsoft.Win32.SafeHandles;

namespace Pen.Platform;

/// <summary>
/// The few libc calls Pen needs, same signatures on macOS and Linux, and CoreFoundation's normalization on macOS.
/// </summary>
internal static partial class Native
{
    private const string Libc = "libc";

    [LibraryImport(Libc, EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint RealPathNative(string path, nint resolved);

    [LibraryImport(Libc, EntryPoint = "free")]
    private static partial void Free(nint ptr);

    /// <summary>Gets the process's real user ID, with getuid(2).</summary>
    [LibraryImport(Libc, EntryPoint = "getuid")]
    public static partial uint GetUid();

    /// <summary>Gets the process's real group ID, with getgid(2).</summary>
    [LibraryImport(Libc, EntryPoint = "getgid")]
    public static partial uint GetGid();

    [LibraryImport(Libc, EntryPoint = "getpwuid_r")]
    private static unsafe partial int GetPwUidRNative(uint uid, byte* passwd, byte* buffer, nuint size, nint* result);

    /// <summary>The size of the buffer given to getpwuid_r for struct passwd: more than either needs.</summary>
    private const int PasswdBufferSize = 128;

    /// <summary>The most getpwuid_r is given for the strings an entry points into.</summary>
    private const int MaxPasswdStrings = 1 << 20;

    /// <summary>Looks up the home directory the user database records for the process's real user ID.</summary>
    /// <returns>
    /// The directory as recorded (pw_dir); none if there's no entry or it records no home; or a failure if the
    /// lookup failed, the platform's layout isn't known, or the directory isn't valid UTF-8 and so can't be named
    /// exactly.
    /// </returns>
    /// <remarks>
    /// It's what HOME normally holds, but it doesn't read HOME, so a process given another HOME still finds it. pw_dir
    /// is at 48 in macOS's 64-bit struct passwd (pw_name, pw_passwd, pw_uid, pw_gid, pw_change, pw_class, pw_gecos,
    /// pw_dir) and at 32 in 64-bit glibc's and musl's (pw_name, pw_passwd, pw_uid, pw_gid, pw_gecos, pw_dir).
    /// </remarks>
    public static unsafe AccountHomeLookup GetAccountHome()
    {
        int dirOffset;
        if (nint.Size == 8 && OperatingSystem.IsMacOS())
            dirOffset = 48;
        else if (nint.Size == 8 && OperatingSystem.IsLinux())
            dirOffset = 32;
        else
            return new AccountHomeLookup.Failed("pen can't read the user database on this platform");
        var uid = GetUid();
        var passwd = stackalloc byte[PasswdBufferSize];
        for (var size = 4096; size <= MaxPasswdStrings; size *= 2)
        {
            var strings = new byte[size];
            nint found = 0;
            int error;
            fixed (byte* pointer = strings)
            {
                error = GetPwUidRNative(uid, passwd, pointer, (nuint)size, &found);
                // pw_dir points into the buffer, so it's read while the buffer is still pinned.
                if (error == 0 && found != 0)
                    return ReadAccountHome(*(byte**)(passwd + dirOffset));
            }
            // No entry: 0 with no result, or one of the codes glibc documents for a name or ID that isn't there.
            if (error is 0 or ENOENT or ESRCH or EBADF or EPERM)
                return new AccountHomeLookup.None();
            if (error != ERANGE)
            {
                return new AccountHomeLookup.Failed(
                    $"looking up user {uid} in the user database failed: {Marshal.GetPInvokeErrorMessage(error)}");
            }
        }
        return new AccountHomeLookup.Failed($"user {uid}'s entry in the user database is too large to read");
    }

    /// <summary>Reads the pw_dir string <paramref name="dir"/> points to.</summary>
    /// <returns>
    /// The home; none if the pointer is null or the string empty; or a failure if it isn't valid UTF-8, since the
    /// decoded text would name another path.
    /// </returns>
    private static unsafe AccountHomeLookup ReadAccountHome(byte* dir)
    {
        if (dir is null)
            return new AccountHomeLookup.None();
        var bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(dir);
        if (bytes.IsEmpty)
            return new AccountHomeLookup.None();
        if (!Utf8.IsValid(bytes))
            return new AccountHomeLookup.Failed("the home directory the user database records isn't valid UTF-8");
        return new AccountHomeLookup.Found(Encoding.UTF8.GetString(bytes));
    }

    [LibraryImport(Libc, EntryPoint = "isatty")]
    private static partial int IsATtyNative(int fd);

    // open(2) is variadic, and on Apple arm64 variadic arguments go on the stack, so a mode passed as a fixed argument
    // arrives as garbage. So this binding never passes O_CREAT (the mode is never read), and creat(2), which isn't
    // variadic, makes missing files.
    [LibraryImport(Libc, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenNative(string path, int flags);

    [LibraryImport(Libc, EntryPoint = "creat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int CreatNative(string path, uint mode);

    [LibraryImport(Libc, EntryPoint = "close")]
    private static partial int CloseNative(int fd);

    [LibraryImport(Libc, EntryPoint = "flock", SetLastError = true)]
    private static partial int FlockNative(int fd, int operation);

    [LibraryImport(Libc, EntryPoint = "rename", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameNative(string from, string to);

    /// <summary>
    /// Moves whatever is at <paramref name="from"/> (a file, a directory or a symlink itself) to
    /// <paramref name="to"/>, with rename(2).
    /// </summary>
    /// <exception cref="IOException">rename(2) failed.</exception>
    /// <remarks>Unlike File.Move/Directory.Move, which follow symlinks to decide what they're moving.</remarks>
    public static void Rename(string from, string to)
    {
        if (RenameNative(from, to) != 0)
            throw new IOException(Marshal.GetLastPInvokeErrorMessage());
    }

    [LibraryImport(Libc, EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int AccessNative(string path, int mode);

    private const int F_OK = 0, X_OK = 1, W_OK = 2, R_OK = 4;

    /// <summary>Checks whether the directory is shut to this user or gone, so host git can't get in either.</summary>
    /// <remarks>
    /// Only those: any other failure (ENAMETOOLONG, say) says nothing about whether it can be entered.
    /// </remarks>
    public static bool IsShutOrGone(string path) =>
        AccessNative(path, X_OK) != 0 && Marshal.GetLastPInvokeError() is EACCES or ENOENT or ENOTDIR;

    /// <summary>Checks whether nothing is at the path.</summary>
    /// <returns>True if nothing is there; false also when something above it just can't be entered.</returns>
    public static bool IsMissing(string path) =>
        AccessNative(path, F_OK) != 0 && Marshal.GetLastPInvokeError() is ENOENT or ENOTDIR;

    /// <summary>Checks whether this user can enter the directory, as host git would have to.</summary>
    /// <returns>True if it can; false also if the directory is gone.</returns>
    public static bool CanEnter(string path) => AccessNative(path, X_OK) == 0;

    /// <summary>Checks whether this user can both enter the directory and list it.</summary>
    /// <returns>True if it can; false also if the directory is gone.</returns>
    public static bool CanList(string path) => AccessNative(path, R_OK | X_OK) == 0;

    /// <summary>Checks whether this user can make and remove entries in the directory.</summary>
    /// <returns>True if it can; false also if the directory is gone.</returns>
    public static bool CanWriteIn(string path) => AccessNative(path, W_OK | X_OK) == 0;

    [LibraryImport(Libc, EntryPoint = "opendir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint OpenDirNative(string path);

    [LibraryImport(Libc, EntryPoint = "readdir", SetLastError = true)]
    private static partial nint ReadDirNative(nint dir);

    [LibraryImport(Libc, EntryPoint = "closedir")]
    private static partial int CloseDirNative(nint dir);

    private const byte DT_UNKNOWN = 0, DT_DIR = 4, DT_LNK = 10;

    /// <summary>Gets where struct dirent keeps d_type and d_name, on the 64-bit layouts Pen knows.</summary>
    /// <returns>The offsets, or null on a platform whose layout isn't known.</returns>
    private static DirentOffsets? GetDirentLayout()
    {
        if (OperatingSystem.IsLinux() && nint.Size == 8)
            return new(Type: 18, Name: 19);
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            return new(Type: 20, Name: 21);
        return null;
    }

    /// <summary>Lists the entries of <paramref name="dir"/> whose names aren't valid UTF-8.</summary>
    /// <returns>
    /// The entries, or null if that can't be found out (including on a platform whose dirent layout isn't known).
    /// </returns>
    /// <remarks>Only readdir(3) sees the real bytes: .NET's listing has U+FFFD in place of the bad ones.</remarks>
    public static IReadOnlyList<UndecodableEntry>? ListUndecodable(string dir)
    {
        if (GetDirentLayout() is not { } layout)
            return null;
        var handle = OpenDirNative(dir);
        if (handle == 0)
            return null;
        try
        {
            var found = new List<UndecodableEntry>();
            while (true)
            {
                var entry = ReadDirNative(handle);
                if (entry == 0)
                    return Marshal.GetLastPInvokeError() == 0 ? found : null;
                var name = new List<byte>();
                for (byte b; (b = Marshal.ReadByte(entry, layout.Name + name.Count)) != 0;)
                    name.Add(b);
                var bytes = name.ToArray();
                if (Utf8.IsValid(bytes))
                    continue;
                // Unknown counts as able to hold a repo: nothing here can look closer.
                var type = Marshal.ReadByte(entry, layout.Type);
                found.Add(new(bytes, type is DT_DIR or DT_LNK or DT_UNKNOWN));
            }
        }
        finally
        {
            CloseDirNative(handle);
        }
    }

    // On macOS x64 the plain opendir and readdir give the old dirent with a 32-bit inode; the $INODE64 symbols give
    // the one arm64 has. closedir is the same for both.
    [LibraryImport(Libc, EntryPoint = "opendir$INODE64", StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true)]
    private static partial nint OpenDirMacX64(string path);

    [LibraryImport(Libc, EntryPoint = "readdir$INODE64", SetLastError = true)]
    private static partial nint ReadDirMacX64(nint dir);

    /// <summary>
    /// Lists at most <paramref name="maxEntries"/> of the names in <paramref name="dir"/> with readdir(3), without
    /// looking at any entry.
    /// </summary>
    /// <returns>
    /// The names but "." and "..", in the order readdir gives them, with U+FFFD in place of bytes that aren't valid
    /// UTF-8; or null if <paramref name="dir"/> can't be listed or the platform's dirent layout isn't known.
    /// </returns>
    /// <remarks>
    /// No entry is stat'ed. .NET's listing stats each symlink's target to tell whether it's a directory, so a link to
    /// a stalled mount would stall the listing. <paramref name="dir"/> itself is opened as named, so a symlink there
    /// is followed.
    /// </remarks>
    public static IReadOnlyList<string>? ListNames(string dir, int maxEntries)
    {
        var macX64 = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
        if ((macX64 ? new DirentOffsets(Type: 20, Name: 21) : GetDirentLayout()) is not { } layout)
            return null;
        var handle = macX64 ? OpenDirMacX64(dir) : OpenDirNative(dir);
        if (handle == 0)
            return null;
        try
        {
            var names = new List<string>();
            while (names.Count < maxEntries)
            {
                var entry = macX64 ? ReadDirMacX64(handle) : ReadDirNative(handle);
                if (entry == 0)
                    return Marshal.GetLastPInvokeError() == 0 ? names : null;
                // d_name is NUL-terminated, and entry isn't null, so neither is the name.
                var name = Marshal.PtrToStringUTF8(entry + layout.Name)!;
                if (name is not ("." or ".."))
                    names.Add(name);
            }
            return names;
        }
        finally
        {
            CloseDirNative(handle);
        }
    }

    public const int LOCK_SH = 1, LOCK_EX = 2, LOCK_NB = 4, LOCK_UN = 8;

    // open(2) flags differ between the platforms; O_RDWR is 2 and ENOENT 2 on both.
    private const int O_RDONLY = 0, O_WRONLY = 1, O_RDWR = 2, ENOENT = 2, EPERM = 1, EACCES = 13, ENOTDIR = 20;
    private static int O_CLOEXEC => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    private static int O_NONBLOCK => OperatingSystem.IsMacOS() ? 0x4 : 0x800;
    private const int ESRCH = 3, ENXIO = 6, EBADF = 9, ENODEV = 19, ERANGE = 34;
    private static int EOPNOTSUPP => OperatingSystem.IsMacOS() ? 102 : 95;
    private static int ELOOP => OperatingSystem.IsMacOS() ? 62 : 40;
    private static int O_NOFOLLOW
    {
        get
        {
            if (OperatingSystem.IsMacOS())
                return 0x100;
            return RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm ? 0x8000 : 0x20000;
        }
    }

    /// <summary>The largest file <see cref="ReadRegularFile"/> reads: far above any real path file or config.</summary>
    private const int MaxTextFile = 1024 * 1024;

    /// <summary>Reads a regular file's text, through a symlink if it's one.</summary>
    /// <returns>The text, or null if it's anything but a regular file or over <see cref="MaxTextFile"/>.</returns>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="IOException">Reading fails.</exception>
    /// <remarks>
    /// Opening a FIFO for reading blocks until a writer comes, and a sparse file costs nothing to make and runs Pen out
    /// of memory. The non-blocking open returns at once, and the size check and read use that same descriptor.
    /// </remarks>
    public static string? ReadRegularFile(string path)
    {
        using var handle = OpenRegular(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        if (handle is null)
            return null;
        var length = RandomAccess.GetLength(handle);
        if (length > MaxTextFile)
            return null;
        using var reader = new StreamReader(new FileStream(handle, FileAccess.Read));
        // One spare char: filling it means the file grew past what was checked.
        var chars = new char[length + 1];
        var read = reader.ReadBlock(chars, 0, chars.Length);
        return read > length ? null : new string(chars, 0, read);
    }

    /// <summary>Reads a regular file as <see cref="ReadRegularFile"/> does, giving null where that throws.</summary>
    /// <returns>
    /// The text, or null if it's anything but a regular file, over <see cref="MaxTextFile"/>, or can't be read
    /// (missing, permission denied or any other I/O error).
    /// </returns>
    public static string? ReadRegularFileOrNull(string path)
    {
        try
        {
            return ReadRegularFile(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reads a regular file's exact bytes, through a symlink if it's one.</summary>
    /// <returns>The bytes, or null as for <see cref="ReadRegularFile"/>.</returns>
    public static byte[]? ReadRegularBytes(string path)
    {
        using var handle = OpenRegular(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        return handle is null ? null : ReadBounded(handle);
    }

    /// <summary>Opens the regular file at <paramref name="path"/> without blocking.</summary>
    /// <returns>
    /// The handle, or null if it's anything else, a symlink too when the flags say O_NOFOLLOW (a FIFO with no reader, a
    /// directory for writing and a socket can't be opened at all, and are null as well).
    /// </returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    private static SafeFileHandle? OpenRegular(string path, int flags) => AsRegular(OpenNative(path, flags), path);

    /// <summary>Takes the descriptor an open of <paramref name="path"/> returned, if it's of a regular file.</summary>
    /// <param name="fd">The descriptor, or a negative number with errno set if the open failed.</param>
    /// <param name="path">What was opened, for messages.</param>
    /// <returns>The handle, or null if the open failed for another reason or it's anything else.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    private static SafeFileHandle? AsRegular(int fd, string path)
    {
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is EACCES or EPERM)
                throw AccessDenied(path);
            if (errno is ENOENT or ENOTDIR)
                throw new FileNotFoundException(path);
            return null;
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (handle.Type == System.IO.FileHandleType.RegularFile)
            return handle;
        handle.Dispose();
        return null;
    }

    /// <summary>Reads a protected file's exact bytes and mode, never through a symlink.</summary>
    /// <returns>
    /// The file, or null if it's anything but a regular file (a symlink isn't followed) or over
    /// <see cref="MaxTextFile"/>.
    /// </returns>
    /// <remarks>Never a partial read: a copy has to be complete to be restorable.</remarks>
    public static RegularFile? ReadProtected(string path)
    {
        using var handle = OpenRegular(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW);
        if (handle is null)
            return null;
        return ReadBounded(handle) is { } bytes ? new(bytes, File.GetUnixFileMode(handle)) : null;
    }

    /// <summary>
    /// Reads a regular file's exact bytes, never through a symlink at the name, if it holds at most
    /// <paramref name="maxLength"/> bytes.
    /// </summary>
    /// <returns>
    /// The bytes, or null if it's anything but a regular file (a symlink isn't followed), holds more, or grows past
    /// its size while read.
    /// </returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    public static byte[]? ReadRegularNoFollow(string path, int maxLength)
    {
        using var handle = OpenRegular(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW);
        return handle is null ? null : ReadBounded(handle, maxLength);
    }

    /// <summary>Reads all of an open file.</summary>
    /// <returns>
    /// The bytes, or null if it's over <paramref name="maxLength"/> (<see cref="MaxTextFile"/> unless given) or grows
    /// past its size while read.
    /// </returns>
    private static byte[]? ReadBounded(SafeFileHandle handle, int maxLength = MaxTextFile)
    {
        var length = RandomAccess.GetLength(handle);
        if (length > maxLength)
            return null;
        // One spare byte: filling it means the file grew past what was checked.
        var bytes = new byte[length + 1];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = RandomAccess.Read(handle, bytes.AsSpan(total), total);
            if (read == 0)
                break;
            total += read;
        }
        return total > length ? null : bytes[..total];
    }

    /// <summary>
    /// Opens the regular file at <paramref name="path"/>, never through a symlink at that name, for changing it through
    /// the descriptor.
    /// </summary>
    /// <returns>The handle, or null if it's anything else.</returns>
    public static SafeFileHandle? OpenProtected(string path, bool write) =>
        OpenRegular(path, (write ? O_WRONLY : O_RDONLY) | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW);

    /// <summary>
    /// Opens the regular file <paramref name="name"/> in the directory open as <paramref name="directory"/>, never
    /// through a symlink there, for changing it through the descriptor, as <see cref="OpenProtected"/> does by path.
    /// </summary>
    /// <returns>The handle, or null if it's anything else.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="FileNotFoundException">Nothing has the name.</exception>
    public static SafeFileHandle? OpenProtectedIn(SafeHandle directory, string name, bool write)
    {
        var flags = (write ? O_WRONLY : O_RDONLY) | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW;
        return AsRegular(WithDescriptor(directory, parent => OpenAtNative(parent, name, flags)), name);
    }

    /// <summary>
    /// Reads the protected file <paramref name="name"/> in the directory open as <paramref name="directory"/>, as
    /// <see cref="ReadProtected"/> does by path.
    /// </summary>
    /// <returns>The file, or null if it's anything but a regular file (a symlink isn't followed) or too big.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="FileNotFoundException">Nothing has the name.</exception>
    public static RegularFile? ReadProtectedIn(SafeHandle directory, string name)
    {
        using var handle = OpenProtectedIn(directory, name, write: false);
        if (handle is null)
            return null;
        return ReadBounded(handle) is { } bytes ? new(bytes, File.GetUnixFileMode(handle)) : null;
    }

    // openat(2) with its mode argument, for Linux, where variadic arguments are passed like any other. Apple's arm64
    // convention passes them on the stack, so macOS creates a file another way (CreateNewIn).
    [LibraryImport(Libc, EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenAtCreateNative(int dirfd, string path, int flags, uint mode);

    /// <summary>Linux's O_CREAT and O_EXCL, the same on x64 and arm64.</summary>
    private const int LinuxOCreate = 0x40, LinuxOExclusive = 0x80;

    [LibraryImport(Libc, EntryPoint = "mkostempsat_np", SetLastError = true)]
    private static partial int MkostempsatNpNative(int dirfd, Span<byte> template, int suffixLength, int flags);

    /// <summary>The name macOS's <see cref="CreateNewIn"/> makes a file under before it's moved to its own.</summary>
    private const string NewFileTemplate = ".pen-new.XXXXXXXX";

    /// <summary>
    /// Creates the regular file <paramref name="name"/> in the directory open as <paramref name="directory"/>, mode
    /// 600, never through a symlink there and never in place of anything that has the name.
    /// </summary>
    /// <returns>The new file's handle, open for writing, which the caller disposes.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="IOException">
    /// Anything else stopped it: something has the name, or the platform can't do it.
    /// </exception>
    /// <remarks>
    /// Linux opens it with O_CREAT, O_EXCL and O_NOFOLLOW. macOS's openat can't be given a mode from here (see
    /// <see cref="OpenNative"/>), so mkostempsat_np makes it under a free name in that directory, mode 600 and
    /// exclusively, and it's renamed to its own there only if nothing has that name. A Pen killed between the two
    /// leaves an empty .pen-new.XXXXXXXX file there, an untracked file that's harmless to Git.
    /// </remarks>
    public static SafeFileHandle CreateNewIn(SafeHandle directory, string name)
    {
        if (OperatingSystem.IsLinux() && CanWalkDescriptors)
        {
            var flags = O_WRONLY | LinuxOCreate | LinuxOExclusive | O_NOFOLLOW | O_CLOEXEC;
            var fd = WithDescriptor(directory, parent => OpenAtCreateNative(parent, name, flags, 0b110_000_000));
            if (fd < 0)
                throw CreateException(name, Marshal.GetLastPInvokeError());
            return new(fd, ownsHandle: true);
        }
        if (!OperatingSystem.IsMacOS())
            throw new IOException("pen can't create a file safely on this platform");
        var template = Encoding.UTF8.GetBytes(NewFileTemplate + "\0");
        var made = WithDescriptor(directory, parent => MkostempsatNpNative(parent, template, 0, O_CLOEXEC));
        if (made < 0)
            throw CreateException(name, Marshal.GetLastPInvokeError());
        var handle = new SafeFileHandle(made, ownsHandle: true);
        var temporary = Encoding.UTF8.GetString(template, 0, template.Length - 1);
        try
        {
            if (!TryRenameNoReplaceIn(directory, temporary, name))
                throw new IOException($"{name} already exists");
            return handle;
        }
        catch
        {
            WithDescriptor(directory, parent => UnlinkAtNative(parent, temporary, 0));
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Turns <paramref name="errno"/>, from creating <paramref name="name"/>, into an exception.</summary>
    private static Exception CreateException(string name, int errno) =>
        errno == EEXIST ? new IOException($"{name} already exists") : ErrnoException(name, errno, "is a symlink");

    [LibraryImport(Libc, EntryPoint = "utimensat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int UTimensAtNative(int dirfd, string path, Span<long> times, int flags);

    /// <summary>Linux's statx offsets of stx_atime and stx_mtime, each a tv_sec (int64) and tv_nsec (uint32).
    /// </summary>
    private const int StatxAtimeOffset = 64, StatxMtimeOffset = 112;

    /// <summary>
    /// Sets the directory <paramref name="path"/>'s access and modification times to the ones it has, through a
    /// descriptor opened without following a symlink there, which makes overlayfs copy it up from a lower layer.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">Permission is denied: it isn't this user's, say.</exception>
    /// <exception cref="IOException">
    /// Anything else stopped it: it isn't a directory (a symlink, say), the file system is read-only, or the platform
    /// isn't Linux or its flags aren't known.
    /// </exception>
    /// <remarks>
    /// overlayfs copies a directory up on any change to its attributes, and a directory copied up has the upper
    /// layer's birth time, which then stays as it is. Setting the times to their own values changes nothing the user
    /// can see, and, unlike a change of mode, can't clear a setgid bit the user's groups wouldn't let them keep. The
    /// descriptor is opened with O_PATH, which takes no permission on the directory, so one that can be searched but
    /// not read works, and the times are set through /proc/self/fd, which names that descriptor's directory.
    /// </remarks>
    public static unsafe void CopyUpDirectory(string path)
    {
        if (!OperatingSystem.IsLinux() || !CanWalkDescriptors)
            throw new IOException("pen can't copy a directory up safely on this platform");
        var fd = OpenNative(path, LinuxOPath | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
        if (fd < 0)
            throw ErrnoException(path, Marshal.GetLastPInvokeError(), "isn't a directory (a symlink, say)");
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        const uint STATX_ATIME = 0x20, STATX_MTIME = 0x40;
        const int AT_EMPTY_PATH = 0x1000;
        var buffer = stackalloc byte[StatBufferSize];
        if (StatxNative(fd, "", AT_EMPTY_PATH, STATX_ATIME | STATX_MTIME, buffer) != 0)
            throw new IOException($"{path} can't be stat'ed");
        var bytes = new ReadOnlySpan<byte>(buffer, StatBufferSize);
        if ((MemoryMarshal.Read<uint>(bytes) & (STATX_ATIME | STATX_MTIME)) != (STATX_ATIME | STATX_MTIME))
            throw new IOException($"{path} can't be stat'ed");
        Span<long> times =
        [
            MemoryMarshal.Read<long>(bytes[StatxAtimeOffset..]),
            MemoryMarshal.Read<uint>(bytes[(StatxAtimeOffset + 8)..]),
            MemoryMarshal.Read<long>(bytes[StatxMtimeOffset..]),
            MemoryMarshal.Read<uint>(bytes[(StatxMtimeOffset + 8)..]),
        ];
        if (UTimensAtNative(AT_FDCWD, $"/proc/self/fd/{fd}", times, 0) != 0)
            throw ErrnoException(path, Marshal.GetLastPInvokeError(), "can't have its times changed");
    }

    /// <summary>
    /// Opens the file at <paramref name="path"/> for reading if it's a regular file, never following a symlink there,
    /// and returning at once for a FIFO.
    /// </summary>
    /// <returns>The handle, or null for anything else or any failure.</returns>
    /// <remarks>Type and contents then come from one descriptor, so swapping the file changes nothing.</remarks>
    public static SafeFileHandle? OpenRegularNoFollow(string path)
    {
        // O_NOFOLLOW differs by architecture on Linux, and fails closed where it isn't known.
        if (!OperatingSystem.IsMacOS()
            && RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            return null;
        }

        try
        {
            return OpenRegular(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Resolves symlinks and, on macOS, the on-disk case, with realpath(3).</summary>
    /// <returns>The real path, or null if the path doesn't exist.</returns>
    public static string? RealPath(string path)
    {
        var resolved = RealPathNative(path, 0);
        if (resolved == 0)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8(resolved);
        }
        finally
        {
            Free(resolved);
        }
    }

    // stat(2) and friends. struct stat differs by platform and architecture, so: on macOS fstatat(2), whose
    // 64-bit-inode struct has one layout on arm64 and x64 (where the symbol is fstatat$INODE64); on Linux statx(2),
    // whose struct has one layout on every architecture.
    [LibraryImport(Libc, EntryPoint = "fstatat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int FStatAtMacArm64(int dirfd, string path, byte* buffer, int flags);

    [LibraryImport(Libc, EntryPoint = "fstatat$INODE64", StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true)]
    private static unsafe partial int FStatAtMacX64(int dirfd, string path, byte* buffer, int flags);

    [LibraryImport(Libc, EntryPoint = "fstat", SetLastError = true)]
    private static unsafe partial int FStatMacArm64(int fd, byte* buffer);

    [LibraryImport(Libc, EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static unsafe partial int FStatMacX64(int fd, byte* buffer);

    [LibraryImport(Libc, EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int StatxNative(int dirfd, string path, int flags, uint mask, byte* buffer);

    [LibraryImport(Libc, EntryPoint = "readlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial nint ReadLinkAtNative(int dirfd, string path, byte* buffer, nuint size);

    // openat(2) is variadic too: as with open, O_CREAT is never passed, so the mode is never read.
    [LibraryImport(Libc, EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenAtNative(int dirfd, string path, int flags);

    [LibraryImport(Libc, EntryPoint = "unlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int UnlinkAtNative(int dirfd, string path, int flags);

    private static int AT_FDCWD => OperatingSystem.IsMacOS() ? -2 : -100;
    private static int AT_SYMLINK_NOFOLLOW => OperatingSystem.IsMacOS() ? 0x20 : 0x100;
    private static int O_DIRECTORY
    {
        get
        {
            if (OperatingSystem.IsMacOS())
                return 0x100000;
            return RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm ? 0x4000 : 0x10000;
        }
    }

    // S_IFMT, S_IFDIR, S_IFLNK and S_IFREG, the same on both platforms.
    private const int ModeTypeMask = 0xF000, ModeDirectory = 0x4000, ModeSymlink = 0xA000, ModeRegular = 0x8000;

    /// <summary>The permission bits of st_mode, with set-user-ID, set-group-ID and sticky.</summary>
    private const int PermissionMask = 0xFFF;

    /// <summary>The size of the buffer given to fstatat or statx: more than either struct needs.</summary>
    private const int StatBufferSize = 512;

    /// <summary>Whether stat calls work here, found on first use.</summary>
    private static readonly Lazy<bool> StatWorks = new(() =>
    {
        try
        {
            return StatAt(AT_FDCWD, "/", follow: true) is not null;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    });

    /// <summary>Gets whether <see cref="Stat(string, bool)"/> works on this platform.</summary>
    /// <remarks>
    /// macOS on arm64 and x64, and Linux with a libc that has statx (glibc 2.28 and later, musl 1.2.5 and later).
    /// </remarks>
    public static bool CanStat => StatWorks.Value;

    /// <summary>Gets what's at <paramref name="path"/> (through a symlink if <paramref name="follow"/>).</summary>
    /// <returns>What's there, or null if that can't be found out (nothing there, or no stat here).</returns>
    public static FileStatus? Stat(string path, bool follow) => CanStat ? StatAt(AT_FDCWD, path, follow) : null;

    /// <summary>Gets what's at <paramref name="path"/> as <see cref="Stat(string, bool)"/> does.</summary>
    /// <param name="path">The path.</param>
    /// <param name="follow">Whether a symlink at the path is followed.</param>
    /// <param name="missing">
    /// Set when the call failed with ENOENT: nothing is there. Any other failure (EACCES on a directory on the way,
    /// say) leaves it false, as does a platform where Pen can't stat.
    /// </param>
    /// <returns>What's there, or null if that can't be found out.</returns>
    public static FileStatus? Stat(string path, bool follow, out bool missing)
    {
        missing = false;
        if (!CanStat)
            return null;
        var status = StatAt(AT_FDCWD, path, follow);
        missing = status is null && Marshal.GetLastPInvokeError() == ENOENT;
        return status;
    }

    [LibraryImport(Libc, EntryPoint = "statfs", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int StatfsNative(string path, Span<byte> buffer);

    /// <summary>overlayfs's magic number, as pen-proxy's FileSystemTypes has it, from linux/magic.h.</summary>
    private const uint OverlayFileSystemType = 0x794C7630;

    /// <summary>The size of the buffer given to statfs: more than 64-bit Linux's struct statfs (120 bytes) needs.
    /// </summary>
    private const int StatfsBufferSize = 256;

    /// <summary>Tells whether <paramref name="path"/> is on an overlay file system (overlayfs), with statfs(2).
    /// </summary>
    /// <returns>
    /// Whether it is; false on macOS, which has no overlayfs; null if that can't be found out (the call failed, or
    /// the platform's layout isn't known).
    /// </returns>
    /// <remarks>
    /// f_type is the first field of 64-bit Linux's struct statfs, a long with glibc and musl, as pen-proxy's own
    /// statfs reads it (Pen.Proxy's Native.FileSystemType); the magic numbers are 32 bits.
    /// </remarks>
    public static bool? IsOnOverlay(string path)
    {
        if (OperatingSystem.IsMacOS())
            return false;
        if (!OperatingSystem.IsLinux() || nint.Size != 8)
            return null;
        Span<byte> buffer = stackalloc byte[StatfsBufferSize];
        if (StatfsNative(path, buffer) != 0)
            return null;
        return (uint)(BitConverter.ToUInt64(buffer) & uint.MaxValue) == OverlayFileSystemType;
    }

    /// <summary>Gets what's at <paramref name="path"/> relative to the directory <paramref name="dirfd"/>.</summary>
    /// <returns>What's there, or null if the call failed or the platform's layout isn't known.</returns>
    private static FileStatus? StatAt(int dirfd, string path, bool follow) =>
        ReadStatus(dirfd, path, follow ? 0 : AT_SYMLINK_NOFOLLOW);

    /// <summary>Gets what the open descriptor <paramref name="fd"/> is, with fstat(2) or statx(2).</summary>
    /// <returns>What it is, or null if the call failed or the platform's layout isn't known.</returns>
    private static FileStatus? StatOpen(int fd) => ReadStatus(fd, null, 0);

    /// <summary>Gets what the file open as <paramref name="handle"/> is, with fstat(2) or statx(2).</summary>
    /// <returns>What it is, or null if that can't be found out (no stat here, or the call failed).</returns>
    /// <remarks>
    /// It describes the file the descriptor has open, whatever has happened to its name since, so comparing its
    /// device and inode with an earlier lstat confirms the open reached the file that was checked.
    /// </remarks>
    public static FileStatus? StatOpenFile(SafeFileHandle handle)
    {
        if (!CanStat)
            return null;
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            return StatOpen((int)handle.DangerousGetHandle());
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }

    /// <summary>
    /// Stats <paramref name="path"/> relative to the directory <paramref name="fd"/> with fstatat or statx, or, when
    /// <paramref name="path"/> is null, the descriptor itself with fstat or statx's AT_EMPTY_PATH.
    /// </summary>
    /// <returns>What's there, or null if the call failed or the platform's layout isn't known.</returns>
    private static unsafe FileStatus? ReadStatus(int fd, string? path, int flags)
    {
        var buffer = stackalloc byte[StatBufferSize];
        var bytes = new ReadOnlySpan<byte>(buffer, StatBufferSize);
        ulong device;
        ulong inode;
        ulong links;
        int mode;
        uint owner;
        long? birthTime;
        ulong? size;
        long? modifiedTime;
        long? changedTime;
        if (OperatingSystem.IsMacOS())
        {
            var result = (RuntimeInformation.ProcessArchitecture, path) switch
            {
                (Architecture.Arm64, null) => FStatMacArm64(fd, buffer),
                (Architecture.X64, null) => FStatMacX64(fd, buffer),
                (Architecture.Arm64, _) => FStatAtMacArm64(fd, path, buffer, flags),
                (Architecture.X64, _) => FStatAtMacX64(fd, path, buffer, flags),
                _ => -1,
            };
            if (result != 0)
                return null;
            // st_dev (int32) at 0, st_mode (uint16) at 4, st_nlink (uint16) at 6, st_ino (uint64) at 8, st_uid
            // (uint32) at 16, st_mtimespec, st_ctimespec and st_birthtimespec (tv_sec and tv_nsec, int64 each) at 48,
            // 64 and 80, a file system without birth times leaving that 0, and st_size (int64) at 96.
            device = MemoryMarshal.Read<uint>(bytes);
            mode = MemoryMarshal.Read<ushort>(bytes[4..]);
            links = MemoryMarshal.Read<ushort>(bytes[6..]);
            inode = MemoryMarshal.Read<ulong>(bytes[8..]);
            owner = MemoryMarshal.Read<uint>(bytes[16..]);
            birthTime = ToNanoseconds(MemoryMarshal.Read<long>(bytes[80..]), MemoryMarshal.Read<long>(bytes[88..]));
            if (birthTime == 0)
                birthTime = null;
            modifiedTime = ToNanoseconds(MemoryMarshal.Read<long>(bytes[48..]), MemoryMarshal.Read<long>(bytes[56..]));
            changedTime = ToNanoseconds(MemoryMarshal.Read<long>(bytes[64..]), MemoryMarshal.Read<long>(bytes[72..]));
            size = MemoryMarshal.Read<ulong>(bytes[96..]);
        }
        else if (OperatingSystem.IsLinux())
        {
            const uint STATX_TYPE = 0x1, STATX_MODE = 0x2, STATX_NLINK = 0x4, STATX_UID = 0x8, STATX_MTIME = 0x40,
                STATX_CTIME = 0x80, STATX_INO = 0x100, STATX_SIZE = 0x200, STATX_BTIME = 0x800;
            const int AT_EMPTY_PATH = 0x1000;
            if (path is null)
                flags |= AT_EMPTY_PATH;
            const uint mask = STATX_TYPE | STATX_MODE | STATX_NLINK | STATX_UID | STATX_MTIME | STATX_CTIME | STATX_INO
                | STATX_SIZE | STATX_BTIME;
            if (StatxNative(fd, path ?? "", flags, mask, buffer) != 0)
                return null;
            // stx_mask (uint32) at 0, stx_nlink (uint32) at 16, stx_uid (uint32) at 20, stx_mode (uint16) at 28,
            // stx_ino (uint64) at 32, stx_size (uint64) at 40, stx_btime, stx_ctime and stx_mtime (tv_sec, int64, and
            // tv_nsec, uint32, each) at 80, 96 and 112, stx_dev_major and stx_dev_minor (uint32) at 136. The mask
            // says which the file system gave.
            links = MemoryMarshal.Read<uint>(bytes[16..]);
            owner = MemoryMarshal.Read<uint>(bytes[20..]);
            mode = MemoryMarshal.Read<ushort>(bytes[28..]);
            inode = MemoryMarshal.Read<ulong>(bytes[32..]);
            device = ((ulong)MemoryMarshal.Read<uint>(bytes[136..]) << 32) | MemoryMarshal.Read<uint>(bytes[140..]);
            birthTime = (MemoryMarshal.Read<uint>(bytes) & STATX_BTIME) != 0
                ? ToNanoseconds(MemoryMarshal.Read<long>(bytes[80..]), MemoryMarshal.Read<uint>(bytes[88..]))
                : null;
            var given = MemoryMarshal.Read<uint>(bytes);
            size = (given & STATX_SIZE) != 0 ? MemoryMarshal.Read<ulong>(bytes[40..]) : null;
            changedTime = (given & STATX_CTIME) != 0
                ? ToNanoseconds(MemoryMarshal.Read<long>(bytes[96..]), MemoryMarshal.Read<uint>(bytes[104..]))
                : null;
            modifiedTime = (given & STATX_MTIME) != 0
                ? ToNanoseconds(MemoryMarshal.Read<long>(bytes[112..]), MemoryMarshal.Read<uint>(bytes[120..]))
                : null;
        }
        else
        {
            return null;
        }
        var type = mode & ModeTypeMask;
        return new(device, inode, type == ModeDirectory, type == ModeSymlink, links, type == ModeRegular, birthTime,
            owner, (UnixFileMode)(mode & PermissionMask), size, modifiedTime, changedTime);
    }

    /// <summary>Gets a time as nanoseconds since the Unix epoch, from its seconds and nanoseconds.</summary>
    private static long ToNanoseconds(long seconds, long nanoseconds) => (seconds * 1_000_000_000) + nanoseconds;

    /// <summary>The largest symlink target <see cref="ReadLink"/> reads: PATH_MAX on Linux, above macOS's.</summary>
    private const int MaxLinkTarget = 4096;

    /// <summary>Reads what the symlink at <paramref name="path"/> holds, as its exact bytes.</summary>
    /// <returns>The bytes, or null if it isn't a symlink or can't be read.</returns>
    public static byte[]? ReadLink(string path) => CanStat ? ReadLinkAt(AT_FDCWD, path) : null;

    private static unsafe byte[]? ReadLinkAt(int dirfd, string path)
    {
        // One spare byte: filling it means the target may be longer than what was read.
        var buffer = new byte[MaxLinkTarget + 1];
        nint read;
        fixed (byte* pointer = buffer)
            read = ReadLinkAtNative(dirfd, path, pointer, (nuint)buffer.Length);
        return read < 0 || read > MaxLinkTarget ? null : buffer[..(int)read];
    }

    /// <summary>
    /// Removes the symlink at <paramref name="path"/>, below <paramref name="root"/>, opening each directory on the
    /// way down from <paramref name="root"/> without following a symlink.
    /// </summary>
    /// <param name="rootHandle">
    /// <paramref name="root"/> held open (<see cref="OpenDirectoryToSearch"/>), or null to open it as named.
    /// </param>
    /// <param name="root">A directory to start from, and its path in messages.</param>
    /// <param name="path">The symlink, below <paramref name="root"/>.</param>
    /// <returns>What the symlink held, as its exact bytes.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied, naming the directory it was in.</exception>
    /// <exception cref="IOException">
    /// Anything else stopped it: what's there isn't a symlink any more, a directory on the way is a symlink now, or
    /// the platform's flags aren't known.
    /// </exception>
    /// <remarks>
    /// A path, rechecked and then removed, could have a directory on the way swapped for a symlink in between, so
    /// the removal would happen wherever that leads. Through descriptors, what's checked (fstatat with
    /// AT_SYMLINK_NOFOLLOW) and what's removed (unlinkat) are in the one directory reached without a symlink, and
    /// unlinkat without AT_REMOVEDIR never removes a directory.
    /// </remarks>
    public static byte[] RemoveSymlink(SafeHandle? rootHandle, string root, string path)
    {
        if (!CanWalkDescriptors)
            throw new IOException("pen can't remove a symlink safely on this platform");
        var parts = SplitBelow(root, path);
        var (fd, at) = OpenDirectoriesDown(new(rootHandle, root), parts, (failed, _) => RemoveSymlinkException(failed),
            opened: null, SearchAccess);
        try
        {
            var name = parts[^1];
            if (StatAt(fd, name, follow: false) is not { IsSymlink: true })
                throw new IOException("it isn't a symlink any more");
            var target = ReadLinkAt(fd, name) ?? throw new IOException("what it holds can't be read");
            if (UnlinkAtNative(fd, name, 0) != 0)
                throw RemoveSymlinkException(at);
            return target;
        }
        finally
        {
            CloseNative(fd);
        }
    }

    /// <summary>Splits <paramref name="path"/> into its names below <paramref name="root"/>.</summary>
    /// <exception cref="IOException">It isn't below <paramref name="root"/>.</exception>
    private static string[] SplitBelow(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == "." || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            throw new IOException($"it isn't below {root}");
        }
        return relative.Split('/');
    }

    [LibraryImport(Libc, EntryPoint = "renameat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameAtNative(SafeHandle fromDir, string from, SafeHandle toDir, string to);

    [LibraryImport(Libc, EntryPoint = "fchmodat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int FChmodAtNative(SafeHandle dir, string path, uint mode, int flags);

    /// <summary>Linux's O_PATH, the same on x64 and arm64: a descriptor that only names a file, opened with no
    /// permission on it.</summary>
    private const int LinuxOPath = 0x200000;

    /// <summary>The flags that open a directory to list it.</summary>
    private static int ReadAccess => O_RDONLY | O_DIRECTORY;

    /// <summary>
    /// The flags that open a directory only to reach what's in it, which takes search permission on it and not read:
    /// macOS's O_SEARCH (O_EXEC with O_DIRECTORY), or Linux's O_PATH with O_DIRECTORY.
    /// </summary>
    private static int SearchAccess => OperatingSystem.IsMacOS() ? 0x40100000 : LinuxOPath | O_DIRECTORY;

    /// <summary>
    /// Opens the directory that holds <paramref name="path"/>, below <paramref name="root"/>: <paramref name="root"/>,
    /// then each directory below it without following a symlink.
    /// </summary>
    /// <param name="rootHandle">
    /// <paramref name="root"/> held open (<see cref="OpenDirectoryToSearch"/>), or null to open it as named.
    /// </param>
    /// <param name="root">A directory to start from, and its path in messages.</param>
    /// <param name="path">A path below <paramref name="root"/>.</param>
    /// <returns>The directory's handle, which the caller disposes.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied, naming the directory.</exception>
    /// <exception cref="IOException">
    /// Anything else stopped it: the path isn't below <paramref name="root"/>, a directory on the way isn't one now (a
    /// symlink, say) or is gone, or the platform's flags aren't known.
    /// </exception>
    /// <remarks>
    /// A change made by path, after a walk found what to change, could have a directory on the way swapped for a
    /// symlink in between (by another session's agent in the same tree), and land wherever that leads. Made relative to
    /// this handle (<see cref="RenameIn"/>, <see cref="ChangeModeIn"/>), it lands in the one directory reached from
    /// <paramref name="root"/> without following a symlink. Each directory on the way is opened only to search it, as
    /// a change by path would take.
    /// </remarks>
    public static SafeFileHandle OpenParentBelow(SafeHandle? rootHandle, string root, string path)
    {
        if (!CanWalkDescriptors)
            throw new IOException("pen can't change the project safely on this platform");
        var parts = SplitBelow(root, path);
        var (fd, _) = OpenDirectoriesDown(new(rootHandle, root), parts,
            (failed, _) => ErrnoException(failed, Marshal.GetLastPInvokeError(),
                "isn't a directory any more (a symlink, say)"),
            opened: null,
            SearchAccess);
        return new(fd, ownsHandle: true);
    }

    /// <summary>
    /// Opens the directory that holds <paramref name="path"/>, below <paramref name="root"/>, as
    /// <see cref="OpenParentBelow"/> does, unless a directory on the way below <paramref name="root"/> is gone.
    /// </summary>
    /// <returns>The directory's handle, which the caller disposes; or null where a directory on the way is gone
    /// (ENOENT), so nothing is at <paramref name="path"/>.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied, naming the directory.</exception>
    /// <exception cref="IOException">Anything else stopped it, as for <see cref="OpenParentBelow"/>.</exception>
    public static SafeFileHandle? OpenParentBelowIfThere(SafeHandle? rootHandle, string root, string path)
    {
        if (!CanWalkDescriptors)
            throw new IOException("pen can't reach the project safely on this platform");
        var parts = SplitBelow(root, path);
        try
        {
            var (fd, _) = OpenDirectoriesDown(new(rootHandle, root), parts,
                (failed, isRoot) =>
                {
                    var errno = Marshal.GetLastPInvokeError();
                    return errno == ENOENT && !isRoot
                        ? new DirectoryNotFoundException(failed)
                        : ErrnoException(failed, errno, "isn't a directory any more (a symlink, say)");
                },
                opened: null,
                SearchAccess);
            return new(fd, ownsHandle: true);
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Gets what's at <paramref name="name"/> in the directory open as <paramref name="directory"/>, never through a
    /// symlink there.
    /// </summary>
    /// <returns>What's there, or null if the call failed (nothing there, say).</returns>
    public static FileStatus? StatIn(SafeHandle directory, string name) =>
        WithDescriptor(directory, fd => StatAt(fd, name, follow: false));

    /// <summary>Gets what's at <paramref name="name"/> in the directory open as <paramref name="directory"/>, as
    /// <see cref="StatIn(SafeHandle, string)"/> does.</summary>
    /// <param name="directory">The directory.</param>
    /// <param name="name">The name in it.</param>
    /// <param name="missing">Set when the call failed with ENOENT: nothing has the name. Any other failure leaves it
    /// false.</param>
    /// <returns>What's there, or null if the call failed.</returns>
    public static FileStatus? StatIn(SafeHandle directory, string name, out bool missing)
    {
        var status = WithDescriptor(directory, fd =>
        {
            var found = StatAt(fd, name, follow: false);
            return (Status: found, Errno: found is null ? Marshal.GetLastPInvokeError() : 0);
        });
        missing = status.Status is null && status.Errno == ENOENT;
        return status.Status;
    }

    /// <summary>
    /// Renames whatever is at <paramref name="from"/> in the directory open as <paramref name="directory"/> (a symlink
    /// itself, never what it leads to) to <paramref name="to"/> there, with renameat(2).
    /// </summary>
    /// <exception cref="IOException">
    /// renameat failed; the message is strerror's and the HResult the errno (<see cref="IsPermissionDenied"/>).
    /// </exception>
    public static void RenameIn(SafeHandle directory, string from, string to)
    {
        if (RenameAtNative(directory, from, directory, to) != 0)
            throw RenameException(Marshal.GetLastPInvokeError());
    }

    /// <summary>The exception for a rename, or another call on a file, that failed with <paramref name="errno"/>:
    /// strerror's message, and the errno as the HResult, as .NET gives its own I/O exceptions on Unix.</summary>
    private static IOException RenameException(int errno) => new(Marshal.GetPInvokeErrorMessage(errno), errno);

    /// <summary>
    /// Tells whether a rename (<see cref="RenameIn"/>, <see cref="TryRenameNoReplaceIn"/>) failed with EACCES or
    /// EPERM.
    /// </summary>
    public static bool IsPermissionDenied(IOException exception) => exception.HResult is EACCES or EPERM;

    // Linux's renameat2 (glibc 2.28 and later, musl 1.2.5 and later) and macOS's renameatx_np: renameat with flags.
    [LibraryImport(Libc, EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Renameat2Native(SafeHandle fromDir, string from, SafeHandle toDir, string to,
        uint flags);

    [LibraryImport(Libc, EntryPoint = "renameatx_np", StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true)]
    private static partial int RenameatxNpNative(SafeHandle fromDir, string from, SafeHandle toDir, string to,
        uint flags);

    /// <summary>Linux's RENAME_NOREPLACE and macOS's RENAME_EXCL: fail with EEXIST rather than replace the target.
    /// </summary>
    private static uint RenameNoReplaceFlag => OperatingSystem.IsMacOS() ? 0x4u : 0x1u;

    private const int EEXIST = 17, EINVAL = 22;
    private static int ENOTSUP => OperatingSystem.IsMacOS() ? 45 : 95;
    private static int ENOSYS => OperatingSystem.IsMacOS() ? 78 : 38;

    /// <summary>
    /// Renames whatever is at <paramref name="from"/> in the directory open as <paramref name="directory"/> to
    /// <paramref name="to"/> there, only if nothing has that name: renameat2 with RENAME_NOREPLACE on Linux,
    /// renameatx_np with RENAME_EXCL on macOS.
    /// </summary>
    /// <returns>True once renamed; false, renaming nothing, if something has the name <paramref name="to"/>.</returns>
    /// <exception cref="IOException">
    /// The rename failed otherwise; the message is strerror's and the HResult the errno
    /// (<see cref="IsPermissionDenied"/>).
    /// </exception>
    /// <remarks>
    /// Neither name is followed if it's a symlink. Where the C library or the file system doesn't take the flag, it
    /// checks that nothing has the name and renames with renameat, which something made in between would be replaced
    /// by.
    /// </remarks>
    public static bool TryRenameNoReplaceIn(SafeHandle directory, string from, string to)
    {
        int result;
        try
        {
            result = OperatingSystem.IsMacOS()
                ? RenameatxNpNative(directory, from, directory, to, RenameNoReplaceFlag)
                : Renameat2Native(directory, from, directory, to, RenameNoReplaceFlag);
        }
        catch (EntryPointNotFoundException)
        {
            return RenameIfFree(directory, from, to);
        }
        if (result == 0)
            return true;
        var errno = Marshal.GetLastPInvokeError();
        if (errno == EEXIST)
            return false;
        if (errno == EINVAL || errno == ENOTSUP || errno == EOPNOTSUPP || errno == ENOSYS)
            return RenameIfFree(directory, from, to);
        throw RenameException(errno);
    }

    /// <summary>Renames <paramref name="from"/> to <paramref name="to"/> in <paramref name="directory"/> with plain
    /// renameat if nothing has the name <paramref name="to"/> now.</summary>
    /// <returns>Whether it renamed.</returns>
    private static bool RenameIfFree(SafeHandle directory, string from, string to)
    {
        if (StatIn(directory, to) is not null)
            return false;
        RenameIn(directory, from, to);
        return true;
    }

    /// <summary>
    /// Opens the directory at <paramref name="name"/> in the directory open as <paramref name="directory"/>, never
    /// through a symlink there.
    /// </summary>
    /// <returns>
    /// The handle, which the caller disposes, or null if it isn't a directory or can't be searched. It's only for
    /// reaching and changing what's in the directory, which takes search permission and not read.
    /// </returns>
    public static SafeFileHandle? OpenDirectoryIn(SafeHandle directory, string name)
    {
        var fd = WithDescriptor(directory, parent => OpenAtNative(parent, name, SearchAccess | O_NOFOLLOW | O_CLOEXEC));
        return fd < 0 ? null : new SafeFileHandle(fd, ownsHandle: true);
    }

    [LibraryImport(Libc, EntryPoint = "mkdirat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MkdirAtNative(SafeHandle dir, string path, uint mode);

    /// <summary>
    /// Makes the directory <paramref name="name"/> in the directory open as <paramref name="directory"/>, with
    /// mkdirat(2), with <paramref name="mode"/> narrowed by the umask.
    /// </summary>
    /// <returns>
    /// True once made; false, making nothing, if something already has the name (a symlink included).
    /// </returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="IOException">Anything else stopped it.</exception>
    /// <remarks>mkdirat never follows a symlink at <paramref name="name"/>: it fails with EEXIST there.</remarks>
    public static bool MakeDirectoryIn(SafeHandle directory, string name, UnixFileMode mode)
    {
        if (MkdirAtNative(directory, name, (uint)mode) == 0)
            return true;
        var errno = Marshal.GetLastPInvokeError();
        if (errno == EEXIST)
            return false;
        throw ErrnoException(name, errno, "can't be made");
    }

    [LibraryImport(Libc, EntryPoint = "fdopendir", SetLastError = true)]
    private static partial nint FdOpenDirNative(int fd);

    // As with opendir, macOS x64's plain fdopendir gives the old dirent; readdir$INODE64 reads the new one.
    [LibraryImport(Libc, EntryPoint = "fdopendir$INODE64", SetLastError = true)]
    private static partial nint FdOpenDirMacX64(int fd);

    [LibraryImport(Libc, EntryPoint = "fsync", SetLastError = true)]
    private static partial int FsyncNative(SafeHandle fd);

    /// <summary>unlinkat's AT_REMOVEDIR: remove an empty directory, and nothing else.</summary>
    private static int AT_REMOVEDIR => OperatingSystem.IsMacOS() ? 0x80 : 0x200;

    /// <summary>
    /// Lists the names in the directory open as <paramref name="directory"/> with readdir(3), without looking at any
    /// entry, as <see cref="ListNames"/> does by path.
    /// </summary>
    /// <param name="directory">The directory, open only to search it or to read it.</param>
    /// <param name="maxEntries">The most names it lists.</param>
    /// <returns>
    /// The names but "." and "..", with U+FFFD in place of bytes that aren't valid UTF-8; or null if it can't be
    /// listed in full (read permission is denied, say), holds more than <paramref name="maxEntries"/> names, or the
    /// platform's dirent layout isn't known.
    /// </returns>
    /// <remarks>It's reopened as "." from its descriptor, so it's the directory the handle holds, wherever its path
    /// leads now.</remarks>
    public static IReadOnlyList<string>? ListNamesIn(SafeHandle directory, int maxEntries)
    {
        var macX64 = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
        if ((macX64 ? new DirentOffsets(Type: 20, Name: 21) : GetDirentLayout()) is not { } layout)
            return null;
        var fd = WithDescriptor(directory, held => OpenAtNative(held, ".", ReadAccess | O_CLOEXEC));
        if (fd < 0)
            return null;
        // fdopendir takes the descriptor over: closedir closes it.
        var handle = macX64 ? FdOpenDirMacX64(fd) : FdOpenDirNative(fd);
        if (handle == 0)
        {
            CloseNative(fd);
            return null;
        }
        try
        {
            List<string> names = [];
            while (true)
            {
                var entry = macX64 ? ReadDirMacX64(handle) : ReadDirNative(handle);
                if (entry == 0)
                    return Marshal.GetLastPInvokeError() == 0 ? names : null;
                // d_name is NUL-terminated, and entry isn't null, so neither is the name.
                var name = Marshal.PtrToStringUTF8(entry + layout.Name)!;
                if (name is "." or "..")
                    continue;
                if (names.Count == maxEntries)
                    return null;
                names.Add(name);
            }
        }
        finally
        {
            CloseDirNative(handle);
        }
    }

    /// <summary>
    /// Creates a regular file under a free name that starts with <paramref name="prefix"/> in the directory open as
    /// <paramref name="directory"/>, mode 600, exclusively: never through a symlink there and never in place of
    /// anything.
    /// </summary>
    /// <param name="directory">The directory.</param>
    /// <param name="prefix">The start of its name.</param>
    /// <param name="name">The name it was made under.</param>
    /// <returns>The new file's handle, open for writing, which the caller disposes.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="IOException">Anything else stopped it, or the platform can't do it.</exception>
    /// <remarks>Linux opens it with O_CREAT, O_EXCL and O_NOFOLLOW under a random name, macOS with mkostempsat_np
    /// (see <see cref="CreateNewIn"/>).</remarks>
    public static SafeFileHandle CreateTemporaryIn(SafeHandle directory, string prefix, out string name)
    {
        if (OperatingSystem.IsLinux() && CanWalkDescriptors)
        {
            var flags = O_WRONLY | LinuxOCreate | LinuxOExclusive | O_NOFOLLOW | O_CLOEXEC;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var candidate = prefix + RandomNumberGenerator.GetHexString(16, lowercase: true);
                var fd = WithDescriptor(directory,
                    parent => OpenAtCreateNative(parent, candidate, flags, 0b110_000_000));
                if (fd >= 0)
                {
                    name = candidate;
                    return new(fd, ownsHandle: true);
                }
                var errno = Marshal.GetLastPInvokeError();
                if (errno != EEXIST)
                    throw CreateException(candidate, errno);
            }
            throw new IOException($"no free name for a file starting {prefix}");
        }
        if (!OperatingSystem.IsMacOS())
            throw new IOException("pen can't create a file safely on this platform");
        var template = Encoding.UTF8.GetBytes(prefix + "XXXXXXXX\0");
        var made = WithDescriptor(directory, parent => MkostempsatNpNative(parent, template, 0, O_CLOEXEC));
        if (made < 0)
            throw CreateException(prefix, Marshal.GetLastPInvokeError());
        name = Encoding.UTF8.GetString(template, 0, template.Length - 1);
        return new(made, ownsHandle: true);
    }

    /// <summary>
    /// Removes <paramref name="name"/> from the directory open as <paramref name="directory"/> with unlinkat(2): a
    /// file, symlink or special file, never followed, or with <paramref name="isDirectory"/> an empty directory.
    /// </summary>
    /// <exception cref="IOException">
    /// unlinkat failed (a directory that isn't empty, or a directory without <paramref name="isDirectory"/>, say);
    /// the message is strerror's and the HResult the errno (<see cref="IsPermissionDenied"/>).
    /// </exception>
    public static void RemoveIn(SafeHandle directory, string name, bool isDirectory)
    {
        var flags = isDirectory ? AT_REMOVEDIR : 0;
        if (WithDescriptor(directory, parent => UnlinkAtNative(parent, name, flags)) != 0)
            throw RenameException(Marshal.GetLastPInvokeError());
    }

    // fcntl(2) is variadic: F_BARRIERFSYNC reads no third argument, so none is passed.
    [LibraryImport(Libc, EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlNative(SafeHandle fd, int command);

    /// <summary>macOS's F_BARRIERFSYNC: fsync, then a barrier that keeps later writes from reaching the disk first.
    /// </summary>
    private const int MacBarrierFsync = 85;

    /// <summary>Writes what's been written to the file open as <paramref name="file"/> to its disk, ahead of anything
    /// written after.</summary>
    /// <exception cref="IOException">The sync failed; the HResult is the errno.</exception>
    /// <remarks>
    /// Linux's fsync(2) makes the writes durable before it returns, so they come before any later one. macOS's
    /// doesn't: the drive may keep them in its cache and write later ones first, so there it's F_BARRIERFSYNC,
    /// which a power loss can still take the writes from, but only with every write after them. A file system
    /// that can't (<see cref="IsUnsupportedFcntl"/>: ENOTSUP, EINVAL, or what an odd file system or device answers
    /// for an fcntl it doesn't know) gets plain fsync, and with it no ordering across a power loss.
    /// </remarks>
    public static void Sync(SafeHandle file)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (FcntlNative(file, MacBarrierFsync) == 0)
                return;
            var errno = Marshal.GetLastPInvokeError();
            if (!IsUnsupportedFcntl(errno))
                throw RenameException(errno);
        }
        if (FsyncNative(file) != 0)
            throw RenameException(Marshal.GetLastPInvokeError());
    }

    /// <summary>macOS's ENOTTY: the descriptor's file system or device has no such fcntl.</summary>
    private const int MacEnotty = 25;

    /// <summary>Tells whether <paramref name="errno"/>, from macOS's F_BARRIERFSYNC, says only that the file system
    /// can't do it: ENOTSUP, EINVAL, ENODEV, ENOTTY, EOPNOTSUPP or ENOSYS.</summary>
    internal static bool IsUnsupportedFcntl(int errno) =>
        errno == ENOTSUP || errno == EINVAL || errno == ENODEV || errno == MacEnotty || errno == EOPNOTSUPP
        || errno == ENOSYS;

    /// <summary>Reopens the directory open as <paramref name="directory"/> to read it, as Linux needs to fsync it
    /// (a descriptor opened only to search can't be).</summary>
    /// <returns>The directory open to read, which the caller disposes; or null where it can't be read (its read
    /// permission is denied, say).</returns>
    public static SafeFileHandle? ReopenDirectoryToRead(SafeHandle directory)
    {
        var fd = WithDescriptor(directory, held => OpenAtNative(held, ".", ReadAccess | O_CLOEXEC));
        return fd < 0 ? null : new(fd, ownsHandle: true);
    }

    /// <summary>Writes the directory open as <paramref name="directory"/> to its disk, so the renames made in it come
    /// before anything written after (<see cref="Sync"/>), reopening it to read.</summary>
    /// <exception cref="IOException">It couldn't be reopened, or the sync failed; the HResult is the errno.
    /// </exception>
    public static void SyncDirectory(SafeHandle directory)
    {
        using var reopened = ReopenDirectoryToRead(directory)
            ?? throw RenameException(Marshal.GetLastPInvokeError());
        Sync(reopened);
    }

    /// <summary>
    /// Sets the permission bits of the directory at <paramref name="name"/> in the directory open as
    /// <paramref name="directory"/> to <paramref name="mode"/>, never through a symlink there, while it's the one
    /// <paramref name="expected"/> describes.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">Permission is denied: it isn't this user's.</exception>
    /// <exception cref="IOException">
    /// Anything else stopped it: it isn't a directory, or that directory, any more; or the platform can't do it.
    /// </exception>
    /// <remarks>
    /// chmod(2) follows a symlink, so a name swapped for one after it was checked would change whatever that leads to.
    /// Linux's fchmodat can't take AT_SYMLINK_NOFOLLOW everywhere, so there the directory is opened with O_PATH and
    /// O_NOFOLLOW, which takes no permission on it, checked to be <paramref name="expected"/>, and changed through
    /// /proc/self/fd, which names that descriptor's file. macOS's fchmodat takes AT_SYMLINK_NOFOLLOW (a symlink there
    /// gets the mode itself, which changes nothing it leads to), and the change is checked afterwards.
    /// </remarks>
    public static void ChangeModeIn(SafeHandle directory, string name, FileStatus expected, UnixFileMode mode)
    {
        if (OperatingSystem.IsLinux())
        {
            var fd = WithDescriptor(directory,
                parent => OpenAtNative(parent, name, LinuxOPath | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC));
            if (fd < 0)
            {
                throw ErrnoException(name, Marshal.GetLastPInvokeError(),
                    "isn't a directory any more (a symlink, say)");
            }
            using var opened = new SafeFileHandle(fd, ownsHandle: true);
            if (StatOpen(fd) is not { } status || !IsSameFile(status, expected))
                throw new IOException($"{name} isn't the directory it was");
            File.SetUnixFileMode($"/proc/self/fd/{fd}", mode);
            return;
        }
        if (!OperatingSystem.IsMacOS())
            throw new IOException("pen can't change a mode safely on this platform");
        if (FChmodAtNative(directory, name, (uint)mode, AT_SYMLINK_NOFOLLOW) != 0)
            throw ErrnoException(name, Marshal.GetLastPInvokeError(), "can't have its mode changed");
        if (StatIn(directory, name) is not { IsDirectory: true, IsSymlink: false } now || !IsSameFile(now, expected))
            throw new IOException($"{name} isn't the directory it was");
    }

    /// <summary>Whether two stats are of the one file: the same device and inode.</summary>
    private static bool IsSameFile(FileStatus first, FileStatus second) =>
        first.Device == second.Device && first.Inode == second.Inode;

    /// <summary>Runs <paramref name="use"/> with <paramref name="handle"/>'s descriptor, held open meanwhile.</summary>
    private static T WithDescriptor<T>(SafeHandle handle, Func<int, T> use)
    {
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            return use((int)handle.DangerousGetHandle());
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }

    /// <summary>
    /// Reads the regular file at <paramref name="relative"/> below <paramref name="root"/>, opening each directory on
    /// the way down from <paramref name="root"/>, and the file itself, without following a symlink.
    /// </summary>
    /// <param name="root">A directory to start from, opened as named.</param>
    /// <param name="relative">
    /// The file, relative to <paramref name="root"/>, with no empty, "." or ".." component.
    /// </param>
    /// <returns>
    /// The file's bytes and mode, both read through the one descriptor, and what each directory on the way and the
    /// file are, from the descriptors opened.
    /// </returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied, naming the path.</exception>
    /// <exception cref="FileNotFoundException">Nothing is at the path, or a directory on the way is gone.</exception>
    /// <exception cref="IOException">
    /// Anything else stopped it: the path isn't below <paramref name="root"/>, a directory on the way isn't one (a
    /// symlink, say), the file is a symlink, isn't a regular file or is over 1 MB, a descriptor can't be stat'ed, or
    /// the platform's flags aren't known.
    /// </exception>
    /// <remarks>
    /// The project can be written by an agent while this runs, so a path checked and then read could have a directory
    /// on the way swapped for a symlink in between, and the read would copy whatever that leads to. Through
    /// descriptors, each step is taken in the directory reached without a symlink. The final open doesn't block, so a
    /// FIFO opens at once and is refused by its type, and type, size, bytes and mode all come from that descriptor.
    /// </remarks>
    public static ProjectFile ReadInsideProject(string root, string relative)
    {
        if (!CanWalkDescriptors)
            throw new IOException("pen can't read a file in the project safely on this platform");
        var parts = relative.Split('/');
        if (Path.IsPathRooted(relative) || relative.Contains('\0') || parts.Any(part => part is "" or "." or ".."))
            throw new IOException($"{relative} isn't a path below {root}");
        var steps = new List<FileStatus>();
        var (fd, _) = OpenDirectoriesDown(new(null, root), parts,
            (failed, isRoot) => ReadInsideException(
                failed, isRoot ? "isn't a directory" : "isn't a directory (a symlink, say)"),
            (opened, at) => steps.Add(StatOpen(opened) ?? throw new IOException($"{at} can't be stat'ed")),
            ReadAccess);
        try
        {
            var path = Path.Combine(root, relative);
            var file = OpenAtNative(fd, parts[^1], O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
            if (file < 0)
                throw ReadInsideException(path, "is a symlink");
            using var handle = new SafeFileHandle(file, ownsHandle: true);
            if (handle.Type != System.IO.FileHandleType.RegularFile)
                throw new IOException($"{path} isn't a regular file");
            var bytes = ReadBounded(handle)
                ?? throw new IOException($"{path} is over 1 MB or changed while it was read");
            steps.Add(StatOpen(file) ?? throw new IOException($"{path} can't be stat'ed"));
            return new(new(bytes, File.GetUnixFileMode(handle)), steps);
        }
        finally
        {
            CloseNative(fd);
        }
    }

    /// <summary>Whether the open flags a walk down through descriptors needs are known here, and stat works.</summary>
    /// <remarks>
    /// O_NOFOLLOW and O_DIRECTORY differ by architecture on Linux, so a walk fails closed where they aren't known.
    /// </remarks>
    public static bool CanWalkDescriptors =>
        CanStat && (OperatingSystem.IsMacOS()
            || RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64);

    /// <summary>
    /// Opens the directory that holds the last of <paramref name="parts"/>: <paramref name="root"/>, then each
    /// directory below it from the one before, without following a symlink.
    /// </summary>
    /// <param name="root">
    /// A directory to start from: the one its handle holds open, or else the one its path names, opened as named.
    /// </param>
    /// <param name="parts">The path below <paramref name="root"/>, split at /; the last part isn't opened.</param>
    /// <param name="refuse">
    /// Gives the exception for an open that failed, from its errno: the path, and whether it's <paramref name="root"/>.
    /// </param>
    /// <param name="opened">Called with each directory below root, its descriptor and path, once it's opened.</param>
    /// <param name="access">
    /// How each directory is opened: <see cref="ReadAccess"/> to list it, or <see cref="SearchAccess"/> only to reach
    /// and change what's in it.
    /// </param>
    /// <returns>The last directory's descriptor, which the caller closes, and its path.</returns>
    /// <remarks>
    /// Each step is taken in the directory reached without a symlink, so a directory on the way swapped for a
    /// symlink can't lead the walk elsewhere. Every descriptor but the one returned is closed, whatever stops it.
    /// </remarks>
    private static (int Fd, string Path) OpenDirectoriesDown(
        WalkRoot root,
        string[] parts,
        Func<string, bool, Exception> refuse,
        Action<int, string>? opened,
        int access)
    {
        var fd = root.Handle is null
            ? OpenNative(root.Path, access | O_CLOEXEC)
            : WithDescriptor(root.Handle, held => OpenAtNative(held, ".", access | O_CLOEXEC));
        if (fd < 0)
            throw refuse(root.Path, true);
        var at = root.Path;
        try
        {
            foreach (var part in parts[..^1])
            {
                at = Path.Combine(at, part);
                var next = OpenAtNative(fd, part, access | O_NOFOLLOW | O_CLOEXEC);
                if (next < 0)
                    throw refuse(at, false);
                CloseNative(fd);
                fd = next;
                opened?.Invoke(fd, at);
            }
        }
        catch
        {
            CloseNative(fd);
            throw;
        }
        return (fd, at);
    }

    /// <summary>Where a walk down through descriptors starts.</summary>
    /// <param name="Handle">The directory, held open, or null to open <paramref name="Path"/> as named.</param>
    /// <param name="Path">The directory's path, which messages name.</param>
    private readonly record struct WalkRoot(SafeHandle? Handle, string Path);

    /// <summary>Opens the directory <paramref name="path"/>, as named, only to reach and change what's in it.</summary>
    /// <returns>
    /// The handle, which the caller disposes, or null if it isn't a directory, can't be opened, or the platform's flags
    /// aren't known. Changes made from it (<see cref="OpenParentBelow"/>, <see cref="RemoveSymlink"/>) land in that
    /// directory, wherever its path leads later.
    /// </returns>
    public static SafeFileHandle? OpenDirectoryToSearch(string path)
    {
        if (!CanWalkDescriptors)
            return null;
        var fd = OpenNative(path, SearchAccess | O_CLOEXEC);
        return fd < 0 ? null : new SafeFileHandle(fd, ownsHandle: true);
    }

    /// <summary>
    /// Turns the last call's errno, in <see cref="ReadInsideProject"/>, into the exception for <paramref name="path"/>,
    /// the path the step opened, which says <paramref name="refused"/> if O_NOFOLLOW or O_DIRECTORY refused it.
    /// </summary>
    private static Exception ReadInsideException(string path, string refused)
    {
        var errno = Marshal.GetLastPInvokeError();
        if (errno == ENOENT)
            return new FileNotFoundException($"{path} doesn't exist", path);
        // A socket or device node can't be opened for reading: ENXIO, EOPNOTSUPP or ENODEV.
        if (errno is ENXIO or ENODEV || errno == EOPNOTSUPP)
            return new IOException($"{path} isn't a regular file");
        return ErrnoException(path, errno, refused);
    }

    /// <summary>
    /// Turns the last call's errno, in <see cref="RemoveSymlink"/>, into the exception for <paramref name="path"/>.
    /// </summary>
    private static Exception RemoveSymlinkException(string path) =>
        ErrnoException(path, Marshal.GetLastPInvokeError(), "isn't a directory any more (a symlink, say)");

    /// <summary>
    /// Turns <paramref name="errno"/>, from a call on <paramref name="path"/>, into an exception, which says
    /// <paramref name="refused"/> about the path if O_NOFOLLOW or O_DIRECTORY refused it.
    /// </summary>
    private static Exception ErrnoException(string path, int errno, string refused)
    {
        if (errno is EACCES or EPERM)
            return AccessDenied(path);
        // ELOOP or ENOTDIR: O_NOFOLLOW met a symlink, or O_DIRECTORY something else.
        if (errno == ELOOP || errno == ENOTDIR)
            return new IOException($"{path} {refused}");
        return new IOException($"{path}: {Marshal.GetPInvokeErrorMessage(errno)}");
    }

    /// <summary>The exception for EACCES or EPERM on <paramref name="path"/>, worded as .NET words its own.</summary>
    private static UnauthorizedAccessException AccessDenied(string path) =>
        new($"Access to the path '{path}' is denied.");

    /// <summary>Checks whether the file descriptor <paramref name="fd"/> is a terminal, with isatty(3).</summary>
    public static bool IsATty(int fd) => IsATtyNative(fd) == 1;

    [LibraryImport(Libc, EntryPoint = "kill")]
    private static partial int KillNative(int pid, int signal);

    /// <summary>SIGTERM's number, the same on macOS and Linux.</summary>
    private const int SIGTERM = 15;

    /// <summary>Sends SIGTERM to the process <paramref name="pid"/>, with kill(2).</summary>
    /// <returns>Whether it was sent: false when there's no such process.</returns>
    public static bool Terminate(int pid) => KillNative(pid, SIGTERM) == 0;

    /// <summary>Opens a lock file with O_CLOEXEC, creating it (mode 600) if needed.</summary>
    /// <exception cref="IOException">The file can't be opened.</exception>
    /// <remarks>Not through .NET's file APIs: their own advisory locking would interfere with flock below.</remarks>
    public static SafeFileHandle OpenLockFile(string path)
    {
        var fd = OpenNative(path, O_RDWR | O_CLOEXEC);
        if (fd < 0 && Marshal.GetLastPInvokeError() == ENOENT)
        {
            // Truncating a lock file is harmless, and racing creators both succeed.
            var created = CreatNative(path, 0b110_000_000);
            if (created >= 0)
                CloseNative(created);
            fd = OpenNative(path, O_RDWR | O_CLOEXEC);
        }
        if (fd < 0)
            throw new IOException($"can't open {path}: {Marshal.GetLastPInvokeErrorMessage()}");
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    /// <summary>Opens a lock file that's already there with O_CLOEXEC, never creating it.</summary>
    /// <returns>The handle, or null if nothing is at the path (ENOENT, or ENOTDIR on the way).</returns>
    /// <exception cref="IOException">The file is there but can't be opened.</exception>
    public static SafeFileHandle? OpenExistingLockFile(string path)
    {
        var fd = OpenNative(path, O_RDWR | O_CLOEXEC);
        if (fd >= 0)
            return new SafeFileHandle(fd, ownsHandle: true);
        var errno = Marshal.GetLastPInvokeError();
        if (errno is ENOENT or ENOTDIR)
            return null;
        throw new IOException($"can't open {path}: {Marshal.GetPInvokeErrorMessage(errno)}");
    }

    /// <summary>Applies or removes a lock on an open file, with flock(2).</summary>
    /// <returns>True on success; false only when the lock is held elsewhere (LOCK_NB).</returns>
    /// <exception cref="IOException">flock(2) failed for another reason.</exception>
    public static bool Flock(SafeFileHandle handle, int operation)
    {
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            if (FlockNative((int)handle.DangerousGetHandle(), operation) == 0)
                return true;
            var errno = Marshal.GetLastPInvokeError();
            // EWOULDBLOCK is 35 on macOS and 11 on Linux.
            if (errno == (OperatingSystem.IsMacOS() ? 35 : 11))
                return false;
            throw new IOException($"flock failed: {Marshal.GetPInvokeErrorMessage(errno)}");
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }

    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    // CFStringNormalizationForm is a CFIndex; kCFStringNormalizationFormC is 2.
    private const nint CFStringNormalizationFormC = 2;

    /// <summary>A CFRange: where a range of a CFString starts and how long it is, both CFIndex.</summary>
    private readonly record struct CFRange(nint Location, nint Length);

    [LibraryImport(CoreFoundation, EntryPoint = "CFStringCreateMutable")]
    private static partial nint CFStringCreateMutable(nint allocator, nint maxLength);

    [LibraryImport(CoreFoundation, EntryPoint = "CFStringAppendCharacters")]
    private static unsafe partial void CFStringAppendCharacters(nint text, char* characters, nint count);

    [LibraryImport(CoreFoundation, EntryPoint = "CFStringNormalize")]
    private static partial void CFStringNormalize(nint text, nint form);

    [LibraryImport(CoreFoundation, EntryPoint = "CFStringGetLength")]
    private static partial nint CFStringGetLength(nint text);

    [LibraryImport(CoreFoundation, EntryPoint = "CFStringGetCharacters")]
    private static unsafe partial void CFStringGetCharacters(nint text, CFRange range, char* buffer);

    [LibraryImport(CoreFoundation, EntryPoint = "CFRelease")]
    private static partial void CFRelease(nint value);

    /// <summary>Gets a name in Unicode normalization form C on macOS, and as it is elsewhere.</summary>
    /// <returns>The name in form C; <paramref name="text"/> itself when it's all ASCII or not on macOS.</returns>
    /// <remarks>
    /// <para>
    /// Pen runs with invariant globalization, where string.Normalize returns its input unchanged, so this asks
    /// CoreFoundation, which every macOS has. macOS file systems (APFS, HFS+) treat NFC and NFD spellings as one
    /// name, so names compared in form C match as they do there.
    /// </para>
    /// <para>
    /// Linux file systems treat NFC and NFD spellings as different names, so there names are compared by their
    /// exact code points, as the file system does.
    /// </para>
    /// </remarks>
    /// <exception cref="OutOfMemoryException">CoreFoundation couldn't make the string.</exception>
    public static unsafe string NormalizeFormC(string text)
    {
        if (!OperatingSystem.IsMacOS() || Ascii.IsValid(text))
            return text;
        var mutable = CFStringCreateMutable(0, 0);
        if (mutable == 0)
            throw new OutOfMemoryException("CoreFoundation couldn't make a string to normalize");
        try
        {
            fixed (char* characters = text)
                CFStringAppendCharacters(mutable, characters, text.Length);
            CFStringNormalize(mutable, CFStringNormalizationFormC);
            var length = (int)CFStringGetLength(mutable);
            var buffer = new char[length];
            fixed (char* destination = buffer)
                CFStringGetCharacters(mutable, new CFRange(0, length), destination);
            return new string(buffer);
        }
        finally
        {
            CFRelease(mutable);
        }
    }

    // macOS's ACL calls (sys/acl.h) and membership lookup (membership.h), in libSystem, which libc is there. acl_t,
    // acl_entry_t, acl_permset_t and acl_flagset_t are pointers; acl_type_t, acl_tag_t, acl_perm_t and acl_flag_t
    // are enums (int); id_t is a uint32.
    [LibraryImport(Libc, EntryPoint = "acl_get_fd_np", SetLastError = true)]
    private static partial nint AclGetFdNative(SafeHandle fd, int type);

    [LibraryImport(Libc, EntryPoint = "acl_set_fd_np", SetLastError = true)]
    private static partial int AclSetFdNative(SafeHandle fd, nint acl, int type);

    [LibraryImport(Libc, EntryPoint = "acl_get_entry")]
    private static unsafe partial int AclGetEntryNative(nint acl, int entryId, nint* entry);

    [LibraryImport(Libc, EntryPoint = "acl_get_tag_type")]
    private static unsafe partial int AclGetTagTypeNative(nint entry, int* tag);

    [LibraryImport(Libc, EntryPoint = "acl_get_qualifier")]
    private static partial nint AclGetQualifierNative(nint entry);

    [LibraryImport(Libc, EntryPoint = "acl_get_permset")]
    private static unsafe partial int AclGetPermsetNative(nint entry, nint* permset);

    [LibraryImport(Libc, EntryPoint = "acl_get_perm_np")]
    private static partial int AclGetPermNative(nint permset, int perm);

    [LibraryImport(Libc, EntryPoint = "acl_get_flagset_np")]
    private static unsafe partial int AclGetFlagsetNative(nint entry, nint* flagset);

    [LibraryImport(Libc, EntryPoint = "acl_get_flag_np")]
    private static partial int AclGetFlagNative(nint flagset, int flag);

    [LibraryImport(Libc, EntryPoint = "acl_delete_entry", SetLastError = true)]
    private static partial int AclDeleteEntryNative(nint acl, nint entry);

    [LibraryImport(Libc, EntryPoint = "acl_free")]
    private static partial int AclFreeNative(nint value);

    [LibraryImport(Libc, EntryPoint = "mbr_uuid_to_id")]
    private static unsafe partial int MbrUuidToIdNative(nint uuid, uint* id, int* idType);

    // ACL_TYPE_EXTENDED, ACL_FIRST_ENTRY, ACL_NEXT_ENTRY, ACL_EXTENDED_DENY, ACL_DELETE and ID_TYPE_UID; macOS's
    // O_DIRECTORY.
    private const int AclTypeExtended = 0x100, AclFirstEntry = 0, AclNextEntry = -1, AclExtendedDeny = 2;
    private const int AclDelete = 1 << 4, IdTypeUid = 0, MacODirectory = 0x100000;

    /// <summary>More entries than an extended ACL can hold (169).</summary>
    private const int MaxAclEntries = 256;

    /// <summary>
    /// Removes from the extended ACL of the directory at <paramref name="name"/> in the directory open as
    /// <paramref name="directory"/>, never through a symlink there, each entry that's exactly
    /// <c>user:&lt;this user&gt; deny delete</c>: Docker Desktop for Mac puts one on the host directory under a bind or
    /// volume mount and leaves it there once the container is gone.
    /// </summary>
    /// <returns>
    /// How many entries it removed: none off macOS, where it isn't a directory or can't be opened, where it has no
    /// extended ACL, or where no entry is exactly that.
    /// </returns>
    /// <exception cref="IOException">The ACL with those entries removed couldn't be set; the message is strerror's.
    /// </exception>
    /// <remarks>
    /// An entry is removed only when its tag is ACL_EXTENDED_DENY, its qualifier is a user whose ID is this process's
    /// real user ID (<see cref="GetUid"/>), its only permission is ACL_DELETE and it has no flags (none inherited or
    /// inheritable). Every other entry stays as it is. Deleting an entry ends an iteration of the ACL's entries, so
    /// each search starts from the first.
    /// </remarks>
    public static int RemoveOwnDenyDeleteIn(SafeHandle directory, string name)
    {
        if (!OperatingSystem.IsMacOS())
            return 0;
        var fd = WithDescriptor(directory,
            parent => OpenAtNative(parent, name, O_RDONLY | MacODirectory | O_NOFOLLOW | O_CLOEXEC));
        if (fd < 0)
            return 0;
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        var acl = AclGetFdNative(handle, AclTypeExtended);
        if (acl == 0)
            return 0;
        try
        {
            var uid = GetUid();
            var removed = 0;
            while (removed < MaxAclEntries && FindOwnDenyDelete(acl, uid) is var entry && entry != 0)
            {
                if (AclDeleteEntryNative(acl, entry) != 0)
                    throw new IOException(Marshal.GetLastPInvokeErrorMessage());
                removed++;
            }
            if (removed > 0 && AclSetFdNative(handle, acl, AclTypeExtended) != 0)
                throw new IOException(Marshal.GetLastPInvokeErrorMessage());
            return removed;
        }
        finally
        {
            AclFreeNative(acl);
        }
    }

    /// <summary>Finds the first entry of <paramref name="acl"/> that's exactly <c>user:&lt;uid&gt; deny delete</c>.
    /// </summary>
    /// <returns>The entry, or 0 if there's none.</returns>
    private static unsafe nint FindOwnDenyDelete(nint acl, uint uid)
    {
        nint entry = 0;
        for (var id = AclFirstEntry; AclGetEntryNative(acl, id, &entry) == 0; id = AclNextEntry)
        {
            if (IsOwnDenyDelete(entry, uid))
                return entry;
        }
        return 0;
    }

    /// <summary>
    /// Tells whether an ACL entry is a deny of ACL_DELETE alone, with no flags, for the user <paramref name="uid"/>.
    /// </summary>
    private static unsafe bool IsOwnDenyDelete(nint entry, uint uid)
    {
        int tag;
        if (AclGetTagTypeNative(entry, &tag) != 0 || tag != AclExtendedDeny)
            return false;
        nint permset = 0, flagset = 0;
        if (AclGetPermsetNative(entry, &permset) != 0 || AclGetFlagsetNative(entry, &flagset) != 0)
            return false;
        // Every bit, so a permission or flag this doesn't name still counts.
        for (var bit = 0; bit < 32; bit++)
        {
            var hasPerm = AclGetPermNative(permset, 1 << bit) == 1;
            if (hasPerm != (1 << bit == AclDelete) || AclGetFlagNative(flagset, 1 << bit) == 1)
                return false;
        }
        var qualifier = AclGetQualifierNative(entry);
        if (qualifier == 0)
            return false;
        try
        {
            uint id;
            int idType;
            return MbrUuidToIdNative(qualifier, &id, &idType) == 0 && idType == IdTypeUid && id == uid;
        }
        finally
        {
            AclFreeNative(qualifier);
        }
    }

    /// <summary>The offsets of d_type and d_name in struct dirent.</summary>
    private readonly record struct DirentOffsets(int Type, int Name);
}

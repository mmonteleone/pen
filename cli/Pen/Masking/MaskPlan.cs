using Pen.Platform;
using Pen.Shared.Control;

namespace Pen.Masking;

/// <summary>
/// What a session mounts over the project to hide, replace and protect files, and what to warn about.
/// </summary>
/// <param name="HiddenFiles">The regular files that get an empty read-only file mounted over them.</param>
/// <param name="HiddenDirs">The directories that get an empty read-only directory mounted over them.</param>
/// <param name="Replacements">The files that get a read-only copy of another file mounted over them.</param>
/// <param name="Warnings">
/// What the user should know: what couldn't be looked in or hidden, extra hard links, protected files that don't
/// exist. Each is safe to print.
/// </param>
/// <remarks>
/// Every path is a real path in the project, with no symlink in it. None of the hidden files, hidden directories and
/// replacements is inside another: a file or directory inside a hidden directory isn't listed, and a replaced file
/// isn't also hidden. A hidden path or replaced file may be inside a protected directory, whose mount goes first, so
/// its own lands on top. The hidden files and directories, and the protected ones, are sorted by
/// <see cref="MaskedPath.RelativePath"/>; the replacements are in [replace]'s order.
/// </remarks>
internal sealed record MaskPlan(
    IReadOnlyList<MaskedPath> HiddenFiles,
    IReadOnlyList<MaskedPath> HiddenDirs,
    IReadOnlyList<Replacement> Replacements,
    IReadOnlyList<string> Warnings)
{
    /// <summary>A plan that hides, replaces and protects nothing.</summary>
    public static MaskPlan Empty { get; } = new([], [], [], []);

    /// <summary>Gets the regular files protect names that are bound over themselves read-only.</summary>
    /// <remarks>None is inside a protected directory, or is hidden or replaced.</remarks>
    public IReadOnlyList<MaskedPath> ProtectedFiles { get; init; } = [];

    /// <summary>
    /// Gets the directories protect names that are bound over themselves read-only, a placeholder made for each that
    /// was missing.
    /// </summary>
    /// <remarks>None is inside another, or inside or at a hidden directory.</remarks>
    public IReadOnlyList<MaskedPath> ProtectedDirs { get; init; } = [];

    /// <summary>
    /// Gets the directories between the project dir and a protected file or directory that are bound over themselves
    /// read-write, so the agent can't rename one away and put something else at the protected path.
    /// </summary>
    /// <remarks>Sorted parents first.</remarks>
    public IReadOnlyList<MaskedPath> SelfBinds { get; init; } = [];

    /// <summary>
    /// Gets the files protect names that don't exist: nothing can be mounted over them, so the session's end looks for
    /// them.
    /// </summary>
    /// <remarks>Sorted by <see cref="MissingPath.RelativePath"/>.</remarks>
    public IReadOnlyList<MissingPath> MissingProtectedFiles { get; init; } = [];

    /// <summary>
    /// Gets how many mounts the plan needs: one per hidden file, hidden directory, replacement, protected file,
    /// protected directory and directory bound over itself.
    /// </summary>
    public int MountCount => HiddenFiles.Count + HiddenDirs.Count + Replacements.Count + ProtectedFiles.Count
        + ProtectedDirs.Count + SelfBinds.Count;

    /// <summary>Gets whether the plan mounts nothing.</summary>
    public bool IsEmpty => MountCount == 0;

    /// <summary>
    /// Gets what the proxy's start.sh protects in the agent's mount namespace: each directory bound over itself,
    /// parents first, then each protected directory and file; or null where the plan protects nothing.
    /// </summary>
    /// <remarks>
    /// pen-mount makes them, not Docker: Docker resolves a bind's source on the host following symlinks, after pen's
    /// last look, so a symlink swapped in there would bind wherever it leads. pen-mount opens each in the agent's
    /// container without following one, and checks it's what the proxy's container finds at that path.
    /// </remarks>
    public ProxyConfigFile.ProtectSettings? ToProtectSettings()
    {
        if (SelfBinds.Count + ProtectedDirs.Count + ProtectedFiles.Count == 0)
            return null;
        return new(
        [
            .. SelfBinds.Select(dir => new ProxyConfigFile.ProtectedPathSettings(dir.Path,
                ProxyConfigFile.SelfBindKind)),
            .. ProtectedDirs.Concat(ProtectedFiles).Select(path => new ProxyConfigFile.ProtectedPathSettings(path.Path,
                ProxyConfigFile.ReadOnlyKind)),
        ]);
    }

    /// <summary>Refuses to start if a path the plan mounts over isn't what it was when the plan was made.</summary>
    /// <exception cref="PenException">
    /// A hidden, replaced or protected file, a hidden or protected directory, or a directory bound over itself is gone,
    /// is of another type, is another file (by device and inode), or isn't its own real path any more (a directory on
    /// its way is a symlink now); or a protected file that was missing is there; naming the first.
    /// </exception>
    /// <remarks>
    /// The plan is made before the image, which can take minutes, and the mounts are made only when the session
    /// starts. Docker creates a missing mount point, and its missing parents, in the project on the host, and a
    /// mount through a symlink lands wherever that leads; so each path is looked at again, without following a
    /// symlink, just before the mounts are written.
    /// </remarks>
    public void ThrowIfChanged()
    {
        foreach (var file in HiddenFiles)
            ThrowIfChanged(file, "hides", isDirectory: false);
        foreach (var dir in HiddenDirs)
            ThrowIfChanged(dir, "hides", isDirectory: true);
        foreach (var replacement in Replacements)
            ThrowIfChanged(replacement.Target, "replaces", isDirectory: false);
        // Parents first, so a directory swapped for a symlink is named rather than what's below it.
        foreach (var dir in SelfBinds)
            ThrowIfChanged(dir, "binds over itself to protect what's in it", isDirectory: true);
        foreach (var dir in ProtectedDirs)
            ThrowIfChanged(dir, "protects", isDirectory: true);
        foreach (var file in ProtectedFiles)
            ThrowIfChanged(file, "protects", isDirectory: false);
        // The session's end would take one made meanwhile for the agent's.
        foreach (var missing in MissingProtectedFiles)
        {
            if (Native.Stat(missing.Path, follow: false) is null)
                continue;
            throw new PenException($"not starting: {Out.Field(missing.RelativePath)}, which this session protects, " +
                "was made: the project changed while the session was being prepared, so run pen again");
        }
    }

    /// <summary>
    /// Refuses to start if <paramref name="masked"/>, a directory or else a regular file, isn't what it was when the
    /// plan was made. <paramref name="verb"/> says what the session does with it, for the message.
    /// </summary>
    private static void ThrowIfChanged(MaskedPath masked, string verb, bool isDirectory)
    {
        var kind = isDirectory ? "directory" : "file";
        var status = Native.Stat(masked.Path, follow: false);
        string change;
        if (status is not { } now)
            change = "is gone";
        else if (now.IsSymlink)
            change = "is a symlink now";
        else if (isDirectory ? !now.IsDirectory : !now.IsRegularFile)
            change = $"is no longer a {kind}";
        else if (now.Device != masked.Device || now.Inode != masked.Inode)
            change = $"is another {kind} now";
        else if (Native.RealPath(masked.Path) is not { } real)
            change = "couldn't be looked at now";
        else if (real == masked.Path)
            return;
        else if (string.Equals(real, masked.Path, StringComparison.OrdinalIgnoreCase))
            change = "is spelled differently now";
        else
            change = "is reached by another path now";
        throw new PenException($"not starting: {Out.Field(masked.RelativePath)}, which this session {verb}, " +
            $"{change}: the project changed while the session was being prepared, so run pen again");
    }
}

/// <summary>A file or directory in the project that a mount covers.</summary>
/// <param name="Path">
/// Its absolute host path, also its path in the container, since the project is mounted at the same path.
/// </param>
/// <param name="RelativePath">Its path in the project, /-separated, for messages.</param>
/// <param name="Device">The device it was on when the plan was made.</param>
/// <param name="Inode">Its inode number on that device then.</param>
/// <remarks>
/// <see cref="RelativePath"/> is the name on disk as it is, which the agent can choose: pass it through
/// <see cref="Out.Field"/> before printing it.
/// </remarks>
internal sealed record MaskedPath(string Path, string RelativePath, ulong Device, ulong Inode);

/// <summary>A file in the project that the agent sees with another file's contents.</summary>
/// <remarks>
/// Bytes are the source's contents as read when the plan was made, and Mode is the source's read and execute bits
/// only: no write, setuid, setgid or sticky bit.
/// </remarks>
internal sealed record Replacement(MaskedPath Target, byte[] Bytes, UnixFileMode Mode);

/// <summary>A path in the project that protect names and that doesn't exist.</summary>
/// <param name="Path">
/// Its absolute host path: the real path of as much of it as exists, then the rest as written.
/// </param>
/// <param name="RelativePath">
/// Its path in the project, /-separated. Pass it through <see cref="Out.Field"/> before printing it.
/// </param>
internal sealed record MissingPath(string Path, string RelativePath);

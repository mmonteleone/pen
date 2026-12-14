namespace Pen.GitProtection;

/// <summary>
/// A mount in the agent container: a host path over itself, a host file over another path, or an empty tmpfs.
/// </summary>
/// <remarks>
/// Path is the path in the container, and the host path mounted there unless Source names another. Verify marks a
/// single file that must not change during the session: a docker session saves it at the start and compares it at the
/// end (<see cref="ProtectedFiles"/>). Directory mounts hold on every engine tested, but case variants of a name can
/// get past a single-file mount. Tmpfs marks an empty tmpfs of the container's own, which binds nothing of the host's
/// (<see cref="EmptyReadOnly"/>).
/// </remarks>
internal sealed record Mount(
    string Path,
    bool ReadOnly,
    bool Verify = false,
    string? Source = null,
    bool Tmpfs = false)
{
    /// <summary>Makes an empty read-only tmpfs at <paramref name="path"/>, binding nothing of the host's.</summary>
    public static Mount EmptyReadOnly(string path) => new(path, ReadOnly: true, Tmpfs: true);
}

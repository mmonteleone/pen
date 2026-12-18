using Pen.Platform;

namespace Pen.Masking;

/// <summary>A protected path the session's end reports (<see cref="ProtectReport"/>).</summary>
/// <param name="RelativePath">Its path in the project, /-separated, as the start recorded it, without a trailing '/'.
/// Pass it through <see cref="Out.Field"/> before printing it.</param>
/// <param name="IsDirectory">Whether it's a protected directory rather than a file.</param>
/// <param name="Change">What became of it.</param>
/// <param name="Reason">With <see cref="ProtectedPathChange.NotChecked"/>, why, escaped for printing; otherwise null.
/// </param>
internal sealed record ProtectedPathFinding(
    string RelativePath, bool IsDirectory, ProtectedPathChange Change, string? Reason);

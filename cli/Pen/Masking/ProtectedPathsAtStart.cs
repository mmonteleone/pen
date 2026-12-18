using Pen.Sessions;

namespace Pen.Masking;

/// <summary>The paths a session protected, as it found them at its start
/// (<see cref="SessionDir.ProtectedFilesRecord"/>), for its end to compare.</summary>
/// <param name="Files">Each protected file, those that were missing included, in the order written.</param>
/// <param name="Dirs">Each protected directory, in the order written.</param>
internal sealed record ProtectedPathsAtStart(
    IReadOnlyList<ProtectedFileRecord> Files,
    IReadOnlyList<ProtectedDirRecord> Dirs)
{
    /// <summary>Gets whether the session made a path read-only: a directory, or a file that was there.</summary>
    /// <remarks>Each path proxy.json makes read-only is one of them, so such a session's proxy keeps a record of
    /// them (<see cref="Shared.Control.ProtectRecord"/>).</remarks>
    public bool MadeAnyReadOnly => Dirs.Count > 0 || Files.Any(file => file.AtStart is not null);
}

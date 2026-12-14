using System.Runtime.InteropServices;
using Pen.Platform;

namespace Pen.GitProtection;

/// <summary>
/// What a run of the .git check renamed, put back, made listable and cleared ACL entries from, kept as it goes, so a
/// run that stops part way still has what was done before it stopped.
/// </summary>
/// <remarks>
/// One <see cref="GitCheck"/> owns it and passes it to its <see cref="ProtectedFileRestore"/>, which runs first:
/// each list holds the protected files' entries first, in the order they were made.
/// </remarks>
internal sealed class CheckChanges
{
    private readonly List<Quarantined> _moved = [];
    private readonly List<RestoredFile> _restored = [];
    private readonly List<ModeChange> _modeChanges = [];
    private readonly List<AclRemoval> _aclRemovals = [];
    private readonly List<string> _blocked = [];

    /// <summary>Gets what was renamed, or couldn't be renamed or restored, in order.</summary>
    public IReadOnlyList<Quarantined> Moved => _moved;

    /// <summary>Gets the protected files that changed with nothing to set aside, in order.</summary>
    public IReadOnlyList<RestoredFile> Restored => _restored;

    /// <summary>Gets the directories made listable (or writable) and left so, in order.</summary>
    public IReadOnlyList<ModeChange> ModeChanges => _modeChanges;

    /// <summary>Gets the directories the deny delete ACL entry Docker Desktop leaves was removed from, in order.
    /// </summary>
    public IReadOnlyList<AclRemoval> AclRemovals => _aclRemovals;

    /// <summary>Gets the directories whose modes kept protected files from being put back, in order.</summary>
    public IReadOnlyList<string> Blocked => _blocked;

    /// <summary>Records a rename, or a rename or restore that failed, in Moved.</summary>
    public void Add(Quarantined moved) => _moved.Add(moved);

    /// <summary>Records a protected file that changed with nothing to set aside in Restored.</summary>
    public void Add(RestoredFile restored) => _restored.Add(restored);

    /// <summary>Records a directory mode change in ModeChanges.</summary>
    public void Add(ModeChange change) => _modeChanges.Add(change);

    /// <summary>Records a directory whose mode kept a protected file from being put back in Blocked.</summary>
    public void AddBlocked(string directory) => _blocked.Add(directory);

    /// <summary>
    /// Makes a directory below <paramref name="root"/> listable (and writable too, with <paramref name="write"/>) with
    /// <see cref="FileModes.TryMakeListable"/> and records the mode change in ModeChanges.
    /// </summary>
    /// <returns>Whether it changed the mode.</returns>
    public bool TryMakeListableRecording(TrustedRoot root, string path, bool write)
    {
        if (!FileModes.TryMakeListable(root, path, write, out var change))
            return false;
        Add(change);
        return true;
    }

    /// <summary>
    /// Removes the deny delete ACL entry Docker Desktop for Mac leaves (<see cref="Native.RemoveOwnDenyDeleteIn"/>)
    /// from the directory <paramref name="name"/> in <paramref name="parent"/>, whose path is <paramref name="path"/>,
    /// and records it in AclRemovals.
    /// </summary>
    /// <returns>Whether it removed an entry: never off macOS.</returns>
    public bool TryRemoveDenyDeleteRecording(SafeHandle parent, string name, string path)
    {
        try
        {
            if (Native.RemoveOwnDenyDeleteIn(parent, name) == 0)
                return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        _aclRemovals.Add(new(path));
        return true;
    }
}

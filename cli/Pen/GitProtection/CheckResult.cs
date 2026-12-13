namespace Pen.GitProtection;

/// <summary>How a run of the .git check went: what it changed and found, and whether it finished.</summary>
/// <remarks>
/// Git is only safe to run in the checked directory if <see cref="Failure"/> is null, and in a repo outside it that a
/// docker session served, or any of its worktrees, if <see cref="OutsideRepos"/> doesn't name it. The lists are copies
/// of what the run had collected when it ended, stopped part way or not.
/// </remarks>
internal sealed record CheckResult
{
    /// <summary>
    /// Gets what the check renamed or removed before it stopped; a <see cref="Quarantined.Failed"/> entry wasn't.
    /// </summary>
    public required IReadOnlyList<Quarantined> Moved { get; init; }

    /// <summary>Gets why the check couldn't finish or vouch for the directory, or null if it did.</summary>
    public required string? Failure { get; init; }

    /// <summary>Gets the directories the check made listable (or writable) and left so.</summary>
    public IReadOnlyList<ModeChange> ModeChanges { get; init; } = [];

    /// <summary>
    /// Gets the directories the check removed the deny delete ACL entry Docker Desktop leaves from, so it could move
    /// them aside.
    /// </summary>
    public IReadOnlyList<AclRemoval> AclRemovals { get; init; } = [];

    /// <summary>Gets the protected files that changed with nothing to set aside.</summary>
    public IReadOnlyList<RestoredFile> Restored { get; init; } = [];

    /// <summary>Gets whether the protected files weren't all put back, so the session's files must be kept.</summary>
    public bool RestoreIncomplete { get; init; }

    /// <summary>Gets the directories whose modes kept protected files from being put back, each once.</summary>
    public IReadOnlyList<string> RestoreBlocked { get; init; } = [];

    /// <summary>Gets the paused operations the check found, which it leaves in place.</summary>
    public IReadOnlyList<PausedOp> Paused { get; init; } = [];

    /// <summary>
    /// Gets the repos outside the checked directory that a docker session served (linked worktrees' common dirs) and
    /// that have what can make git run a program and wasn't there at the session's start, or that couldn't be
    /// checked; each once, in the order checked.
    /// </summary>
    public IReadOnlyList<OutsideRepo> OutsideRepos { get; init; } = [];

    /// <summary>
    /// Gets the project dir, or the git dir it started with outside it, where it isn't the directory the session pinned
    /// any more (moved away, removed, or something else at its path), so the check changed nothing there, and checking
    /// again would meet the same.
    /// </summary>
    public IReadOnlyList<string> RootsReplaced { get; init; } = [];

    /// <summary>
    /// Gets whether the project dir is among <see cref="RootsReplaced"/>: then nothing was checked or put back.
    /// </summary>
    public bool ProjectReplaced { get; init; }

    /// <summary>
    /// Gets whether the project dir is a symlink to the directory the session pinned, moved during the session, which
    /// the check reached it through: the agent may have reached the git dirs below it once it was moved.
    /// </summary>
    public bool ProjectThroughLink { get; init; }

    /// <summary>
    /// Gets whether <see cref="Failure"/> names anything beyond the git dir in <see cref="RootsReplaced"/> and the
    /// protected files in it that couldn't be put back.
    /// </summary>
    public bool FailedBeyondReplacedRoots { get; init; }

    /// <summary>
    /// Gets whether the protected files weren't all put back only because they're under a directory in
    /// <see cref="RootsReplaced"/>, so no check again can.
    /// </summary>
    public bool RestoreLostWithReplacedRoots { get; init; }

    /// <summary>
    /// Gets whether checking again could finish what this check couldn't: never when the project dir was replaced,
    /// nor when the only failure is a git dir outside it that was, since a check again would meet the same.
    /// </summary>
    public bool ChecksAgain => Failure is not null && !ProjectReplaced && FailedBeyondReplacedRoots;
}

/// <summary>A repo outside the checked directory, by its git dir, and what the check found there that it left.
/// </summary>
/// <param name="GitDir">The repo's common git dir.</param>
/// <param name="Findings">What it found there, a line each.</param>
internal sealed record OutsideRepo(string GitDir, IReadOnlyList<string> Findings);

/// <summary>
/// One thing the check renamed or removed, or couldn't: <see cref="Moved"/>, <see cref="LinkRemoved"/> or
/// <see cref="Failed"/>, which are all there are.
/// </summary>
internal abstract record Quarantined
{
    private Quarantined(string from, string why)
    {
        From = from;
        Why = why;
    }

    /// <summary>Gets what was moved or removed, or couldn't be (or couldn't be restored).</summary>
    public string From { get; }

    /// <summary>Gets why it was moved or removed, and if it couldn't be, why not.</summary>
    public string Why { get; }

    /// <summary>A rename the check made, which renaming <see cref="To"/> back to From undoes.</summary>
    /// <remarks>
    /// For a protected file written back in place, From is that file, To is where its changed version was kept, and
    /// OriginalWrittenBack is set: renaming To back replaces the original. Otherwise nothing was left at From.
    /// ToIsDirectory is set when what was moved aside to To, over a written-back original, is a directory, which a
    /// rename can't put over that file. Inner is a second rename inside the moved item (a .git directory's HEAD), if
    /// any.
    /// </remarks>
    internal sealed record Moved(
        string From, string To, string Why, InnerRename? Inner = null, bool OriginalWrittenBack = false,
        bool ToIsDirectory = false)
        : Quarantined(From, Why);

    /// <summary>
    /// A symlink the check removed rather than renamed: it holds no data, and under any name leads to the same place.
    /// </summary>
    /// <remarks>
    /// LinkTarget is what it held, so it can be made again. LinkTargetEscaped is set when that isn't valid UTF-8, so
    /// LinkTarget shows it with octal escapes and names it only for reading.
    /// </remarks>
    internal sealed record LinkRemoved(string From, string Why, string LinkTarget, bool LinkTargetEscaped = false)
        : Quarantined(From, Why);

    /// <summary>
    /// Something the check couldn't move or remove, or a protected file it couldn't restore: it fails the check.
    /// </summary>
    internal sealed record Failed(string From, string Why) : Quarantined(From, Why);
}

/// <summary>A rename inside an item the check moved, from the name it had inside the item's new place.</summary>
internal sealed record InnerRename(string From, string To);

/// <summary>
/// A protected file that changed with nothing to set aside, and what happened to it: it was missing, its directory
/// went, or only its mode changed.
/// </summary>
internal sealed record RestoredFile(string Path, string What);

/// <summary>A directory the check made listable (or writable) and left that way.</summary>
internal sealed record ModeChange(string Path, UnixFileMode Was, UnixFileMode Now);

/// <summary>
/// A directory the check removed the <c>user:&lt;you&gt; deny delete</c> ACL entry from, which Docker Desktop for Mac
/// leaves on a directory it had a mount over, so it could move it aside; its path before it was moved.
/// </summary>
internal sealed record AclRemoval(string Path);

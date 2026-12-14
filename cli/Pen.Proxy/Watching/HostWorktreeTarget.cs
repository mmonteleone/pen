namespace Pen.Proxy.Watching;

/// <summary>Where a <c>.git</c> file that may be a linked worktree host Git added to the tree leads: an entry in the
/// <c>worktrees/</c> of a common dir outside the tree the git filter serves, named directly or through a symlink in a
/// directory of symlinks the proxy's container has from the host (<see cref="TreeRules.HostWorktreeTarget"/>).
/// </summary>
/// <param name="GitFile">The <c>.git</c> file's absolute path, which the entry's <c>gitdir</c> must lead back to.
/// </param>
/// <param name="Entry">The entry, when the file names it directly; null when it names a symlink.</param>
/// <param name="LinkDir">The directory of symlinks, when the file names a symlink in it; null otherwise.</param>
/// <param name="LinkName">The symlink's name in <paramref name="LinkDir"/>, or null.</param>
internal sealed record HostWorktreeTarget(string GitFile, HostWorktreeEntry? Entry, string? LinkDir, string? LinkName);

/// <summary>An entry in a common dir's <c>worktrees/</c>.</summary>
/// <param name="CommonDir">The common dir, one of the watcher's <c>CommonDirs</c>.</param>
/// <param name="Name">The entry's name in its <c>worktrees/</c>.</param>
internal sealed record HostWorktreeEntry(string CommonDir, string Name);

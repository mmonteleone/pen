namespace Pen.Proxy.Watching;

/// <summary>Where a <c>.git</c> file of the kind host Git makes points: a directory under the git dir's
/// <c>modules/</c> or <c>worktrees/</c>, with the names Git takes to reach it.</summary>
/// <param name="Path">Its absolute path, with no "." or ".." in it.</param>
/// <param name="Up">For a path relative to the file's directory, how many ".." it starts with; null for an absolute
/// path, which reaches the git dir by the git dir's own path.</param>
/// <param name="Names">For a relative path, the names after those "..", in order; empty for an absolute one.</param>
/// <param name="Area">The directory in the git dir it's under: <c>modules</c> or <c>worktrees</c>.</param>
/// <param name="Within">The names under <paramref name="Area"/>, in order.</param>
internal sealed record GitFileTarget(
    string Path, int? Up, IReadOnlyList<byte[]> Names, string Area, IReadOnlyList<byte[]> Within);

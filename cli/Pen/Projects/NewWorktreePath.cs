using Pen.Platform;

namespace Pen.Projects;

/// <summary>Checks where pen worktree add may make a worktree.</summary>
/// <remarks>
/// The new worktree's .git file and checkout must be out of every sandbox's reach until someone has reviewed them:
/// not inside a Git working tree, where a session could write into it, nor inside a directory a sandbox writes, where
/// another repo's sandbox would own its .git file.
/// </remarks>
internal static class NewWorktreePath
{
    private const string Beside = ": put worktrees beside the repo, as ../<repo>-<branch>";

    /// <summary>Resolves <paramref name="given"/> and checks that a worktree may be made there.</summary>
    /// <param name="given">The path as given, absolute or relative to <paramref name="startDir"/>.</param>
    /// <param name="startDir">The directory Pen started in.</param>
    /// <param name="host">The host, for <see cref="Project.CheckAllowed"/>.</param>
    /// <param name="trees">The sandbox-writable trees (<see cref="SandboxTrees.Find"/>).</param>
    /// <returns>The path, in its parent's real path, which doesn't exist yet.</returns>
    /// <exception cref="PenException">It's refused; the message says why.</exception>
    public static string Check(string given, string startDir, HostEnv host, SandboxTrees trees)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(given, startDir));
        var name = Path.GetFileName(full);
        if (full == "/" || name.Length == 0)
            throw Refuse(given, "it names no directory to create");
        var parent = Paths.GetParent(full);
        var realParent = Native.RealPath(parent);
        if (realParent is null || !Directory.Exists(realParent))
            throw Refuse(given, $"its parent {Out.Field(parent)} isn't a directory pen can resolve: create it first");
        var path = Path.Combine(realParent, name);
        if (PathChecks.ExistsOrIsLink(path))
            throw Refuse(path, "it already exists");
        if (FindEnclosingWorkingTree(realParent) is { } tree)
        {
            throw Refuse(path, $"it's inside the Git working tree {Out.Field(tree)}, where a session could write " +
                "into it before you've reviewed it" + Beside);
        }
        if (!trees.IsComplete)
        {
            throw Refuse(path, "pen can't read " + string.Join(", ", trees.Unreadable.Select(Out.Field)) +
                ", so it can't tell whether a sandbox writes there");
        }
        if (trees.ContainsWithoutFollowing(path))
        {
            throw Refuse(path, "it's inside a directory a sandbox writes, so that sandbox would own the new worktree"
                + Beside);
        }
        try
        {
            Project.CheckAllowed(path, host);
        }
        catch (PenException exception)
        {
            throw Refuse(path, $"a session couldn't run there ({exception.Message})");
        }
        return path;
    }

    /// <summary>
    /// Finds the nearest directory from <paramref name="dir"/> up that has a .git, of any type: a Git working tree.
    /// </summary>
    /// <returns>That directory, or null if there's none.</returns>
    private static string? FindEnclosingWorkingTree(string dir)
    {
        foreach (var candidate in Paths.EnumerateAncestors(dir).Prepend(dir))
        {
            if (PathChecks.ExistsOrIsLink(Path.Combine(candidate, ".git")))
                return candidate;
        }
        return null;
    }

    private static PenException Refuse(string path, string why) =>
        new($"refusing to add the worktree {Out.Field(path)}: {why}");
}

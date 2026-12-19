using Pen.CommandLine;
using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>Runs pen completion query: prints what the last word of a command line could be.</summary>
/// <param name="readHost">Reads the host, which fails where HOME isn't set; only sessions need it.</param>
/// <param name="readStartDir">Reads the start directory, or null when it can't be read.</param>
/// <param name="tree">Pen's command line.</param>
/// <remarks>
/// The completion scripts run it on each Tab, so it changes nothing and can't fail: it makes no directory, takes no
/// lock, starts no process and reads no config or .pen/. What a source can't read is left out, silently.
/// </remarks>
internal sealed class CompletionQueryCommand(Func<HostEnv> readHost, Func<string?> readStartDir, CommandTree tree)
{
    /// <summary>Writes the answer for <paramref name="words"/> to stdout (<see cref="Completion.Format"/>).</summary>
    /// <param name="words">Every word after pen up to the cursor, the last possibly empty.</param>
    /// <returns>0.</returns>
    public int Run(IReadOnlyList<string> words)
    {
        var completer = new CommandCompleter(
            tree, () => ReadSource(FindSessions), word => ReadSource(() => FindWorktrees(word)));
        Out.WriteStdout(completer.Complete(words).Format());
        return 0;
    }

    /// <summary>Reads all of a source, taking one that fails as having nothing.</summary>
    private static IReadOnlyList<CompletionCandidate> ReadSource(Func<IEnumerable<CompletionCandidate>> find)
    {
        try
        {
            return [.. find()];
        }
        catch (Exception exception) when (exception is PenException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Finds the sessions pen attach takes, in every project, with their project and command.</summary>
    /// <remarks>
    /// Whether one is still running isn't asked: that takes its session.lock and its gate for a moment, and a Pen that
    /// doesn't wait for one could fail meanwhile. So one whose Pen was killed may be offered, and pen attach then says
    /// it isn't running.
    /// </remarks>
    private IEnumerable<CompletionCandidate> FindSessions()
    {
        var host = readHost();
        foreach (var session in SessionRegistry.FindOpenEverywhere(host))
        {
            if (!File.Exists(session.AttachableMarker) || SessionRegistry.IsEndCheckUnsettled(session))
                continue;
            var project = session.ReadEnv().TryGetValue("PROJECT_DIR", out var dir) ? host.Display(dir) : "?";
            yield return new(session.Id, $"{project}: {PsCommand.Describe(session.ReadCommand())}");
        }
    }

    /// <summary>
    /// Finds the linked worktrees of the start directory's repo that are there, with their branches.
    /// </summary>
    /// <param name="word">
    /// The word being completed: the paths are absolute when it starts with /, otherwise from the start directory.
    /// </param>
    /// <remarks>
    /// A docker session's agent can write the entries these come from, so a path here is only an offer: pen worktree
    /// remove makes its own checks of what it's given.
    /// </remarks>
    private IEnumerable<CompletionCandidate> FindWorktrees(string word)
    {
        if (readStartDir() is not { } startDir || Native.RealPath(startDir) is not { } dir)
            return [];
        var (common, mainCheckout) = Project.FindRepo(dir);
        // Pen doesn't support a bare repo's worktrees.
        if (common is null || !RepoGuard.IsMainCheckoutGitDir(common))
            return [];
        return WorktreeListing.Read(common, mainCheckout).Worktrees.Skip(1)
            .Where(worktree => worktree.State == ListedWorktreeState.Present && worktree.Path != mainCheckout)
            .DistinctBy(worktree => worktree.Path)
            .Select(worktree => new CompletionCandidate(
                word.StartsWith('/') ? worktree.Path : Path.GetRelativePath(dir, worktree.Path), worktree.Head));
    }
}

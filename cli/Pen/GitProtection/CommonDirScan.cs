using System.Security.Cryptography;
using System.Text;
using Pen.Platform;
using Pen.Shared.Git;

namespace Pen.GitProtection;

/// <summary>
/// Reads what in a linked worktree's common dir outside the project can make git on this machine run a program, for
/// a docker session's end check to compare with what was there at the session's start.
/// </summary>
/// <remarks>
/// <para>
/// In a docker session proxy-dind binds each such common dir read-only in a container in dind's PID namespace, but a
/// privileged container the agent starts there can undo that and write it through /proc/&lt;pid&gt;/root.
/// Host Git and other sessions change the same dir meanwhile, so nothing is put back to how it was: what's new is
/// told apart from what was there by <see cref="CommonDirItem.Key"/>.
/// </para>
/// <para>
/// It looks in the common dir and each submodule repo in it (<see cref="RepoScan.ScanModules"/>): at the settings in
/// their config, config.worktree, each worktree entry's config.worktree and the files those include inside the common
/// dir, leaving out the ones Git writes in everyday use that run nothing (<see cref="IsEveryday"/>); and at their
/// hooks, by content and mode, leaving out the *.sample hooks Git never runs and what Pen moved aside. A commondir that
/// doesn't lead back, and a symlink where Git keeps a worktree's entry, are never Git's own doing
/// (<see cref="CommonDirProblem"/>). Like the rest of <see cref="RepoGuard"/>, it reads files directly and never runs
/// git.
/// </para>
/// <para>
/// <see cref="TakeHooks"/> reads the hooks alone, for the git dirs inside the project a docker session serves (its own
/// .git and each served clone's), which containers in dind can reach past the filter through a non-recursive bind.
/// </para>
/// </remarks>
internal static class CommonDirScan
{
    /// <summary>The core settings Git writes in everyday use, none of which runs a program.</summary>
    /// <remarks>core.worktree isn't one of them but in a submodule's repo (<see cref="IsEveryday"/>).</remarks>
    private static readonly HashSet<string> EverydayCore = new(StringComparer.Ordinal)
    {
        "repositoryformatversion", "filemode", "bare", "logallrefupdates", "ignorecase", "precomposeunicode",
        "symlinks", "untrackedcache", "sparsecheckout", "sparsecheckoutcone", "autocrlf", "eol",
        "safecrlf", "quotepath", "splitindex", "commitgraph", "multipackindex", "preloadindex", "checkstat",
        "trustctime", "abbrev",
    };

    /// <summary>Reads what in <paramref name="commonDir"/> can make git run a program.</summary>
    /// <param name="commonDir">The common dir, a real path.</param>
    /// <param name="home">The host user's home, for includes of ~/ paths.</param>
    /// <returns>What it found, and what it couldn't look at or must go.</returns>
    public static CommonDirSnapshot Take(string commonDir, string home)
    {
        var scan = new Walk(commonDir, new GitConfigIncludes(home));
        scan.Run();
        return new(scan.Items, scan.Problems);
    }

    /// <summary>Reads the hooks in <paramref name="gitDir"/> and in each submodule repo in it, as
    /// <see cref="Take"/> does, and nothing else.</summary>
    /// <param name="gitDir">The git dir, a real path.</param>
    /// <returns>The hooks (and a symlink where git keeps hooks), and what couldn't be looked at.</returns>
    public static CommonDirSnapshot TakeHooks(string gitDir)
    {
        var scan = new Walk(gitDir, includes: null);
        scan.Run();
        return new(scan.Items, scan.Problems);
    }

    /// <summary>Gets the fingerprint of <paramref name="item"/> a session's record keeps: a hash of its key, so the
    /// record holds no setting's value.</summary>
    public static string Fingerprint(CommonDirItem item) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.Key)));

    /// <summary>
    /// Tells whether Git writes a setting in everyday use (branches' upstreams, remotes, submodules' URLs, the repo's
    /// format), none of which makes it run a program; any other setting added during a session is reported.
    /// </summary>
    /// <param name="entry">The setting.</param>
    /// <param name="inModule">Whether it's in a submodule's repo, whose core.worktree Git writes to find its checkout.
    /// Elsewhere a new core.worktree points host Git's checkouts and resets at another directory.</param>
    internal static bool IsEveryday(GitConfigFile.Entry entry, bool inModule) => entry.Section switch
    {
        "branch" => entry.Key != "mergeoptions",
        "remote" => entry.Key is not ("receivepack" or "uploadpack" or "vcs"),
        "submodule" => entry.Key != "update",
        "core" => entry.Subsection is null
            && (EverydayCore.Contains(entry.Key) || (inModule && entry.Key == "worktree")),
        "extensions" or "gc" or "maintenance" or "user" or "pull" or "push" or "fetch" or "rerere" or "index"
            or "feature" => true,
        _ => false,
    };

    /// <summary>One walk of a common dir, or with no <paramref name="includes"/>, of a git dir's hooks alone.</summary>
    private sealed class Walk(string commonDir, GitConfigIncludes? includes)
    {
        private readonly List<CommonDirItem> _items = [];
        private readonly List<CommonDirProblem> _problems = [];

        public IReadOnlyList<CommonDirItem> Items => _items;

        public IReadOnlyList<CommonDirProblem> Problems => _problems;

        public void Run()
        {
            LookIn(commonDir, inModule: false);
            var modules = RepoScan.ScanModules(commonDir);
            foreach (var repo in modules.Repos)
            {
                if (PathChecks.IsLink(repo))
                {
                    if (includes is not null)
                    {
                        _items.Add(new($"module-link\0{Relative(repo)}\0{new FileInfo(repo).LinkTarget}",
                            CommonDirItemKind.Setting, repo, "is a symlink where git keeps a submodule's repo"));
                    }
                    continue;
                }
                LookIn(repo, inModule: true);
            }
            // The end check of a git dir in the project checks its module repos itself, and moves aside a symlinked
            // one or one it can't read.
            if (includes is null)
                return;
            foreach (var dir in modules.UnreadableDirs)
                _problems.Add(new(dir, "can't be read, so pen can't check the submodule repos in it", Move: false));
            foreach (var name in modules.BadNames)
            {
                _problems.Add(new(name.DisplayPath, "has a name that isn't valid UTF-8, so pen can't look inside it",
                    Move: false));
            }
        }

        /// <summary>Looks in one git dir: the common dir or a submodule repo in it.</summary>
        private void LookIn(string gitDir, bool inModule)
        {
            if (includes is null)
            {
                ReadHooks(gitDir);
                return;
            }
            var commondir = Path.Combine(gitDir, "commondir");
            if (PathChecks.ExistsOrIsLink(commondir))
            {
                _problems.Add(new(commondir, "a normal repo never has one: it makes git read config and hooks from " +
                    "another directory", Move: true));
            }
            List<string> configs = [Path.Combine(gitDir, "config"), Path.Combine(gitDir, "config.worktree")];
            foreach (var entry in ListEntries(gitDir))
            {
                CheckEntryCommondir(gitDir, entry);
                configs.Add(Path.Combine(entry, "config.worktree"));
            }
            ReadSettings(includes, configs, inModule);
            ReadHooks(gitDir);
        }

        /// <summary>Lists the worktree entries of <paramref name="gitDir"/> that are directories.</summary>
        private List<string> ListEntries(string gitDir)
        {
            var worktrees = Path.Combine(gitDir, "worktrees");
            if (PathChecks.IsLink(worktrees))
            {
                _problems.Add(new(worktrees, "a symlink where git keeps its worktrees' files: it points git at " +
                    "config in another directory", Move: true));
                return [];
            }
            if (!Directory.Exists(worktrees))
                return [];
            List<string> listed;
            try
            {
                listed = [.. Directory.EnumerateFileSystemEntries(worktrees).Order(StringComparer.Ordinal)];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _problems.Add(new(worktrees, "can't be listed, so pen can't check the worktrees' config in it",
                    Move: false));
                return [];
            }
            List<string> entries = [];
            foreach (var entry in listed)
            {
                if (PathChecks.IsLink(entry))
                {
                    _problems.Add(new(entry, "a symlink where git keeps a worktree's files: it points git at " +
                        "config in another directory", Move: true));
                }
                else if (Directory.Exists(entry))
                {
                    entries.Add(entry);
                }
            }
            return entries;
        }

        /// <summary>Notes an entry's commondir that doesn't lead back to <paramref name="gitDir"/>, which git would
        /// take config and hooks from instead.</summary>
        private void CheckEntryCommondir(string gitDir, string entry)
        {
            var commondir = Path.Combine(entry, "commondir");
            if (!PathChecks.ExistsOrIsLink(commondir))
                return;
            var target = PathChecks.IsLink(commondir) ? null : RepoScan.ReadPathText(commondir)?.TrimEnd('\n');
            if (target is { Length: > 0 }
                && Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(entry, target)))
                    == Path.TrimEndingDirectorySeparator(gitDir))
            {
                return;
            }
            _problems.Add(new(commondir, "a worktree's commondir that doesn't lead back to its repo: it makes git " +
                "read config and hooks from another directory", Move: true));
        }

        /// <summary>Reads the settings in <paramref name="configs"/> and the files they include inside the common
        /// dir, each file once.</summary>
        private void ReadSettings(GitConfigIncludes reader, List<string> configs, bool inModule)
        {
            var queue = new Queue<string>(configs);
            var seen = new HashSet<string>(configs, StringComparer.Ordinal);
            while (queue.TryDequeue(out var file))
            {
                if (!reader.TryRead(file, out var lines, out _, out _))
                {
                    _problems.Add(new(file, "can't be read or parsed as git config, so pen can't tell what was added " +
                        "to it", Move: false));
                    continue;
                }
                foreach (var line in lines)
                {
                    var entry = line.Entry;
                    if (!IsEveryday(entry, inModule))
                    {
                        _items.Add(new(
                            $"setting\0{entry.Section}\0{entry.Subsection ?? "\x01"}\0{entry.Key}\0{entry.Value}",
                            CommonDirItemKind.Setting, file, $"sets {Name(entry)}"));
                    }
                    // Followed whether or not git reads it now: a condition can hold in another worktree.
                    if (line.Include is { Target: GitConfigFile.ExpandedPath.Expanded { Path: var included } }
                        && Path.GetFullPath(included) is var full && PathChecks.IsInside(commonDir, full)
                        && seen.Count < GitConfigIncludes.MaxFiles && seen.Add(full))
                    {
                        queue.Enqueue(full);
                    }
                }
            }
        }

        /// <summary>Reads the hooks in <paramref name="gitDir"/>'s hooks dir.</summary>
        private void ReadHooks(string gitDir)
        {
            var hooks = Path.Combine(gitDir, "hooks");
            if (PathChecks.IsLink(hooks))
            {
                _items.Add(new($"hooks-link\0{Relative(hooks)}\0{new FileInfo(hooks).LinkTarget}",
                    CommonDirItemKind.Setting, hooks, "is a symlink where git keeps hooks"));
                return;
            }
            if (!Directory.Exists(hooks))
                return;
            List<string> listed;
            try
            {
                listed = [.. Directory.EnumerateFileSystemEntries(hooks).Order(StringComparer.Ordinal)];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _problems.Add(new(hooks, "can't be listed, so pen can't check the hooks in it", Move: false));
                return;
            }
            foreach (var hook in listed)
            {
                var name = Path.GetFileName(hook);
                // Git runs a hook by its exact name, which is never one of these.
                if (name.EndsWith(".sample", StringComparison.Ordinal)
                    || name.Contains(GitQuarantine.Suffix, StringComparison.Ordinal) || name.Contains('\uFFFD'))
                {
                    continue;
                }
                if (DescribeHook(hook) is { } content)
                    _items.Add(new($"hook\0{Relative(hook)}\0{content}", CommonDirItemKind.Hook, hook, "a hook"));
            }
        }

        /// <summary>Describes a hook so that any change to what git would run changes it: a symlink by its target, a
        /// file by whether it's executable and its content's hash (or its size and time, if it's too large to read).
        /// </summary>
        /// <returns>The description, or null for a directory, which git doesn't run, or one that can't be read
        /// (a problem).</returns>
        private string? DescribeHook(string hook)
        {
            var info = new FileInfo(hook);
            if (info.LinkTarget is { } target)
                return $"link\0{target}";
            if (Directory.Exists(hook))
                return null;
            try
            {
                if (Native.ReadProtected(hook) is { } file)
                {
                    var executable = (file.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherExecute)) != 0;
                    return $"file\0{executable}\0{Convert.ToHexStringLower(SHA256.HashData(file.Bytes))}";
                }
                return $"other\0{info.Length}\0{info.LastWriteTimeUtc.Ticks}\0{info.UnixFileMode}";
            }
            catch (FileNotFoundException)
            {
                return null; // gone since it was listed
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _problems.Add(new(hook, "can't be read, so pen can't tell whether it changed", Move: false));
                return null;
            }
        }

        /// <summary>Gets a path inside the common dir relative to it, for keys that don't depend on where it is.
        /// </summary>
        private string Relative(string path) => Path.GetRelativePath(commonDir, path);

        /// <summary>Gets a setting's name as git config names it: section, subsection and key.</summary>
        private static string Name(GitConfigFile.Entry entry) =>
            entry.Subsection is null
                ? $"{entry.Section}.{entry.Key}"
                : $"{entry.Section}.{entry.Subsection}.{entry.Key}";
    }
}

/// <summary>What in a common dir can make git run a program.</summary>
/// <param name="Key">What it is and holds, the same for as long as it's unchanged.</param>
/// <param name="Kind">Whether it's a hook, which can be moved aside, or a setting, which is reported.</param>
/// <param name="Path">The file it's in, or is.</param>
/// <param name="What">What it is, for messages: "sets core.fsmonitor", "a hook".</param>
internal sealed record CommonDirItem(string Key, CommonDirItemKind Kind, string Path, string What);

/// <summary>What kind of thing a <see cref="CommonDirItem"/> is.</summary>
internal enum CommonDirItemKind
{
    /// <summary>A setting, or a symlink git follows to settings or hooks elsewhere: reported if new.</summary>
    Setting,

    /// <summary>A hook: moved out of git's way if new or changed.</summary>
    Hook,
}

/// <summary>Something in a common dir that's never Git's own doing, or that Pen can't look at.</summary>
/// <param name="Path">Where it is.</param>
/// <param name="Why">Why it's named.</param>
/// <param name="Move">Whether it's moved out of git's way; otherwise it's reported.</param>
internal sealed record CommonDirProblem(string Path, string Why, bool Move);

/// <summary>What a walk of a common dir found.</summary>
internal sealed record CommonDirSnapshot(IReadOnlyList<CommonDirItem> Items, IReadOnlyList<CommonDirProblem> Problems);

/// <summary>What a docker session recorded at its start of a common dir outside the project it served.</summary>
/// <param name="Dir">The common dir.</param>
/// <param name="Home">The host user's home, for includes of ~/ paths.</param>
/// <param name="Fingerprints">Its items' fingerprints (<see cref="CommonDirScan.Fingerprint"/>).</param>
internal sealed record CommonDirBaseline(string Dir, string Home, IReadOnlySet<string> Fingerprints);

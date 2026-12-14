using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Pen.Platform;
using Pen.Sessions;

namespace Pen.GitProtection;

/// <summary>
/// The .git check that ends a docker session, or precedes pen sign and the host Git of a pen worktree add or remove
/// that pauses docker sessions, and the check of the working tree alone that ends any other session: one run over a
/// project dir, which keeps what it finds and changes as it goes.
/// </summary>
/// <remarks>
/// <para>
/// It reads files directly and never runs git, and it renames whatever would make host git read config or hooks the
/// agent could write, before the shell prompt or an IDE runs git there. It runs before Pen's own git calls.
/// <see cref="GitCheckReport"/> prints what it found.
/// </para>
/// <para>
/// What it finds goes into its fields as it's found, so a run that stops part way still reports everything it found
/// and renamed before it stopped, then says why it stopped. Each run is a new instance.
/// </para>
/// </remarks>
internal sealed class GitCheck
{
    /// <summary>The project dir; messages are relative to it.</summary>
    private readonly string _dir;

    /// <summary>
    /// The directories the run trusts, which what it renames or makes listable is reached from without following a
    /// symlink (<see cref="GitQuarantine.RootFor"/>): the project dir, and the git dir it started with and the served
    /// common dirs where they're outside it, each opened as the run first needs it (<see cref="UseRoot"/>).
    /// </summary>
    private readonly List<TrustedRoot> _roots = [];

    /// <summary>
    /// The directories a session pinned at its start as the ones its end may change things in, by path
    /// (<see cref="SessionDir.ReadTrustedRoots"/>), each of which is opened only while it's still that directory
    /// (<see cref="PinnedDir.IsSameRoot(FileStatus)"/>); or
    /// null to open each root as named, for a run that isn't a session's end or a session that pinned none.
    /// </summary>
    private IReadOnlyDictionary<string, PinnedDir>? _pins;

    /// <summary>The pinned directories that aren't the ones pinned any more, which nothing is changed in.</summary>
    private readonly HashSet<string> _replacedRoots = new(StringComparer.Ordinal);

    /// <summary>
    /// The project dir, or the git dir it started with outside it, where it isn't the directory the session pinned any
    /// more: moved away, removed or replaced.
    /// </summary>
    private readonly List<string> _rootsReplaced = [];

    /// <summary>
    /// Why the git dir the session started with outside the project wasn't checked, where it isn't the directory the
    /// session pinned any more; null otherwise. Nothing in it is checked or changed, but the project's tree still is.
    /// </summary>
    private string? _lostGitDir;

    /// <summary>Whether the project dir is a symlink to the directory the session pinned, moved, which this run
    /// reached it through.</summary>
    private bool _projectThroughLink;

    /// <summary>The directories this run holds open for its roots, which it closes once it's done.</summary>
    private readonly List<SafeFileHandle> _rootHandles = [];

    /// <summary>
    /// Whether this run may add u+rx (or u+rwx) to a directory and keep that, and remove the deny delete ACL entry
    /// Docker Desktop leaves from a directory it must move aside.
    /// </summary>
    private readonly bool _mayChangeModes;

    /// <summary>Adds u+rx to a directory so it can be listed, or null when this run may not change modes.</summary>
    private readonly Func<string, bool>? _tryMakeListable;

    /// <summary>
    /// What it renamed or couldn't, put back and made listable, in order: the protected files' first.
    /// </summary>
    private readonly CheckChanges _changes = new();

    /// <summary>The directories it couldn't list, so what's in them can't be vouched for.</summary>
    private readonly List<string> _unlistable = [];

    /// <summary>The entries whose names aren't valid UTF-8.</summary>
    private readonly List<BadName> _badNames = [];

    /// <summary>The paused operations found, which stay in place.</summary>
    private readonly List<PausedOp> _paused = [];

    /// <summary>Whether the protected files are all back, or there were none to put back.</summary>
    private bool _restoreDone;

    /// <summary>Whether the project dir's working tree is scanned for nested repos.</summary>
    private bool _scanTree = true;

    /// <summary>Whether only the working tree is checked, for a repo made where the session started without one and
    /// for nested repos: the git dir it started with was served by the git filter throughout.</summary>
    private bool _treeOnly;

    /// <summary>Tells which nested repos stay where they are: the clones a session's git filter served.</summary>
    private Func<NestedRepo, NestedChoice> _chooseNested = _ => NestedChoice.Move;

    /// <summary>The nested repos left as <see cref="NestedChoice.Leave"/>, which fail the check.</summary>
    private readonly List<NestedRepo> _leftNested = [];

    /// <summary>Whether the .git of each clone a docker session served, and kept, is checked as the project's own is:
    /// containers the agent started in dind could reach it past the git filter.</summary>
    private bool _checkKeptClones;

    /// <summary>The .git dirs of the served clones kept, in the order kept, each once.</summary>
    private readonly List<string> _keptClones = [];

    /// <summary>The common dirs outside the project a docker session served, with what could make git run a program
    /// in each at its start; none otherwise.</summary>
    private IReadOnlyList<CommonDirBaseline> _commonDirs = [];

    /// <summary>Those common dirs with what's new in them that's reported rather than moved, or why they couldn't be
    /// checked.</summary>
    private readonly List<OutsideRepo> _outsideRepos = [];

    /// <summary>The moves that failed in those common dirs, which their repos' findings name, not the project's
    /// failure.</summary>
    private readonly HashSet<Quarantined> _outsideFailedMoves = new(ReferenceEqualityComparer.Instance);

    /// <summary>The hooks of each git dir inside the project a docker session served past the filter (its own .git and
    /// each served clone's), by git dir, at its start (<see cref="CommonDirScan.TakeHooks"/>); none otherwise.
    /// </summary>
    private IReadOnlyDictionary<string, IReadOnlySet<string>> _hooksAtStart =
        new Dictionary<string, IReadOnlySet<string>>();

    /// <summary>The hooks dirs and hooks in those git dirs that couldn't be read, with why.</summary>
    private readonly List<string> _unreadHooks = [];

    /// <summary>
    /// The records of the worktree entries pen worktree add made, which vouch for Git's copy of a config.worktree,
    /// at a session's end; null otherwise.
    /// </summary>
    private WorktreeRecords? _records;

    /// <summary>Prepares a run over the project dir <paramref name="dir"/>.</summary>
    /// <remarks>
    /// <paramref name="mayChangeModes"/> lets it add u+rx (or u+rwx) to a directory it can enter but not list (or
    /// rename in), and keep that, and remove the deny delete ACL entry Docker Desktop leaves from a directory it can't
    /// move aside otherwise (<see cref="MoveAside"/>): only at a session's end, when no session of the repo can still
    /// be running.
    /// </remarks>
    private GitCheck(string dir, bool mayChangeModes)
    {
        _dir = dir;
        _mayChangeModes = mayChangeModes;
        if (mayChangeModes)
            _tryMakeListable = TryMakeListable;
    }

    /// <summary>
    /// Checks <paramref name="dir"/> and quarantines what it flags, changing no modes and restoring nothing,
    /// reporting whether it finished.
    /// </summary>
    /// <param name="dir">The project dir.</param>
    /// <param name="startedWithGit">Whether the session started with a .git there.</param>
    /// <param name="commonGitDir">
    /// The git dir it started with, or null for dir/.git. For a linked worktree it's the main checkout's: the
    /// .git-level checks run on it, and worktrees of it in the tree are the project's own.
    /// </param>
    /// <param name="modulesAtStart">
    /// The submodule repos in that git dir when the session started: any other is quarantined, and the checkouts of
    /// those left are the project's own. Null (pen sign, which doesn't end a session) takes the ones there now.
    /// </param>
    /// <param name="chooseNested">
    /// Tells what becomes of each nested repo (<see cref="Sessions.NestedExports.ChooseIn"/>): those a session would
    /// serve as clones stay, since no session runs in the dir and each that ran there was checked at its end; the
    /// user's own clones a session wouldn't serve stay too, failing the check. Null moves every one aside.
    /// </param>
    /// <returns>
    /// The result, with <see cref="CheckResult.ModeChanges"/>, <see cref="CheckResult.Restored"/> and
    /// <see cref="CheckResult.RestoreBlocked"/> empty.
    /// </returns>
    /// <remarks>
    /// <para>
    /// It changes no modes: a session may still be running in another worktree of the repo, so a directory that
    /// can't be listed is a Failure rather than something to make listable.
    /// </para>
    /// <para>
    /// No config.worktree is touched: with no record of the start, one can't be told from the user's.
    /// </para>
    /// </remarks>
    public static CheckResult RunWithoutSession(
        string dir,
        bool startedWithGit,
        string? commonGitDir,
        IReadOnlyCollection<string>? modulesAtStart,
        Func<NestedRepo, NestedChoice>? chooseNested = null) =>
        new GitCheck(dir, mayChangeModes: false) { _chooseNested = chooseNested ?? (_ => NestedChoice.Move) }
            .Run(session: null, () => new(startedWithGit, commonGitDir), () => modulesAtStart);

    /// <summary>
    /// Checks the common git dir of the main checkout <paramref name="repoDir"/> and quarantines what it flags, as
    /// <see cref="RunWithoutSession"/> does, without scanning the main checkout's working tree.
    /// </summary>
    /// <param name="repoDir">The main checkout.</param>
    /// <param name="commonGitDir">Its .git, the repo's common git dir.</param>
    /// <returns>The result, as <see cref="RunWithoutSession"/> gives it.</returns>
    /// <remarks>
    /// For host Git run from the main checkout while the repo's sessions are paused (pen worktree add, and pen
    /// worktree remove of a worktree whose directory is gone): it checks the git dir's commondir,
    /// module repos, repos in the git dir, prompt hazards and paused operations. Nested repos in the working tree are
    /// left to the end checks of the sessions there, since Git run from the main checkout doesn't enter them. It
    /// doesn't flag a symlink in place of worktrees/: callers check that themselves.
    /// </remarks>
    public static CheckResult RunOnCommonGitDir(string repoDir, string commonGitDir) =>
        new GitCheck(repoDir, mayChangeModes: false) { _scanTree = false }
            .Run(session: null, () => new(StartedWithGit: true, commonGitDir), () => null);

    /// <summary>
    /// Checks <paramref name="dir"/> for a docker session that's ending, against what <paramref name="session"/>
    /// recorded at its start, first putting its protected files back.
    /// </summary>
    /// <returns>The result; the caller must not run git unless its Failure is null.</returns>
    /// <remarks>
    /// <para>
    /// First the protected files go back to their saved copies (<see cref="ProtectedFileRestore"/>), so what follows
    /// reads those. If that doesn't complete, RestoreIncomplete says the session's files must be kept for a retry,
    /// since they hold the only good copies. A directory it can enter but not list gets u+rx so it can be scanned,
    /// and keeps it (ModeChanges).
    /// </para>
    /// <para>
    /// Never throws: whatever goes wrong here (or in code it reaches), a session must still be torn down, and
    /// retrying wouldn't help.
    /// </para>
    /// <para>
    /// The nested clones the session's git filter served stay, each while it's still the directory it was at the
    /// start: the filter refused every hazardous write the agent made to them, and the watcher moved aside one the
    /// host replaced. Containers in dind could reach a clone's .git past the filter (through a non-recursive bind), so
    /// each one kept is then checked as the project's own .git is, its saved config files having been put back with
    /// the rest.
    /// </para>
    /// <para>
    /// The hooks of the project's own .git and of each served clone kept, which containers in dind can reach past the
    /// filter too, are checked against what the session recorded at its start: a hook that's new or changed is moved
    /// aside.
    /// </para>
    /// <para>
    /// The session's proxy-dind serves each linked worktree's common dir outside the project to containers in
    /// dind read-only, from a read-only bind, but a privileged container can still write it, so each is checked
    /// against what the session recorded at its start (<see cref="CheckServedCommonDir"/>), whatever becomes of the
    /// project's own check, and reported in <see cref="CheckResult.OutsideRepos"/>.
    /// </para>
    /// </remarks>
    public static CheckResult RunAtSessionEnd(string dir, SessionDir session) =>
        // A session from a Pen that didn't record its module repos keeps none.
        new GitCheck(dir, mayChangeModes: true)
        {
            _chooseNested = KeepsServed(dir, session.ReadServedRepos(), session.ReadServedWorktrees(),
                HostWorktreeDirs.None),
            _checkKeptClones = true,
            _commonDirs = session.ReadServedCommonDirs(),
            _hooksAtStart = session.ReadServedHooks(),
            _pins = session.ReadTrustedRoots(),
        }
            .Run(session, session.ReadGit, () => session.ReadModules() ?? []);

    /// <summary>
    /// Checks the working tree of <paramref name="dir"/> for a session without Docker-in-Docker that's ending, moving
    /// aside each repo in it that isn't one the session started with, and a .git in the dir itself if it started
    /// without one.
    /// </summary>
    /// <returns>The result, with <see cref="CheckResult.Restored"/> and <see cref="CheckResult.Paused"/> empty.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The git filter served the session's git dirs throughout, so they aren't checked, but the watcher that moves
    /// aside a repo the agent makes in the tree runs only while the session's proxy does, and the agent can stop it
    /// for a moment before it's paused. This finds what it missed, as the start's check would
    /// (<see cref="RepoScan.ScanNested"/>): a .git of any kind and a directory laid out as a git dir. Each is
    /// renamed, a .git directory's HEAD too, and each symlink into the git dir is removed, but for the repos the
    /// session started with: the project's own .git, its worktrees and its submodules' checkouts, by the module repos
    /// in its git dir now (the filter refused the agent's), and the nested clones and linked worktrees' .git files it
    /// served (<see cref="KeepsServed"/>), and a linked worktree host Git added of a repo whose worktrees it served
    /// (<see cref="IsHostWorktree"/>). It never runs git.
    /// </para>
    /// <para>
    /// Any other repo the host made in the tree while the session ran can't be told from one the agent made, so it's
    /// moved aside too; the warning says how to put it back. A directory it can enter but not list, or that's this
    /// user's and shut, gets u+rx so it can be scanned, and keeps it (ModeChanges).
    /// </para>
    /// <para>Never throws: what stops the check is its Failure.</para>
    /// </remarks>
    public static CheckResult RunOnTreeAtSessionEnd(string dir, SessionDir session) =>
        new GitCheck(dir, mayChangeModes: true)
        {
            _chooseNested = KeepsServed(dir, session.ReadServedRepos(), session.ReadServedWorktrees(),
                session.ReadHostWorktreeDirs()),
            _treeOnly = true,
            _pins = session.ReadTrustedRoots(),
        }
            .Run(session: null, session.ReadGit, () => null);

    /// <summary>Makes the check that keeps the nested clones a session served, while each is the same directory: the
    /// same device, inode and birth time (<see cref="PinnedDir.IsSame"/>); the linked worktrees' .git files it
    /// kept, while each holds just what it held at the start; and the .git files of linked worktrees host Git added
    /// that lead where <paramref name="hostWorktrees"/> says (<see cref="IsHostWorktree"/>).</summary>
    /// <remarks>The birth time counts on macOS too, where the trusted roots go without it
    /// (<see cref="PinnedDir.IsSameRoot(FileStatus)"/>): a served clone that no longer matches is only moved aside, and
    /// the git filter, mounted over its .git throughout, refuses the agent a change to that directory's times.
    /// </remarks>
    private static Func<NestedRepo, NestedChoice> KeepsServed(
        string dir,
        IReadOnlyDictionary<string, PinnedDir> served,
        IReadOnlyDictionary<string, string> worktrees,
        HostWorktreeDirs hostWorktrees)
    {
        if (served.Count == 0 && worktrees.Count == 0 && hostWorktrees.CommonDirs.Count == 0)
            return _ => NestedChoice.Move;
        List<NestedRepo> clones = [.. served.Keys.Select(gitDir => new NestedRepo(gitDir, NestedKind.GitDir))];
        return repo => repo.Kind switch
        {
            NestedKind.GitDir when served.TryGetValue(repo.Path, out var pinned)
                && Native.Stat(repo.Path, follow: false) is { IsDirectory: true, IsSymlink: false } now
                && pinned.IsSame(now) => NestedChoice.Keep,
            NestedKind.GitFile when worktrees.TryGetValue(repo.Path, out var content)
                && !PathChecks.IsLink(repo.Path) && RepoScan.ReadPathText(repo.Path) == content => NestedChoice.Keep,
            NestedKind.GitFile when IsHostWorktree(dir, repo, clones, hostWorktrees) => NestedChoice.Keep,
            _ => NestedChoice.Move,
        };
    }

    /// <summary>
    /// Tells whether <paramref name="repo"/>, a .git file in the project <paramref name="dir"/>, is a linked worktree
    /// the next session's start would serve (<see cref="RepoGuard.IsOutsideWorktree"/>) whose entry is in one of
    /// <paramref name="hostWorktrees"/>' common dirs, reached directly or through a symlink in one of its directories
    /// of symlinks: one host Git added while the session ran.
    /// </summary>
    /// <remarks>
    /// The agent can't make one: the git filter refused new entries in those common dirs and changes to their entries'
    /// gitdir and commondir files, whose gitdir leads back to this .git file, and the agent's container had a read-only
    /// copy of each directory of symlinks, never the host's.
    /// </remarks>
    private static bool IsHostWorktree(
        string dir,
        NestedRepo repo,
        IReadOnlyList<NestedRepo> clones,
        HostWorktreeDirs hostWorktrees) =>
        hostWorktrees.CommonDirs.Count > 0
        && RepoGuard.IsOutsideWorktree(dir, repo, clones) is { } worktree
        && hostWorktrees.CommonDirs.Contains(worktree.CommonDir, StringComparer.Ordinal)
        && (worktree.Link is null
            || hostWorktrees.LinkDirs.Contains(Paths.GetParent(worktree.Link), StringComparer.Ordinal));

    /// <summary>Runs the check, first putting back the protected files of the session that's ending, if any.</summary>
    /// <param name="session">The session that's ending, or null when no session's end is being checked.</param>
    /// <param name="readGit">Reads whether there was a .git there and its git dir (null for dir/.git).</param>
    /// <param name="readModules">
    /// Reads the module repos in that git dir to keep, or null for those there now. It's called after the restore,
    /// and not if the restore stops.
    /// </param>
    /// <returns>
    /// The result; without a session, Restored and RestoreBlocked are empty and RestoreIncomplete is false.
    /// </returns>
    /// <remarks>Never throws: what stops the check is its Failure.</remarks>
    private CheckResult Run(
        SessionDir? session,
        Func<GitAtStart> readGit,
        Func<IReadOnlyCollection<string>?> readModules)
    {
        // Decides RestoreIncomplete if the run stops before the restore does.
        _restoreDone = session is null || !File.Exists(session.ProtectedManifest);
        string? stopped = null;
        try
        {
            try
            {
                RestoreAndCheck(session, readGit, readModules);
            }
            catch (Exception exception)
            {
                stopped = Out.Describe(exception);
            }
            // After the project's check, which may move a module repo of a linked worktree's common dir aside whole,
            // and whatever stopped it: these repos are checked apart from the project.
            foreach (var baseline in _commonDirs)
                CheckOutsideRepo(baseline);
        }
        finally
        {
            foreach (var handle in _rootHandles)
                handle.Dispose();
        }
        return Summarize(stopped) with
        {
            ModeChanges = [.. _changes.ModeChanges],
            AclRemovals = [.. _changes.AclRemovals],
            Restored = [.. _changes.Restored],
            RestoreIncomplete = !_restoreDone,
            RestoreBlocked = [.. _changes.Blocked.Distinct(StringComparer.Ordinal)],
            OutsideRepos = [.. _outsideRepos],
            RootsReplaced = [.. _rootsReplaced],
            ProjectReplaced = _rootsReplaced.Contains(_dir),
            ProjectThroughLink = _projectThroughLink,
            RestoreLostWithReplacedRoots = !_restoreDone && IsRestoreLostWithReplacedRoots(),
        };
    }

    /// <summary>
    /// Whether what kept the protected files from all being put back is only a root that isn't the pinned directory:
    /// the project dir, so none were, or else every file that couldn't be is under the git dir outside it.
    /// </summary>
    private bool IsRestoreLostWithReplacedRoots()
    {
        if (_rootsReplaced.Contains(_dir))
            return true;
        var failed = FindFailedMoves();
        return failed.Count > 0 && failed.All(move => IsUnderReplacedRoot(move.From));
    }

    /// <summary>What the check couldn't move or restore, apart from in the repos outside the project.</summary>
    private List<Quarantined> FindFailedMoves() =>
        [.. _changes.Moved.Where(moved => moved is Quarantined.Failed && !_outsideFailedMoves.Contains(moved))];

    /// <summary>Whether <paramref name="path"/> is in a root that isn't the pinned directory any more.</summary>
    /// <remarks>
    /// By the root it's reached from, the deepest holding it, not by path alone: a project dir inside the lost git
    /// dir's path (a worktree in a bare repo's dir) is a root of its own, whose failures aren't the lost dir's.
    /// </remarks>
    private bool IsUnderReplacedRoot(string path) =>
        RootFor(path) is { IsRefused: true } root && _rootsReplaced.Contains(root.Path);

    /// <summary>Builds the result of the run, stating why it can't be vouched for, if it can't.</summary>
    /// <param name="stopped">What stopped the run early, or null if nothing did.</param>
    /// <returns>The result, with Moved, Failure and Paused.</returns>
    private CheckResult Summarize(string? stopped)
    {
        var failures = new List<string>();
        if (_lostGitDir is not null)
            failures.Add(_lostGitDir);
        if (stopped is not null)
            failures.Add(stopped);
        if (_unlistable.Count > 0)
            failures.Add(DescribeUnlistable());

        // The walk of the git dir meets the names the module walk reports too.
        var badNames = _badNames.DistinctBy(n => n.DisplayPath, StringComparer.Ordinal).ToList();
        if (badNames.Count > 0)
        {
            failures.Add("these names aren't valid UTF-8, so pen can't look inside them or rename them, though git on "
                + "this machine can still enter them and run what's there (shown with octal escapes): "
                + string.Join(", ", RepoGuard.FormatBadNames(_dir, badNames)));
        }
        var failedMoves = FindFailedMoves();
        if (failedMoves.Count > 0)
            failures.Add("a file named above couldn't be moved out of git's way, removed or restored");
        if (_leftNested.Count > 0)
            failures.Add(DescribeLeftNested());
        if (_unreadHooks.Count > 0)
        {
            failures.Add("pen couldn't read these hooks, which containers in Docker-in-Docker could reach, so it " +
                $"can't tell whether they changed: {CappedList.Join(_unreadHooks, RepoGuard.MaxListed)}");
        }
        var failure = failures.Count == 0 ? null : string.Join("; ", failures);
        // A file in the lost git dir that couldn't be put back is the lost dir's doing, which a check again would meet.
        var lostOnly = _lostGitDir is not null ? 1 : 0;
        if (failedMoves.Count > 0 && failedMoves.All(move => IsUnderReplacedRoot(move.From)))
            lostOnly++;
        return new()
        {
            Moved = [.. _changes.Moved],
            Failure = failure,
            Paused = [.. _paused],
            FailedBeyondReplacedRoots = failures.Count > lostOnly,
        };
    }

    /// <summary>Words the failure for the nested repos left where they are, naming the first few.</summary>
    private string DescribeLeftNested()
    {
        var repos = CappedList.Join(_leftNested, RepoGuard.MaxListed,
            repo => Out.Field(PathChecks.FormatPath(_dir, repo.RepoDir)));
        return $"pen left the nested repo{(_leftNested.Count == 1 ? "" : "s")} {repos} where " +
            $"{(_leftNested.Count == 1 ? "it is" : "they are")}: a session wouldn't serve " +
            $"{(_leftNested.Count == 1 ? "it" : "them")} as a clone now (pen says why when you start one here), so " +
            "the sandbox may have changed what git on this machine runs there. Inspect them, and fix or move them " +
            "yourself";
    }

    /// <summary>Words the failure for the directories it couldn't list, naming the first few.</summary>
    private string DescribeUnlistable()
    {
        // The walk of the git dir and the prompt-hazard scan can both meet a worktrees dir, or an entry in one.
        var unlistable = _unlistable.Distinct(StringComparer.Ordinal).ToList();
        return "pen can't list these directories, so it can't see a repo inside one: " +
            CappedList.Join(unlistable, RepoGuard.MaxListed, path => PathChecks.FormatPath(_dir, path));
    }

    /// <summary>
    /// Reads what the check is against, puts the session's protected files back if there's a session, and checks
    /// the dir, sweeping prompt hazards if either of the last two stops.
    /// </summary>
    private void RestoreAndCheck(
        SessionDir? session,
        Func<GitAtStart> readGit,
        Func<IReadOnlyCollection<string>?> readModules)
    {
        var (startedWithGit, commonGitDir) = readGit();
        OpenRoots(commonGitDir);
        var atStart = session is null ? null : ProtectedFiles.AtStart(session);
        _records = session is null ? null : new WorktreeRecords(session.RuntimeDir);
        var swept = _treeOnly || _lostGitDir is not null ? null : FindSweptGitDir(startedWithGit, commonGitDir);
        try
        {
            if (session is not null)
            {
                RestoreProtectedFiles(session, commonGitDir);
                if (!Directory.Exists(_dir))
                {
                    // A session that pinned no roots: checking again here would meet the same.
                    _rootsReplaced.Add(_dir);
                    throw new PenException($"{Out.Field(_dir)} isn't there any more or can't be reached, so pen " +
                        "couldn't check it. If it was moved, inspect its .git by hand before running git in it");
                }
            }
            Check(startedWithGit, commonGitDir, readModules(), atStart);
        }
        catch (Exception)
        {
            SweepHazardsAfterStop(swept, atStart);
            throw;
        }
    }

    /// <summary>
    /// Opens the roots the project's check changes things from: the project dir, and, unless only the working tree is
    /// checked, the git dir it started with where that's outside it, then the served common dirs outside it
    /// (<see cref="UseRoot"/>).
    /// </summary>
    /// <exception cref="PenException">
    /// The project dir isn't the directory the session pinned any more (moved away, removed, or something else at its
    /// path) or can't be entered, or that git dir can't be entered, so nothing is checked.
    /// </exception>
    /// <remarks>
    /// <para>
    /// A root inside the project dir would be opened by its path, which a symlink there could redirect, so what's
    /// there is reached from the project dir.
    /// </para>
    /// <para>
    /// A git dir outside the project that isn't the one pinned any more is left out of the check (<see
    /// cref="_lostGitDir"/>), but the project's tree is still checked: a repo the sandbox planted there would otherwise
    /// stay to be taken for one of the user's.
    /// </para>
    /// </remarks>
    private void OpenRoots(string? commonGitDir)
    {
        if (UseRoot(_dir) is null)
            throw RefuseReplaced(_dir);
        if (!_treeOnly && commonGitDir is not null && !PathChecks.IsInside(_dir, commonGitDir)
            && UseRoot(commonGitDir) is null)
        {
            var refusal = RefuseReplaced(commonGitDir);
            // Pinned but shut: once its mode is fixed, a check again reaches it.
            if (!_rootsReplaced.Contains(commonGitDir))
                throw refusal;
            _lostGitDir = refusal.Message;
        }
        foreach (var common in _commonDirs.Where(common => !PathChecks.IsInside(_dir, common.Dir)))
            UseRoot(common.Dir);
    }

    /// <summary>Finds the root at <paramref name="dir"/>, opening it if this run hasn't yet.</summary>
    /// <returns>
    /// The root, or null if the session pinned <paramref name="dir"/> and it isn't that directory any more (or can't
    /// be opened): then the root kept for it refuses every change below it (<see cref="TrustedRoot.Refused"/>).
    /// </returns>
    [SuppressMessage("Reliability", "CA2000", Justification = "Kept in a list that Run disposes once it's done")]
    private TrustedRoot? UseRoot(string dir)
    {
        if (_replacedRoots.Contains(dir))
            return null;
        if (_roots.Find(root => root.Path == dir) is { } open)
            return open;
        if (_pins is null || !_pins.TryGetValue(dir, out var pin))
        {
            var named = TrustedRoot.AsNamed(dir);
            _roots.Add(named);
            return named;
        }
        // A symlink put in its place that leads to the pinned directory itself, moved, is taken: changes made from the
        // root land in that directory.
        var handle = Native.OpenDirectoryToSearch(dir);
        // A check of the working tree alone opens a pinned directory the agent shut, which macOS won't open to search
        // and Linux opens (O_PATH) but can't enter; a docker session's check keeps its files for a retry instead, with
        // the way out it prints.
        if (_treeOnly && _mayChangeModes && (handle is null || !Native.CanEnter(dir)) && TryOpenShutRoot(dir, pin))
            handle ??= Native.OpenDirectoryToSearch(dir);
        if (handle is not null)
            _rootHandles.Add(handle);
        if (handle is null || Native.StatOpenFile(handle) is not { IsDirectory: true } status
            || !pin.IsSameRoot(status))
        {
            _replacedRoots.Add(dir);
            _roots.Add(TrustedRoot.Refused(dir));
            return null;
        }
        var held = TrustedRoot.Held(dir, handle);
        _roots.Add(held);
        if (dir == _dir && PathChecks.IsLink(dir))
            _projectThroughLink = true;
        return held;
    }

    /// <summary>
    /// Adds u+rx to the pinned directory <paramref name="dir"/>, which can't be searched, if it's this user's and
    /// still the directory <paramref name="pin"/> names, and records the change.
    /// </summary>
    /// <returns>Whether it changed the mode.</returns>
    /// <remarks>
    /// The agent can shut the project dir itself (chmod 000), which the user could open again and then run git in. The
    /// directory is reached from its parent without following a symlink there, and its mode is changed only if what's
    /// there is the pinned directory, by device, inode and birth time, and still is as the mode changes
    /// (<see cref="Native.ChangeModeIn"/>), so a directory swapped in at the path is never opened up. The parent is
    /// opened as named: whatever it leads to, only the pinned directory is changed.
    /// </remarks>
    private bool TryOpenShutRoot(string dir, PinnedDir pin)
    {
        if (Path.GetDirectoryName(dir) is not { } parentPath)
            return false;
        using var parent = Native.OpenDirectoryToSearch(parentPath);
        if (parent is null)
            return false;
        var name = Path.GetFileName(dir);
        var status = Native.StatIn(parent, name);
        if (status is not { IsDirectory: true, IsSymlink: false, Owner: { } owner, Permissions: { } was }
            || owner != Native.GetUid() || !pin.IsSameRoot(status.Value))
        {
            return false;
        }
        var now = was | UnixFileMode.UserRead | UnixFileMode.UserExecute;
        if (now == was)
            return false; // the mode isn't why it can't be opened
        try
        {
            Native.ChangeModeIn(parent, name, status.Value, now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        _changes.Add(new ModeChange(dir, was, now));
        return true;
    }

    /// <summary>
    /// Refuses to check <paramref name="dir"/>, the project dir or the git dir it started with, which isn't the
    /// directory the session pinned any more, or which pen can't open, noting that in Blocked.
    /// </summary>
    /// <remarks>
    /// One that isn't the pinned directory, whether it's gone or something else is at its path, is added to
    /// <see cref="_rootsReplaced"/>: the directory the agent could write is elsewhere now, if anywhere, so checking
    /// again here would never finish.
    /// </remarks>
    private PenException RefuseReplaced(string dir)
    {
        // The pinned directory, which pen just couldn't open (macOS opens it only with search permission), rather
        // than one in its place.
        if (_pins is not null && _pins.TryGetValue(dir, out var pin)
            && Native.Stat(dir, follow: true) is { } now && pin.IsSameRoot(now))
        {
            // Its mode kept any protected file in it from being put back, which the advice on the kept copies names.
            _changes.AddBlocked(dir);
            return new($"pen can't enter {Out.Field(dir)}. Once its permissions are fixed, git can run whatever " +
                "was planted there, until pen has checked it again");
        }
        _rootsReplaced.Add(dir);
        // The project's own git dirs, which the agent may have reached once it was moved, go unchecked with it.
        var advice = dir == _dir
            ? GitCheckWording.MovedProjectAdvice
            : "inspect its .git and any repos nested in it by hand before running git in it";
        if (!PathChecks.ExistsOrIsLink(dir))
        {
            return new($"{Out.Field(dir)} isn't there any more: it was moved or removed during the session (another " +
                "session's sandbox can do that to a directory inside its own project), so pen couldn't check it, and " +
                $"Git there, wherever it went, wasn't checked. If it was moved, find where it went, and {advice}");
        }
        return new($"{Out.Field(dir)} isn't the directory the session started with any more: it was moved or " +
            "replaced during the session (another session's sandbox can do that to a directory inside its own " +
            $"project), so pen changed nothing through it. Find where the directory went, and {advice}");
    }

    /// <summary>Puts the session's protected files back, recording what the restore does even if it stops.</summary>
    private void RestoreProtectedFiles(SessionDir session, string? commonGitDir)
        => _restoreDone = new ProtectedFileRestore(
            session, _dir, commonGitDir, RootFor, _changes, root => _rootsReplaced.Contains(root.Path)).Run();

    /// <summary>Finds the git dir whose prompt hazards are swept if the check stops.</summary>
    /// <returns>The git dir the session started with, or null if it started with none.</returns>
    private string? FindSweptGitDir(bool startedWithGit, string? commonGitDir)
    {
        if (!startedWithGit)
            return null;
        return commonGitDir ?? Path.Combine(_dir, ".git");
    }

    /// <summary>
    /// Checks the dir: a repo made during the session, the git dir's commondir and module repos, repos in the git dir
    /// where git keeps none, nested repos and symlinks into the git dir, then what a shell prompt would run and the
    /// paused operations.
    /// </summary>
    /// <remarks>
    /// <paramref name="commonGitDir"/> is the git dir the session started with, or null for dir/.git;
    /// <paramref name="modulesAtStart"/> is null to take the module repos there now; and <paramref name="atStart"/>,
    /// what the session saved at its start, is null when there's no such record.
    /// </remarks>
    private void Check(
        bool startedWithGit,
        string? commonGitDir,
        IReadOnlyCollection<string>? modulesAtStart,
        ProtectedManifest? atStart)
    {
        if (!Directory.Exists(_dir))
            return;
        // The agent could make a mount's root unenterable too. The user will fix the mode and then run git, so "host
        // git can't get in" doesn't excuse it.
        if (!Native.CanEnter(_dir))
        {
            throw new PenException($"pen can't enter {Out.Field(_dir)}. Once its permissions are " +
                "fixed, git can run whatever was planted there, until pen has checked it again");
        }

        var git = Path.Combine(_dir, ".git");
        HashSet<string> known = [];
        if (!startedWithGit)
        {
            QuarantineNewRepo(git);
        }
        else if (_lostGitDir is not null)
        {
            // Nothing in a git dir that isn't the one pinned is read: what's at its path now could be anyone's.
            git = commonGitDir ?? git;
        }
        else if (_treeOnly)
        {
            git = commonGitDir ?? git;
            known = [.. RepoScan.FindModuleRepos(git).Where(repo => !PathChecks.IsLink(repo))];
        }
        else
        {
            git = commonGitDir ?? git;
            known = CheckGitDir(git, modulesAtStart);
            QuarantineGitDirRepos(git, known);
        }

        var checkGitDir = startedWithGit && !_treeOnly && _lostGitDir is null;
        if (checkGitDir)
            CheckHooks(git);
        if (_scanTree)
            QuarantineNestedRepos(git, known);
        foreach (var clone in _keptClones)
            CheckKeptClone(clone, atStart);

        // Last, so what was just quarantined isn't looked through.
        if (checkGitDir)
        {
            SweepHazards(git, atStart);
            _paused.AddRange(PausedGit.Find(git));
        }
    }

    /// <summary>Checks the .git of a clone a docker session served, as the project's own is: its commondir, its module
    /// repos (a served clone had none), repos in it, its hooks, what a shell prompt would run and its paused
    /// operations.</summary>
    private void CheckKeptClone(string git, ProtectedManifest? atStart)
    {
        var known = CheckGitDir(git, modulesAtStart: []);
        QuarantineGitDirRepos(git, known);
        CheckHooks(git);
        SweepHazards(git, atStart);
        _paused.AddRange(PausedGit.Find(git));
    }

    /// <summary>
    /// Moves aside the hooks in <paramref name="gitDir"/> and its module repos that are new or changed since a docker
    /// session's start, when the session recorded them (<see cref="_hooksAtStart"/>): containers in dind can reach
    /// them past the git filter, through a non-recursive bind of the project.
    /// </summary>
    private void CheckHooks(string gitDir)
    {
        if (!_hooksAtStart.TryGetValue(gitDir, out var atStart))
            return;
        var now = CommonDirScan.TakeHooks(gitDir);
        foreach (var problem in now.Problems)
            _unreadHooks.Add($"{PathChecks.FormatPath(_dir, problem.Path)} {problem.Why}");
        foreach (var item in now.Items.Where(item => !atStart.Contains(CommonDirScan.Fingerprint(item))))
        {
            Quarantine(item.Path, item.Kind == CommonDirItemKind.Hook
                ? "a hook that wasn't there at the session's start, or has changed since, which containers in " +
                    "Docker-in-Docker could write past the git filter: git on this machine runs it"
                : "a symlink where git keeps hooks, which containers in Docker-in-Docker could make past the git " +
                    "filter: it points git at hooks in another directory", breakLayout: false);
        }
    }

    /// <summary>Checks a common dir outside the project that a docker session served
    /// (<see cref="CheckServedCommonDir"/>), noting in <see cref="_outsideRepos"/> what it leaves there, or that the
    /// check stopped.</summary>
    private void CheckOutsideRepo(CommonDirBaseline baseline)
    {
        List<string> findings = [];
        var movedBefore = _changes.Moved.Count;
        try
        {
            if (UseRoot(baseline.Dir) is null && PathChecks.ExistsOrIsLink(baseline.Dir))
            {
                findings.Add("isn't the directory the session started with any more: it was moved or replaced " +
                    "during the session, so pen couldn't check it, and changed nothing through it");
            }
            else
            {
                CheckServedCommonDir(baseline, findings);
            }
        }
        catch (Exception exception)
        {
            findings.Add($"pen couldn't finish checking it: {Out.Describe(exception)}");
        }
        foreach (var failed in _changes.Moved.Skip(movedBefore).OfType<Quarantined.Failed>())
        {
            _outsideFailedMoves.Add(failed);
            findings.Add($"{PathChecks.FormatPath(baseline.Dir, failed.From)} couldn't be moved out of git's way");
        }
        if (findings.Count > 0)
            _outsideRepos.Add(new(baseline.Dir, findings));
    }

    /// <summary>
    /// Checks a common dir outside the project that a docker session served, against what it held at the start: moves
    /// aside the hooks that are new or changed, what's never Git's own doing (a commondir that doesn't lead back) and
    /// what a shell prompt would run, and adds to <paramref name="findings"/> the settings that are new and what it
    /// couldn't look at.
    /// </summary>
    /// <remarks>
    /// Host Git and other sessions change the dir as the session runs, so nothing is put back as it was, and a setting
    /// Git writes in everyday use isn't looked at (<see cref="CommonDirScan.IsEveryday"/>). A setting can't be moved
    /// without the rest of its file, so it's reported, with what it couldn't look at, in a warning that says not to
    /// run git in the repo.
    /// </remarks>
    private void CheckServedCommonDir(CommonDirBaseline baseline, List<string> findings)
    {
        var dir = baseline.Dir;
        if (!Directory.Exists(dir))
        {
            findings.Add("isn't there any more or can't be reached, so pen couldn't check it");
            return;
        }
        var now = CommonDirScan.Take(dir, baseline.Home);
        foreach (var problem in now.Problems)
        {
            if (problem.Move)
                Quarantine(problem.Path, problem.Why, breakLayout: false);
            else
                findings.Add($"{PathChecks.FormatPath(dir, problem.Path)} {problem.Why}");
        }
        foreach (var item in now.Items.Where(item => !baseline.Fingerprints.Contains(CommonDirScan.Fingerprint(item))))
        {
            if (item.Kind == CommonDirItemKind.Hook)
            {
                Quarantine(item.Path, "a hook that wasn't there at the session's start, or has changed since, in the " +
                    "git dir of a repo outside the project that a privileged container in Docker-in-Docker could " +
                    "reach: git on this machine runs it. If you added or changed it yourself, put it back",
                    breakLayout: false);
            }
            else
            {
                findings.Add($"{PathChecks.FormatPath(dir, item.Path)} {item.What}");
            }
        }
        var scan = new PromptHazardScan(dir, tryMakeListable: null, atStart: null);
        try
        {
            scan.Run();
        }
        finally
        {
            foreach (var unreachable in scan.UnreachableDirs)
            {
                findings.Add($"{PathChecks.FormatPath(dir, unreachable)} can't be listed, so pen can't check " +
                    "what's in it");
            }
        }
        foreach (var hazard in scan.Hazards)
            MoveHazard(hazard);
    }

    /// <summary>Quarantines a .git made in a dir that the session started without one.</summary>
    private void QuarantineNewRepo(string git)
    {
        if (PathChecks.ExistsOrIsLink(git))
        {
            Quarantine(git, "a repo created during the session (git init): " +
                "its config and hooks were writable from the sandbox", breakLayout: true);
        }
    }

    /// <summary>Checks the git dir the session started with: that it can be read, its commondir and modules.</summary>
    /// <returns>The module repos left, whose checkouts in the tree are the project's own.</returns>
    private HashSet<string> CheckGitDir(string git, IReadOnlyCollection<string>? modulesAtStart)
    {
        // As with the dir itself, nothing under an unlistable git dir can be seen, and it's what git reads first.
        // Git and the shell prompt read through one they can search without listing it.
        if (Native.CanEnter(git) && !Native.CanList(git))
            _tryMakeListable?.Invoke(git);
        if (Directory.Exists(git) && !Native.CanList(git))
        {
            throw new PenException($"pen can't read {Out.Field(git)}. Once its permissions are " +
                "fixed, git can run whatever was planted there, until pen has checked it again");
        }

        var commondir = Path.Combine(git, "commondir");
        if (PathChecks.ExistsOrIsLink(commondir))
        {
            Quarantine(commondir, "a normal repo never has one: it makes " +
                "git read config and hooks from another directory", breakLayout: false);
        }

        return CheckModuleRepos(git, modulesAtStart);
    }

    /// <summary>
    /// Quarantines the repos nested in the tree that aren't the project's own, and removes the symlinks in it that
    /// lead into the git dir.
    /// </summary>
    /// <param name="git">
    /// The git dir the tree's own worktrees belong to, unless it isn't the one the session started with any more
    /// (<see cref="_lostGitDir"/>): then none are, so a worktree there can't vouch for a .git file in the tree.
    /// </param>
    /// <param name="known">The module repos whose checkouts in the tree are the project's own.</param>
    private void QuarantineNestedRepos(string git, HashSet<string> known) =>
        QuarantineFound(
            LeaveKept(RepoScan.ScanNested(_dir, git, known, _tryMakeListable, trustWorktrees: _lostGitDir is null)),
            repo => NestedRepoWording.DescribeQuarantined(repo.Kind),
            movedAside => LeaveKept(RepoScan.ScanNested(_dir, git, known, _tryMakeListable, from: movedAside,
                trustWorktrees: _lostGitDir is null)));

    /// <summary>
    /// Drops from <paramref name="scan"/> the nested repos that stay (<see cref="_chooseNested"/>), noting those
    /// that fail the check.
    /// </summary>
    private NestedScan LeaveKept(NestedScan scan)
    {
        List<NestedRepo> moved = [];
        foreach (var repo in scan.Repos)
        {
            switch (_chooseNested(repo))
            {
                case NestedChoice.Move:
                    moved.Add(repo);
                    break;
                case NestedChoice.Leave:
                    _leftNested.Add(repo);
                    break;
                case NestedChoice.Keep when _checkKeptClones && repo.Kind == NestedKind.GitDir
                    && !_keptClones.Contains(repo.Path, StringComparer.Ordinal):
                    _keptClones.Add(repo.Path);
                    break;
            }
        }
        return scan with { Repos = moved };
    }

    /// <summary>
    /// Quarantines the repos anywhere in the git dir where git keeps none (<see cref="RepoScan.ScanGitDir"/>). The
    /// module repos kept in it (<paramref name="known"/>) are its own.
    /// </summary>
    private void QuarantineGitDirRepos(string git, HashSet<string> known) =>
        QuarantineFound(
            RepoScan.ScanGitDir(git, known, _tryMakeListable),
            NestedRepoWording.DescribeQuarantinedInGitDir,
            movedAside => RepoScan.ScanGitDir(git, known, _tryMakeListable, from: movedAside));

    /// <summary>
    /// Quarantines what a walk found and removes the symlinks it found, then walks each .git directory it moved
    /// aside with <paramref name="walkFrom"/>, and so on.
    /// </summary>
    /// <remarks>
    /// A walk doesn't enter a .git directory, whose contents are that repo's. Once it's moved aside, with its HEAD,
    /// what's inside is reachable all the same (by a symlink to its new, predictable name, or one in it), so it's
    /// walked before the check ends: each round is inside the last one's, so it ends.
    /// </remarks>
    private void QuarantineFound(NestedScan scan, Func<NestedRepo, string> describe,
        Func<List<string>, NestedScan> walkFrom)
    {
        while (true)
        {
            _unlistable.AddRange(scan.UnlistableDirs);
            _badNames.AddRange(scan.BadNames);
            var movedAside = new List<string>();
            foreach (var repo in scan.Repos)
            {
                var isDir = repo.Kind == NestedKind.GitDir;
                var moved = MoveFound(repo.Path, describe(repo), breakLayout: isDir);
                _changes.Add(moved);
                if (isDir && moved is Quarantined.Moved { To: var to })
                    movedAside.Add(to);
            }
            foreach (var link in scan.GitDirLinks)
            {
                RemoveLink(link, "a symlink into the git dir, or one that would lead there once a directory it " +
                    "names is made: git run through it would use whatever repo the sandbox put there, and renamed " +
                    "it would lead there still, so it's removed (a symlink holds no data)");
            }
            foreach (var link in scan.UntracedLinks)
            {
                RemoveLink(link, "a symlink pen can't trace (a directory on the way can't be searched, or its " +
                    "target can't be read or isn't valid UTF-8), so it may lead into the git dir, where git run " +
                    "through it would use whatever repo the sandbox put there: it's removed (a symlink holds no data)");
            }
            if (movedAside.Count == 0)
                return;
            scan = walkFrom(movedAside);
        }
    }

    /// <summary>
    /// Renames a repo a walk found aside; at a session's end, adding u+rwx to the directory holding it first if that's
    /// what stops it, as the watcher does.
    /// </summary>
    /// <returns>The rename made, or why it couldn't be.</returns>
    private Quarantined MoveFound(string path, string why, bool breakLayout)
    {
        var attempt = MoveAside(path, why, breakLayout);
        if (attempt is Quarantined.Failed && _mayChangeModes
            && MakeListableRecording(Paths.GetParent(path), write: true))
        {
            attempt = MoveAside(path, why, breakLayout);
        }
        return attempt;
    }

    /// <summary>
    /// Renames <paramref name="path"/> aside (<see cref="GitQuarantine.Move"/>); at a session's end, where the rename
    /// is denied, removing the deny delete ACL entry Docker Desktop for Mac leaves from it first and trying again, and
    /// recording that (AclRemovals).
    /// </summary>
    /// <returns>The rename made, or why it couldn't be.</returns>
    /// <remarks>
    /// Docker Desktop puts the entry on the host directory under a bind or volume mount and keeps it after the
    /// container is gone; Pen's sessions mount none over a served git dir, but an older Pen's did. The check runs at a
    /// session's end only once its containers are gone, so the agent can't race the removal. Only that exact entry
    /// goes (<see cref="Native.RemoveOwnDenyDeleteIn"/>), and only from a directory reached without following a
    /// symlink, through the directory that holds it.
    /// </remarks>
    private Quarantined MoveAside(string path, string why, bool breakLayout) =>
        GitQuarantine.Move(RootFor(path), path, why, breakLayout,
            _mayChangeModes ? (parent, name) => _changes.TryRemoveDenyDeleteRecording(parent, name, path) : null);

    /// <summary>
    /// Removes the symlink <paramref name="link"/> and records it, adding u+w to the directory holding it first if
    /// that's what stops it and this run may, or records that it couldn't.
    /// </summary>
    private void RemoveLink(string link, string why)
    {
        var attempt = GitQuarantine.RemoveLink(RootFor(link), link, why);
        if (attempt is Quarantined.Failed && _mayChangeModes
            && MakeListableRecording(Paths.GetParent(link), write: true))
        {
            attempt = GitQuarantine.RemoveLink(RootFor(link), link, why);
        }
        _changes.Add(attempt);
    }

    /// <summary>
    /// Quarantines the submodule repos in <paramref name="gitDir"/> that weren't there at the start, any symlink
    /// where git keeps them, and a commondir in one that stays. Null <paramref name="modulesAtStart"/> keeps all.
    /// </summary>
    /// <returns>The repos left, whose checkouts in the tree are the project's own.</returns>
    /// <remarks>
    /// Repos nested in a quarantined one go with it. A directory there that can't be read is quarantined whether or
    /// not it was there at the start, since nothing vouches for what's in it now.
    /// </remarks>
    private HashSet<string> CheckModuleRepos(string gitDir, IReadOnlyCollection<string>? modulesAtStart)
    {
        var listed = modulesAtStart is null ? null : new HashSet<string>(modulesAtStart, StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        var gone = new List<string>();
        var scan = ScanModules(gitDir);
        _badNames.AddRange(scan.BadNames);
        foreach (var repo in scan.Repos)
        {
            if (gone.Any(quarantined => PathChecks.IsInside(quarantined, repo)))
                continue;
            if (TryQuarantineModuleRepo(repo, listed))
            {
                gone.Add(repo);
                continue;
            }
            QuarantineCommondir(repo);
            // The repo is the project's own only with no commondir left.
            if (!PathChecks.ExistsOrIsLink(Path.Combine(repo, "commondir")))
                known.Add(repo);
        }
        foreach (var unreadable in scan.UnreadableDirs)
        {
            if (gone.Any(quarantined => PathChecks.IsInside(quarantined, unreadable)))
                continue;
            const string why = "a directory where git keeps submodule repos that can't be read, " +
                "so pen can't check it: inspect its contents before you fix its permissions";
            if (!TryRenameMakingWritable(unreadable, why, breakLayout: true))
                Quarantine(unreadable, why, breakLayout: true);
        }
        return known;
    }

    /// <summary>
    /// Scans the module repos in <paramref name="gitDir"/>, first making listable the worktrees dirs it can.
    /// </summary>
    /// <remarks>
    /// A worktrees dir is made listable if it can be (session end only), since what's in it can be checked by name,
    /// and moving it breaks every worktree of the repo.
    /// </remarks>
    private ModuleScan ScanModules(string gitDir)
    {
        var scan = RepoScan.ScanModules(gitDir);
        // Each can only be made listable once, so this ends.
        while (_tryMakeListable is { } tryMakeListable
            && scan.UnreadableDirs.Any(dir => Path.GetFileName(dir) == "worktrees" && tryMakeListable(dir)))
        {
            scan = RepoScan.ScanModules(gitDir);
        }
        return scan;
    }

    /// <summary>
    /// Quarantines a module repo that's a symlink or the session didn't list at its start
    /// (<see cref="ModuleBaseline"/>). Null <paramref name="listed"/> keeps all.
    /// </summary>
    /// <returns>Whether it's one of those, so it's gone (or named as couldn't be moved).</returns>
    private bool TryQuarantineModuleRepo(string repo, HashSet<string>? listed)
    {
        if (PathChecks.IsLink(repo))
        {
            Quarantine(repo, "a symlink where git keeps a submodule's repo: " +
                "it points git at config and hooks in another directory", breakLayout: false);
            return true;
        }
        if (listed is not null && !listed.Contains(repo))
        {
            Quarantine(repo, "a submodule repo that wasn't there at the session's start, or that another " +
                "session could have made: its config and hooks were writable from the sandbox", breakLayout: true);
            return true;
        }
        return false;
    }

    /// <summary>Quarantines a commondir in a module repo that stays.</summary>
    private void QuarantineCommondir(string repo)
    {
        var commondir = Path.Combine(repo, "commondir");
        if (PathChecks.ExistsOrIsLink(commondir))
        {
            Quarantine(commondir, "a submodule's repo never has one: it " +
                "makes git read config and hooks from another directory", breakLayout: false);
        }
    }

    /// <summary>
    /// Quarantines what a shell prompt would run in the git dir <paramref name="git"/>. <paramref name="atStart"/>,
    /// what the session saved at its start, is null when there's no such record.
    /// </summary>
    /// <remarks>
    /// What the scan couldn't reach is kept even if it stops, as the directories in it can't be vouched for.
    /// </remarks>
    private void SweepHazards(string git, ProtectedManifest? atStart)
    {
        var scan = new PromptHazardScan(git, _tryMakeListable, atStart, _records);
        try
        {
            scan.Run();
        }
        finally
        {
            _unlistable.AddRange(scan.UnreachableDirs);
        }
        foreach (var hazard in scan.Hazards)
            MoveHazard(hazard);
    }

    /// <summary>
    /// Sweeps prompt hazards for a check that stopped early, if the session started with a git dir to sweep.
    /// </summary>
    /// <remarks>
    /// If the check stops early, what a shell prompt would run still has to go, since the prompt reads through a git
    /// dir Pen can't list and doesn't wait for the failure to be read: every known name is tried directly. If even
    /// that stops, the check's own failure stands and says not to run git, so the caller rethrows it.
    /// </remarks>
    private void SweepHazardsAfterStop(string? git, ProtectedManifest? atStart)
    {
        if (git is null)
            return;
        try
        {
            SweepHazards(git, atStart);
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or PenException)
        {
            // The check's own failure stands, and says not to run git.
        }
    }

    /// <summary>Gets what a shell prompt would run out of its way.</summary>
    /// <remarks>
    /// The prompt doesn't wait for the user to read a warning. Try to rename the file, then the state directory
    /// holding it. Session teardown can retry each move with more owner permissions. If neither moves, record
    /// the failure so Pen stops before running host git.
    /// </remarks>
    private void MoveHazard(PromptHazard hazard)
    {
        // Gone with a state directory that an earlier one in it took aside.
        if (!PathChecks.ExistsOrIsLink(hazard.Path))
            return;
        if (TryRenameMakingWritable(hazard.Path, hazard.Why, breakLayout: false))
            return;
        if (hazard.StateDir is not null && TryRenameMakingWritable(hazard.StateDir, hazard.Why, breakLayout: false))
            return;
        Quarantine(hazard.StateDir ?? hazard.Path, hazard.Why, breakLayout: false);
    }

    /// <summary>
    /// Renames <paramref name="path"/> aside. When this run may change modes, it retries after making the parent
    /// writable, then after making the directory itself writable if the filesystem requires it.
    /// </summary>
    /// <returns>Whether it moved. The caller decides what to do if the rename still fails.</returns>
    private bool TryRenameMakingWritable(string path, string why, bool breakLayout)
    {
        var attempt = MoveAside(path, why, breakLayout);
        if (attempt is Quarantined.Failed && _mayChangeModes)
        {
            if (MakeListableRecording(Paths.GetParent(path), write: true))
                attempt = MoveAside(path, why, breakLayout);

            // Some macOS filesystems require write permission on the directory even for a rename within its parent.
            if (attempt is Quarantined.Failed && Native.Stat(path, follow: false) is { IsDirectory: true }
                && FileModes.TryMakeListable(RootFor(path), path, write: true, out var change))
            {
                attempt = MoveAside(path, why, breakLayout);
                _changes.Add(attempt is Quarantined.Moved moved ? change with { Path = moved.To } : change);
            }
        }
        if (attempt is Quarantined.Failed)
            return false;
        _changes.Add(attempt);
        return true;
    }

    /// <summary>Renames <paramref name="path"/> aside and records it, or records that it couldn't.</summary>
    private void Quarantine(string path, string why, bool breakLayout) =>
        _changes.Add(MoveAside(path, why, breakLayout));

    private bool TryMakeListable(string path) => MakeListableRecording(path, write: false);

    /// <summary>Adds u+rx (and u+w with <paramref name="write"/>) to a directory and records it.</summary>
    /// <returns>Whether it changed the mode.</returns>
    private bool MakeListableRecording(string path, bool write) =>
        _changes.TryMakeListableRecording(RootFor(path), path, write);

    /// <summary>Picks the root <paramref name="path"/> is reached from without following a symlink.</summary>
    private TrustedRoot RootFor(string path) => GitQuarantine.RootFor(_roots, path);
}

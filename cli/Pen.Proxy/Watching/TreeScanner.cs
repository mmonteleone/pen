using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
using Pen.Shared.Control;

namespace Pen.Proxy.Watching;

/// <summary>Finds the <c>.git</c> entries in a working tree and moves aside each one <see cref="TreeRules"/> doesn't
/// keep, publishing <see cref="GitMovedAside"/> for each, and breaks the git dir layout of any directory that has
/// one, by renaming its <c>HEAD</c>.</summary>
/// <remarks>
/// <para>Git takes a directory holding <c>HEAD</c> with <c>objects</c> and <c>refs</c>, or with a <c>commondir</c>,
/// for a git dir, and Git run below it uses that repo's config. Session start refuses one in the project, outside the
/// git dirs, so each one found is the agent's or new: whenever a directory is listed, or one of those names appears in
/// it, its <c>HEAD</c> is renamed aside if it has that layout.</para>
/// <para>The agent can change the tree while this runs, so each entry is reached from a descriptor of the tree's root,
/// one name at a time and never through a symlink (<see cref="Walk"/>): a directory swapped for a symlink ends the walk
/// rather than leading outside the tree or into the git dir. A scan opens each directory from its parent's
/// descriptor, so what it costs grows with the directories it lists, not with their depth. Names are the bytes the
/// file system holds (<see cref="TreePaths"/>), whether they're UTF-8 or not, and a directory is listed through its
/// descriptor.</para>
/// <para>It runs as the tree's owner, as the agent may. A directory its owner can search but not list could hide a
/// repository host Git still finds, and one its owner can't search can be made searchable at any moment, with no
/// notification of what's in it, so each directory it looks in gets owner read and search permission where it lacks
/// them, and one it must move a <c>.git</c> out of gets owner write permission too. It keeps the permissions it gives:
/// the agent, as the same user, could give them too. No mode is ever changed by name through a symlink.</para>
/// <para>It tells the running watch (<see cref="Watch"/>) of each directory it enters, before it lists it, so what's
/// made there once it's listed is reported.</para>
/// <para>What one look can't settle it looks at again on the clock: a <c>.git</c> it couldn't move, and a directory it
/// couldn't open or watch, each <see cref="RetryInterval"/>; and a <c>.git</c> file it keeps or that waits, as often,
/// in case it was written without a notification naming it (through another name, or a mapping). A <c>.git</c> file
/// with another name is moved at once. While a <c>.git</c> it couldn't move is still there, it tells the watcher, which
/// isn't ready meanwhile, so Pen pauses the agent (<see cref="WatcherHeartbeat.NotMovedAside"/>). What's due is looked
/// at in one round, in path order through one walk, a step at a time (<see cref="RecheckDue"/>): a step ends once a
/// notification waits or after <see cref="StepBudget"/>, and the next goes on where it ended, so the watcher handles
/// notifications first.</para>
/// <para>It remembers when each scan of a new entry or of the whole tree that finished in full started, each from a
/// walk of its own, so the watcher can skip a new entry's notice one of them has answered (<see cref="FinishedScans"/>,
/// <see cref="AlreadyScanned"/>). A round's scans, whose walk may hold directories opened before they started, don't
/// count.</para>
/// <para>Every <see cref="TicksPerCheckpoint"/> opens or entries, whatever it's doing, it tells the watcher how far
/// behind its clock it is, and learns whether a notification waits.</para>
/// <para>Running out of descriptors (<see cref="TooManyOpenFilesException"/>) ends what it's doing, for the caller to
/// scan the whole tree once it has some again.</para>
/// <para>Not thread-safe: the watcher calls it from one loop.</para>
/// </remarks>
internal sealed partial class TreeScanner : IDisposable
{
    /// <summary>How long a <c>.git</c> it couldn't move or a directory it couldn't open waits for the next try, and a
    /// <c>.git</c> file it keeps or that waits for its next check.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How long one step of a round of looking again runs before it lets the watcher check its other work.
    /// </summary>
    public static readonly TimeSpan StepBudget = TimeSpan.FromMilliseconds(50);

    /// <summary>How many opens or entries go between two calls to the checkpoint.</summary>
    private const int TicksPerCheckpoint = 32;

    /// <summary>How many names a move tries before it waits for its next try: another can have a random name only by
    /// chance.</summary>
    private const int MaxQuarantineAttempts = 8;

    /// <summary>How many paths each list of things to look at again is meant to hold. Past it, the whole tree is
    /// scanned instead of retrying each path; but a <c>.git</c> file kept or waiting is still kept and checked again,
    /// since moving the user's own aside for want of room is the harm, and one not checked again could be rewritten
    /// unseen. The watcher reports itself not ready meanwhile (<see cref="WatcherHeartbeat"/>), so Pen pauses the
    /// agent, whose <c>.git</c> files could grow those lists without bound.</summary>
    public const int MaxTracked = WatcherDetails.MaxTracked;

    private const UnixFileMode OwnerReadSearch = UnixFileMode.UserRead | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerWriteSearch = UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TreeRules _rules;
    private readonly EventPublisher _events;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    /// <summary>The name of a git dir's <c>HEAD</c>, and the name <see cref="BreakLayout"/> gives it.</summary>
    private static readonly byte[] Head = "HEAD"u8.ToArray(), HeadAside = "HEAD.pen-quarantine"u8.ToArray();

    private readonly QuarantineNames _names;
    private readonly Func<TimeSpan, bool> _checkpoint;
    private readonly Action<bool>? _tooManyGitFiles;
    private readonly Action<(string Path, string Reason)?>? _notMovedAside;
    private readonly SafeFileHandle _root;
    private readonly FileId? _gitDir;
    private readonly TimeSpan _patience;

    // The .git files that are empty or point under the git dir's modules/ or worktrees/ at a directory that isn't
    // there yet, with when that was first seen and what was last read.
    private readonly Dictionary<byte[], (long Since, GitFileRead Read)> _waiting = new(TreePaths.Comparer);

    // What pins each kept .git directory (a nested clone's, which the git filter serves), by the directory it's in:
    // one there is kept, by whichever spelling, only while it's that directory.
    private readonly Dictionary<byte[], RootPin> _keptByDirectory = new(TreePaths.Comparer);

    // The .git files kept for pointing at a directory under modules/ or worktrees/, with what was read.
    private readonly Dictionary<byte[], GitFileRead> _keptFiles = new(TreePaths.Comparer);

    // What pins each common dir outside the tree that a linked worktree host Git adds may lead to, by its path: a
    // .git file leading there is kept only while it's the directory pen-mount mounted the filter over.
    private readonly Dictionary<string, RootPin> _commonDirs = new(StringComparer.Ordinal);

    // What each .git file is read into, one at a time.
    private readonly byte[] _content = new byte[TreeRules.MaxGitFileBytes + 1];

    // The .git entries that couldn't be moved and the directories that couldn't be opened, to try again.
    private readonly Dictionary<byte[], Retry> _retries = new(TreePaths.Comparer);

    // The .git entries that couldn't be moved aside and haven't been since, with why: each one is also in _retries,
    // which bounds them (see MaxTracked) and looks at each again, and nothing else.
    private readonly Dictionary<byte[], string> _notMoved = new(TreePaths.Comparer);

    // One that couldn't be moved when _retries had no room for it, with why, until a scan of the whole tree finds
    // none it has no room for: that scan looks at it again.
    private (byte[] Path, string Reason)? _notMovedUntracked;

    // The one last named to the watcher, while it's outstanding.
    private byte[]? _notMovedNamed;
    private string? _notMovedNamedReason;

    // The directories whose git dir layout couldn't be broken, scanned again until it is, so that's published once.
    private readonly HashSet<byte[]> _unbroken = new(TreePaths.Comparer);

    // The scans that finished in full, which answer the new entries' notices queued before they started.
    private readonly FinishedScans _finished = new();

    // How many times a scan left something unseen: noted to look at again (RetryLater), or dropped as out of its
    // reach (ReturnToParent). A scan during which it rose didn't finish in full.
    private long _leftUnseen;

    private long _retriedAt;
    private long _filesCheckedAt;
    private bool _scanAllDue;

    // Whether more .git files are kept or waiting than MaxTracked, as last told.
    private bool _tooMany;

    // The round of looking again under way, or null.
    private Round? _round;

    // Within a step of a round: when it started, whether it has done anything yet, and whether the last checkpoint
    // found a notice waiting.
    private bool _inStep;
    private long _stepStarted;
    private bool _progressed;
    private bool _noticeWaiting;
    private int _ticks;

    /// <summary>Opens the tree's root.</summary>
    /// <param name="rules">The tree and what it keeps.</param>
    /// <param name="gitFilePatience">How long a <c>.git</c> file may be empty, or point under the git dir's
    /// <c>modules/</c> or <c>worktrees/</c> at a directory that isn't there, before it's moved: host Git writes a
    /// submodule's before making the directory.</param>
    /// <param name="names">The names moved entries get.</param>
    /// <param name="events">Where each move is published.</param>
    /// <param name="time">The clock for the patience and retries, and that events are stamped with.</param>
    /// <param name="logger">Where moves, failures and permission changes are logged.</param>
    /// <param name="checkpoint">Called every <see cref="TicksPerCheckpoint"/> opens or entries with
    /// <see cref="Overdue"/>; returns whether a notice waits, which ends a step of a round.</param>
    /// <param name="kept">What pins each <c>.git</c> directory kept, by its path relative to the tree (one of the
    /// rules' kept entries): one is kept only while it's that directory.</param>
    /// <param name="commonDirs">What pins each of the rules' common dirs outside the tree, by its path: a linked
    /// worktree's <c>.git</c> file host Git adds is kept only while the common dir it leads to is that directory.
    /// </param>
    /// <param name="tooManyGitFiles">Told each time more <c>.git</c> files come to be kept or waiting than
    /// <see cref="MaxTracked"/>, and each time no longer.</param>
    /// <param name="notMovedAside">Told, each time that changes, of a <c>.git</c> that couldn't be moved aside and
    /// hasn't been since (its path relative to the tree, and why), or that none is outstanding any more.</param>
    /// <exception cref="IOException">The tree's root isn't a directory or can't be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The tree's root can't be read.</exception>
    public TreeScanner(
        TreeRules rules,
        TimeSpan gitFilePatience,
        QuarantineNames names,
        EventPublisher events,
        TimeProvider time,
        ILogger logger,
        Func<TimeSpan, bool> checkpoint,
        IReadOnlyDictionary<string, RootPin>? kept = null,
        IReadOnlyDictionary<string, RootPin>? commonDirs = null,
        Action<bool>? tooManyGitFiles = null,
        Action<(string Path, string Reason)?>? notMovedAside = null)
    {
        _rules = rules;
        foreach (var (path, pin) in commonDirs ?? new Dictionary<string, RootPin>())
            _commonDirs[path] = pin;
        foreach (var (path, keptId) in kept ?? new Dictionary<string, RootPin>())
        {
            var slash = path.LastIndexOf('/');
            _keptByDirectory[TreePaths.FromText(slash < 0 ? "" : path[..slash])] = keptId;
        }
        _patience = gitFilePatience;
        _names = names;
        _events = events;
        _time = time;
        _logger = logger;
        _checkpoint = checkpoint;
        _tooManyGitFiles = tooManyGitFiles;
        _notMovedAside = notMovedAside;
        _root = Native.OpenDirectoryNoFollow(rules.Tree)
            ?? throw new IOException($"{rules.Tree} isn't a directory");
        // On a file system that ignores case, a notification can name the git dir by another spelling. A .git file
        // is kept only while the git dir by its path is still this one.
        if (rules.GitDir is { } gitDir && Native.TryGetFileId(gitDir, out var id))
            _gitDir = id;
    }

    /// <summary>What to do again with a path that couldn't be settled.</summary>
    private enum Retry
    {
        /// <summary>Check the <c>.git</c> there.</summary>
        Check,

        /// <summary>Scan the directory there.</summary>
        Scan,
    }

    /// <summary>What a <c>.git</c> file holds.</summary>
    private enum GitFile
    {
        /// <summary>Nothing is there any more.</summary>
        Gone,

        /// <summary>It points at a directory under the git dir's <c>modules/</c> or <c>worktrees/</c>.</summary>
        Kept,

        /// <summary>It's empty, or points under the git dir's <c>modules/</c> or <c>worktrees/</c> where nothing is
        /// yet: Git refuses it for now.</summary>
        Waiting,

        /// <summary>Anything else, or what can't be read.</summary>
        Other,
    }

    /// <summary>What's looked at again on the clock, each with its own interval.</summary>
    [Flags]
    private enum Due
    {
        None = 0,

        /// <summary>The retries, and a scan of the whole tree when a list overflowed.</summary>
        Retries = 1,

        /// <summary>The <c>.git</c> files kept or waiting.</summary>
        Files = 2,
    }

    /// <summary>What a round does with a path, in the order it does them for one path.</summary>
    private enum RoundWork
    {
        /// <summary>Check a waiting <c>.git</c> file whose patience ran out.</summary>
        Check,

        /// <summary>Try again what couldn't be settled.</summary>
        Retry,

        /// <summary>Check a <c>.git</c> file kept or waiting, in case it changed with no notification.</summary>
        Recheck,

        /// <summary>Scan the whole tree.</summary>
        ScanAll,
    }

    /// <summary>Gets or sets the running watch, told of each directory entered, or null when none runs.</summary>
    /// <remarks>Setting it drops the round under way, whose walk knows the directories by the watch before; the next
    /// starts again from what's due.</remarks>
    public ITreeWatch? Watch
    {
        get;
        set
        {
            field = value;
            _round?.Dispose();
            _round = null;
        }
    }

    public void Dispose()
    {
        _round?.Dispose();
        _root.Dispose();
    }

    /// <summary>What a <c>.git</c> file held when it was read: its length and hash rather than its content, so each
    /// one tracked holds the same few bytes however many there are (see <see cref="MaxTracked"/>).</summary>
    /// <param name="Stat">Its stat before it was read.</param>
    /// <param name="Length">How many bytes it held, up to one more than a <c>.git</c> file kept may hold.</param>
    /// <param name="Hash">The SHA-256 of those bytes.</param>
    internal readonly record struct GitFileRead(FileStat Stat, int Length, ContentHash Hash)
    {
        /// <summary>Reads what <paramref name="content"/>, a file read with stat <paramref name="stat"/>,
        /// held.</summary>
        public static GitFileRead Of(FileStat stat, ReadOnlySpan<byte> content)
        {
            var hash = default(ContentHash);
            SHA256.HashData(content, hash);
            return new(stat, content.Length, hash);
        }

        /// <summary>Tells whether <paramref name="content"/> is what was read.</summary>
        public bool Holds(ReadOnlySpan<byte> content)
        {
            if (content.Length != Length)
                return false;
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(content, hash);
            var expected = Hash;
            return hash.SequenceEqual(expected);
        }
    }

    /// <summary>A SHA-256, held inline.</summary>
    [InlineArray(SHA256.HashSizeInBytes)]
    internal struct ContentHash
    {
        private byte _first;
    }

    /// <summary>One thing a round does.</summary>
    /// <param name="Work">What it does.</param>
    /// <param name="Path">Where, relative to the tree.</param>
    private readonly record struct RoundItem(RoundWork Work, byte[] Path)
    {
        /// <summary>Orders items by their paths a name at a time, so a walk through them climbs and opens each
        /// directory once, then by what they do.</summary>
        public static int Compare(RoundItem x, RoundItem y)
        {
            var shared = x.Path.AsSpan().CommonPrefixLength(y.Path);
            if (shared < x.Path.Length && shared < y.Path.Length)
                return Rank(x.Path[shared]) - Rank(y.Path[shared]);
            var byLength = x.Path.Length - y.Path.Length;
            return byLength != 0 ? byLength : x.Work - y.Work;

            // '/' ends a name, so it comes before any byte a name may hold.
            static int Rank(byte value) => value == (byte)'/' ? -1 : value;
        }
    }

    /// <summary>Gets how long until something is due to be looked at again.</summary>
    /// <returns>The time, zero when something is due now or a round is under way, or null when nothing is waiting to
    /// be.</returns>
    public TimeSpan? UntilRecheck()
    {
        if (_round is not null)
            return TimeSpan.Zero;
        TimeSpan? next = null;
        if (_waiting.Count > 0)
            next = Earliest(next, _patience - _time.GetElapsedTime(_waiting.Values.Min(waiting => waiting.Since)));
        if (_retries.Count > 0 || _scanAllDue)
            next = Earliest(next, RetryInterval - _time.GetElapsedTime(_retriedAt));
        if (_keptFiles.Count > 0 || _waiting.Count > 0)
            next = Earliest(next, RetryInterval - _time.GetElapsedTime(_filesCheckedAt));
        return next;

        static TimeSpan Earliest(TimeSpan? earliest, TimeSpan left)
        {
            var due = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            return earliest is { } other && other < due ? other : due;
        }
    }

    /// <summary>Gets how long past its time the latest look again on the clock is: the round under way, or what's due
    /// and not yet in a round.</summary>
    /// <returns>The time, or zero when nothing is late.</returns>
    public TimeSpan Overdue()
    {
        var overdue = TimeSpan.Zero;
        if (_round is { } round)
            overdue = round.LateBy + _time.GetElapsedTime(round.Started);
        if (_retries.Count > 0 || _scanAllDue)
            overdue = Later(overdue, _time.GetElapsedTime(_retriedAt) - RetryInterval);
        if (_keptFiles.Count > 0 || _waiting.Count > 0)
            overdue = Later(overdue, _time.GetElapsedTime(_filesCheckedAt) - RetryInterval);
        return overdue;

        static TimeSpan Later(TimeSpan latest, TimeSpan late) => late > latest ? late : latest;
    }

    /// <summary>Takes a step of looking again at what's due, starting a round when none is under way: each
    /// <c>.git</c> file whose patience has run out (kept if it's kept now, moved if not), each retry, and each
    /// <c>.git</c> file kept or waiting.</summary>
    /// <remarks>The step ends when the round is done, or once it has done something and a notice waits or
    /// <see cref="StepBudget"/> has passed; the next step goes on where it ended.</remarks>
    /// <param name="cancellationToken">Ends the step, with <see cref="OperationCanceledException"/>.</param>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors; the round is dropped, to start
    /// again.</exception>
    public void RecheckDue(CancellationToken cancellationToken)
    {
        var round = _round ??= StartRound();
        _inStep = true;
        _progressed = false;
        _noticeWaiting = false;
        _stepStarted = _time.GetTimestamp();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (round.Scan is { } scan)
                {
                    if (!RunScan(scan, round.Walk, cancellationToken))
                        return;
                    round.Scan = null;
                    continue;
                }
                if (YieldDue())
                    return;
                if (round.Next == round.Items.Count)
                {
                    FinishRound(round);
                    return;
                }
                Run(round, round.Items[round.Next++]);
                _progressed = true;
            }
        }
        catch
        {
            // What the round left half done is looked at again in the next one.
            _round = null;
            round.Dispose();
            throw;
        }
        finally
        {
            _inStep = false;
        }
    }

    /// <summary>Scans the whole tree, telling the running watch of the scan (<see cref="ITreeWatch.FullScanStarting"/>
    /// and, once it's done, <see cref="ITreeWatch.FullScanFinished"/>).</summary>
    /// <param name="cancellationToken">Ends the scan, with <see cref="OperationCanceledException"/>.</param>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    public void ScanAll(CancellationToken cancellationToken)
    {
        _scanAllDue = false;
        Watch?.FullScanStarting();
        var started = _time.GetTimestamp();
        var leftUnseen = _leftUnseen;
        using (var walk = new Walk(this))
            Scan(walk, [], cancellationToken);
        if (_leftUnseen == leftUnseen)
            _finished.Add([], started);
        Watch?.FullScanFinished();
    }

    /// <summary>Does what <paramref name="notice"/> asks.</summary>
    /// <param name="notice">The notice.</param>
    /// <param name="cancellationToken">Ends a scan, with <see cref="OperationCanceledException"/>.</param>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    public void Handle(TreeNotice notice, CancellationToken cancellationToken)
    {
        // Before the walk opens anything (see FinishedScans).
        var started = _time.GetTimestamp();
        var leftUnseen = _leftUnseen;
        using var walk = new Walk(this);
        if (notice.Kind is TreeNoticeKind.Entry)
        {
            var (directory, name) = TreePaths.Split(notice.Path);
            if (TreePaths.IsGitDirLayoutName(name))
                BreakLayoutIn(walk, directory);
            ScanIfDirectory(walk, notice.Path, cancellationToken);
            if (_leftUnseen == leftUnseen)
                _finished.Add(notice.Path, started);
        }
        else
        {
            Check(walk, notice.Path);
        }
    }

    /// <summary>Tells whether a scan that finished in full has already done what <paramref name="notice"/> asks, so
    /// the watcher can skip it: it's a new entry's, and a scan at its path or a directory it's in started after it was
    /// queued (<see cref="FinishedScans"/>).</summary>
    public bool AlreadyScanned(TreeNotice notice) =>
        notice.Kind is TreeNoticeKind.Entry && _finished.Answers(notice.Path, notice.Queued);

    /// <summary>Forgets the scans that finished, as when no notice waits for them to answer. A notice they would
    /// have answered after all (stamped before one started, but queued after the queue was found empty) is handled
    /// rather than skipped.</summary>
    public void ForgetFinishedScans() => _finished.Clear();

    /// <summary>Breaks the git dir layout of the directory <paramref name="directory"/>, if it has one.</summary>
    private void BreakLayoutIn(Walk walk, byte[] directory)
    {
        if (!walk.TryMoveTo(directory, out var denied))
        {
            if (denied)
                RetryLater(directory, Retry.Scan);
            return;
        }
        Grant(walk.Current, directory, UnixFileMode.UserExecute);
        BreakBareLayout(walk.Current, directory);
    }

    /// <summary>Starts a round of what's due, in path order.</summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "The round owns the walk and disposes it")]
    private Round StartRound()
    {
        var lateBy = Overdue();
        List<RoundItem> items = [];
        var included = Due.None;
        foreach (var (relative, waiting) in _waiting)
        {
            if (_time.GetElapsedTime(waiting.Since) >= _patience)
                items.Add(new(RoundWork.Check, relative));
        }
        if ((_retries.Count > 0 || _scanAllDue) && _time.GetElapsedTime(_retriedAt) >= RetryInterval)
        {
            included |= Due.Retries;
            if (_scanAllDue)
            {
                _scanAllDue = false;
                items.Add(new(RoundWork.ScanAll, []));
            }
            foreach (var relative in _retries.Keys)
                items.Add(new(RoundWork.Retry, relative));
        }
        if ((_keptFiles.Count > 0 || _waiting.Count > 0) && _time.GetElapsedTime(_filesCheckedAt) >= RetryInterval)
        {
            included |= Due.Files;
            foreach (var relative in _keptFiles.Keys)
                items.Add(new(RoundWork.Recheck, relative));
            foreach (var relative in _waiting.Keys)
                items.Add(new(RoundWork.Recheck, relative));
        }
        items.Sort(RoundItem.Compare);
        return new Round(new Walk(this), items, included, _time.GetTimestamp(), lateBy);
    }

    /// <summary>Ends <paramref name="round"/>, starting the clock again for what it looked at.</summary>
    private void FinishRound(Round round)
    {
        var now = _time.GetTimestamp();
        if ((round.Included & Due.Retries) != 0)
            _retriedAt = now;
        if ((round.Included & Due.Files) != 0)
            _filesCheckedAt = now;
        _round = null;
        round.Dispose();
    }

    /// <summary>Does <paramref name="item"/>, if what it's for is still there to do: a notice may have settled it
    /// since the round started.</summary>
    private void Run(Round round, RoundItem item)
    {
        switch (item.Work)
        {
            case RoundWork.Check
                when _waiting.TryGetValue(item.Path, out var waiting)
                    && _time.GetElapsedTime(waiting.Since) >= _patience:
                Check(round.Walk, item.Path);
                break;
            case RoundWork.Retry when _retries.TryGetValue(item.Path, out var retry):
                if (retry is Retry.Scan)
                    round.Scan = new ScanState(item.Path);
                else
                    Check(round.Walk, item.Path);
                break;
            case RoundWork.Recheck when _keptFiles.TryGetValue(item.Path, out var read):
                RecheckFile(round.Walk, item.Path, read);
                break;
            case RoundWork.Recheck when _waiting.TryGetValue(item.Path, out var waiting):
                RecheckFile(round.Walk, item.Path, waiting.Read);
                break;
            case RoundWork.ScanAll:
                round.Scan = new ScanState([]);
                break;
        }
    }

    /// <summary>Scans <paramref name="relative"/> if it's a directory.</summary>
    private void ScanIfDirectory(Walk walk, byte[] relative, CancellationToken cancellationToken)
    {
        var (directory, name) = TreePaths.Split(relative);
        if (!walk.TryMoveTo(directory, out var denied))
        {
            if (denied)
                RetryLater(relative, Retry.Scan);
            return;
        }
        Grant(walk.Current, directory, UnixFileMode.UserExecute);
        if (Native.TryStatAt(walk.Current, name, out var entry) && entry.Type is not FileHandleType.Directory)
            return;
        Scan(walk, relative, cancellationToken);
    }

    /// <summary>Checks the <c>.git</c> at <paramref name="relative"/>, moving it aside unless it's kept.</summary>
    private void Check(Walk walk, byte[] relative)
    {
        var (directory, name) = TreePaths.Split(relative);
        if (!walk.TryMoveTo(directory, out var denied))
        {
            _waiting.Remove(relative);
            _keptFiles.Remove(relative);
            TellTracked();
            if (denied)
                NotMovedAside(relative, "its directory couldn't be opened");
            else
                Settle(relative);
            return;
        }
        Grant(walk.Current, directory, UnixFileMode.UserExecute);
        CheckEntry(walk.Current, directory, name);
    }

    /// <summary>Finds every <c>.git</c> in and under the directory <paramref name="relative"/>, but not in a
    /// <c>.git</c> or through a symlink, and checks each.</summary>
    private void Scan(Walk walk, byte[] relative, CancellationToken cancellationToken) =>
        RunScan(new ScanState(relative), walk, cancellationToken);

    /// <summary>Goes on with <paramref name="scan"/>, depth first, opening each directory from its parent's
    /// descriptor through <paramref name="walk"/>, which it leaves in the directory scanned.</summary>
    /// <returns>True once it's done; false when it stopped for the step to end (<see cref="YieldDue"/>), with
    /// <paramref name="walk"/> where the next call goes on.</returns>
    private bool RunScan(ScanState scan, Walk walk, CancellationToken cancellationToken)
    {
        if (!scan.Started)
        {
            scan.Started = true;
            if (!walk.TryMoveTo(scan.Start, out var denied))
            {
                if (denied)
                {
                    RetryLater(scan.Start, Retry.Scan);
                }
                else
                {
                    ForgetScanRetry(scan.Start);
                }
                return true;
            }
            ForgetScanRetry(scan.Start);
            scan.Depth = walk.Depth;
            Enter(scan, walk);
        }
        while (scan.Frames.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (YieldDue())
                return false;
            var frame = scan.Frames[^1];
            if (frame.Next == frame.Entries.Count)
            {
                scan.Frames.RemoveAt(scan.Frames.Count - 1);
                if (scan.Frames.Count > 0)
                    ReturnToParent(scan, walk);
                continue;
            }
            var (name, type) = frame.Entries[frame.Next++];
            Tick();
            var child = walk.ChildPath(name);
            if (_rules.IsInGitDir(child))
                continue;
            if (TreePaths.IsDotGit(name))
            {
                CheckEntry(walk.Current, walk.Path.ToArray(), name);
            }
            else if (type is FileHandleType.Directory or FileHandleType.Unknown)
            {
                if (walk.TryDescend(name, out var denied))
                    Enter(scan, walk);
                else if (denied)
                    RetryLater(TreePaths.Join(walk.Path, name), Retry.Scan);
            }
        }
        if (scan.Start.Length == 0)
            FinishedWholeTree();
        return true;
    }

    /// <summary>Watches and lists the directory <paramref name="walk"/> has just moved into, as the next level of
    /// <paramref name="scan"/>.</summary>
    private void Enter(ScanState scan, Walk walk)
    {
        // Opening it took only read permission; what's in it can be stat'ed and opened only with search. Watching it
        // takes read.
        Grant(walk.Current, walk.Path, OwnerReadSearch);
        WatchCurrent(walk);
        var entries = TryList(walk.Current, walk.Path) ?? [];
        scan.Frames.Add(new Frame(entries));
        if (HoldsHead(entries))
            BreakBareLayout(walk.Current, walk.Path);
    }

    /// <summary>Tells whether <paramref name="entries"/> hold a <c>HEAD</c>, in any case.</summary>
    private static bool HoldsHead(IReadOnlyList<(byte[] Name, FileHandleType Type)> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (Ascii.EqualsIgnoreCase(entries[i].Name, Head))
                return true;
        }
        return false;
    }

    /// <summary>Tells whether the open directory <paramref name="directory"/> has a git dir's layout, looking its names
    /// up as Git does: a <c>HEAD</c> that's a symlink or anything but a directory, with <c>objects</c> and <c>refs</c>
    /// or with a <c>commondir</c>, each of any type.</summary>
    private static bool HasGitDirLayout(SafeFileHandle directory) =>
        Native.TryStatAt(directory, Head, out var head)
        && head.Type is not FileHandleType.Directory
        && ((Native.TryStatAt(directory, "objects"u8, out _) && Native.TryStatAt(directory, "refs"u8, out _))
            || Native.TryStatAt(directory, "commondir"u8, out _));

    /// <summary>Renames the <c>HEAD</c> of the open directory <paramref name="handle"/>, at
    /// <paramref name="directory"/> in the tree, to a quarantine name beside it, never replacing anything, when the
    /// directory has a git dir's layout, publishing <see cref="GitMovedAside"/>; or notes it to scan again.</summary>
    /// <remarks>Only the <c>HEAD</c> goes: Git then takes the directory for none, and renaming it back restores it.
    /// The agent can make another, which is renamed in turn.</remarks>
    private void BreakBareLayout(SafeFileHandle handle, ReadOnlySpan<byte> directory)
    {
        if (!HasGitDirLayout(handle))
        {
            _unbroken.Remove(directory.ToArray());
            return;
        }
        var relative = TreePaths.Join(directory, Head);
        var gaveWrite = false;
        var outcome = RenameOutcome.Exists;
        for (var attempt = 0; attempt < MaxQuarantineAttempts; attempt++)
        {
            var aside = _names.For(Head);
            outcome = RenameNoReplace(handle, Head, aside);
            switch (outcome)
            {
                case RenameOutcome.Done:
                    _unbroken.Remove(directory.ToArray());
                    PublishMovedAside(handle, directory, Head, aside);
                    return;
                case RenameOutcome.NotFound:
                    return;
                case RenameOutcome.Exists:
                    continue;
                case RenameOutcome.AccessDenied when !gaveWrite:
                    gaveWrite = true;
                    if (Grant(handle, directory, OwnerWriteSearch))
                        continue;
                    break;
            }
            break;
        }
        var reason = outcome switch
        {
            RenameOutcome.Exists => "every name tried for it was taken",
            RenameOutcome.AccessDenied => "permission was denied",
            _ => "the rename failed",
        };
        RetryLater(directory.ToArray(), Retry.Scan);
        var shown = Display(relative);
        if (_unbroken.Count < MaxTracked && _unbroken.Add(directory.ToArray()))
        {
            LogNotMovedAside(_logger, shown, reason);
            _events.Publish(new GitNotMovedAside(_time.GetUtcNow(), _rules.Tree, shown, reason));
        }
        else
        {
            LogStillNotMovedAside(_logger, shown, reason);
        }
    }

    /// <summary>Tells the running watch of the directory <paramref name="walk"/> is in, before it's listed, trying
    /// again later when its permissions changed under the scan.</summary>
    private void WatchCurrent(Walk walk)
    {
        if (Watch is not { } watch)
            return;
        var name = walk.Depth == 0 ? [] : walk.NameAt(walk.Depth);
        var parent = walk.Depth == 0 ? 0 : walk.WatchAt(walk.Depth - 1);
        if (watch.WatchDirectory(walk.Current, parent, name, out var watched) is DirectoryWatch.Denied)
        {
            LogWatchDenied(_logger, Display(walk.Path));
            RetryLater(walk.Path.ToArray(), Retry.Scan);
        }
        walk.SetWatch(watched);
    }

    /// <summary>Moves <paramref name="walk"/> back up to the directory <paramref name="scan"/> goes on listing,
    /// dropping the levels of the scan it can no longer reach.</summary>
    /// <remarks>What a dropped level had yet to list goes unseen, so the scan doesn't finish in full; where a directory
    /// on the way is there but couldn't be opened, the shallowest level dropped is scanned again later.</remarks>
    private void ReturnToParent(ScanState scan, Walk walk)
    {
        if (walk.TryClimb())
            return;
        // Moved, or no longer readable by "..": it's opened by its path from the root again, as far as that goes.
        var parent = walk.PathAt(walk.Depth - 1).ToArray();
        walk.Reset();
        if (walk.TryMoveTo(parent, out var denied))
            return;
        var reachable = Math.Max(0, walk.Depth - scan.Depth + 1);
        scan.Frames.RemoveRange(reachable, scan.Frames.Count - reachable);
        _leftUnseen++;
        if (denied)
            RetryLater(FirstNames(parent, Math.Max(walk.Depth + 1, scan.Depth)), Retry.Scan);
    }

    /// <summary>Gets the directory <paramref name="names"/> names down <paramref name="path"/>, a directory's path in
    /// the tree with no empty name: the tree for zero, and the path itself when it has no more.</summary>
    private static byte[] FirstNames(byte[] path, int names)
    {
        if (names <= 0)
            return [];
        var seen = 0;
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == (byte)'/' && ++seen == names)
                return path[..i];
        }
        return path;
    }

    /// <summary>Lists the open directory <paramref name="directory"/>, trying again later if it can't.</summary>
    /// <returns>Its entries, or null when it can't be listed.</returns>
    private IReadOnlyList<(byte[] Name, FileHandleType Type)>? TryList(
        SafeFileHandle handle, ReadOnlySpan<byte> directory)
    {
        try
        {
            return Native.ListDirectory(handle);
        }
        catch (IOException exception) when (exception is not TooManyOpenFilesException)
        {
            LogListFailed(_logger, Display(directory), exception.Message);
            RetryLater(directory.ToArray(), Retry.Scan);
            return null;
        }
    }

    /// <summary>Checks the <c>.git</c> file <paramref name="relative"/>, kept or waiting, again if it doesn't hold
    /// what was <paramref name="read"/> or has another name now: either can mean it was written without a notification
    /// naming it.</summary>
    /// <remarks>Its content is read each time, not only when its stat changed: a write to a page of a shared mapping
    /// that was written before moves neither its modification nor its change time. Where it points is followed again
    /// only when it changed: past its own directory and the ".." Git climbs from there, the names on the way are the
    /// git dir's own path and what's in it, which the session's wiring keeps from the agent.</remarks>
    private void RecheckFile(Walk walk, byte[] relative, GitFileRead read)
    {
        var (directory, name) = TreePaths.Split(relative);
        if (!walk.TryMoveTo(directory, out var denied))
        {
            _keptFiles.Remove(relative);
            _waiting.Remove(relative);
            TellTracked();
            if (denied)
                RetryLater(relative, Retry.Check);
            return;
        }
        if (!StillHolds(walk.Current, name, read))
            CheckEntry(walk.Current, directory, name);
    }

    /// <summary>Counts an open or an entry, calling the checkpoint every <see cref="TicksPerCheckpoint"/>.</summary>
    private void Tick()
    {
        _progressed = true;
        if (++_ticks < TicksPerCheckpoint)
            return;
        _ticks = 0;
        _noticeWaiting = _checkpoint(Overdue());
    }

    /// <summary>Tells whether a step of a round should end here: it has done something, and a notice waits or its
    /// budget is spent. Never outside a step.</summary>
    private bool YieldDue() =>
        _inStep && _progressed && (_noticeWaiting || _time.GetElapsedTime(_stepStarted) >= StepBudget);

    /// <summary>Tells whether the regular file named <paramref name="name"/> in <paramref name="parent"/> still has
    /// one name, and the stat and content it had when <paramref name="read"/>.</summary>
    private bool StillHolds(SafeFileHandle parent, byte[] name, GitFileRead read)
    {
        try
        {
            using var file = Native.OpenRegularAt(parent, name);
            return file is not null
                && Native.LinkCount(file) == 1
                && Native.StatOf(file).IsUnchangedFrom(read.Stat)
                && read.Holds(_content.AsSpan(0, ReadContent(file)));
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
        {
            return false;
        }
    }

    /// <summary>Moves the <c>.git</c> named <paramref name="name"/> in <paramref name="parent"/> aside, unless it's
    /// the git dir, a kept directory that's still the one it started as, a <c>.git</c> file the rules keep, or one
    /// still within its patience.</summary>
    /// <param name="parent">The directory's descriptor.</param>
    /// <param name="directory">The directory, relative to the tree.</param>
    /// <param name="name">The <c>.git</c>'s name.</param>
    private void CheckEntry(SafeFileHandle parent, byte[] directory, byte[] name)
    {
        var relative = TreePaths.Join(directory, name);
        var gitFile = GitFile.Other;
        var read = default(GitFileRead);
        // The git dir and a kept directory stay, by their device and inode (and a kept one's birth time), which a
        // notification naming either by another spelling (on a file system that ignores case) finds too.
        if (!Native.TryStatAt(parent, name, out var entry) || entry.Stat.File == _gitDir || IsKept(directory, entry))
            gitFile = GitFile.Gone;
        else if (_rules.TryGetKeptFile(directory, out var pinned))
            gitFile = ReadPinnedGitFile(parent, name, pinned, out read);
        else if (entry.Type is FileHandleType.RegularFile)
            gitFile = ReadGitFile(parent, directory, name, out read);

        if (gitFile is not GitFile.Kept)
            _keptFiles.Remove(relative);
        if (gitFile is not GitFile.Waiting)
            _waiting.Remove(relative);
        switch (gitFile)
        {
            case GitFile.Gone:
                Settle(relative);
                TellTracked();
                return;
            case GitFile.Kept:
                // However many are kept (see MaxTracked).
                Settle(relative);
                StartFileChecks();
                _keptFiles[relative] = read;
                TellTracked();
                return;
            case GitFile.Waiting:
                // One that couldn't be moved aside gets no patience again: it's tried again at once, so it stays
                // outstanding, and the watcher not ready, until it's moved aside or gone.
                if (IsNotMovedAside(relative))
                    break;
                if (!_waiting.TryGetValue(relative, out var waiting))
                {
                    StartFileChecks();
                    _waiting[relative] = (_time.GetTimestamp(), read);
                    TellTracked();
                    return;
                }
                if (_time.GetElapsedTime(waiting.Since) < _patience)
                {
                    _waiting[relative] = waiting with { Read = read };
                    return;
                }
                break;
        }
        _waiting.Remove(relative);
        TellTracked();
        MoveAside(parent, directory, name);
    }

    /// <summary>Tells whether <paramref name="entry"/>, a <c>.git</c> in <paramref name="directory"/>, is the kept
    /// directory there: the one that was there when the session started.</summary>
    private bool IsKept(byte[] directory, EntryStat entry) =>
        entry.Type is FileHandleType.Directory
        && _keptByDirectory.TryGetValue(directory, out var kept)
        && kept.Matches(entry.Stat);

    /// <summary>Tells the watcher when more <c>.git</c> files have come to be kept or waiting than
    /// <see cref="MaxTracked"/>, or no longer.</summary>
    private void TellTracked()
    {
        var tooMany = _keptFiles.Count > MaxTracked || _waiting.Count > MaxTracked;
        if (tooMany == _tooMany)
            return;
        _tooMany = tooMany;
        if (tooMany)
            LogTooManyGitFiles(_logger, MaxTracked);
        _tooManyGitFiles?.Invoke(tooMany);
    }

    /// <summary>Starts the clock for checking <c>.git</c> files again when none is kept or waiting yet.</summary>
    private void StartFileChecks()
    {
        if (_keptFiles.Count == 0 && _waiting.Count == 0)
            _filesCheckedAt = _time.GetTimestamp();
    }

    /// <summary>Reads the regular file named <paramref name="name"/> in <paramref name="parent"/> as a <c>.git</c>
    /// file.</summary>
    /// <param name="parent">The directory's descriptor.</param>
    /// <param name="directory">The directory, relative to the tree.</param>
    /// <param name="name">The file's name.</param>
    /// <param name="read">What it held, when it's read.</param>
    private GitFile ReadGitFile(SafeFileHandle parent, byte[] directory, byte[] name, out GitFileRead read)
    {
        read = default;
        try
        {
            using var file = Native.OpenRegularAt(parent, name);
            if (file is null)
                return GitFile.Other;
            // Through another name it could be rewritten with no notification naming this one.
            if (Native.LinkCount(file) > 1)
                return GitFile.Other;
            var stat = Native.StatOf(file);
            var length = ReadContent(file);
            read = GitFileRead.Of(stat, _content.AsSpan(0, length));
            if (length == 0)
                return GitFile.Waiting;
            if (length > TreeRules.MaxGitFileBytes)
                return GitFile.Other;
            var content = _content.AsSpan(0, length);
            if (_rules.KeptGitFileTarget(content, directory) is { } target)
                return Follow(parent, target);
            return _rules.HostWorktreeTarget(content, directory, name) is { } host
                ? FollowHostWorktree(host)
                : GitFile.Other;
        }
        catch (FileNotFoundException)
        {
            return GitFile.Gone;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
        {
            return GitFile.Other;
        }
    }

    /// <summary>Reads the <c>.git</c> named <paramref name="name"/> in <paramref name="parent"/>, where the session
    /// started with a linked worktree's <c>.git</c> file holding <paramref name="pinned"/>: kept only while it's a
    /// regular file with one name holding just that, never by where it points.</summary>
    /// <param name="parent">The directory's descriptor.</param>
    /// <param name="name">The <c>.git</c>'s name.</param>
    /// <param name="pinned">What the file held at the start.</param>
    /// <param name="read">What it held, when it's read.</param>
    /// <remarks>The agent's container has it read-only, but on a file system that ignores case another spelling of
    /// its name writes through, and the host's Git reads what's there. Host Git rewrites it only to move or repair the
    /// worktree, which a session that serves it doesn't expect either.</remarks>
    private GitFile ReadPinnedGitFile(SafeFileHandle parent, byte[] name, byte[] pinned, out GitFileRead read)
    {
        read = default;
        try
        {
            using var file = Native.OpenRegularAt(parent, name);
            if (file is null || Native.LinkCount(file) > 1)
                return GitFile.Other;
            var stat = Native.StatOf(file);
            var length = ReadContent(file);
            read = GitFileRead.Of(stat, _content.AsSpan(0, length));
            return _content.AsSpan(0, length).SequenceEqual(pinned) ? GitFile.Kept : GitFile.Other;
        }
        catch (FileNotFoundException)
        {
            return GitFile.Gone;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
        {
            return GitFile.Other;
        }
    }

    /// <summary>Reads the open file <paramref name="file"/> into <see cref="_content"/>, up to one byte more than a
    /// <c>.git</c> file kept may hold.</summary>
    /// <returns>How many bytes it read.</returns>
    private int ReadContent(SafeFileHandle file)
    {
        var length = 0;
        while (length < _content.Length && Native.ReadAt(file, _content.AsSpan(length), length) is var count and > 0)
            length += count;
        return length;
    }

    /// <summary>Tells what a <c>.git</c> file in <paramref name="parent"/> pointing at <paramref name="target"/> is,
    /// by following the names Git takes from there, never through a symlink.</summary>
    /// <returns><see cref="GitFile.Kept"/> when they reach the directory under the git dir that
    /// <paramref name="target"/> names; <see cref="GitFile.Waiting"/> when neither it nor what they lead to is there;
    /// <see cref="GitFile.Other"/> otherwise, a symlink on the way included.</returns>
    /// <remarks>A relative path is followed from the file's directory, which was reached without following a
    /// symlink: its ".." first, as the kernel takes them, then each name. An absolute one names the git dir by its own
    /// path, so it's followed from there as the directory itself is.</remarks>
    private GitFile Follow(SafeFileHandle parent, GitFileTarget target)
    {
        var named = FollowFromGitDir(target, out var namedMissing);
        var (reached, reachedMissing) = (named, namedMissing);
        if (target.Up is { } up)
            reached = FollowNames(parent, up, target.Names, out reachedMissing);
        if (named is not null && reached == named)
            return GitFile.Kept;
        return namedMissing && reachedMissing ? GitFile.Waiting : GitFile.Other;
    }

    /// <summary>Tells what a <c>.git</c> file that may be a linked worktree host Git added, leading to
    /// <paramref name="target"/>, is: kept when the entry it leads to, through the symlink it names where it names one,
    /// is in a common dir that's still the one pinned, with a <c>commondir</c> of <c>../..</c> and a <c>gitdir</c>
    /// leading back to the file.</summary>
    /// <returns><see cref="GitFile.Kept"/> then; <see cref="GitFile.Waiting"/> while a name on the way, or one of those
    /// files, isn't there (host Git writes the <c>.git</c> file before the entry's <c>commondir</c>);
    /// <see cref="GitFile.Other"/> otherwise.</returns>
    /// <remarks>The common dir and the directory of symlinks, outside the tree, are opened by their paths, which the
    /// agent can't reach in the proxy's container; each name below them is taken without following a symlink.
    /// </remarks>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    private GitFile FollowHostWorktree(HostWorktreeTarget target)
    {
        try
        {
            var entry = target.Entry;
            if (target is { LinkDir: { } linkDir, LinkName: { } linkName })
            {
                using var links = Native.OpenDirectoryNoFollow(linkDir);
                var held = links is null ? null : Native.ReadLinkAt(links, Encoding.UTF8.GetBytes(linkName));
                entry = held is null ? null : _rules.EntryOfLink(linkDir, held);
            }
            if (entry is null || !_commonDirs.TryGetValue(entry.CommonDir, out var pin))
                return GitFile.Other;
            using var common = Native.OpenDirectoryNoFollow(entry.CommonDir);
            if (common is null || !pin.Matches(Native.StatOf(common)))
                return GitFile.Other;
            using var worktrees = Native.OpenDirectoryAt(common, "worktrees"u8);
            using var opened = worktrees is null
                ? null
                : Native.OpenDirectoryAt(worktrees, Encoding.UTF8.GetBytes(entry.Name));
            if (opened is null)
                return GitFile.Other;
            return TreeRules.IsCommonDirOfEntry(ReadEntryFile(opened, "commondir"u8))
                && TreeRules.LeadsBack(ReadEntryFile(opened, "gitdir"u8), entry, target.GitFile)
                    ? GitFile.Kept
                    : GitFile.Other;
        }
        catch (FileNotFoundException)
        {
            return GitFile.Waiting;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
        {
            return GitFile.Other;
        }
    }

    /// <summary>Reads the regular file named <paramref name="name"/> in an entry, up to one byte more than a
    /// <c>.git</c> file kept may hold.</summary>
    /// <returns>What it holds; nothing if it isn't a regular file.</returns>
    /// <exception cref="FileNotFoundException">Nothing has the name.</exception>
    private static byte[] ReadEntryFile(SafeFileHandle entry, ReadOnlySpan<byte> name)
    {
        using var file = Native.OpenRegularAt(entry, name);
        if (file is null)
            return [];
        var buffer = new byte[TreeRules.MaxGitFileBytes + 1];
        var length = 0;
        while (length < buffer.Length && Native.ReadAt(file, buffer.AsSpan(length), length) is var count and > 0)
            length += count;
        return buffer[..length];
    }

    /// <summary>Finds the directory under the git dir that <paramref name="target"/> names, never through a symlink
    /// under the git dir.</summary>
    /// <param name="target">Where a <c>.git</c> file points.</param>
    /// <param name="missing">Whether a name on the way isn't there.</param>
    /// <returns>Its device and inode, or null when it isn't a directory reached that way, isn't where host Git puts
    /// one (<see cref="FollowInGitDir"/>), or the git dir by its path isn't the one found at the start.</returns>
    private FileId? FollowFromGitDir(GitFileTarget target, out bool missing)
    {
        missing = false;
        if (_rules.GitDir is not { } path || _gitDir is not { } started)
            return null;
        SafeFileHandle? gitDir = null;
        try
        {
            gitDir = Native.OpenDirectoryNoFollow(path);
            return gitDir is not null && Native.FileIdOf(gitDir) == started
                ? FollowInGitDir(gitDir, target, out missing)
                : null;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
        {
            return null;
        }
        finally
        {
            gitDir?.Dispose();
        }
    }

    /// <summary>Follows <paramref name="target"/>'s names from the open git dir <paramref name="gitDir"/>, never
    /// through a symlink, taking only the shapes host Git makes.</summary>
    /// <param name="gitDir">The git dir; not disposed.</param>
    /// <param name="target">Where a <c>.git</c> file points.</param>
    /// <param name="missing">Whether a name on the way isn't there.</param>
    /// <returns>The device and inode of the directory reached, or null when a name on the way isn't there, is a
    /// symlink or anything but a directory, can't be opened, or isn't where Git puts a git dir.</returns>
    /// <remarks>Git puts a linked worktree's directory directly in <c>worktrees/</c>, and a submodule's in
    /// <c>modules/</c> under its name, whose '/' make more directories. A submodule's own submodules go in its git
    /// dir's <c>modules/</c>, and its linked worktrees directly in its <c>worktrees/</c>; a linked worktree's
    /// submodules go in its directory's <c>modules/</c>. So past a directory that's a git dir (it holds <c>HEAD</c>),
    /// the next name must be <c>modules</c> with a name after it, or <c>worktrees</c> with one name after it, the last:
    /// never <c>refs</c>, <c>objects</c> or anything else in a git dir. A linked worktree's directory with a name after
    /// it must be a git dir.</remarks>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    private static FileId? FollowInGitDir(SafeFileHandle gitDir, GitFileTarget target, out bool missing)
    {
        missing = false;
        SafeFileHandle? current = null;
        try
        {
            current = Native.OpenDirectoryAt(gitDir, Encoding.UTF8.GetBytes(target.Area));
            var within = target.Within;
            var inGitDir = false;
            for (var i = 0; current is not null && i < within.Count; i++)
            {
                var name = within[i];
                var left = within.Count - 1 - i;
                if (inGitDir
                    && !(name.AsSpan().SequenceEqual("modules"u8) && left >= 1)
                    && !(name.AsSpan().SequenceEqual("worktrees"u8) && left == 1))
                {
                    return null;
                }
                var next = Native.OpenDirectoryAt(current, name);
                current.Dispose();
                current = next;
                // A name after modules/ or worktrees/ in a git dir is never one itself.
                inGitDir = !inGitDir && current is not null && left > 0 && Native.TryStatAt(current, "HEAD"u8, out _);
                if (i == 0 && left > 0 && current is not null && !inGitDir && target.Area == "worktrees")
                    return null;
            }
            return current is null ? null : Native.FileIdOf(current);
        }
        catch (FileNotFoundException)
        {
            missing = true;
            return null;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
        {
            return null;
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>Follows ".." <paramref name="up"/> times from the open directory <paramref name="start"/>, then each of
    /// <paramref name="names"/>, never through a symlink.</summary>
    /// <param name="start">Where to start; not disposed.</param>
    /// <param name="up">How many ".." to take first.</param>
    /// <param name="names">The names to take then.</param>
    /// <param name="missing">Whether a name on the way isn't there.</param>
    /// <returns>The device and inode of the directory they reach, or null when a name on the way isn't there, is a
    /// symlink or anything but a directory, or can't be opened.</returns>
    /// <exception cref="TooManyOpenFilesException">The process is out of descriptors.</exception>
    private static FileId? FollowNames(SafeFileHandle start, int up, IReadOnlyList<byte[]> names, out bool missing)
    {
        missing = false;
        SafeFileHandle? current = null;
        try
        {
            for (var step = 0; step < up + names.Count; step++)
            {
                var name = step < up ? ".."u8 : names[step - up];
                var next = Native.OpenDirectoryAt(current ?? start, name);
                current?.Dispose();
                current = next;
                if (current is null)
                    return null;
            }
            return Native.FileIdOf(current ?? start);
        }
        catch (FileNotFoundException)
        {
            missing = true;
            return null;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
        {
            return null;
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>Renames the <c>.git</c> named <paramref name="name"/> in <paramref name="parent"/> to a quarantine
    /// name in the same directory, never replacing anything, or notes it to try again.</summary>
    private void MoveAside(SafeFileHandle parent, byte[] directory, byte[] name)
    {
        var relative = TreePaths.Join(directory, name);
        var gaveWrite = false;
        var outcome = RenameOutcome.Exists;
        for (var attempt = 0; attempt < MaxQuarantineAttempts; attempt++)
        {
            var aside = _names.For(name);
            outcome = RenameNoReplace(parent, name, aside);
            switch (outcome)
            {
                case RenameOutcome.Done:
                    Settle(relative);
                    BreakLayout(parent, aside);
                    PublishMovedAside(parent, directory, name, aside);
                    return;
                case RenameOutcome.NotFound:
                    Settle(relative);
                    return;
                case RenameOutcome.Exists:
                    continue;
                case RenameOutcome.AccessDenied when !gaveWrite:
                    gaveWrite = true;
                    if (Grant(parent, directory, OwnerWriteSearch))
                        continue;
                    break;
            }
            break;
        }

        NotMovedAside(relative, outcome switch
        {
            RenameOutcome.Exists => "every name tried for it was taken",
            RenameOutcome.AccessDenied => "permission was denied",
            RenameOutcome.NameTooLong => "its new name was too long",
            _ => "the rename failed",
        });
    }

    /// <summary>Logs and publishes <see cref="GitMovedAside"/> for <paramref name="name"/>, renamed to
    /// <paramref name="aside"/> in the open directory <paramref name="handle"/>, which the scan found at
    /// <paramref name="directory"/> (<see cref="WhereNow"/>).</summary>
    private void PublishMovedAside(SafeFileHandle handle, ReadOnlySpan<byte> directory, byte[] name, byte[] aside)
    {
        var now = WhereNow(handle, directory, out var directoryMoved);
        var path = Display(TreePaths.Join(now, name));
        var movedTo = Display(TreePaths.Join(now, aside));
        LogMovedAside(_logger, path, movedTo);
        _events.Publish(new GitMovedAside(_time.GetUtcNow(), _rules.Tree, path, movedTo, directoryMoved));
    }

    /// <summary>Finds the path in the tree that leads to the open directory <paramref name="handle"/> now, which the
    /// scan found at <paramref name="directory"/> and may since have been renamed: the scan holds its descriptor, so
    /// what it moved aside is in that directory wherever it is.</summary>
    /// <param name="handle">The directory; not disposed.</param>
    /// <param name="directory">Where the scan found it.</param>
    /// <param name="moved">Whether neither leads to it: it's left the tree, or was moved again in between, or is
    /// gone, so the path returned is where it was found, not where it is.</param>
    /// <returns><paramref name="directory"/> while that still leads to it from the tree's root, never through a
    /// symlink; otherwise the path the kernel has for it now, when that's in the tree and leads to it.</returns>
    private byte[] WhereNow(SafeFileHandle handle, ReadOnlySpan<byte> directory, out bool moved)
    {
        moved = false;
        try
        {
            var id = Native.FileIdOf(handle);
            if (FollowNames(_root, 0, TreePaths.Names(directory), out _) == id)
                return directory.ToArray();
            // The paths of the tree's root and of the directory as the proxy's container sees them now, both from
            // the kernel, so a root renamed meanwhile or reached through a symlink still maps.
            if (Native.PathOf(_root) is { } root
                && Native.PathOf(handle) is { } absolute
                && TreePaths.TryRelativeTo(root, absolute, out var relative)
                && FollowNames(_root, 0, TreePaths.Names(relative), out _) == id)
            {
                return relative;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Out of descriptors or failing: only where it was found can be named.
        }
        moved = true;
        return directory.ToArray();
    }

    /// <summary>Renames the <c>HEAD</c> in what was just moved aside as <paramref name="aside"/>, where that's a
    /// directory, so that Git doesn't take it for a bare repo under its new name, as host Git run in it would and the
    /// next session's start, which refuses a repo in the project, does.</summary>
    /// <remarks>Best effort, never replacing anything: the agent can make another <c>HEAD</c> there, and the next
    /// session's start then refuses the repo, saying it's in what was moved aside.</remarks>
    private static void BreakLayout(SafeFileHandle parent, byte[] aside)
    {
        try
        {
            using var moved = Native.OpenDirectoryAt(parent, aside);
            if (moved is not null)
                _ = RenameNoReplace(moved, Head, HeadAside);
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or (IOException and not TooManyOpenFilesException))
        {
            // Gone, shut or failing since the move: nothing to rename, or nothing Git can read either.
        }
    }

    /// <summary>Notes that the <c>.git</c> at <paramref name="relative"/> is still there, to try again, publishing
    /// <see cref="GitNotMovedAside"/> the first time.</summary>
    private void NotMovedAside(byte[] relative, string reason)
    {
        var first = !_retries.ContainsKey(relative);
        RetryLater(relative, Retry.Check);
        if (_retries.ContainsKey(relative))
            _notMoved[relative] = reason;
        else
            _notMovedUntracked = (relative, reason);
        TellNotMovedAside();
        var path = Display(relative);
        if (!first)
        {
            LogStillNotMovedAside(_logger, path, reason);
            return;
        }
        LogNotMovedAside(_logger, path, reason);
        _events.Publish(new GitNotMovedAside(_time.GetUtcNow(), _rules.Tree, path, reason));
    }

    /// <summary>Notes <paramref name="relative"/> to look at again after <see cref="RetryInterval"/>; past
    /// <see cref="MaxTracked"/> paths, the whole tree is scanned then instead.</summary>
    /// <remarks>A <c>.git</c> that couldn't be moved aside is checked again, never scanned: a scan wouldn't look at
    /// it.</remarks>
    private void RetryLater(byte[] relative, Retry retry)
    {
        _leftUnseen++;
        if (_retries.ContainsKey(relative) || _retries.Count < MaxTracked)
        {
            if (_retries.Count == 0 && !_scanAllDue)
                _retriedAt = _time.GetTimestamp();
            _retries[relative] = _notMoved.ContainsKey(relative) ? Retry.Check : retry;
            return;
        }
        _scanAllDue = true;
    }

    /// <summary>Forgets the retry of <paramref name="relative"/>, now settled: the <c>.git</c> there was moved aside,
    /// is gone or is kept, or the directory there is gone.</summary>
    private void Settle(byte[] relative)
    {
        _retries.Remove(relative);
        if (_notMoved.Remove(relative))
            TellNotMovedAside();
    }

    /// <summary>Forgets the retry of a scan of <paramref name="relative"/>, which has started, unless it's a
    /// <c>.git</c> that couldn't be moved aside, which stays to be checked again.</summary>
    private void ForgetScanRetry(byte[] relative)
    {
        if (!_notMoved.ContainsKey(relative))
            _retries.Remove(relative);
    }

    /// <summary>Tells whether <paramref name="relative"/> is a <c>.git</c> that couldn't be moved aside and hasn't
    /// been since.</summary>
    private bool IsNotMovedAside(byte[] relative) =>
        _notMoved.ContainsKey(relative)
        || (_notMovedUntracked is { } untracked && TreePaths.Comparer.Equals(untracked.Path, relative));

    /// <summary>Notes that the scan of the whole tree under way has finished: a <c>.git</c> that couldn't be moved
    /// while there was no room to look at it again was looked at again in it, unless there's still no room.</summary>
    private void FinishedWholeTree()
    {
        if (_scanAllDue || _notMovedUntracked is null)
            return;
        _notMovedUntracked = null;
        TellNotMovedAside();
    }

    /// <summary>Tells the watcher of a <c>.git</c> that couldn't be moved aside and hasn't been since, keeping the one
    /// it named while that's outstanding, or that none is any more, when that changed.</summary>
    private void TellNotMovedAside()
    {
        byte[]? path = null;
        string? reason = null;
        if (_notMovedNamed is { } named && _notMoved.TryGetValue(named, out var namedReason))
        {
            (path, reason) = (named, namedReason);
        }
        else if (_notMovedUntracked is { } untracked)
        {
            (path, reason) = untracked;
        }
        else
        {
            foreach (var (first, firstReason) in _notMoved)
            {
                (path, reason) = (first, firstReason);
                break;
            }
        }
        if (ReferenceEquals(path, _notMovedNamed) && reason == _notMovedNamedReason)
            return;
        _notMovedNamed = path;
        _notMovedNamedReason = reason;
        _notMovedAside?.Invoke(path is null || reason is null ? null : (Display(path), reason));
    }

    /// <summary>Renames without replacing, by renameat with a check first where the file system doesn't take the
    /// flag (it answers EINVAL).</summary>
    /// <remarks>The check leaves a moment in which a name made at the target would be replaced: what the agent made
    /// there, never anything of the host's.</remarks>
    private static RenameOutcome RenameNoReplace(SafeFileHandle directory, byte[] name, byte[] newName)
    {
        var outcome = Native.RenameNoReplaceAt(directory, name, newName);
        if (outcome is not RenameOutcome.Invalid)
            return outcome;
        if (Native.TryStatAt(directory, newName, out _))
            return RenameOutcome.Exists;
        outcome = Native.RenameAt(directory, name, newName);
        return outcome is RenameOutcome.NotEmpty ? RenameOutcome.Exists : outcome;
    }

    /// <summary>Opens the directory <paramref name="name"/> in <paramref name="parent"/>, giving the owner read and
    /// search permission on it first if it can't be opened.</summary>
    /// <param name="parent">The parent's descriptor.</param>
    /// <param name="parentPath">The parent, relative to the tree, for the log; with a '/' after it but for the tree.
    /// </param>
    /// <param name="name">The directory's name, or "." for the parent itself.</param>
    /// <param name="denied">Whether it's there, or may be, but couldn't be opened even so: permission was denied, or
    /// the open failed some other way (an I/O error and the like), for the caller to try again later.</param>
    private SafeFileHandle? OpenChild(
        SafeFileHandle parent, ReadOnlySpan<byte> parentPath, ReadOnlySpan<byte> name, out bool denied)
    {
        parentPath = parentPath.TrimEnd((byte)'/');
        denied = false;
        for (var granted = false; ; granted = true)
        {
            try
            {
                return Native.OpenDirectoryAt(parent, name);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (UnauthorizedAccessException) when (!granted)
            {
                // Nothing in a parent its owner can't search can be opened, whatever its own mode.
                var gaveSearch = Grant(parent, parentPath, UnixFileMode.UserExecute);
                var gaveRead = GrantAt(parent, parentPath, name);
                if (!gaveSearch && !gaveRead)
                {
                    denied = true;
                    return null;
                }
            }
            catch (UnauthorizedAccessException)
            {
                denied = true;
                return null;
            }
            catch (IOException exception) when (exception is not TooManyOpenFilesException)
            {
                LogOpenFailed(_logger, Display(TreePaths.Join(parentPath, name)), exception.Message);
                denied = true;
                return null;
            }
        }
    }

    /// <summary>Gives the owner <paramref name="wanted"/> permissions on the open directory
    /// <paramref name="directory"/>, through its descriptor.</summary>
    /// <returns>Whether it lacked any and now has them.</returns>
    /// <remarks>The permissions given are kept (see the class's remarks).</remarks>
    private bool Grant(SafeFileHandle directory, ReadOnlySpan<byte> relative, UnixFileMode wanted)
    {
        try
        {
            var mode = (UnixFileMode)Native.StatOf(directory).Mode;
            if ((mode & wanted) == wanted)
                return false;
            Native.SetMode(directory, mode | wanted);
            LogGranted(_logger, relative.IsEmpty ? "." : Display(relative), Octal(mode | wanted));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Gives the owner read and search permission on the directory <paramref name="name"/> in
    /// <paramref name="parent"/>, never through a symlink there
    /// (<see cref="Native.AddDirectoryModeAt"/>).</summary>
    /// <returns>Whether it lacked either and now has both.</returns>
    /// <remarks>The permissions given are kept (see the class's remarks).</remarks>
    private bool GrantAt(SafeFileHandle parent, ReadOnlySpan<byte> parentPath, ReadOnlySpan<byte> name)
    {
        if (name.SequenceEqual("."u8))
            return Grant(parent, parentPath, OwnerReadSearch);
        try
        {
            if (Native.AddDirectoryModeAt(parent, name, OwnerReadSearch) is not { } mode)
                return false;
            LogGranted(_logger, Display(TreePaths.Join(parentPath, name)), Octal(mode));
            return true;
        }
        catch (IOException exception) when (exception is not TooManyOpenFilesException)
        {
            return false;
        }
    }

    private static string Display(ReadOnlySpan<byte> relative) => TreePaths.Display(relative);

    private static string Octal(UnixFileMode mode) => Convert.ToString((int)mode, 8);

    /// <summary>A round of looking again: what it does, in path order, and how far it has got.</summary>
    /// <param name="walk">The walk it goes through its paths with.</param>
    /// <param name="items">What it does.</param>
    /// <param name="included">What it starts the clock again for when it's done.</param>
    /// <param name="started">When it started.</param>
    /// <param name="lateBy">How long past its time it started.</param>
    private sealed class Round(Walk walk, List<RoundItem> items, Due included, long started, TimeSpan lateBy)
        : IDisposable
    {
        public Walk Walk { get; } = walk;

        public List<RoundItem> Items { get; } = items;

        public Due Included { get; } = included;

        public long Started { get; } = started;

        public TimeSpan LateBy { get; } = lateBy;

        /// <summary>Gets or sets the next item to do.</summary>
        public int Next { get; set; }

        /// <summary>Gets or sets the scan an item started and the round goes on with first, or null.</summary>
        public ScanState? Scan { get; set; }

        public void Dispose() => Walk.Dispose();
    }

    /// <summary>A scan of a directory, depth first, and how far it has got.</summary>
    /// <param name="start">The directory, relative to the tree.</param>
    private sealed class ScanState(byte[] start)
    {
        public byte[] Start { get; } = start;

        /// <summary>Gets or sets whether it has moved to <see cref="Start"/>.</summary>
        public bool Started { get; set; }

        /// <summary>Gets or sets the walk's depth at <see cref="Start"/>: each frame is a level below it.</summary>
        public int Depth { get; set; }

        /// <summary>Gets each directory on the way from <see cref="Start"/> down to the walk's, listed.</summary>
        public List<Frame> Frames { get; } = [];
    }

    /// <summary>A directory a scan has listed, and how far through its entries it has got.</summary>
    private sealed class Frame(IReadOnlyList<(byte[] Name, FileHandleType Type)> entries)
    {
        public IReadOnlyList<(byte[] Name, FileHandleType Type)> Entries { get; } = entries;

        public int Next { get; set; }
    }

    [LoggerMessage(EventId = 98, Level = LogLevel.Warning,
        Message = "more than {Limit} .git files are kept or waiting: checking each again on the clock, and not ready "
            + "until there are fewer")]
    private static partial void LogTooManyGitFiles(ILogger logger, int limit);

    [LoggerMessage(EventId = 70, Level = LogLevel.Information, Message = "moved {Path} aside to {MovedTo}")]
    private static partial void LogMovedAside(ILogger logger, string path, string movedTo);

    [LoggerMessage(EventId = 71, Level = LogLevel.Warning,
        Message = "couldn't move {Path} aside ({Reason}): trying again")]
    private static partial void LogNotMovedAside(ILogger logger, string path, string reason);

    [LoggerMessage(EventId = 72, Level = LogLevel.Information, Message = "gave {Path} mode {Mode}")]
    private static partial void LogGranted(ILogger logger, string path, string mode);

    [LoggerMessage(EventId = 73, Level = LogLevel.Debug, Message = "couldn't list {Path} ({Reason}): trying again")]
    private static partial void LogListFailed(ILogger logger, string path, string reason);

    [LoggerMessage(EventId = 99, Level = LogLevel.Debug, Message = "couldn't open {Path} ({Reason}): trying again")]
    private static partial void LogOpenFailed(ILogger logger, string path, string reason);

    [LoggerMessage(EventId = 77, Level = LogLevel.Debug,
        Message = "couldn't watch {Path} (permission denied): scanning it again")]
    private static partial void LogWatchDenied(ILogger logger, string path);

    [LoggerMessage(EventId = 78, Level = LogLevel.Debug, Message = "still couldn't move {Path} aside ({Reason})")]
    private static partial void LogStillNotMovedAside(ILogger logger, string path, string reason);
}

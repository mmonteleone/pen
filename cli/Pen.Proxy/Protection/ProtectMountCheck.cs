using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Shared.Control;

namespace Pen.Proxy.Protection;

/// <summary>Checks, from its target's mount table, that each path start.sh protected still has the mount it made there
/// on top, and looks at what's at each path no mount protects, for when start.sh can protect it.</summary>
/// <remarks>
/// <para>
/// A path's mount is the one on top at it at the first look, and is known after that by its mount ID and device, not
/// by the path the table gives it: on a host whose file system folds names (a macOS host's share), the agent looking up
/// another spelling of a protected directory renames the kernel's entry for it, and the table then lists the same
/// mount under that spelling, though a lookup of the path still reaches it. A mount under a spelling that differs from
/// its path in case alone is taken as still the path's only where the two name one file in pen-proxy's container
/// (device and inode) that can't have two names: a directory, or a regular file with one link. Under any other path,
/// as after the host renamed a protected path and so carried the agent's mount along, it's lost; so is one the table
/// no longer lists (Linux detaches the mounts on a file or directory the host replaces or removes), one on another
/// device, and one something else is mounted over, at its path or a directory on the way. Within a run the mount ID
/// is enough: only start.sh, before the run, makes mounts there, so none takes a lost mount's ID meanwhile.
/// </para>
/// <para>
/// A writable mount at a path made read-only doesn't protect it, at the first look or later: it's pen-mount's own bind,
/// left before pen-mount made it read-only (it was stopped in between), which pen-mount finishes once start.sh runs it
/// again.
/// </para>
/// <para>
/// At the first look it also reads which mount each is from the target (<see cref="IProtectTarget.IdentifyMountAt"/>),
/// for the record (<see cref="ToRecord"/>), so the next run can tell a mount made again since from the one this run
/// watched (<see cref="TakeLostSince"/>).
/// </para>
/// <para>
/// The table is read about once a second, so one whose bytes are those of the last that passed with each mount at its
/// own path isn't parsed again: the same bytes are the same mounts. One with a mount under another spelling is parsed
/// and checked each time, as the files there may have been renamed since without a change to the table.
/// </para>
/// </remarks>
/// <param name="paths">The protected paths, in proxy.json's order.</param>
/// <param name="target">The target, whose mounts are identified at the first look.</param>
/// <param name="statEntry">Stats what's at a path in pen-proxy's container.</param>
internal sealed class ProtectMountCheck(IReadOnlyList<ProtectedPath> paths, IProtectTarget target, StatEntry statEntry)
{
    /// <summary>Each path's mount ID, or -1 where no mount protects it now.</summary>
    private readonly int[] _ids = new int[paths.Count];

    /// <summary>Each path's mount's device, as the first look found it.</summary>
    private readonly string?[] _devices = new string?[paths.Count];

    /// <summary>Which mount each path's is, as the first look read it from the target, or null where it couldn't.
    /// </summary>
    private readonly ProtectMountIdentity?[] _identities = new ProtectMountIdentity?[paths.Count];

    /// <summary>How each path lost its protection in the session, as this run and the runs before found it.</summary>
    private readonly ProtectLoss?[] _lost = new ProtectLoss?[paths.Count];

    private readonly PassedTable _passed = new();

    /// <summary>What's at each of <see cref="_unprotected"/>, as the last look found it.</summary>
    private readonly List<ProtectableState> _states = [];

    private readonly List<string> _newlyRefused = [];

    private List<ProtectedPath>? _unprotected;

    /// <summary>Gets the paths no mount protects: those it protected at the first look (start.sh protected nothing
    /// there, or left a writable mount where it makes one read-only), and those it found lost since
    /// (<see cref="MarkLost"/>), in the order they were found; or null before the first look.</summary>
    public IReadOnlyList<ProtectedPath>? Unprotected => _unprotected;

    /// <summary>Gets what's at each of <see cref="Unprotected"/>, as the last look found it.</summary>
    public IReadOnlyList<ProtectableState> States => _states;

    /// <summary>Gets the paths the last <see cref="LookAtUnprotected"/> found something pen-mount refuses at that it
    /// hadn't before.</summary>
    public IReadOnlyList<string> NewlyRefused => _newlyRefused;

    /// <summary>Gets how many tables were parsed.</summary>
    internal int Parsed { get; private set; }

    /// <summary>Looks at <paramref name="table"/>: at the first look, notes the mount protecting each path; at each,
    /// finds a path whose mount isn't on top at it any more, or is writable where it must be read-only.</summary>
    /// <param name="table">The target's mountinfo, as read.</param>
    /// <returns>The path, or null when each that had a mount has it still.</returns>
    public string? FindLost(ReadOnlySpan<byte> table)
    {
        if (_passed.Matches(table))
            return null;

        _passed.Forget();
        Parsed++;
        var mounts = MountTable.Parse(Encoding.UTF8.GetString(table));
        if (_unprotected is null)
            Identify(mounts);
        var respelled = false;
        for (var i = 0; i < paths.Count; i++)
        {
            if (_ids[i] < 0)
                continue;
            var path = paths[i].Path!;
            if (mounts.Find(_ids[i]) is not { } mount || mount.Device != _devices[i]
                || mounts.TopAt(mount.MountPoint)?.Id != mount.Id || !IsProtecting(i, mount))
            {
                return path;
            }
            if (mount.MountPoint == path)
                continue;
            if (!IsRespelled(mount.MountPoint, path))
                return path;
            respelled = true;
        }

        if (!respelled)
            _passed.Remember(table);
        return null;
    }

    /// <summary>Takes <paramref name="path"/>, which <see cref="FindLost"/> found lost, and each path below it as
    /// no longer protected: they're <see cref="Unprotected"/> from now on, and no look finds them lost again.</summary>
    /// <param name="path">The path.</param>
    /// <param name="named">Where to add each path made read-only whose protection that took away (the path itself,
    /// or each below a directory bound over itself) with how, each only where the record had no loss for it yet, or
    /// only an unverified one.</param>
    /// <returns>What's at <paramref name="path"/> now.</returns>
    public ProtectableState MarkLost(string path, ICollection<(string Path, ProtectLoss Reason)> named)
    {
        var unprotected = _unprotected ?? throw new InvalidOperationException("nothing is lost before the first look");
        var state = ProtectableState.Absent;
        for (var i = 0; i < paths.Count; i++)
        {
            var at = paths[i].Path!;
            if (!IsAtOrBelow(at, path))
                continue;
            var now = Classify(paths[i]);
            if (at == path)
                state = now;
            if (_ids[i] >= 0)
            {
                _ids[i] = -1;
                unprotected.Add(paths[i]);
                _states.Add(now);
            }
            Name(i, LossOf(now), named);
        }
        return state;
    }

    /// <summary>Takes up, after the first look, where the run of pen-proxy before this one in the session left off:
    /// the losses it recorded are this run's too, and each path whose mount it last found on top lost it while no
    /// run watched it where no mount protects the path now, or where the mount that does isn't the one that run
    /// recorded; where that can't be told, the path is taken as possibly lost.</summary>
    /// <param name="previous">That run's record, checked to be for these paths in this order; or null where it can't
    /// be read, when each path is taken as protected by a mount this run can't tell from the one there now.</param>
    /// <param name="named">Where to add each path made read-only whose protection that took away (the path itself,
    /// or each below a directory bound over itself) with how, as <see cref="MarkLost"/> does.</param>
    /// <returns>The paths whose mounts were lost meanwhile, or may have been, with how, and whether a mount protects
    /// each now.</returns>
    public IReadOnlyList<(string Path, ProtectLoss Reason, bool ProtectedNow)> TakeLostSince(
        ProtectRecord? previous, ICollection<(string Path, ProtectLoss Reason)> named)
    {
        if (_unprotected is null)
            throw new InvalidOperationException("nothing is lost before the first look");
        if (previous is not null)
        {
            for (var i = 0; i < paths.Count; i++)
                _lost[i] = previous.Paths[i].Lost;
        }
        List<(string Path, ProtectLoss Reason, bool ProtectedNow)> lost = [];
        for (var i = 0; i < paths.Count; i++)
        {
            var before = previous?.Paths[i];
            if (before is { State: ProtectMountState.Unprotected })
                continue;
            if (LossSince(before, i) is not { } reason)
                continue;
            var path = paths[i].Path!;
            lost.Add((path, reason, _ids[i] >= 0));
            for (var j = 0; j < paths.Count; j++)
            {
                if (IsAtOrBelow(paths[j].Path!, path))
                    Name(j, reason is ProtectLoss.Unverified ? reason : LossOf(Classify(paths[j])), named);
            }
        }
        return lost;
    }

    /// <summary>Takes each path made read-only that no mount protected at the session's first look as lost: the
    /// entrypoint runs the agent only once start.sh has protected each, so its protection went after that.</summary>
    /// <param name="named">Where to add each, with how, by what's at it now, as <see cref="MarkLost"/> does.</param>
    /// <returns>The paths, with how.</returns>
    /// <remarks>Only for the session's first run: a later one finds the paths the run before left unprotected
    /// unprotected too, and its record says why (<see cref="TakeLostSince"/>). <c>Protect:Paths</c> names only paths
    /// that were there when the session started, so a missing protected file, which nothing mounts, is never one.
    /// </remarks>
    public IReadOnlyList<(string Path, ProtectLoss Reason)> TakeUnprotectedAtFirstLook(
        ICollection<(string Path, ProtectLoss Reason)> named)
    {
        if (_unprotected is null)
            throw new InvalidOperationException("nothing is lost before the first look");
        List<(string Path, ProtectLoss Reason)> lost = [];
        for (var i = 0; i < paths.Count; i++)
        {
            if (_ids[i] >= 0 || paths[i].Kind is not ProtectedPathKind.ReadOnly)
                continue;
            var reason = LossOf(Classify(paths[i]));
            lost.Add((paths[i].Path!, reason));
            Name(i, reason, named);
        }
        return lost;
    }

    /// <summary>Makes the record of what this run found, for the next run (<see cref="TakeLostSince"/>) and the
    /// session's end.</summary>
    /// <param name="tree">The project dir, which holds every protected path.</param>
    /// <param name="runStarted">When this run started watching.</param>
    public ProtectRecord ToRecord(string tree, DateTimeOffset runStarted)
    {
        var entries = new ProtectRecordEntry[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            var state = StateOf(i);
            entries[i] = new(
                paths[i].Path![(tree.Length + 1)..],
                paths[i].Kind is ProtectedPathKind.ReadOnly,
                state,
                state is ProtectMountState.Protected ? _identities[i] : null,
                _lost[i]);
        }
        return new(tree, runStarted, entries);
    }

    /// <summary>Tells whether <paramref name="record"/> is one for these paths, in this order, under
    /// <paramref name="tree"/>.</summary>
    public bool IsRecordOfThese(ProtectRecord record, string tree)
    {
        if (record.Tree != tree || record.Paths.Count != paths.Count)
            return false;
        for (var i = 0; i < paths.Count; i++)
        {
            var entry = record.Paths[i];
            if (tree.Length + 1 + entry.Path.Length != paths[i].Path!.Length
                || !paths[i].Path!.EndsWith(entry.Path, StringComparison.Ordinal)
                || paths[i].Path![tree.Length] != '/'
                || entry.ReadOnly != (paths[i].Kind is ProtectedPathKind.ReadOnly))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Looks at each of <see cref="Unprotected"/> as it's now in pen-proxy's container.</summary>
    /// <returns>The first path start.sh can protect now, and whether what's at any changed since the last look.
    /// </returns>
    public UnprotectedLook LookAtUnprotected()
    {
        _newlyRefused.Clear();
        string? protectable = null;
        var changed = false;
        for (var i = 0; i < (_unprotected?.Count ?? 0); i++)
        {
            var path = _unprotected![i];
            var now = Classify(path);
            if (now != _states[i])
            {
                changed = true;
                if (now is ProtectableState.Refused)
                    _newlyRefused.Add(path.Path!);
                _states[i] = now;
            }
            if (now is ProtectableState.Protectable)
                protectable ??= path.Path;
        }
        return new(protectable, changed);
    }

    /// <summary>Tells how the path at <paramref name="index"/>, which <paramref name="before"/> doesn't say was
    /// unprotected, lost its protection since the run before this one last looked.</summary>
    /// <returns>How, or null where the mount the run before recorded protects it still.</returns>
    private ProtectLoss? LossSince(ProtectRecordEntry? before, int index)
    {
        if (_ids[index] < 0)
            return LossOf(Classify(paths[index]));
        if (before is not { State: ProtectMountState.Protected, Mount: { } was } || _identities[index] is not { } now)
            return ProtectLoss.Unverified;
        return was.IsSameAs(now) switch
        {
            true => null,
            false => ProtectLoss.Replaced,
            null => ProtectLoss.Unverified,
        };
    }

    /// <summary>Tells whether a mount protects the path at <paramref name="index"/>, as far as this run has looked.
    /// </summary>
    private ProtectMountState StateOf(int index)
    {
        if (_unprotected is null)
            return ProtectMountState.Unknown;
        return _ids[index] >= 0 ? ProtectMountState.Protected : ProtectMountState.Unprotected;
    }

    /// <summary>Tells what <c>pen-mount --protect</c> would make of <paramref name="path"/> as it's now in
    /// pen-proxy's container, walking it as pen-mount does, with no symlink on the way or at it.</summary>
    /// <remarks>A directory on the way that can't be stat'ed (as nothing is there) is taken as absent, though
    /// pen-mount fails on one it may not search; so is one that isn't a directory, which pen-mount finds absent.
    /// </remarks>
    internal ProtectableState Classify(ProtectedPath path)
    {
        var at = path.Path!;
        for (var end = at.IndexOf('/', 1); end >= 0; end = at.IndexOf('/', end + 1))
        {
            if (!statEntry(at[..end], out var parent))
                return ProtectableState.Absent;
            if (parent.Type is FileHandleType.SymbolicLink)
                return ProtectableState.Refused;
            if (parent.Type is not FileHandleType.Directory)
                return ProtectableState.Absent;
        }
        if (!statEntry(at, out var entry))
            return ProtectableState.Absent;
        return entry.Type is FileHandleType.Directory
            || (path.Kind is ProtectedPathKind.ReadOnly && entry.Type is FileHandleType.RegularFile)
                ? ProtectableState.Protectable
                : ProtectableState.Refused;
    }

    /// <summary>Tells whether <paramref name="spelled"/>, where the mount table lists a mount, is another spelling of
    /// <paramref name="path"/> that names the same file, one that can't have two names, in pen-proxy's container: so
    /// the file system folds names, and a lookup of either reaches the mount.</summary>
    /// <remarks>Two names of one file that differ in case alone are one name on a file system that folds names, and
    /// on one that doesn't, hard links, which a directory can't have.</remarks>
    private bool IsRespelled(string spelled, string path) =>
        string.Equals(spelled, path, StringComparison.OrdinalIgnoreCase)
        && statEntry(spelled, out var found)
        && statEntry(path, out var named)
        && found.Stat.File == named.Stat.File
        && (found.Type is FileHandleType.Directory || (found.Type is FileHandleType.RegularFile && found.Links == 1));

    /// <summary>Names the path at <paramref name="index"/> as lost, with how, where it's made read-only and the record
    /// has no loss for it yet, or only an unverified one where <paramref name="reason"/> is plainer.</summary>
    private void Name(int index, ProtectLoss reason, ICollection<(string Path, ProtectLoss Reason)> named)
    {
        if (paths[index].Kind is not ProtectedPathKind.ReadOnly)
            return;
        if (_lost[index] is { } had && (had is not ProtectLoss.Unverified || reason is ProtectLoss.Unverified))
            return;
        _lost[index] = reason;
        named.Add((paths[index].Path!, reason));
    }

    /// <summary>Tells whether <paramref name="mount"/>, on top at the path at <paramref name="index"/>, protects it:
    /// it's read-only where the path is made read-only.</summary>
    private bool IsProtecting(int index, MountTable.Entry mount) =>
        mount.ReadOnly || paths[index].Kind is not ProtectedPathKind.ReadOnly;

    /// <summary>Tells whether <paramref name="at"/> is <paramref name="path"/> or a path below it.</summary>
    private static bool IsAtOrBelow(string at, string path) =>
        at == path
        || (at.StartsWith(path, StringComparison.Ordinal) && at.Length > path.Length && at[path.Length] == '/');

    /// <summary>Gives how a path lost its protection, by what's at it now.</summary>
    private static ProtectLoss LossOf(ProtectableState state) => state switch
    {
        ProtectableState.Protectable => ProtectLoss.Replaced,
        ProtectableState.Refused => ProtectLoss.Unprotectable,
        _ => ProtectLoss.Removed,
    };

    /// <summary>Notes the mount on top at each path, or under another spelling of it
    /// (<see cref="IsRespelled"/>), and which it is; the paths with none, or with a writable one where
    /// they're made read-only, are <see cref="Unprotected"/>.</summary>
    private void Identify(MountTable mounts)
    {
        _unprotected = [];
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i].Path!;
            var top = mounts.TopAt(path);
            if (top is null)
            {
                foreach (var mount in mounts.Entries)
                {
                    if (mount.MountPoint != path && IsRespelled(mount.MountPoint, path)
                        && mounts.TopAt(mount.MountPoint)?.Id == mount.Id)
                    {
                        top = mount;
                        break;
                    }
                }
            }
            if (top is not null && !IsProtecting(i, top))
                top = null;
            _ids[i] = top?.Id ?? -1;
            _devices[i] = top?.Device;
            if (top is null)
            {
                _unprotected.Add(paths[i]);
                _states.Add(Classify(paths[i]));
                continue;
            }
            // The mount the lookup reaches must be the one the table showed on top, read a moment before.
            var identity = target.IdentifyMountAt(path);
            _identities[i] = identity?.Id == top.Id ? identity : null;
        }
    }
}

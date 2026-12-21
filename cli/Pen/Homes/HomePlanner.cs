namespace Pen.Homes;

/// <summary>Plans how a repo's sandbox home follows its layers, at the paths they supply and the manifest names, and
/// how one managed path is reset. It reads nothing and changes nothing.</summary>
/// <remarks>
/// <para>
/// Only bytes and the owner executable bit are compared. A file Pen installed or adopted follows the highest layer
/// that supplies it while the home's copy is what Pen last put there; once the home changes or deletes it, it's the
/// home's until reset. A file the home has that differs from its source when first met is the home's from the start.
/// Pen never removes anything but an unchanged copy of its own or an empty directory it manages, and never opens or
/// follows a symlink or special file.
/// </para>
/// <para>
/// A path the manifest records as local or deleted masks everything below it until reset. A path or a directory above
/// it that couldn't be looked at is skipped with its subtree, and its siblings go on. So is a path whose name the home
/// may hold under another spelling: one its directory's listing lacks while a name there differs by case alone or a
/// lookup finds something, or one a lookup finds in a directory whose names, the home's own included, couldn't be
/// listed. Where a layer couldn't be read, nothing is decided from it or a lower layer.
/// </para>
/// </remarks>
/// <param name="manifest">What Pen manages in the home.</param>
/// <param name="sources">The layers.</param>
/// <param name="observed">What the home has at each of <see cref="ListIncomingPaths"/>, the home itself among them as a
/// directory with its names; a path it lacks counts as one that couldn't be looked at, and a home without its names
/// as a directory whose names couldn't be listed. Each is looked up by name even where its directory's listing lacks
/// it, so where the file system folds names, what it finds under another spelling is reported.</param>
internal sealed class HomePlanner(
    HomeManifest manifest,
    HomeSources sources,
    IReadOnlyDictionary<string, ObservedEntry> observed)
{
    /// <summary>Lists the paths a refresh or reset looks at: the home itself (<see cref="HomePath.Root"/>), then each
    /// path a layer names or the manifest records, and each directory above them, parents first.</summary>
    /// <remarks>The scan of the home gives an <see cref="ObservedEntry"/> for each, with a directory's names, the
    /// home's own included: where the file system folds names, a lookup can't tell a name from the home's under
    /// another spelling, so nothing found below a directory whose names aren't known is planned over.</remarks>
    public static IReadOnlyList<string> ListIncomingPaths(HomeManifest manifest, HomeSources sources)
    {
        List<string> paths = [HomePath.Root];
        Collect(PathNode.Build(manifest, sources), paths);
        return paths;

        static void Collect(PathNode node, List<string> paths)
        {
            foreach (var child in node.Children)
            {
                paths.Add(child.Path);
                Collect(child, paths);
            }
        }
    }

    /// <summary>Plans a refresh of the whole home.</summary>
    public HomePlan PlanRefresh()
    {
        var pass = new Pass(manifest, sources, observed);
        pass.Refresh();
        return pass.ToPlan();
    }

    /// <summary>Plans a reset of <paramref name="path"/>, one managed path as written: the winning file or directory
    /// back in place of the home's, or the tracked override removed where every layer has withdrawn it.</summary>
    /// <remarks>Resetting a directory clears its mask: what's missing below it is put back, and files made again
    /// there and overrides of their own are kept. Nothing the reset doesn't manage is removed, and no populated
    /// directory.</remarks>
    public HomeResetResult PlanReset(string path)
    {
        if (!HomePath.IsValid(path))
            return new HomeResetResult.Refused(HomeResetRefusal.InvalidPath, path);
        return new Pass(manifest, sources, observed).Reset(path);
    }

    /// <summary>A path in the merged tree of the layers and the manifest.</summary>
    private sealed class PathNode(string path)
    {
        public string Path { get; } = path;

        public string Name { get; } = HomePath.GetName(path);

        public List<PathNode> Children { get; } = [];

        /// <summary>Builds the tree of every path a layer names or the manifest records, with each directory above
        /// them; children in ordinal order.</summary>
        /// <returns>The home's root.</returns>
        public static PathNode Build(HomeManifest manifest, HomeSources sources)
        {
            var root = new PathNode(HomePath.Root);
            Dictionary<string, PathNode> nodes = new(StringComparer.Ordinal) { [HomePath.Root] = root };
            foreach (var path in sources.EnumeratePaths().Concat(manifest.Entries.Select(entry => entry.Path)))
                Add(path);
            foreach (var node in nodes.Values)
                node.Children.Sort((first, second) => string.CompareOrdinal(first.Name, second.Name));
            return root;

            PathNode Add(string path)
            {
                if (nodes.TryGetValue(path, out var node))
                    return node;
                node = new PathNode(path);
                nodes[path] = node;
                Add(HomePath.GetParent(path)).Children.Add(node);
                return node;
            }
        }

        /// <summary>Finds the node at <paramref name="path"/>, or null.</summary>
        public PathNode? Find(string path)
        {
            var node = this;
            foreach (var name in path.Split('/'))
            {
                node = node.Children.Find(child => child.Name == name);
                if (node is null)
                    return null;
            }
            return node;
        }
    }

    /// <summary>How a path's directory stands, for what's below it.</summary>
    private enum ParentState
    {
        /// <summary>It's in the home: what's in it is what the scan found.</summary>
        Present,

        /// <summary>The plan makes it, so nothing is in it yet.</summary>
        Fresh,
    }

    /// <summary>What's at a path once the plan is done, as far as removing the directory holding it goes.</summary>
    private enum Remains
    {
        /// <summary>Nothing.</summary>
        Nothing,

        /// <summary>Something: what's there stays, or the plan puts something there.</summary>
        Something,

        /// <summary>Not known: the path, or something below it, was skipped.</summary>
        Unknown,
    }

    /// <summary>What a path's directory tells the visit of the path.</summary>
    /// <param name="Parent">How the directory stands.</param>
    /// <param name="Listing">The names in it, where it's present and they're known.</param>
    /// <param name="FoldedListing">The same names, compared without case.</param>
    /// <param name="Restoring">Whether a followed path that's missing is put back rather than taken as deleted: below
    /// a directory being reset, which clears the mask on what's below it. Elsewhere, below a directory the plan makes
    /// too, a followed path that's missing was deleted with its directory.</param>
    private readonly record struct Context(
        ParentState Parent,
        IReadOnlySet<string>? Listing,
        IReadOnlySet<string>? FoldedListing,
        bool Restoring)
    {
        public static Context Fresh(bool restoring) => new(ParentState.Fresh, null, null, restoring);

        public static Context In(ObservedEntry directory, bool restoring) =>
            new(ParentState.Present, directory.Children,
                directory.Children is { } names ? Fold(names) : null, restoring);

        /// <summary>Gets <paramref name="names"/> compared without case, built once for each listing.</summary>
        private static HashSet<string> Fold(IReadOnlySet<string> names) => new(names, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>One plan's work, and what it has collected.</summary>
    private sealed class Pass(
        HomeManifest manifest,
        HomeSources sources,
        IReadOnlyDictionary<string, ObservedEntry> observed)
    {
        private readonly Dictionary<string, ManagedEntry> _base =
            manifest.Entries.ToDictionary(entry => entry.Path, StringComparer.Ordinal);

        private readonly PathNode _root = PathNode.Build(manifest, sources);
        private readonly Dictionary<string, ManagedEntry?> _updates = new(StringComparer.Ordinal);
        private readonly List<HomeAction> _actions = [];
        private readonly List<HomeWarning> _warnings = [];
        private readonly HashSet<(HomeLayer, string)> _unknownWarned = [];

        public void Refresh()
        {
            var top = Context.In(ObserveRoot(), restoring: false);
            foreach (var child in _root.Children)
                Visit(child, top);
        }

        public HomeResetResult Reset(string path)
        {
            if (!_base.ContainsKey(path))
                return new HomeResetResult.Refused(HomeResetRefusal.NotManaged, path);
            foreach (var ancestor in HomePath.EnumerateAncestors(path))
            {
                if (_base.GetValueOrDefault(ancestor) is { IsOverride: true })
                    return new HomeResetResult.Refused(HomeResetRefusal.MaskedByAncestor, ancestor);
            }
            var winner = sources.Resolve(path);
            if (winner is SourceWinner.Unknown unknown)
            {
                return new HomeResetResult.Refused(HomeResetRefusal.SourceUncertain, path)
                {
                    Problems = [DescribeUnknown(unknown)],
                };
            }
            var (found, parentThere, collision) = ObserveThroughAncestors(path);
            if (collision is not null)
                return new HomeResetResult.Refused(HomeResetRefusal.Inaccessible, path) { Problems = [collision] };
            if (found.Kind is ObservedKind.Inaccessible or ObservedKind.BlockedParent)
            {
                return new HomeResetResult.Refused(HomeResetRefusal.Inaccessible, path)
                {
                    Problems = [new(HomeWarningKind.Inaccessible, path) { Found = found.Kind }],
                };
            }
            if (!parentThere && winner is not SourceWinner.Absent)
                return new HomeResetResult.Refused(HomeResetRefusal.ParentMissing, path);

            // The node is there: the manifest records the path.
            var node = _root.Find(path) ?? throw new InvalidOperationException("a managed path isn't in the tree");
            var refusal = ResetAt(node, found, winner);
            if (refusal == HomeResetRefusal.Populated)
                return new HomeResetResult.Refused(HomeResetRefusal.Populated, path);
            List<HomeWarning> unknowns = [.. _warnings.Where(warning => warning.Kind == HomeWarningKind.SourceUnknown)];
            if (unknowns.Count > 0)
                return new HomeResetResult.Refused(HomeResetRefusal.SourceUncertain, path) { Problems = unknowns };
            List<HomeWarning> skipped =
            [
                .. _warnings.Where(warning => warning.Kind is HomeWarningKind.Inaccessible
                    or HomeWarningKind.NameCollision),
            ];
            if (skipped.Count > 0)
                return new HomeResetResult.Refused(HomeResetRefusal.Inaccessible, path) { Problems = skipped };
            if (refusal is { } reason)
            {
                // Nothing below it was skipped, but its names couldn't be listed, so it may hold the home's own.
                return new HomeResetResult.Refused(reason, path)
                {
                    Problems = [new(HomeWarningKind.Inaccessible, path) { Found = ObservedKind.Directory }],
                };
            }
            return new HomeResetResult.Planned(ToPlan());
        }

        public HomePlan ToPlan()
        {
            List<ManagedEntryUpdate> updates = [];
            foreach (var (path, entry) in _updates.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (entry != _base.GetValueOrDefault(path))
                    updates.Add(new(path, entry));
            }
            return new HomePlan(manifest, updates, _actions, _warnings);
        }

        /// <summary>Plans one path and what's below it.</summary>
        /// <returns>What will be at the path once the plan is done.</returns>
        private Remains Visit(PathNode node, Context context)
        {
            var path = node.Path;
            var winner = sources.Resolve(path);
            if (winner is SourceWinner.Unknown unknown)
            {
                WarnUnknown(unknown);
                return Remains.Unknown;
            }
            var entry = _base.GetValueOrDefault(path);
            // A recorded override or deletion is kept, whatever is there, and masks everything below it.
            if (entry is { IsOverride: true })
                return Remains.Something;
            // What Pen neither manages nor is supplied at a path it can't look at is the home's, and stays.
            var untracked = entry is null && winner is SourceWinner.Absent;
            if (FindsAlias(path, context, out var alias))
            {
                if (untracked)
                    return Remains.Something;
                _warnings.Add(new(HomeWarningKind.NameCollision, path) { Found = alias });
                return Remains.Unknown;
            }
            var found = Observe(node, context);
            if (found.Kind is ObservedKind.Inaccessible or ObservedKind.BlockedParent)
            {
                if (untracked)
                    return Remains.Something;
                _warnings.Add(new(HomeWarningKind.Inaccessible, path) { Found = found.Kind });
                return Remains.Unknown;
            }
            if (context.Restoring && entry is not null && found.Kind == ObservedKind.Missing)
            {
                // Forgotten even if what's planned here fails, so the next refresh puts it back.
                entry = null;
                Update(path, null);
            }
            return winner switch
            {
                SourceWinner.File file => FollowFile(node, entry, found, file, context.Restoring),
                SourceWinner.Directory directory => FollowDirectory(node, entry, found, directory, context.Restoring),
                _ => Withdraw(node, entry, found, context.Restoring),
            };
        }

        /// <summary>Plans a path no layer supplies, whose entry follows or is null.</summary>
        private Remains Withdraw(PathNode node, ManagedEntry? entry, ObservedEntry found, bool restoring)
        {
            var path = node.Path;
            if (entry is null)
            {
                if (found.Kind == ObservedKind.Directory)
                    VisitChildren(node, Context.In(found, restoring));
                return found.Kind == ObservedKind.Missing ? Remains.Nothing : Remains.Something;
            }
            if (entry.Kind == ManagedKind.Directory)
                return WithdrawDirectory(node, entry, found, restoring);
            if (found.Kind == ObservedKind.File && found.File == entry.Installed)
            {
                Act(HomeActionKind.RemoveFile, path, found.ToFingerprint(), PathFingerprint.Missing, null);
                return Remains.Nothing;
            }
            if (found.Kind == ObservedKind.Missing)
            {
                Update(path, entry with { State = ManagedState.Deleted });
                return Remains.Nothing;
            }
            KeepLocal(entry with { State = ManagedState.Local }, found);
            return Remains.Something;
        }

        /// <summary>Plans a followed directory no layer supplies: removed once empty, forgotten if the home keeps
        /// something in it, and left as it is while that isn't known.</summary>
        private Remains WithdrawDirectory(PathNode node, ManagedEntry entry, ObservedEntry found, bool restoring)
        {
            switch (found.Kind)
            {
                case ObservedKind.Directory:
                    var inside = VisitChildrenAndCheckEmpty(node, found, restoring);
                    if (inside == Remains.Nothing)
                        RemoveDirectory(node.Path);
                    else if (inside == Remains.Something)
                        Update(node.Path, null);
                    return inside;
                case ObservedKind.Missing:
                    Update(node.Path, entry with { State = ManagedState.Deleted });
                    return Remains.Nothing;
                default:
                    KeepLocal(entry with { State = ManagedState.Local }, found);
                    return Remains.Something;
            }
        }

        /// <summary>Plans a path where a layer's file wins, whose entry follows or is null.</summary>
        private Remains FollowFile(
            PathNode node,
            ManagedEntry? entry,
            ObservedEntry found,
            SourceWinner.File source,
            bool restoring)
        {
            var path = node.Path;
            if (entry is { Kind: ManagedKind.Directory })
                return ReplaceDirectoryWithFile(node, entry, found, source, restoring);
            switch (found.Kind)
            {
                case ObservedKind.Missing when entry is null:
                    Install(path, source);
                    return Remains.Something;
                case ObservedKind.Missing:
                    Update(path, entry with { State = ManagedState.Deleted });
                    return Remains.Nothing;
                case ObservedKind.File when entry is null && found.File == source.Content:
                    // Adopted without rewriting it.
                    Update(path, ManagedEntry.FollowingFile(path, source.Layer, source.Content));
                    return Remains.Something;
                case ObservedKind.File when entry is not null && found.File == entry.Installed:
                    if (found.File == source.Content)
                    {
                        Update(path, ManagedEntry.FollowingFile(path, source.Layer, source.Content));
                    }
                    else
                    {
                        Act(HomeActionKind.ReplaceFile, path, found.ToFingerprint(), PathFingerprint.Of(source.Content),
                            source.Layer);
                    }
                    return Remains.Something;
                default:
                    KeepLocal(entry is null
                        ? ManagedEntry.LocalFromTheStart(path, ManagedKind.File, source.Layer)
                        : entry with { State = ManagedState.Local }, found);
                    return Remains.Something;
            }
        }

        /// <summary>Plans a followed directory whose layers now supply a file: replaced once it's empty, kept local
        /// while the home keeps something in it, and left as it is while that isn't known.</summary>
        private Remains ReplaceDirectoryWithFile(
            PathNode node,
            ManagedEntry entry,
            ObservedEntry found,
            SourceWinner.File source,
            bool restoring)
        {
            switch (found.Kind)
            {
                case ObservedKind.Directory:
                    switch (VisitChildrenAndCheckEmpty(node, found, restoring))
                    {
                        case Remains.Nothing:
                            RemoveDirectory(node.Path);
                            Install(node.Path, source);
                            return Remains.Something;
                        case Remains.Something:
                            KeepLocal(ManagedEntry.LocalFromTheStart(node.Path, ManagedKind.File, source.Layer), found);
                            return Remains.Something;
                        default:
                            return Remains.Unknown;
                    }
                case ObservedKind.Missing:
                    Update(node.Path, entry with { State = ManagedState.Deleted });
                    return Remains.Nothing;
                default:
                    KeepLocal(entry with { State = ManagedState.Local }, found);
                    return Remains.Something;
            }
        }

        /// <summary>Plans a path where a directory wins, whose entry follows or is null.</summary>
        private Remains FollowDirectory(
            PathNode node,
            ManagedEntry? entry,
            ObservedEntry found,
            SourceWinner.Directory source,
            bool restoring)
        {
            var path = node.Path;
            var following = ManagedEntry.FollowingDirectory(path, source.Layer);
            if (entry is { Kind: ManagedKind.File })
                return ReplaceFileWithDirectory(node, entry, found, following, restoring);
            switch (found.Kind)
            {
                case ObservedKind.Missing when entry is null:
                    Act(HomeActionKind.CreateDirectory, path, PathFingerprint.Missing, PathFingerprint.Directory,
                        source.Layer);
                    VisitChildren(node, Context.Fresh(restoring));
                    return Remains.Something;
                case ObservedKind.Missing:
                    Update(path, entry with { State = ManagedState.Deleted });
                    return Remains.Nothing;
                case ObservedKind.Directory:
                    // Found already there, or Pen's own.
                    Update(path, following);
                    VisitChildren(node, Context.In(found, restoring));
                    return Remains.Something;
                default:
                    KeepLocal(entry is null
                        ? ManagedEntry.LocalFromTheStart(path, ManagedKind.Directory, source.Layer)
                        : entry with { State = ManagedState.Local }, found);
                    return Remains.Something;
            }
        }

        /// <summary>Plans a followed file whose layers now supply a directory: replaced while it's unchanged.</summary>
        private Remains ReplaceFileWithDirectory(
            PathNode node,
            ManagedEntry entry,
            ObservedEntry found,
            ManagedEntry following,
            bool restoring)
        {
            var path = node.Path;
            switch (found.Kind)
            {
                case ObservedKind.File when found.File == entry.Installed:
                    Act(HomeActionKind.RemoveFile, path, found.ToFingerprint(), PathFingerprint.Missing, null);
                    Act(HomeActionKind.CreateDirectory, path, PathFingerprint.Missing, PathFingerprint.Directory,
                        following.Layer);
                    VisitChildren(node, Context.Fresh(restoring));
                    return Remains.Something;
                case ObservedKind.Missing:
                    Update(path, entry with { State = ManagedState.Deleted });
                    return Remains.Nothing;
                case ObservedKind.Directory:
                    // The home made the directory its layers now supply: found already there.
                    Update(path, following);
                    VisitChildren(node, Context.In(found, restoring));
                    return Remains.Something;
                default:
                    KeepLocal(entry with { State = ManagedState.Local }, found);
                    return Remains.Something;
            }
        }

        /// <summary>Plans the reset of a managed path whose directory the home has, unless nothing is to be there.
        /// </summary>
        /// <returns>Why it can't be made, where it would have to remove a directory that isn't known to be empty;
        /// otherwise null.</returns>
        private HomeResetRefusal? ResetAt(PathNode node, ObservedEntry found, SourceWinner winner)
        {
            var path = node.Path;
            switch (winner)
            {
                case SourceWinner.File source:
                    if (found.Kind == ObservedKind.Directory)
                    {
                        if (FindWhyNotEmptied(node, found) is { } refusal)
                            return refusal;
                        RemoveDirectory(path);
                        Install(path, source);
                    }
                    else if (found.Kind == ObservedKind.Missing)
                    {
                        Install(path, source);
                    }
                    else if (found.File == source.Content)
                    {
                        Update(path, ManagedEntry.FollowingFile(path, source.Layer, source.Content));
                    }
                    else
                    {
                        Act(HomeActionKind.ReplaceFile, path, found.ToFingerprint(), PathFingerprint.Of(source.Content),
                            source.Layer);
                    }
                    return null;
                case SourceWinner.Directory source:
                    if (found.Kind == ObservedKind.Directory)
                    {
                        Update(path, ManagedEntry.FollowingDirectory(path, source.Layer));
                        VisitChildren(node, Context.In(found, restoring: true));
                        return null;
                    }
                    if (found.Kind != ObservedKind.Missing)
                        Act(HomeActionKind.RemoveFile, path, found.ToFingerprint(), PathFingerprint.Missing, null);
                    Act(HomeActionKind.CreateDirectory, path, PathFingerprint.Missing, PathFingerprint.Directory,
                        source.Layer);
                    VisitChildren(node, Context.Fresh(restoring: true));
                    return null;
                default:
                    if (found.Kind == ObservedKind.Directory)
                    {
                        if (FindWhyNotEmptied(node, found) is { } refusal)
                            return refusal;
                        RemoveDirectory(path);
                    }
                    else if (found.Kind == ObservedKind.Missing)
                    {
                        Update(path, null);
                    }
                    else
                    {
                        Act(HomeActionKind.RemoveFile, path, found.ToFingerprint(), PathFingerprint.Missing, null);
                    }
                    return null;
            }
        }

        /// <summary>Plans what's below a directory a reset removes.</summary>
        /// <returns>Why it can't be removed, or null.</returns>
        private HomeResetRefusal? FindWhyNotEmptied(PathNode node, ObservedEntry directory) =>
            VisitChildrenAndCheckEmpty(node, directory, restoring: true) switch
            {
                Remains.Nothing => null,
                Remains.Something => HomeResetRefusal.Populated,
                _ => HomeResetRefusal.Inaccessible,
            };

        private void VisitChildren(PathNode node, Context context)
        {
            foreach (var child in node.Children)
                Visit(child, context);
        }

        /// <summary>Plans what's below a directory in the home that's to be removed.</summary>
        /// <returns>What will be in it once the plan is done: <see cref="Remains.Something"/> where a name in it
        /// stays; otherwise <see cref="Remains.Unknown"/> where its names aren't known or one of them was skipped, so
        /// it's never taken to be empty or to hold something of the home's.</returns>
        private Remains VisitChildrenAndCheckEmpty(PathNode node, ObservedEntry directory, bool restoring)
        {
            HashSet<string> gone = new(StringComparer.Ordinal);
            HashSet<string> skipped = new(StringComparer.Ordinal);
            var context = Context.In(directory, restoring);
            foreach (var child in node.Children)
            {
                var remains = Visit(child, context);
                if (remains == Remains.Nothing)
                    gone.Add(child.Name);
                else if (remains == Remains.Unknown)
                    skipped.Add(child.Name);
            }
            if (directory.Children is not { } names)
                return Remains.Unknown;
            if (names.Any(name => !gone.Contains(name) && !skipped.Contains(name)))
                return Remains.Something;
            return names.Any(skipped.Contains) ? Remains.Unknown : Remains.Nothing;
        }

        /// <summary>Tells whether a path in a directory the home has may name something there under another
        /// spelling, rather than what its name says: the directory's listing lacks the name, and a lookup of the path
        /// found something or a name listed differs from its own by case alone; or the directory's names aren't
        /// known, and a lookup found something there, whose spelling the lookup can't tell.</summary>
        /// <param name="path">The path.</param>
        /// <param name="context">What its directory tells.</param>
        /// <param name="found">What a lookup of the path found there, if anything.</param>
        /// <remarks>A name that differs by Unicode normalization is left to the scan's lookup, as Pen has no
        /// normalization of its own here; a file system that folds names finds the file under the other spelling.
        /// The case check holds on a file system that doesn't fold names too, where both could be there: it errs on
        /// the side of leaving the home's file alone. Where the names aren't known, what couldn't be looked at is
        /// left to be reported as such.</remarks>
        private bool FindsAlias(string path, Context context, out ObservedKind? found)
        {
            found = null;
            if (context.Parent != ParentState.Present)
                return false;
            var name = HomePath.GetName(path);
            var lookup = observed.GetValueOrDefault(path);
            if (context is { Listing: { } names, FoldedListing: { } folded })
            {
                if (names.Contains(name))
                    return false;
                found = lookup is { Kind: not ObservedKind.Missing } ? lookup.Kind : null;
                return found is not null || folded.Contains(name);
            }
            if (lookup?.Kind is null or ObservedKind.Missing or ObservedKind.Inaccessible or ObservedKind.BlockedParent)
                return false;
            found = lookup.Kind;
            return true;
        }

        /// <summary>Finds what the home itself is, as a directory: one whose names aren't known where the scan didn't
        /// report them.</summary>
        private ObservedEntry ObserveRoot() =>
            observed.GetValueOrDefault(HomePath.Root) is { Kind: ObservedKind.Directory } root
                ? root
                : ObservedEntry.OfDirectory(null);

        /// <summary>Finds what's at a path, from what its directory tells.</summary>
        private ObservedEntry Observe(PathNode node, Context context)
        {
            if (context.Parent == ParentState.Fresh)
                return ObservedEntry.Missing;
            // A name the listing lacks is missing only where the lookup says so: under another normalization, the
            // listing's spelling can differ from the path's without either folding to the other by case.
            return observed.GetValueOrDefault(node.Path) ?? ObservedEntry.Inaccessible;
        }

        /// <summary>Finds what's at a path from the top of the home down, for a reset.</summary>
        /// <returns>What's there, whether the directory holding it is there, and the warning for a name on the way
        /// that may be another's under another spelling, if any.</returns>
        private (ObservedEntry Found, bool ParentThere, HomeWarning? Collision) ObserveThroughAncestors(string path)
        {
            List<string> ancestors = [HomePath.Root, .. HomePath.EnumerateAncestors(path)];
            for (var i = 0; i < ancestors.Count; i++)
            {
                var ancestor = i == 0
                    ? ObserveRoot()
                    : observed.GetValueOrDefault(ancestors[i]) ?? ObservedEntry.Inaccessible;
                switch (ancestor.Kind)
                {
                    case ObservedKind.Directory:
                        var next = i + 1 < ancestors.Count ? ancestors[i + 1] : path;
                        if (FindsAlias(next, Context.In(ancestor, restoring: true), out var alias))
                        {
                            var collision = new HomeWarning(HomeWarningKind.NameCollision, next) { Found = alias };
                            return (ObservedEntry.Missing, false, collision);
                        }
                        if (ancestor.Children is not { } names || names.Contains(HomePath.GetName(next)))
                            continue;
                        return (ObservedEntry.Missing, next == path, null);
                    case ObservedKind.Missing:
                        return (ObservedEntry.Missing, false, null);
                    default:
                        return (ObservedEntry.BlockedParent, false, null);
                }
            }
            return (observed.GetValueOrDefault(path) ?? ObservedEntry.Inaccessible, true, null);
        }

        private void RemoveDirectory(string path) =>
            Act(HomeActionKind.RemoveDirectory, path, PathFingerprint.Directory, PathFingerprint.Missing, null);

        private void Install(string path, SourceWinner.File source) =>
            Act(HomeActionKind.InstallFile, path, PathFingerprint.Missing, PathFingerprint.Of(source.Content),
                source.Layer);

        /// <summary>Records <paramref name="local"/> as the home's own, warning where it's not what its source
        /// supplies: this is the only time it's warned of, as a local entry is never looked at again until reset.
        /// </summary>
        private void KeepLocal(ManagedEntry local, ObservedEntry found)
        {
            Update(local.Path, local);
            HomeWarningKind? warning = (local.Kind, found.Kind) switch
            {
                (ManagedKind.Directory, not ObservedKind.Directory) => HomeWarningKind.NotADirectory,
                (ManagedKind.File, ObservedKind.Directory) => HomeWarningKind.DirectoryInPlaceOfFile,
                (ManagedKind.File, ObservedKind.Symlink or ObservedKind.Special) => HomeWarningKind.NotARegularFile,
                _ => null,
            };
            if (warning is { } kind)
                _warnings.Add(new(kind, local.Path) { Found = found.Kind });
        }

        private void Update(string path, ManagedEntry? entry) => _updates[path] = entry;

        private void Act(
            HomeActionKind kind,
            string path,
            PathFingerprint before,
            PathFingerprint after,
            HomeLayer? source) =>
            _actions.Add(new(kind, path, before, after, source));

        private void WarnUnknown(SourceWinner.Unknown unknown)
        {
            if (_unknownWarned.Add((unknown.Layer, unknown.Root)))
                _warnings.Add(DescribeUnknown(unknown));
        }

        private static HomeWarning DescribeUnknown(SourceWinner.Unknown unknown) =>
            new(HomeWarningKind.SourceUnknown, unknown.Root) { Layer = unknown.Layer, Problem = unknown.Problem };
    }
}

using System.Text;
using Pen.Homes;

namespace Pen.Tests;

/// <summary>Builds a layer's snapshot for HomePlanner's tests, adding each directory above what it names.</summary>
internal sealed class FakeLayer(HomeLayer layer)
{
    private readonly Dictionary<string, FileFingerprint> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceProblem> _unknown = new(StringComparer.Ordinal);

    public static FakeLayer Defaults() => new(HomeLayer.Defaults);
    public static FakeLayer Inherited() => new(HomeLayer.Inherited);
    public static FakeLayer Seed() => new(HomeLayer.Seed);

    public FakeLayer File(string path, string content, bool executable = false)
    {
        AddParents(path);
        _files[path] = FakeHome.Fingerprint(content, executable);
        return this;
    }

    public FakeLayer Dir(string path)
    {
        AddParents(path);
        _directories.Add(path);
        return this;
    }

    public FakeLayer Unknown(string path, SourceProblem problem)
    {
        if (path != HomePath.Root)
            AddParents(path);
        if (problem == SourceProblem.IncompleteListing && path != HomePath.Root)
            _directories.Add(path);
        _unknown[path] = problem;
        return this;
    }

    public HomeLayerSnapshot Build() => HomeLayerSnapshot.Create(layer, _files, _directories, _unknown);

    /// <summary>Merges <paramref name="layers"/>, each layer not among them confirmed empty.</summary>
    public static HomeSources Sources(params FakeLayer[] layers)
    {
        List<HomeLayerSnapshot> given = [.. layers.Select(fake => fake.Build())];
        var empty = Enum.GetValues<HomeLayer>().Where(layer => given.All(snapshot => snapshot.Layer != layer));
        return new HomeSources([.. given, .. empty.Select(HomeLayerSnapshot.Empty)]);
    }

    private void AddParents(string path)
    {
        foreach (var ancestor in HomePath.EnumerateAncestors(path))
            _directories.Add(ancestor);
    }
}

/// <summary>A home in memory: files, directories, symlinks, special files, paths that can't be looked at and
/// directories whose names can't be listed, which a plan's actions are applied to as Pen's would be, each only over
/// what it expects.</summary>
internal sealed class FakeHome
{
    private static readonly Dictionary<string, string> Contents = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, Item> _items = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unlistable = new(StringComparer.Ordinal);

    public static FileFingerprint Fingerprint(string content, bool executable = false)
    {
        var fingerprint = FileFingerprint.Of(Encoding.UTF8.GetBytes(content), executable);
        lock (Contents)
            Contents[fingerprint.Digest] = content;
        return fingerprint;
    }

    public FakeHome File(string path, string content, bool executable = false)
    {
        AddParents(path);
        _items[path] = new Item(ItemKind.File, content, executable);
        return this;
    }

    public FakeHome Dir(string path)
    {
        AddParents(path);
        _items[path] = new Item(ItemKind.Directory);
        return this;
    }

    public FakeHome Put(string path, ItemKind kind)
    {
        AddParents(path);
        _items[path] = new Item(kind);
        return this;
    }

    /// <summary>Removes the path and everything below it, as rm -rf in the sandbox would.</summary>
    public FakeHome Remove(string path)
    {
        var below = _items.Keys.Where(key => key == path || key.StartsWith(path + "/", StringComparison.Ordinal));
        foreach (var key in below.ToList())
            _items.Remove(key);
        return this;
    }

    /// <summary>Makes the names in a directory listable or not; what's in it can still be looked up by name.</summary>
    public FakeHome SetListable(string path, bool listable)
    {
        if (listable)
            _unlistable.Remove(path);
        else
            _unlistable.Add(path);
        return this;
    }

    public ItemKind? KindAt(string path) => _items.TryGetValue(path, out var item) ? item.Kind : null;

    public string? Read(string path) =>
        _items.TryGetValue(path, out var item) && item.Kind == ItemKind.File ? item.Content : null;

    public bool IsExecutable(string path) => _items.TryGetValue(path, out var item) && item.Executable;

    public IReadOnlyList<string> Paths => [.. _items.Keys];

    public Dictionary<string, ObservedEntry> Observe(IEnumerable<string> paths)
    {
        Dictionary<string, ObservedEntry> observed = new(StringComparer.Ordinal);
        foreach (var path in paths)
            observed[path] = ObserveAt(path);
        return observed;
    }

    /// <summary>Applies a plan's actions in order, skipping each at or below the path of one that failed.</summary>
    /// <returns>The actions done.</returns>
    public HashSet<HomeAction> Apply(HomePlan plan, Func<HomeAction, bool>? fails = null)
    {
        HashSet<HomeAction> done = [];
        List<string> failed = [];
        foreach (var action in plan.Actions)
        {
            if (failed.Any(path => action.Path == path || action.Path.StartsWith(path + "/", StringComparison.Ordinal)))
                continue;
            if (fails?.Invoke(action) == true)
            {
                failed.Add(action.Path);
                continue;
            }
            Assert.Equal(action.Before, ObserveAt(action.Path).ToFingerprint());
            switch (action.Kind)
            {
                case HomeActionKind.CreateDirectory:
                    Assert.Equal(ItemKind.Directory, ParentKind(action.Path));
                    _items[action.Path] = new Item(ItemKind.Directory);
                    break;
                case HomeActionKind.InstallFile or HomeActionKind.ReplaceFile:
                    Assert.Equal(ItemKind.Directory, ParentKind(action.Path));
                    string content;
                    lock (Contents)
                        content = Contents[action.After.Digest!];
                    _items[action.Path] = new Item(ItemKind.File, content, action.After.Executable);
                    break;
                case HomeActionKind.RemoveFile:
                    _items.Remove(action.Path);
                    break;
                case HomeActionKind.RemoveDirectory:
                    // As rmdir: a directory with anything left in it stays, and the action fails.
                    if (_items.Keys.Any(key => key.StartsWith(action.Path + "/", StringComparison.Ordinal)))
                    {
                        failed.Add(action.Path);
                        continue;
                    }
                    _items.Remove(action.Path);
                    break;
            }
            done.Add(action);
        }
        return done;
    }

    private ItemKind? ParentKind(string path)
    {
        var parent = HomePath.GetParent(path);
        return parent == HomePath.Root ? ItemKind.Directory : KindAt(parent);
    }

    private ObservedEntry ObserveAt(string path)
    {
        if (path == HomePath.Root)
            return ObservedEntry.OfDirectory(_unlistable.Contains(path) ? null : ListChildren(path));
        foreach (var ancestor in HomePath.EnumerateAncestors(path))
        {
            if (!_items.TryGetValue(ancestor, out var above))
                return ObservedEntry.Missing;
            if (above.Kind != ItemKind.Directory)
                return ObservedEntry.BlockedParent;
        }
        if (!_items.TryGetValue(path, out var item))
            return ObservedEntry.Missing;
        return item.Kind switch
        {
            ItemKind.File => ObservedEntry.OfFile(Fingerprint(item.Content!, item.Executable)),
            ItemKind.Directory => ObservedEntry.OfDirectory(_unlistable.Contains(path) ? null : ListChildren(path)),
            ItemKind.Symlink => ObservedEntry.Symlink,
            ItemKind.Special => ObservedEntry.Special,
            _ => ObservedEntry.Inaccessible,
        };
    }

    private HashSet<string> ListChildren(string path) =>
        [.. _items.Keys.Where(key => HomePath.GetParent(key) == path).Select(HomePath.GetName)];

    private void AddParents(string path)
    {
        foreach (var ancestor in HomePath.EnumerateAncestors(path))
        {
            if (!_items.ContainsKey(ancestor))
                _items[ancestor] = new Item(ItemKind.Directory);
        }
    }

    private sealed record Item(ItemKind Kind, string? Content = null, bool Executable = false);
}

public enum ItemKind
{
    File,
    Directory,
    Symlink,
    Special,
    Inaccessible,
}

/// <summary>A home and its manifest across refreshes, each one's manifest written and read back as Pen would.</summary>
internal sealed class HomeScenario
{
    public FakeHome Home { get; } = new();

    public static HomeIdentity Identity { get; } = new(1, 2, 3);

    public HomeManifest Manifest { get; private set; } = HomeManifest.Empty(Identity);

    public ManagedEntry? Entry(string path) => Manifest.Entries.FirstOrDefault(entry => entry.Path == path);

    public HomePlan Plan(params FakeLayer[] layers) => CreatePlanner(layers).PlanRefresh();

    /// <summary>Plans a refresh, applies it and commits what was done.</summary>
    public HomePlan Refresh(params FakeLayer[] layers) => Refresh(null, layers);

    public HomePlan Refresh(Func<HomeAction, bool>? fails, params FakeLayer[] layers)
    {
        var plan = Plan(layers);
        Commit(plan, fails);
        return plan;
    }

    public HomeResetResult PlanReset(string path, params FakeLayer[] layers) => CreatePlanner(layers).PlanReset(path);

    public HomePlan Reset(string path, params FakeLayer[] layers)
    {
        var result = PlanReset(path, layers);
        var plan = Assert.IsType<HomeResetResult.Planned>(result).Plan;
        Commit(plan, null);
        return plan;
    }

    /// <summary>Saves the plan's pending record, makes only its first <paramref name="made"/> actions, as a crash
    /// would leave it, and recovers the manifest from the record read back, as the next start would.</summary>
    /// <returns>The actions done.</returns>
    public HashSet<HomeAction> Interrupt(HomePlan plan, int made)
    {
        Assert.Null(plan.FindWhyNotCommittable());
        var record = HomePendingRecord.Parse(HomePendingRecord.For(plan).Format());
        HashSet<HomeAction> attempted = [.. plan.Actions.Take(made)];
        var done = Home.Apply(plan, action => !attempted.Contains(action));
        Assert.True(record.AppliesTo(Manifest));
        Manifest = HomeManifest.Parse(record.ComposeManifest(Manifest, done.Contains).Format());
        return done;
    }

    private void Commit(HomePlan plan, Func<HomeAction, bool>? fails)
    {
        Assert.Null(plan.FindWhyNotCommittable());
        var pending = HomePendingRecord.Parse(HomePendingRecord.For(plan).Format());
        Assert.Equal(plan.Actions, pending.Actions);
        Assert.Equal(plan.Updates, pending.Updates);
        Assert.Equal(Manifest.Generation, pending.BaseGeneration);
        var done = Home.Apply(plan, fails);
        var manifest = plan.ComposeManifest(done.Contains);
        Manifest = HomeManifest.Parse(manifest.Format());
        Assert.Equal(manifest.Entries, Manifest.Entries);
    }

    private HomePlanner CreatePlanner(FakeLayer[] layers)
    {
        var sources = FakeLayer.Sources(layers);
        var observed = Home.Observe(HomePlanner.ListIncomingPaths(Manifest, sources));
        return new HomePlanner(Manifest, sources, observed);
    }
}

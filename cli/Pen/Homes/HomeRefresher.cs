using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Pen.Platform;

namespace Pen.Homes;

/// <summary>Refreshes a repo's sandbox home from its layers, or resets one managed path, keeping its manifest and
/// pending record beside it in the project's runtime dir.</summary>
/// <remarks>
/// <para>
/// The records (<see cref="ManifestName"/>, <see cref="PendingName"/>) are the host user's, outside every sandbox
/// mount: the runtime dir itself is never mounted, only the home in it. Each is written whole into a new private file
/// (mode 600), synced, and renamed into place, and the runtime dir synced after.
/// </para>
/// <para>
/// Each refresh or reset first recovers one that was interrupted: a pending record a later manifest has committed is
/// deleted; otherwise each path it was changing is looked at, through descriptors without following a symlink, and
/// the actions found done are committed with its other changes (<see cref="HomePendingRecord.ComposeManifest"/>),
/// whatever else is there being the home's own. No bytes are put in place from the record: what wasn't done is
/// planned afresh from the layers. A manifest saved under the home's device as it was before is saved under its
/// device now only once the pending record is found sound. Then the plan is made; one that couldn't be committed is
/// skipped whole; otherwise its pending record is saved, its actions made (<see cref="HomeApplier"/>), what was done
/// committed, and the record deleted. Before either commits what was done, each directory it changed is synced
/// (<see cref="Native.Sync"/>), so a crash, or a power loss where the file system orders the syncs, never keeps a
/// manifest that counts as done a change it lost.
/// </para>
/// <para>
/// A home that isn't a directory the user owns, a record Pen can't trust (damaged, from another version, or about
/// another home or manifest), or a record that can't be read or saved stops it with a <see cref="PenException"/>
/// before anything is changed, or with what was changed recorded for the next one to recover, and says how to go on.
/// The caller holds the home idle: no session or writer uses it meanwhile.
/// </para>
/// </remarks>
/// <param name="host">The host, for the paths in messages.</param>
/// <param name="projectKey">The project whose home it is.</param>
internal sealed class HomeRefresher(HostEnv host, string projectKey)
{
    /// <summary>The manifest's name in the runtime dir.</summary>
    public const string ManifestName = "home-manifest.json";

    /// <summary>The pending record's name in the runtime dir.</summary>
    public const string PendingName = "home-pending.json";

    /// <summary>The start of the name a record is written under before it's renamed into place.</summary>
    internal const string TemporaryPrefix = ".home-record.";

    /// <summary>Why a record about another directory than the home is refused, naming the likely causes.</summary>
    private const string NotTheHome = "the home isn't the directory it was written for, as when the home is " +
        "removed and made again, or restored from a backup";

    private const string Starting = "not starting";
    private const string Resetting = "refusing to reset";
    private const string Explaining = "can't explain the sandbox home";

    /// <summary>Gets what's called with each action just before it's made (<see cref="HomeApplier.Looked"/>): for
    /// tests that change the home then, or stop the refresh there.</summary>
    internal Action<HomeAction>? Looked { get; init; }

    private string RuntimeDir => host.GetRuntimeDir(projectKey);

    /// <summary>Refreshes the home from <paramref name="layers"/>.</summary>
    /// <param name="layers">One for each layer.</param>
    /// <returns>What it did, and what it left as it was.</returns>
    /// <exception cref="PenException">The home or its records can't be used safely: the session mustn't start.
    /// </exception>
    public HomeUpdateResult Refresh(IReadOnlyList<StagedLayer> layers) => Update(layers, null, Starting);

    /// <summary>Resets <paramref name="path"/>, one managed path, to what <paramref name="layers"/> supply.</summary>
    /// <param name="layers">One for each layer.</param>
    /// <param name="path">The home-relative path, as written.</param>
    /// <returns>What it did, or why it was refused (<see cref="HomeUpdateResult.ResetRefused"/>).</returns>
    /// <exception cref="PenException">The home or its records can't be used safely.</exception>
    public HomeUpdateResult Reset(IReadOnlyList<StagedLayer> layers, string path) =>
        Update(layers, path, Resetting);

    /// <summary>Looks at the home and its records, and plans the refresh <paramref name="layers"/> would make,
    /// changing nothing: an interrupted refresh or reset is reported and what recovering it would commit planned from,
    /// but it isn't recovered.</summary>
    /// <param name="layers">One for each layer; or null to read the records alone.</param>
    /// <returns>The manifest as the next refresh would plan from it, and that plan.</returns>
    /// <exception cref="PenException">The home or its records can't be used safely, which would stop a start too.
    /// </exception>
    public HomePreview Preview(IReadOnlyList<StagedLayer>? layers)
    {
        using var home = Pin(Explaining);
        var records = ReadRecords(home, Explaining);
        if (layers is null)
            return new(records.Manifest, records.Pending, null);
        var sources = new HomeSources(layers.Select(layer => layer.Snapshot));
        var observed = HomeScanner.Observe(home, HomePlanner.ListIncomingPaths(records.Manifest, sources));
        var plan = new HomePlanner(records.Manifest, sources, observed).PlanRefresh();
        return new(records.Manifest, records.Pending, plan);
    }

    /// <summary>Opens the home, recovers any interrupted refresh or reset, and plans and makes one.</summary>
    /// <param name="layers">One for each layer.</param>
    /// <param name="resetPath">The path to reset, or null to refresh the whole home.</param>
    /// <param name="refusal">How a message stopping it starts.</param>
    private HomeUpdateResult Update(IReadOnlyList<StagedLayer> layers, string? resetPath, string refusal)
    {
        var sources = new HomeSources(layers.Select(layer => layer.Snapshot));
        using var home = Pin(refusal);
        var manifest = Recover(home, refusal, out var recovered);
        var observed = HomeScanner.Observe(home, HomePlanner.ListIncomingPaths(manifest, sources));
        var planner = new HomePlanner(manifest, sources, observed);
        HomePlan plan;
        if (resetPath is null)
        {
            plan = planner.PlanRefresh();
        }
        else
        {
            switch (planner.PlanReset(resetPath))
            {
                case HomeResetResult.Planned planned:
                    plan = planned.Plan;
                    break;
                case HomeResetResult.Refused refused:
                    return new() { Recovered = recovered, ResetRefused = refused };
                default:
                    throw new InvalidOperationException("a reset is planned or refused");
            }
        }
        if (!plan.ChangesAnything)
            return new() { Warnings = plan.Warnings, Recovered = recovered, Complete = true };
        if (plan.FindWhyNotCommittable() is { } reason)
            return new() { Warnings = plan.Warnings, Recovered = recovered, Skipped = reason };
        var finishing = resetPath is null ? refusal : $"couldn't finish resetting {Out.Field(resetPath)}";
        var applied = Commit(home, plan, layers, refusal, finishing);
        return new()
        {
            Warnings = [.. plan.Warnings, .. applied.Warnings],
            Recovered = recovered,
            Done = [.. plan.Actions.Where(applied.Done.Contains)],
            Complete = applied.Done.Count == plan.Actions.Count,
        };
    }

    /// <summary>Saves the plan's pending record, makes its actions, commits what was done and deletes the record.
    /// </summary>
    /// <param name="home">The home.</param>
    /// <param name="plan">The plan.</param>
    /// <param name="layers">The staged layers the actions copy from.</param>
    /// <param name="refusal">How a message stopping it before the home is changed starts.</param>
    /// <param name="finishing">How a message stopping it once the home may have been changed starts: the pending
    /// record is left, and the next refresh or reset finishes recording what was done.</param>
    private HomeApplyResult Commit(
        PinnedHome home, HomePlan plan, IReadOnlyList<StagedLayer> layers, string refusal, string finishing)
    {
        if (plan.Actions.Count == 0)
        {
            Save(home, ManifestName, plan.Manifest.Format(), refusal);
            return new(new HashSet<HomeAction>(), []);
        }
        Save(home, PendingName, HomePendingRecord.For(plan).Format(), refusal);
        var applied = new HomeApplier(home, layers) { Looked = Looked }.Apply(plan.Actions);
        SyncChanged(home, applied.Done, finishing);
        Save(home, ManifestName, plan.ComposeManifest(applied.Done.Contains).Format(), finishing);
        Delete(home, PendingName, finishing);
        return applied;
    }

    /// <summary>Reads the manifest, recovering an interrupted refresh or reset into it first.</summary>
    /// <param name="home">The home.</param>
    /// <param name="refusal">How a message stopping it starts.</param>
    /// <param name="recovered">Whether an interrupted one was recovered.</param>
    /// <returns>The manifest to plan from: an empty one where there's none yet.</returns>
    private HomeManifest Recover(PinnedHome home, string refusal, out bool recovered)
    {
        var records = ReadRecords(home, refusal);
        recovered = records.Done is not null;
        if (records.Done is { } done)
        {
            SyncChanged(home, done, refusal);
            Save(home, ManifestName, records.Manifest.Format(), refusal);
        }
        else
        {
            SaveRenumbered(home, records.Saved, records.Renumbered, refusal);
        }
        if (records.Pending)
            Delete(home, PendingName, refusal);
        return records.Manifest;
    }

    /// <summary>Reads the manifest and any pending record, and works out what recovering an interrupted refresh or
    /// reset would commit, changing nothing.</summary>
    /// <param name="home">The home.</param>
    /// <param name="refusal">How a message stopping it starts.</param>
    /// <exception cref="PenException">A record can't be read or trusted.</exception>
    private HomeRecords ReadRecords(PinnedHome home, string refusal)
    {
        var manifest = ReadManifest(home, refusal, out var renumbered);
        if (Read(home, PendingName, HomePendingRecord.MaxBytes, refusal) is not { } bytes)
            return new(manifest, manifest, renumbered, Pending: false, Done: null);
        HomePendingRecord record;
        try
        {
            record = HomePendingRecord.Parse(bytes);
        }
        catch (FormatException error)
        {
            throw Untrusted(home, PendingName, error.Message, refusal);
        }
        if (!record.Home.Names(home.Identity))
            throw Untrusted(home, PendingName, NotTheHome, refusal);
        // The manifest is under the home's identity as it is now.
        record = record with { Home = home.Identity };
        // Committed already: only its deletion was cut short.
        if (manifest.Generation > record.BaseGeneration)
            return new(manifest, manifest, renumbered, Pending: true, Done: null);
        if (!record.AppliesTo(manifest))
            throw Untrusted(home, PendingName, "it's about a later manifest than the one beside the home", refusal);
        var done = FindDone(home, record);
        HomeManifest composed;
        try
        {
            composed = record.ComposeManifest(manifest, done.Contains);
            composed.Format();
        }
        catch (FormatException error)
        {
            throw Untrusted(home, PendingName, error.Message, refusal);
        }
        return new(composed, manifest, renumbered, Pending: true, Done: done);
    }

    /// <summary>Reads the manifest, under the home's identity as it is now.</summary>
    /// <param name="home">The home.</param>
    /// <param name="refusal">How a message stopping it starts.</param>
    /// <param name="renumbered">Whether it was saved under the home's device as it was before (a reboot, say),
    /// which the caller saves anew once nothing stops it: a refused start writes nothing.</param>
    private HomeManifest ReadManifest(PinnedHome home, string refusal, out bool renumbered)
    {
        renumbered = false;
        if (Read(home, ManifestName, HomeManifest.MaxBytes, refusal) is not { } bytes)
            return HomeManifest.Empty(home.Identity);
        HomeManifest manifest;
        try
        {
            manifest = HomeManifest.Parse(bytes);
        }
        catch (FormatException error)
        {
            throw Untrusted(home, ManifestName, error.Message, refusal);
        }
        if (!manifest.Home.Names(home.Identity))
            throw Untrusted(home, ManifestName, NotTheHome, refusal);
        renumbered = manifest.Home != home.Identity;
        return manifest with { Home = home.Identity };
    }

    /// <summary>Saves <paramref name="manifest"/> where <paramref name="renumbered"/>: the same home, its device
    /// numbered anew since it was saved.</summary>
    /// <returns><paramref name="manifest"/>.</returns>
    private HomeManifest SaveRenumbered(PinnedHome home, HomeManifest manifest, bool renumbered, string refusal)
    {
        if (renumbered)
            Save(home, ManifestName, manifest.Format(), refusal);
        return manifest;
    }

    /// <summary>Finds the actions of an interrupted refresh or reset that were done.</summary>
    /// <remarks>Of a path's actions, the last whose result the path holds was done, with each before it. A path
    /// whose directory isn't a directory, that couldn't be looked at, or whose name its directory lists only under
    /// another spelling holds none of them.</remarks>
    private static HashSet<HomeAction> FindDone(PinnedHome home, HomePendingRecord record)
    {
        HashSet<HomeAction> done = [];
        Dictionary<string, HashSet<string>?> listings = new(StringComparer.Ordinal);
        foreach (var actions in record.Actions.GroupBy(action => action.Path, StringComparer.Ordinal))
        {
            if (Inspect(home, actions.Key, listings) is not { } holds)
                continue;
            var steps = actions.ToList();
            var last = steps.FindLastIndex(action => action.After == holds);
            for (var i = 0; i <= last; i++)
                done.Add(steps[i]);
        }
        return done;
    }

    /// <summary>Finds what's at <paramref name="path"/>, for recovery.</summary>
    /// <returns>Its fingerprint; or null where its directory is there but isn't one, it couldn't be looked at, or
    /// something is there that its directory doesn't list under its own name.</returns>
    private static PathFingerprint? Inspect(PinnedHome home, string path, Dictionary<string, HashSet<string>?> listings)
    {
        var parent = HomePath.GetParent(path);
        using var directory = HomeTree.OpenDirectory(home, parent, out var below);
        if (directory is null)
            return below == ObservedKind.Missing ? PathFingerprint.Missing : null;
        var name = HomePath.GetName(path);
        var look = HomeTree.Look(home, directory, name, listNames: false, out var entered);
        entered?.Dispose();
        if (look.Entry.Kind is ObservedKind.Inaccessible or ObservedKind.BlockedParent)
            return null;
        if (look.Entry.Kind == ObservedKind.Missing)
            return PathFingerprint.Missing;
        if (!listings.TryGetValue(parent, out var names))
        {
            names = HomeTree.ListNames(directory);
            listings[parent] = names;
        }
        return names is not null && names.Contains(name) ? look.Entry.ToFingerprint() : null;
    }

    /// <summary>Writes each directory of the home that <paramref name="done"/> changed to its disk, so a manifest
    /// counting them as done never outlasts their changes.</summary>
    /// <remarks>A directory that's gone was removed by one of them, which changed, and syncs, the directory that
    /// held it. One that can't be synced stops it, leaving the pending record for the next one to recover.</remarks>
    private void SyncChanged(PinnedHome home, IEnumerable<HomeAction> done, string refusal)
    {
        foreach (var path in done.Select(action => HomePath.GetParent(action.Path)).Distinct(StringComparer.Ordinal))
        {
            string? failure;
            try
            {
                failure = TrySyncDirectory(home, path) ? null : "it couldn't be opened";
            }
            catch (IOException exception)
            {
                failure = Out.Describe(exception);
            }
            if (failure is not null)
            {
                var shown = Out.Field(host.Display(Path.Combine(home.Path, path)));
                throw new PenException(
                    $"{refusal}: Pen couldn't write its changes in the sandbox home's directory {shown} to disk: " +
                        failure,
                    hint: "fix its permissions, then try again");
            }
        }
    }

    /// <summary>Syncs the home's directory at <paramref name="path"/>, unless it's gone.</summary>
    /// <returns>Whether it was synced or is gone; false where it couldn't be opened.</returns>
    /// <exception cref="IOException">fsync, or reopening it to read, failed.</exception>
    private static bool TrySyncDirectory(PinnedHome home, string path)
    {
        using var directory = HomeTree.OpenDirectory(home, path, out var below);
        if (directory is null)
            return below == ObservedKind.Missing;
        Native.SyncDirectory(directory);
        return true;
    }

    private PinnedHome Pin(string refusal)
    {
        if (PinnedHome.TryOpen(RuntimeDir, out var home, out var problem))
            return home;
        var path = Out.Field(host.Display(host.GetSandboxHomeDir(projectKey)));
        throw problem switch
        {
            HomeRootProblem.Missing => new PenException($"{refusal}: the sandbox home {path} is gone",
                hint: "run pen again, and it creates an empty home"),
            HomeRootProblem.Symlink => new PenException($"{refusal}: the sandbox home {path} is a symlink",
                hint: "remove the link, and the next session creates an empty home"),
            HomeRootProblem.NotADirectory => new PenException(
                $"{refusal}: the sandbox home {path} isn't a directory",
                hint: "move it aside, and the next session creates an empty home"),
            HomeRootProblem.NotOwned => new PenException($"{refusal}: the sandbox home {path} isn't yours",
                hint: "make your user its owner again, then try again"),
            HomeRootProblem.Unsupported => new PenException(
                $"{refusal}: Pen can't update the sandbox home safely on this platform"),
            _ => new PenException($"{refusal}: Pen couldn't open the sandbox home {path}",
                hint: "fix its permissions and those of the directory holding it, then try again"),
        };
    }

    /// <summary>Reads the record <paramref name="name"/> in the runtime dir, never through a symlink.</summary>
    /// <returns>Its bytes, up to one past <paramref name="maxBytes"/>; or null where there's none.</returns>
    [SuppressMessage("Reliability", "CA2000", Justification = "The using block disposes it once it isn't null")]
    private byte[]? Read(PinnedHome home, string name, int maxBytes, string refusal)
    {
        SafeFileHandle? file;
        try
        {
            file = Native.OpenProtectedIn(home.Runtime, name, write: false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PenException($"{refusal}: Pen couldn't read {Describe(home, name)}: {Out.Describe(exception)}",
                hint: "fix its permissions, then try again");
        }
        if (file is null)
            throw Untrusted(home, name, "it isn't a regular file", refusal);
        using (file)
        {
            try
            {
                return HomeFiles.ReadBounded(file, maxBytes);
            }
            catch (IOException exception)
            {
                throw new PenException(
                    $"{refusal}: Pen couldn't read {Describe(home, name)}: {Out.Describe(exception)}",
                    hint: "try again");
            }
        }
    }

    /// <summary>Writes the record <paramref name="name"/> in the runtime dir whole, through a new private file
    /// renamed into place.</summary>
    private void Save(PinnedHome home, string name, byte[] bytes, string refusal)
    {
        string? temporaryName = null;
        try
        {
            using (var file = Native.CreateTemporaryIn(home.Runtime, TemporaryPrefix, out temporaryName))
            {
                RandomAccess.Write(file, bytes, 0);
                Native.Sync(file);
            }
            Native.RenameIn(home.Runtime, temporaryName, name);
            temporaryName = null;
            Native.SyncDirectory(home.Runtime);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (temporaryName is not null)
                RemoveQuietly(home, temporaryName);
            throw new PenException($"{refusal}: Pen couldn't save {Describe(home, name)}: {Out.Describe(exception)}",
                hint: "make room on its disk or fix the permissions of the directory holding it, then try again");
        }
    }

    /// <summary>Deletes the record <paramref name="name"/> in the runtime dir, if it's there.</summary>
    private void Delete(PinnedHome home, string name, string refusal)
    {
        try
        {
            if (Native.StatIn(home.Runtime, name) is null)
                return;
            Native.RemoveIn(home.Runtime, name, isDirectory: false);
            Native.SyncDirectory(home.Runtime);
        }
        catch (IOException exception)
        {
            throw new PenException(
                $"{refusal}: Pen couldn't delete {Describe(home, name)}: {Out.Describe(exception)}",
                hint: "fix the permissions of the directory holding it, then try again");
        }
    }

    private static void RemoveQuietly(PinnedHome home, string name)
    {
        try
        {
            Native.RemoveIn(home.Runtime, name, isDirectory: false);
        }
        catch (IOException)
        {
            // An unused file in the runtime dir, which pen clean removes with it.
        }
    }

    /// <summary>Makes the error for a record Pen can't trust, which it leaves as it is.</summary>
    private PenException Untrusted(PinnedHome home, string name, string reason, string refusal) =>
        new($"{refusal}: Pen can't use {Describe(home, name)}, its record of the sandbox home: {reason}",
            hint: name == ManifestName
                ? "move it aside, and the next session takes the home as it is, forgetting what it deleted and " +
                    "changed of Pen's: what it deleted comes back, and what matches Pen's sources follows them again"
                : "move it aside, and the next session goes on from the manifest beside it: what the interrupted " +
                    "update changed may be kept as the home's own until it's reset");

    private string Describe(PinnedHome home, string name) =>
        Out.Field(host.Display(Path.Combine(home.RuntimeDir, name)));
}

/// <summary>A home's records as <see cref="HomeRefresher"/> read them, and what recovering them would commit.
/// </summary>
/// <param name="Manifest">The manifest to plan from: what's beside the home, with what an interrupted refresh or reset
/// did composed into it.</param>
/// <param name="Saved">The manifest as it's beside the home, under the home's identity as it is now.</param>
/// <param name="Renumbered">Whether <paramref name="Saved"/> was written under the home's device as it was
/// before.</param>
/// <param name="Pending">Whether a pending record is there, to be deleted once what it did is committed.</param>
/// <param name="Done">The interrupted one's actions that were done, which <paramref name="Manifest"/> commits; null
/// where there's nothing to recover.</param>
internal sealed record HomeRecords(
    HomeManifest Manifest,
    HomeManifest Saved,
    bool Renumbered,
    bool Pending,
    IReadOnlySet<HomeAction>? Done);

/// <summary>What a home's records hold and what its next refresh would do (<see cref="HomeRefresher.Preview"/>).
/// </summary>
/// <param name="Manifest">What Pen manages in it, with what an interrupted refresh or reset did.</param>
/// <param name="Pending">Whether an interrupted refresh or reset is waiting for the next one to finish recording it.
/// </param>
/// <param name="Plan">What the next refresh would do; null where no layers were given.</param>
internal sealed record HomePreview(HomeManifest Manifest, bool Pending, HomePlan? Plan);

/// <summary>What a refresh or reset of a home did (<see cref="HomeRefresher"/>).</summary>
internal sealed record HomeUpdateResult
{
    /// <summary>Gets what it left as it was, and why, for whoever reports it.</summary>
    public IReadOnlyList<HomeWarning> Warnings { get; init; } = [];

    /// <summary>Gets whether an interrupted refresh or reset was found, and what it did committed, first.</summary>
    public bool Recovered { get; init; }

    /// <summary>Gets why the plan was skipped whole, changing nothing, where it was: its pending record or manifest
    /// would be one Pen doesn't write.</summary>
    public string? Skipped { get; init; }

    /// <summary>Gets whether every change planned was made and committed.</summary>
    public bool Complete { get; init; }

    /// <summary>Gets the changes made in the home and committed, in the order they were made.</summary>
    public IReadOnlyList<HomeAction> Done { get; init; } = [];

    /// <summary>Gets why a reset was refused, where it was: nothing was changed but what recovery committed.
    /// </summary>
    public HomeResetResult.Refused? ResetRefused { get; init; }
}

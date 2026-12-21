using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Pen.Configuration;
using Pen.Homes;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;
using Pen.Tools;

namespace Pen.Commands;

/// <summary>Runs pen home --explain: shows what Pen manages in the project's sandbox home, what the home changed or
/// deleted of it, and what the next refresh would do.</summary>
/// <remarks>
/// <para>
/// It changes nothing in the home or the runtime dir: it makes neither, takes no lock (a session's lock file is only
/// probed, as pen ps does), runs no Docker and recovers nothing. An interrupted refresh or reset is reported, and the
/// preview plans from what recovering it would commit (<see cref="HomeRefresher.Preview"/>).
/// </para>
/// <para>
/// The preview stages the sources as a start does, into a directory private to the user in the host's temp dir, which
/// is removed before it returns. It holds a lock on a file in that directory while it works, and removes any other
/// such directory of the user's whose lock no one holds, which a run that was killed left. With user config it can't
/// use, it says why and shows the manifest alone: a start would refuse too. Paths are escaped and no file's contents
/// are shown (<see cref="HomeWording"/>).
/// </para>
/// </remarks>
internal sealed class HomeExplainCommand(HostEnv host, Project project, RecipeCatalog catalog)
{
    /// <summary>The start of the name of the private directory in the temp dir the sources are staged under.</summary>
    internal const string TempPrefix = "pen-home-explain-";

    /// <summary>The name of the file in the private directory whose lock a run holds while it works there.</summary>
    internal const string LockName = "explain.lock";

    /// <summary>The most paths the preview's sections show each; the last line counts any more.</summary>
    internal const int MaxListed = 1000;

    private const UnixFileMode PrivateDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Gets what's called with the directory the sources were staged in, once they're staged, for tests.
    /// </summary>
    internal Action<string>? Staged { get; init; }

    /// <summary>Explains the home.</summary>
    /// <returns>0; a home or record Pen can't use throws.</returns>
    /// <exception cref="PenException">The home or its records can't be used safely, which would stop a start.
    /// </exception>
    public int Run()
    {
        var home = host.GetSandboxHomeDir(project.Key);
        var shown = Out.Field(host.Display(home));
        var inherit = ReadInherit();
        RemoveStale();
        if (!PathChecks.ExistsOrIsLink(home))
        {
            Out.WriteListing([new("sandbox home", [new([shown])])]);
            Out.Note($"{shown} doesn't exist yet: a session here creates it, with what Pen's sources supply");
            NoteSecrets(inherit);
            return 0;
        }

        var refresher = new HomeRefresher(host, project.Key);
        var preview = inherit is null ? refresher.Preview(null) : PreviewWithSources(refresher, inherit);
        Out.WriteListing([new("sandbox home", [new([shown])]), DescribeManaged(preview.Manifest),
            .. DescribePlan(preview)]);
        if (preview.Pending)
        {
            Out.Note("an update of the sandbox home was interrupted: the next refresh finishes recording it first, " +
                "as shown");
        }
        NoteDeferral(configUsable: inherit is not null);
        NoteSecrets(inherit);
        return 0;
    }

    /// <summary>Reads [home].inherit from the user config as it is now.</summary>
    /// <returns>The selections; or null, with a warning, where the user config can't be used.</returns>
    private IReadOnlyList<HomeSelection>? ReadInherit()
    {
        try
        {
            return ConfigLoader.LoadUser(host.ConfigDir, host.Display(host.ConfigDir), catalog).HomeInherit;
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            var reason = error is PenException refusal ? refusal.Message : Out.Describe(error);
            Out.Warning($"not previewing the next refresh: {Out.Field(host.Display(host.UserConfigPath))} can't be " +
                "used", [reason], hint: "fix it: no session starts until then");
            return null;
        }
    }

    /// <summary>Stages the sources privately in the temp dir, previews the refresh from them, and removes them.
    /// </summary>
    /// <returns>The preview; without a plan, with a warning, where the sources couldn't be staged.</returns>
    private HomePreview PreviewWithSources(HomeRefresher refresher, IReadOnlyList<HomeSelection> inherit)
    {
        string parent;
        FileLock working;
        try
        {
            (parent, working) = MakeLockedPrivateDir();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Out.Warning($"not previewing the next refresh: Pen couldn't make a directory in " +
                $"{Out.Field(host.Display(host.TempDir))} to stage its sources in: {Out.Describe(exception)}");
            return refresher.Preview(null);
        }
        try
        {
            string staging;
            try
            {
                staging = HomeAdmission.MakeStagingDir(parent);
            }
            catch (IOException exception)
            {
                Out.Warning($"not previewing the next refresh: Pen couldn't make a directory to stage its sources " +
                    $"in: {Out.Describe(exception)}");
                return refresher.Preview(null);
            }
            try
            {
                IReadOnlyList<StagedLayer> layers;
                try
                {
                    layers = HomeAdmission.Stage(host, inherit, staging);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Out.Warning($"not previewing the next refresh: Pen couldn't stage its sources: " +
                        Out.Describe(exception));
                    return refresher.Preview(null);
                }
                Staged?.Invoke(staging);
                return refresher.Preview(layers);
            }
            finally
            {
                HomeAdmission.RemoveStaging(host, staging, parent, "the next pen home --explain removes it");
            }
        }
        finally
        {
            RemovePrivateDir(parent);
            working.Dispose();
        }
    }

    /// <summary>Makes a new directory, private to the user, in the temp dir, and takes the lock on its lock file.
    /// </summary>
    /// <returns>The directory, and the lock, which the caller disposes once it has removed the directory.</returns>
    /// <exception cref="IOException">It couldn't be made or locked.</exception>
    /// <remarks>Another run's sweep can take the lock file between its making and its locking, and remove the
    /// directory: that one is left to it, and another made.</remarks>
    [SuppressMessage("Reliability", "CA2000", Justification = "the lock returned is the caller's to dispose")]
    private (string Dir, FileLock Working) MakeLockedPrivateDir()
    {
        var temp = host.TempDir;
        using var opened = Native.OpenDirectoryToSearch(temp) ?? throw new IOException($"{temp} can't be opened");
        for (var tries = 0; tries < 8; tries++)
        {
            var name = TempPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            if (!Native.MakeDirectoryIn(opened, name, PrivateDirectory))
                continue;
            var dir = Path.Combine(temp, name);
            if (TryLockFresh(Path.Combine(dir, LockName)) is { } working)
                return (dir, working);
        }
        throw new IOException($"no new directory in {temp} that stayed there");
    }

    /// <summary>Removes a private directory once only its lock file is left in it.</summary>
    /// <param name="parent">The private directory, whose lock the caller holds until this returns: the lock file is
    /// unlinked first, so no other run takes it once it's let go.</param>
    private void RemovePrivateDir(string parent)
    {
        try
        {
            if (Directory.EnumerateFileSystemEntries(parent).All(entry => Path.GetFileName(entry) == LockName))
            {
                File.Delete(Path.Combine(parent, LockName));
                Directory.Delete(parent);
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Already gone.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Out.Warning($"couldn't remove {Out.Field(host.Display(parent))}: {Out.Describe(exception)}",
                hint: "the next pen home --explain removes it");
        }
    }

    /// <summary>Removes the private directories in the temp dir that runs which were killed left.</summary>
    /// <remarks>
    /// Only the user's own directories, never through a symlink, and only those whose lock file is there and no one
    /// holds: a run holds it while it works, so a run under way keeps its directory. One without a lock file is
    /// empty, as a run makes it before it stages anything, and is left. What's in one goes with
    /// <see cref="TreeRemover"/>, each staging directory held in it.
    /// </remarks>
    private void RemoveStale()
    {
        var temp = host.TempDir;
        List<string> found;
        try
        {
            found = [.. Directory.EnumerateFileSystemEntries(temp, TempPrefix + "*")];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }
        var uid = Native.GetUid();
        foreach (var dir in found)
        {
            if (Native.Stat(dir, follow: false) is not { IsDirectory: true, IsSymlink: false, Owner: var owner }
                || owner != uid)
            {
                continue;
            }
            try
            {
                RemoveIfAbandoned(dir);
            }
            catch (DirectoryNotFoundException)
            {
                // Another run removed it meanwhile.
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Out.Warning($"couldn't remove {Out.Field(host.Display(dir))}, which an earlier pen home --explain " +
                    $"left: {Out.Describe(exception)}");
            }
        }
    }

    /// <summary>Removes a private directory of the user's in the temp dir where its lock file is there and no one
    /// holds it, holding it meanwhile.</summary>
    /// <exception cref="IOException">It couldn't be listed or locked, or something in it couldn't be removed.
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">As for <see cref="IOException"/>.</exception>
    private void RemoveIfAbandoned(string dir)
    {
        var lockFile = Path.Combine(dir, LockName);
        using var stale = FileLock.TryTakeExisting(lockFile, exclusive: true, out _);
        // Unlinked: the run (or another sweep) that held it has removed the directory, or is removing it.
        if (stale is null || IsUnlinked(stale))
            return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir).ToList())
        {
            if (entry == lockFile)
                continue;
            if (PathChecks.IsLink(entry) || !Directory.Exists(entry))
                File.Delete(entry);
            else
                HomeAdmission.RemoveStaging(host, entry, dir, "the next pen home --explain removes it");
        }
        RemovePrivateDir(dir);
    }

    /// <summary>Takes the lock on a lock file a run just made, unless another run's sweep has taken it or removed it.
    /// </summary>
    /// <returns>The lock; or null where the file, or its directory, is gone or going.</returns>
    /// <exception cref="IOException">It couldn't be made or locked.</exception>
    [SuppressMessage("Reliability", "CA2000", Justification = "a lock returned is the caller's; any other is disposed")]
    private static FileLock? TryLockFresh(string lockFile)
    {
        FileLock? taken;
        try
        {
            taken = FileLock.TryTake(lockFile, exclusive: true);
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException) when (!PathChecks.ExistsOrIsLink(lockFile))
        {
            // Made, then taken and removed by a sweep before it could be opened again to lock.
            return null;
        }
        if (taken is null || !IsUnlinked(taken))
            return taken;
        taken.Dispose();
        return null;
    }

    /// <summary>Checks whether the lock's file was unlinked before the lock was taken: its directory is being
    /// removed, or is gone.</summary>
    private static bool IsUnlinked(FileLock taken) => Native.StatOpenFile(taken.Handle) is { Links: 0 };

    /// <summary>Says whether the next start would refresh the home, from the repo's open sessions.</summary>
    /// <remarks>Each session's lock and gate are probed without creating them (<see cref="FileLock.IsHeld"/>). Docker
    /// isn't asked whether any of the repo's containers is left, which would hold the refresh back too.</remarks>
    /// <param name="configUsable">Whether the user config can be used: where it can't, no session starts, so
    /// nothing is said of what the next start does.</param>
    private void NoteDeferral(bool configUsable)
    {
        var open = SessionRegistry.FindOpen(project.Key, host.GetRuntimeDir(project.Key));
        var running = open.Count(session =>
            FileLock.IsHeld(session.LockFile) || SessionRegistry.HasAttached(session));
        if (running > 0)
        {
            Out.Note($"the refresh waits: {(running == 1 ? "a session" : $"{running} sessions")} of this repo " +
                $"{(running == 1 ? "is" : "are")} running, and sessions share the home as it stands",
                hint: configUsable ? "the first session to start once all have ended refreshes it" : null);
        }
        else if (open.Count > 0)
        {
            Out.Note("the refresh waits: an earlier session of this repo hasn't ended",
                hint: configUsable ? "the next start ends it first if it can, then refreshes the home" : null);
        }
        else if (configUsable)
        {
            Out.Note("the next session to start here refreshes the home, unless Docker still has one of this repo's " +
                "containers");
        }
    }

    /// <summary>Cautions that files inherited from the user's home can hold secrets, where config selects any.
    /// </summary>
    private static void NoteSecrets(IReadOnlyList<HomeSelection>? inherit)
    {
        if (inherit is not { Count: > 0 })
            return;
        Out.Warning("[home].inherit copies files from your home into every repo's sandbox home, where agents can " +
            "read them: besides the credentials Pen leaves out, they can hold secrets",
            hint: "keep the selections narrow");
    }

    /// <summary>Lists the paths the manifest records, with what each follows or how the home overrides it.</summary>
    internal static ListingSection DescribeManaged(HomeManifest manifest)
    {
        if (manifest.Entries.Count == 0)
            return new("managed paths", [], "Pen manages nothing in the home yet.");
        var overrides = manifest.Entries.Where(entry => entry.IsOverride && entry.Kind == ManagedKind.Directory)
            .Select(entry => entry.Path)
            .ToHashSet(StringComparer.Ordinal);
        List<ListingItem> items = [];
        foreach (var entry in manifest.Entries.Take(MaxListed))
        {
            var state = DescribeEntry(entry);
            var mask = HomePath.EnumerateAncestors(entry.Path).FirstOrDefault(overrides.Contains);
            if (mask is not null)
                state += $"; below {HomeWording.Show(mask, directory: true)}, which masks it";
            items.Add(new([HomeWording.Show(entry.Path, entry.Kind == ManagedKind.Directory), state]));
        }
        if (manifest.Entries.Count > MaxListed)
            items.Add(new([$"… and {manifest.Entries.Count - MaxListed} more"]));
        return new("managed paths", items,
            "What Pen last applied. Sources, lowest first: Pen's defaults, your home (the files [home].inherit\n" +
            "selects), the seed (~/.config/pen/home). What the home changed or deleted stays until pen home reset\n" +
            "<path>.");
    }

    private static string DescribeEntry(ManagedEntry entry)
    {
        var source = HomeWording.Name(entry.Layer);
        var directory = entry.Kind == ManagedKind.Directory;
        return entry.State switch
        {
            ManagedState.Following => $"follows {source}",
            ManagedState.Local when directory =>
                $"not a directory in the home, kept with nothing below it updated until reset (from {source})",
            ManagedState.Local when entry.Digest is null =>
                $"the home's own, which differed from {source} when Pen first met it, kept until reset",
            ManagedState.Local => $"changed in the home, kept until reset (from {source})",
            ManagedState.Deleted when directory =>
                $"deleted in the home, which masks it and everything below it until reset (from {source})",
            _ => $"deleted in the home, kept deleted until reset (from {source})",
        };
    }

    /// <summary>Lists what the next refresh would do, and what it would leave as it is.</summary>
    internal static IReadOnlyList<ListingSection> DescribePlan(HomePreview preview)
    {
        if (preview.Plan is not { } plan)
            return [];
        List<ListingSection> sections = [];
        var why = plan.FindWhyNotCommittable();
        List<(string Path, ListingItem Item)> changes = [];
        var acted = plan.Actions.Select(action => action.Path).ToHashSet(StringComparer.Ordinal);
        var bases = plan.Base.Entries.ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        foreach (var action in plan.Actions)
        {
            var directory = action.After.Kind == PathKind.Directory || action.Kind == HomeActionKind.RemoveDirectory;
            changes.Add((action.Path, new([HomeWording.Show(action.Path, directory), DescribeAction(action)])));
        }
        foreach (var update in plan.Updates.Where(update => !acted.Contains(update.Path)))
        {
            var before = bases.GetValueOrDefault(update.Path);
            var directory = (update.Entry ?? before)?.Kind == ManagedKind.Directory;
            changes.Add((update.Path,
                new([HomeWording.Show(update.Path, directory), DescribeUpdate(before, update.Entry, directory)])));
        }
        // By path, a path's own changes in the order they're made.
        changes = [.. changes.OrderBy(change => change.Path, StringComparer.Ordinal)];
        var shown = changes.Take(MaxListed).Select(change => change.Item).ToList();
        if (changes.Count > MaxListed)
            shown.Add(new([$"… and {changes.Count - MaxListed} more"]));
        var note = (changes.Count, why) switch
        {
            (0, _) => "Nothing to change: the home follows its sources as they are now.",
            (_, null) => "What the next refresh would do, from the sources as they are now.",
            _ => $"The next refresh would change none of this, since {why}.",
        };
        sections.Add(new("next refresh", shown, note));
        if (plan.Warnings.Count > 0)
        {
            List<ListingItem> left =
                [.. plan.Warnings.Take(MaxListed).Select(warning =>
                    new ListingItem([HomeWording.Show(warning.Path), HomeWording.Describe(warning)]))];
            if (plan.Warnings.Count > MaxListed)
                left.Add(new([$"… and {plan.Warnings.Count - MaxListed} more"]));
            sections.Add(new("left as it is", left, "What the next refresh would skip, and why."));
        }
        return sections;
    }

    private static string DescribeAction(HomeAction action)
    {
        var source = action.Source is { } layer ? HomeWording.Name(layer) : "";
        return action.Kind switch
        {
            HomeActionKind.CreateDirectory => $"make it, from {source}",
            HomeActionKind.InstallFile => $"install it from {source}",
            HomeActionKind.ReplaceFile => $"replace Pen's copy with the one from {source}",
            HomeActionKind.RemoveDirectory => "remove the empty directory: no source has it any more",
            _ => "remove Pen's copy: no source has it any more",
        };
    }

    private static string DescribeUpdate(ManagedEntry? before, ManagedEntry? after, bool directory)
    {
        if (after is null)
            return "stop managing it: no source has it any more, and the home keeps what's there";
        var source = HomeWording.Name(after.Layer);
        return (before?.State, after.State) switch
        {
            (null, ManagedState.Following) when directory => $"follow {source}: the home has it already",
            (null, ManagedState.Following) => $"follow {source}, which the home's copy matches",
            (null, ManagedState.Local) => $"keep it as the home's own: it differs from {source}",
            (_, ManagedState.Local) => "keep it as the home's own: the home changed it",
            (_, ManagedState.Deleted) => "remember the home deleted it",
            _ => $"follow {source}",
        };
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Pen.Configuration;
using Pen.Homes;
using Pen.Platform;
using Pen.Projects;

namespace Pen.Sessions;

/// <summary>Admits a repo's sessions to its sandbox home one start at a time, and refreshes the home from its layers
/// when a start finds it idle.</summary>
/// <remarks>
/// <para>
/// A session's start holds the repo's admission lock (<see cref="GetLockFile"/>, in the runtime dir its worktrees
/// share, as they share the home) exclusive from just after its signals are held until its compose.yaml is written or
/// the start fails. So two starts never refresh at once, and among starts by this Pen, a start that finds no session
/// open is the only one that could write the home: any start before it has published its session, which is then found
/// running. An older Pen's start takes no admission lock, and its sandbox copied the seed into the home as it started,
/// so one that hasn't published its session yet can still write the home while a refresh runs.
/// </para>
/// <para>
/// The home is refreshed only while it's idle: no session of the repo is open (one recovery couldn't end counts) and
/// Docker confirms none of its agent, dind or proxy containers is left (<see cref="Docker.ListHomeWriters"/>). Where
/// that can't be told, the refresh is skipped, never guessed. Only then are the layers staged, each into a new
/// directory under a private one of its own in the runtime dir, which no sandbox mounts, and removed afterwards.
/// </para>
/// <para>
/// A source Pen couldn't read, or a path in the home it couldn't change, only warns, and the session starts. A home or
/// record Pen can't use safely (<see cref="HomeRefresher"/>'s <see cref="PenException"/>) stops the start.
/// </para>
/// </remarks>
/// <param name="host">The host, whose seed, defaults and home the layers come from.</param>
/// <param name="projectKey">The repo's project key, shared by its worktrees.</param>
/// <param name="inherit">The paths [home].inherit in user config selects.</param>
internal sealed class HomeAdmission(HostEnv host, string projectKey, IReadOnlyList<HomeSelection> inherit)
{
    /// <summary>The start of the name of a directory sources are staged in, in the runtime dir.</summary>
    internal const string StagingPrefix = "home-staging-";

    /// <summary>How long a start waits for another start of the repo to publish its session.</summary>
    internal static readonly TimeSpan LockWait = TimeSpan.FromMinutes(10);

    /// <summary>The most warnings about the home's paths shown for one refresh; the last counts any more.</summary>
    internal const int MaxWarnings = 20;

    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(100);

    private const UnixFileMode PrivateDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Gets what lists the repo's containers that could write its home (<see cref="Docker.ListHomeWriters"/>).
    /// </summary>
    internal Func<string, IReadOnlyList<string>> ListWriters { get; init; } = Docker.ListHomeWriters;

    /// <summary>Gets what's called with each action of the refresh just before it's made
    /// (<see cref="HomeRefresher.Looked"/>), for tests.</summary>
    internal Action<HomeAction>? Looked { get; init; }

    private string RuntimeDir => host.GetRuntimeDir(projectKey);

    /// <summary>Gets the path of the repo's admission lock in its runtime dir.</summary>
    public static string GetLockFile(string runtimeDir) => Path.Combine(runtimeDir, "admission.lock");

    /// <summary>Takes the repo's admission lock exclusive, waiting for another start to publish its session.</summary>
    /// <param name="runtimeDir">The repo's runtime dir, which exists.</param>
    /// <param name="clock">The clock the wait is measured on.</param>
    /// <param name="stopping">Tells whether the start has been asked to stop meanwhile (Ctrl-C, a hangup or SIGTERM).
    /// </param>
    /// <returns>The lock, which the caller releases once its session's compose.yaml is written.</returns>
    /// <exception cref="PenException">It's still held after <see cref="LockWait"/>, or the start was stopped.
    /// </exception>
    [SuppressMessage("Reliability", "CA2000", Justification = "The lock is returned to the caller, which disposes it")]
    public static FileLock Take(string runtimeDir, TimeProvider clock, Func<bool> stopping)
    {
        var path = GetLockFile(runtimeDir);
        if (FileLock.TryTake(path, exclusive: true) is { } taken)
            return taken;
        Out.Note("waiting for another session of this repo to finish starting", hint: "press Ctrl-C to stop waiting");
        var started = clock.GetTimestamp();
        while (true)
        {
            if (stopping())
                throw new PenException("not starting: stopped while waiting for another session of this repo to start");
            if (clock.GetElapsedTime(started) > LockWait)
            {
                throw new PenException("not starting: another session of this repo is still starting",
                    hint: "try again once it's running");
            }
            Retry.Wait(LockPoll);
            if (FileLock.TryTake(path, exclusive: true) is { } waited)
                return waited;
        }
    }

    /// <summary>Refreshes the home if it's idle, staging its layers only then. The caller holds the admission lock.
    /// </summary>
    /// <returns>Whether it refreshed the home, and if not, why.</returns>
    /// <exception cref="PenException">The home or its records can't be used safely: the session mustn't start.
    /// </exception>
    public HomeAdmissionOutcome RefreshIfIdle()
    {
        var open = SessionRegistry.FindOpen(projectKey, RuntimeDir);
        // Sessions share the live home as it stands; one running now is told nothing, and pen home --explain shows
        // the refresh is waiting.
        if (open.Any(SessionRegistry.IsRunning))
            return HomeAdmissionOutcome.SessionRunning;
        if (open.Count > 0)
        {
            Out.Warning("not refreshing the sandbox home: an earlier session of this repo hasn't ended",
                hint: "the next start that finds it ended refreshes it");
            return HomeAdmissionOutcome.SessionOpen;
        }
        IReadOnlyList<string> writers;
        try
        {
            writers = ListWriters(projectKey);
        }
        catch (PenException exception)
        {
            Out.Warning($"not refreshing the sandbox home: {exception.Message}", exception.Details,
                exception.Hint ?? "the next start that can tell none of the repo's containers is left refreshes it");
            return HomeAdmissionOutcome.WritersUnknown;
        }
        if (writers.Count > 0)
        {
            Out.Warning($"not refreshing the sandbox home: {Docker.DescribeWriting(writers, "the")}",
                hint: $"remove {(writers.Count == 1 ? "it" : "them")} with docker rm -f {string.Join(' ', writers)}");
            return HomeAdmissionOutcome.WritersLeft;
        }
        RemoveLeftoverStaging(host, RuntimeDir);
        return StageAndRefresh();
    }

    /// <summary>Removes what an interrupted start or reset left of its staging in <paramref name="runtimeDir"/>.
    /// </summary>
    /// <remarks>The caller holds what keeps any other start or reset from staging there: the admission lock, or
    /// project.lock exclusive. Staged copies are Pen's own, but a removal still follows no symlink.</remarks>
    /// <returns>Whether every leftover is gone; one that isn't is warned of.</returns>
    internal static bool RemoveLeftoverStaging(HostEnv host, string runtimeDir)
    {
        if (!Directory.Exists(runtimeDir))
            return true;
        var removed = true;
        foreach (var leftover in Directory.EnumerateFileSystemEntries(runtimeDir, StagingPrefix + "*"))
            removed &= RemoveStaging(host, leftover, host.StateRoot);
        return removed;
    }

    /// <summary>Lists what Pen keeps about the home beside it in <paramref name="runtimeDir"/>: its manifest and
    /// pending record, a record a killed Pen was writing, and leftover staging.</summary>
    /// <returns>The paths there, in order.</returns>
    internal static IReadOnlyList<string> ListRecords(string runtimeDir)
    {
        if (!Directory.Exists(runtimeDir))
            return [];
        return [.. Directory.EnumerateFileSystemEntries(runtimeDir)
            .Where(path => Path.GetFileName(path) is var name
                && (name is HomeRefresher.ManifestName or HomeRefresher.PendingName
                    || name.StartsWith(HomeRefresher.TemporaryPrefix, StringComparison.Ordinal)
                    || name.StartsWith(StagingPrefix, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Removes <paramref name="records"/>, from <see cref="ListRecords"/>, once the home is gone.</summary>
    /// <returns>What couldn't be removed, and why.</returns>
    /// <remarks>The caller holds project.lock exclusive, so no start or reset uses them meanwhile. A directory goes
    /// with <see cref="TreeRemover"/>, anything else is unlinked: a symlink there is never followed.</remarks>
    internal static IReadOnlyList<TreeRemovalFailure> RemoveRecords(HostEnv host, IReadOnlyList<string> records)
    {
        List<TreeRemovalFailure> failures = [];
        foreach (var record in records)
        {
            try
            {
                if (PathChecks.IsLink(record) || !Directory.Exists(record))
                    File.Delete(record);
                else
                    failures.AddRange(TreeRemover.Remove(record, host.StateRoot, host.Home));
            }
            catch (ArgumentException refused)
            {
                failures.Add(new(record, new IOException(TreeRemover.DescribeRefusal(refused), refused)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(new(record, exception));
            }
        }
        return failures;
    }

    private HomeAdmissionOutcome StageAndRefresh()
    {
        string staging;
        try
        {
            staging = MakeStagingDir(RuntimeDir);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Out.Warning($"not refreshing the sandbox home: Pen couldn't make a directory to stage its sources in: " +
                Out.Describe(exception));
            return HomeAdmissionOutcome.StagingFailed;
        }
        try
        {
            IReadOnlyList<StagedLayer> layers;
            try
            {
                layers = Stage(host, inherit, staging);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Out.Warning($"not refreshing the sandbox home: Pen couldn't stage its sources: " +
                    Out.Describe(exception));
                return HomeAdmissionOutcome.StagingFailed;
            }
            var result = new HomeRefresher(host, projectKey) { Looked = Looked }.Refresh(layers);
            Report(result);
            return HomeAdmissionOutcome.Refreshed;
        }
        finally
        {
            RemoveStaging(host, staging, host.StateRoot);
        }
    }

    /// <summary>Makes a new directory to stage the layers in, private to the user, in <paramref name="parent"/>.
    /// </summary>
    /// <param name="parent">The directory to make it in, which exists: the runtime dir, which no sandbox mounts, or
    /// one of Pen's own private to the user.</param>
    /// <returns>Its path, named <see cref="StagingPrefix"/> and random hex.</returns>
    /// <exception cref="IOException">It couldn't be made.</exception>
    internal static string MakeStagingDir(string parent)
    {
        using var opened = Native.OpenDirectoryToSearch(parent)
            ?? throw new IOException($"{parent} can't be opened");
        for (var tries = 0; tries < 8; tries++)
        {
            var name = StagingPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            if (Native.MakeDirectoryIn(opened, name, PrivateDirectory))
                return Path.Combine(parent, name);
        }
        throw new IOException($"no new name for a staging directory in {parent}");
    }

    /// <summary>Stages the defaults, the personal files <paramref name="inherit"/> selects and the seed, each into a
    /// new directory under <paramref name="staging"/> (<see cref="MakeStagingDir"/>), and shows staging's warnings.
    /// </summary>
    /// <exception cref="IOException">A layer's directory couldn't be made.</exception>
    /// <exception cref="UnauthorizedAccessException">A layer's directory couldn't be made.</exception>
    /// <returns>One layer for each, lowest first.</returns>
    internal static IReadOnlyList<StagedLayer> Stage(HostEnv host, IReadOnlyList<HomeSelection> inherit, string staging)
    {
        var defaults = DefaultsStaging.Stage(host, Path.Combine(staging, "defaults"));
        var trees = SandboxTrees.Find(host);
        var inherited = new SeedStaging(host, trees, SeedLimits.Default)
            .StageInherited(inherit, Path.Combine(staging, "inherited"));
        var seed = new SeedStaging(host, trees, SeedLimits.Default).StageSeed(Path.Combine(staging, "seed"));
        foreach (var warning in inherited.Warnings.Concat(seed.Warnings))
            Out.Warning(warning);
        return [defaults, inherited.ReadLayer(), seed.ReadLayer()];
    }

    /// <summary>Removes a staging directory, warning of what couldn't be removed.</summary>
    /// <param name="host">The host.</param>
    /// <param name="staging">The directory, from <see cref="MakeStagingDir"/>.</param>
    /// <param name="within">A directory of Pen's that holds it
    /// (<see cref="TreeRemover.Remove(string, string, string)"/>).</param>
    /// <param name="leftoverHint">What removes what's left, for the warning.</param>
    /// <returns>Whether it's gone.</returns>
    internal static bool RemoveStaging(HostEnv host, string staging, string within,
        string leftoverHint = "the next refresh or pen clean removes it")
    {
        IReadOnlyList<TreeRemovalFailure> failures;
        try
        {
            failures = TreeRemover.Remove(staging, within, host.Home);
        }
        catch (ArgumentException refused)
        {
            Out.Warning($"couldn't remove {Out.Field(host.Display(staging))}: {TreeRemover.DescribeRefusal(refused)}");
            return false;
        }
        if (failures.Count == 0)
            return true;
        Out.Warning($"couldn't remove all of {Out.Field(host.Display(staging))}, where Pen staged the sandbox " +
            "home's sources:",
            [.. failures.Select(failure => $"{Out.Field(host.Display(failure.Path))}: {Out.Describe(failure.Error)}")],
            hint: leftoverHint);
        return false;
    }

    /// <summary>Shows what the refresh recovered, skipped or left as it was.</summary>
    private static void Report(HomeUpdateResult result)
    {
        if (result.Recovered)
            Out.WriteLine("finished recording an interrupted update of the sandbox home");
        if (result.Skipped is { } skipped)
            Out.Warning($"didn't refresh the sandbox home: {skipped}");
        var messages = result.Warnings.Select(Describe).OfType<string>().ToList();
        foreach (var message in messages.Take(MaxWarnings))
            Out.Warning(message);
        if (messages.Count > MaxWarnings)
            Out.Warning($"… and {messages.Count - MaxWarnings} more about the sandbox home");
    }

    /// <summary>Words a warning about a path the refresh left as it was.</summary>
    /// <returns>The message; or null for a seed or inherited path staging couldn't read, which staging warned of.
    /// </returns>
    internal static string? Describe(HomeWarning warning)
    {
        var path = warning.Path.Length == 0
            ? "the sandbox home"
            : $"the sandbox home's {Out.Field("~/" + warning.Path)}";
        return warning.Kind switch
        {
            HomeWarningKind.NotARegularFile =>
                $"{path} isn't a regular file, so Pen keeps it as the home's own and never opens or follows it",
            HomeWarningKind.NotADirectory =>
                $"{path} isn't a directory, so Pen keeps it as the home's own and updates nothing below it",
            HomeWarningKind.DirectoryInPlaceOfFile =>
                $"{path} is a directory where Pen's sources have a file, so Pen keeps it as the home's own",
            HomeWarningKind.Inaccessible =>
                $"Pen couldn't look at {path}, so it left it, and anything below it, as it was",
            HomeWarningKind.NameCollision =>
                $"{path} may be another file under a name that differs only in case or Unicode form, so Pen left it, " +
                "and anything below it, as it was",
            HomeWarningKind.SourceUnknown when warning.Layer is HomeLayer.Defaults =>
                $"Pen couldn't stage its own default for {path}, so it left that path as it was",
            HomeWarningKind.SourceUnknown => null,
            HomeWarningKind.ChangeFailed =>
                $"Pen couldn't update {path}, so it left it, and anything below it, as it was; the next refresh " +
                "tries again",
            _ => null,
        };
    }
}

/// <summary>What a start did about its repo's sandbox home (<see cref="HomeAdmission.RefreshIfIdle"/>).</summary>
internal enum HomeAdmissionOutcome
{
    /// <summary>It was idle, and was refreshed (as far as its sources and paths allowed).</summary>
    Refreshed,

    /// <summary>A session of the repo is running, or attached to: the start uses the home as it stands.</summary>
    SessionRunning,

    /// <summary>A session of the repo is open that recovery couldn't end.</summary>
    SessionOpen,

    /// <summary>Docker couldn't say whether any of the repo's containers is left.</summary>
    WritersUnknown,

    /// <summary>Some of the repo's containers are left, which could write the home.</summary>
    WritersLeft,

    /// <summary>The sources couldn't be staged at all.</summary>
    StagingFailed,
}

using System.Text.RegularExpressions;
using Pen.Images;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;
using Pen.Trust;

namespace Pen.Commands;

/// <summary>
/// Runs pen clean --stale: removes what moved or deleted projects left behind (volumes, project-layer images,
/// the runtime dir) and tools images on an old base, after asking.
/// </summary>
/// <remarks>
/// A key's project is known from the project-dir file its runtime dir holds
/// (<see cref="ProjectRuntime.EnsureRuntimeDir"/>).
/// </remarks>
internal sealed partial class CleanStaleCommand(HostEnv host, Answers answers)
{
    /// <summary>What became of a key's project.</summary>
    internal enum Status
    {
        /// <summary>Its recorded dir still resolves to the key.</summary>
        Live,

        /// <summary>Its recorded dir resolves to another key.</summary>
        Moved,

        /// <summary>Its recorded dir is gone.</summary>
        Missing,

        /// <summary>It has no record.</summary>
        Unknown,
    }

    /// <summary>What became of a key's project, with what the listing shows for it.</summary>
    internal abstract record Fate
    {
        private Fate(Status status) => Status = status;

        /// <summary>Gets which of the four it is.</summary>
        public Status Status { get; }

        /// <summary>Its recorded dir still resolves to the key.</summary>
        /// <param name="Dir">The recorded dir.</param>
        public sealed record Live(string Dir) : Fate(Status.Live);

        /// <summary>Its recorded dir resolves to another key.</summary>
        /// <param name="Dir">The recorded dir.</param>
        /// <param name="CurrentKey">The key the recorded dir has now.</param>
        public sealed record Moved(string Dir, string CurrentKey) : Fate(Status.Moved);

        /// <summary>Its recorded dir is gone.</summary>
        /// <param name="Dir">The recorded dir.</param>
        public sealed record Missing(string Dir) : Fate(Status.Missing);

        /// <summary>It has no record.</summary>
        public sealed record Unknown : Fate
        {
            /// <summary>Initializes the fate.</summary>
            public Unknown() : base(Status.Unknown)
            {
            }
        }
    }

    /// <summary>One project key, with what it has and what became of its project.</summary>
    internal sealed record Entry
    {
        public required string Key { get; init; }

        /// <summary>Gets what became of its project.</summary>
        public required Fate Fate { get; init; }

        /// <summary>Gets which of the fates its project has.</summary>
        public Status Status => Fate.Status;

        /// <summary>Gets its volumes, in order.</summary>
        public required IReadOnlyList<string> Volumes { get; init; }

        /// <summary>Gets its project-layer images (repository:tag), in order.</summary>
        public required IReadOnlyList<string> Images { get; init; }

        /// <summary>Gets its runtime dir, or null when there's none.</summary>
        public required string? RuntimeDir { get; init; }

        /// <summary>
        /// Gets its open sessions (<see cref="FindMaybeOpen"/>), by ID; only a moved or missing key's are
        /// looked for, so a live or unknown key has none.
        /// </summary>
        public required IReadOnlyList<OpenSession> OpenSessions { get; init; }

        /// <summary>
        /// Gets whether pen clean --stale removes it: its project moved or is missing, and no session there is open.
        /// </summary>
        /// <remarks>
        /// An open session's protected dir may hold the only good copies of the project's git files, and nothing ends
        /// it while its project is away, so the key is kept until the session is ended or its dir removed by hand.
        /// </remarks>
        public bool Removable => OpenSessions.Count == 0 && Status is Status.Moved or Status.Missing;
    }

    /// <summary>A moved or missing key's session that hasn't ended.</summary>
    /// <param name="Session">The session's dir.</param>
    /// <param name="Running">
    /// Whether it may still be running, through its Pen or an attached shell (<see cref="SessionRegistry.IsRunning"/>);
    /// true too when it can't be read.
    /// </param>
    /// <param name="HasProtectedCopies">Whether its protected dir has its manifest, so copies are there.</param>
    /// <param name="Unreadable">Whether its dir or lock can't be read, so it can't be told whether it runs.</param>
    internal sealed record OpenSession(
        SessionDir Session, bool Running, bool HasProtectedCopies, bool Unreadable = false);

    /// <summary>Lists every key and the old tools images, and removes the ones to remove if the user agrees.</summary>
    /// <returns>
    /// 0 once all are removed, or when there's nothing to remove; 1 when the user declines or one fails.
    /// </returns>
    public int Run()
    {
        var images = ListImages();
        var entries = Find(host, ListVolumes(), images);
        var staleTools = FindStaleToolsImages(images, ToolsImage.ReadCurrentBaseId(), ReadBaseId);
        if (entries.Count == 0 && staleTools.Count == 0)
        {
            Out.WriteLine("nothing to clean: no project has volumes or state");
            return 0;
        }
        if (entries.Count > 0)
            Out.WriteListing(CreateListing(host, entries), toStderr: true);

        var removable = entries.Where(entry => entry.Removable).ToList();
        if (removable.Count == 0 && staleTools.Count == 0)
        {
            Out.WriteLine("nothing stale to clean");
            return 0;
        }
        WriteWhatGoes(removable, staleTools);
        if (!Out.Confirm(removable.Count + staleTools.Count == 1 ? "remove it?" : "remove them?", answers))
        {
            Out.WriteLine("nothing removed");
            return 1;
        }

        return RemoveAll(removable, staleTools) ? 0 : 1;
    }

    /// <summary>Writes which tools images go, and what removing the keys deletes.</summary>
    private static void WriteWhatGoes(List<Entry> removable, IReadOnlyList<string> staleTools)
    {
        if (staleTools.Count > 0)
            Out.Note("to remove, tools images on an old base image:", staleTools);
        if (removable.Count > 0)
        {
            Out.Note("removing deletes " +
                $"{(removable.Count == 1 ? "that project's" : $"those {removable.Count} projects'")} " +
                "sandbox homes in ~/.local/state/pen (agent logins and config, shell history), " +
                "Docker-in-Docker images, project layers and pen's state for them. No project files are touched.");
        }
    }

    /// <summary>Removes the keys, then the tools images.</summary>
    /// <returns>Whether all of them went; each failure is reported.</returns>
    private bool RemoveAll(List<Entry> removable, IReadOnlyList<string> staleTools)
    {
        var failed = 0;
        foreach (var entry in removable)
        {
            if (!Remove(host, entry))
                failed++;
        }

        foreach (var image in staleTools)
        {
            var result = Proc.Capture("docker", ["image", "rm", image]);
            if (result.ExitStatus.ExitCode != 0)
            {
                Out.Error($"couldn't remove {image}: {Docker.DescribeError(result.StandardError)}");
                failed++;
            }
        }
        return failed == 0;
    }

    /// <summary>Finds the tools images no session can ask for any more, since their name depends on the base.</summary>
    /// <param name="images">The images docker lists, as repository:tag.</param>
    /// <param name="currentBase">The ID of pen:latest now, or null when there's none.</param>
    /// <param name="readBaseId">Reads an image's base-ID label, or null if it can't be read.</param>
    /// <returns>The images in the repository pen-tools itself whose label names another base, in order.</returns>
    /// <remarks>
    /// Going by the repository matters: a project layer stacked on a tools image inherits the label, and a project
    /// named tools has a repository that starts the same way. With no current base to compare, or a label that
    /// can't be read, nothing is called old.
    /// </remarks>
    internal static IReadOnlyList<string> FindStaleToolsImages(
        IEnumerable<string> images,
        string? currentBase,
        Func<string, string?> readBaseId)
    {
        if (currentBase is null)
            return [];
        return [.. images
            .Where(image => ToolsTag().IsMatch(image))
            .Where(image => readBaseId(image) is { } id
                && id.StartsWith("sha256:", StringComparison.Ordinal) && id != currentBase)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Reads <paramref name="image"/>'s base-ID label.</summary>
    /// <returns>The label, or null if the image can't be inspected.</returns>
    private static string? ReadBaseId(string image)
    {
        var result = Proc.Capture("docker",
            ["image", "inspect", "--format", $"{{{{ index .Config.Labels \"{ToolsImage.BaseIdLabel}\" }}}}", image]);
        return result.ExitStatus.ExitCode == 0 ? result.StandardOutput.Trim() : null;
    }

    /// <summary>
    /// Finds every key that has volumes or a runtime dir, and classifies it, from the volumes and images (as
    /// repository:tag) docker lists.
    /// </summary>
    /// <returns>The keys, in order.</returns>
    internal static IReadOnlyList<Entry> Find(HostEnv host, IEnumerable<string> volumes, IEnumerable<string> images)
    {
        var byKey = GroupVolumesByKey(volumes);
        if (Directory.Exists(host.StateRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(host.StateRoot))
            {
                var key = Path.GetFileName(dir);
                if (KeyPattern().IsMatch(key) && !byKey.ContainsKey(key))
                    byKey[key] = [];
            }
        }

        var imageList = images.ToList();
        return [.. byKey.Select(group => DescribeEntry(host, group.Key, group.Value, imageList))];
    }

    /// <summary>Groups Pen's volumes in <paramref name="volumes"/> by their project key.</summary>
    private static SortedDictionary<string, List<string>> GroupVolumesByKey(IEnumerable<string> volumes)
    {
        var byKey = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var volume in volumes)
        {
            if (FindKeyOfVolume(volume) is not { } key)
                continue;
            if (!byKey.TryGetValue(key, out var list))
                byKey[key] = list = [];
            list.Add(volume);
        }
        return byKey;
    }

    /// <summary>Describes <paramref name="key"/>: what it has, and what became of its project.</summary>
    private static Entry DescribeEntry(HostEnv host, string key, List<string> volumes, List<string> images)
    {
        var runtimeDir = host.GetRuntimeDir(key);
        if (!Directory.Exists(runtimeDir))
            runtimeDir = null;
        var recorded = runtimeDir is null ? null : ReadProjectDir(runtimeDir);
        var fate = Classify(key, recorded);
        return new Entry
        {
            Key = key,
            Fate = fate,
            Volumes = [.. volumes.Order(StringComparer.Ordinal)],
            Images = [.. images.Where(image => IsImageOf(key, image)).Order(StringComparer.Ordinal)],
            RuntimeDir = runtimeDir,
            OpenSessions = runtimeDir is not null && fate.Status is Status.Moved or Status.Missing
                ? FindOpenSessions(key, runtimeDir)
                : [],
        };
    }

    /// <summary>Finds a moved or missing key's open sessions, with whether each still runs and has copies.</summary>
    /// <remarks>
    /// A live or unknown key is never removed, so its sessions aren't read, and a sessions dir there that can't be
    /// read changes nothing. Here an error stops the command, since the key can't be shown to have none open.
    /// </remarks>
    private static IReadOnlyList<OpenSession> FindOpenSessions(string key, string runtimeDir) =>
        [.. FindMaybeOpen(key, runtimeDir).Select(Inspect)];

    /// <summary>
    /// Finds the sessions in <paramref name="runtimeDir"/> that may be open: their compose.yaml is there, or can't be
    /// shown to be missing.
    /// </summary>
    /// <returns>The sessions, by ID.</returns>
    /// <remarks>
    /// <see cref="SessionRegistry.FindOpen"/> goes by File.Exists, which takes a session dir that can't be searched for
    /// one that ended; here that would delete what may be the only good copies of the project's git files. A sessions
    /// dir that can't be read throws.
    /// </remarks>
    internal static IReadOnlyList<SessionDir> FindMaybeOpen(string key, string runtimeDir)
    {
        List<string> paths;
        try
        {
            paths = [.. Directory.EnumerateDirectories(Path.Combine(runtimeDir, "sessions"))
                .Order(StringComparer.Ordinal)];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        return [.. paths.Select(path => new SessionDir(key, path)).Where(MayBeOpen)];
    }

    /// <summary>Tells whether <paramref name="session"/> may be open: compose.yaml isn't known to be gone.</summary>
    private static bool MayBeOpen(SessionDir session)
    {
        try
        {
            File.GetAttributes(session.ComposeFile);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Reads <paramref name="session"/>: whether it may still be running (its session.lock or its gate is held), and
    /// whether that can't be told (compose.yaml can't be statted, or a lock can't be probed: a read-only session dir
    /// without one, say).
    /// </summary>
    /// <remarks>Such a session is kept and marked, and never offered for removal.</remarks>
    private static OpenSession Inspect(SessionDir session)
    {
        var copies = File.Exists(session.ProtectedManifest);
        try
        {
            File.GetAttributes(session.ComposeFile);
            return new OpenSession(session, SessionRegistry.IsRunning(session), copies);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new OpenSession(session, Running: true, copies, Unreadable: true);
        }
    }

    /// <summary>
    /// Classifies what became of the project <paramref name="key"/> recorded as <paramref name="recordedDir"/>.
    /// </summary>
    /// <returns>
    /// Live when that dir still resolves to the key (by its main checkout, as <see cref="Project.Resolve"/> does),
    /// moved (with the key it has now) when it resolves to another key, missing when it's gone, unknown without a
    /// record.
    /// </returns>
    internal static Fate Classify(string key, string? recordedDir)
    {
        if (recordedDir is null)
            return new Fate.Unknown();
        if (!Directory.Exists(recordedDir))
            return new Fate.Missing(recordedDir);
        var real = Native.RealPath(recordedDir);
        if (real is null)
            return new Fate.Missing(recordedDir);
        var current = Project.ComputeKey(Project.FindRepo(real).RepoDir);
        return current == key ? new Fate.Live(recordedDir) : new Fate.Moved(recordedDir, current);
    }

    /// <summary>
    /// Finds the project key a Pen volume (a dir's &lt;key&gt;_dind or &lt;key&gt;_dind-&lt;hash&gt;, a docker
    /// session's &lt;key&gt;-&lt;session ID&gt;_tmp or &lt;key&gt;-&lt;session ID&gt;_var-tmp, or a leftover
    /// &lt;key&gt;_home or &lt;key&gt;_nuget) belongs to.
    /// </summary>
    /// <returns>The key, or null for any other volume.</returns>
    /// <remarks>
    /// A temp volume's key is what comes before its session ID (<see cref="CleanCommand.TryParseTempVolume"/>).
    /// Every other suffix's only underscore starts it, so the key is what comes before the last underscore.
    /// </remarks>
    internal static string? FindKeyOfVolume(string volume)
    {
        if (CleanCommand.TryParseTempVolume(volume, out var sessionKey, out _))
            return KeyPattern().IsMatch(sessionKey) ? sessionKey : null;
        var underscore = volume.LastIndexOf('_');
        if (underscore < 0)
            return null;
        var key = volume[..underscore];
        var known = CleanCommand.IsDindVolumeOf(key, volume)
            || CleanCommand.LegacyVolumeSuffixes.Contains(volume[(underscore + 1)..], StringComparer.Ordinal);
        return known && KeyPattern().IsMatch(key) ? key : null;
    }

    /// <summary>
    /// Tells whether <paramref name="image"/> (repository:tag) is a project layer of <paramref name="key"/>.
    /// </summary>
    /// <remarks>
    /// That's &lt;key&gt;, or &lt;key&gt;-&lt;hash&gt; for a linked worktree, tagged latest or with a tools image's
    /// hash (<see cref="Image.GetProjectLayerName"/>).
    /// </remarks>
    internal static bool IsImageOf(string key, string image) =>
        image.StartsWith(key, StringComparison.Ordinal) && LayerSuffix().IsMatch(image[key.Length..]);

    /// <summary>Reads the main checkout <paramref name="runtimeDir"/>'s project-dir records.</summary>
    /// <returns>The dir, or null when there's no record or it isn't an absolute path.</returns>
    internal static string? ReadProjectDir(string runtimeDir)
    {
        try
        {
            var dir = File.ReadAllText(Path.Combine(runtimeDir, ProjectRuntime.ProjectDirFile)).TrimEnd('\n');
            return dir.StartsWith('/') ? dir : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists every key, grouped by status, with how to remove an unknown one by hand and how to have a moved or
    /// missing one's open sessions ended.
    /// </summary>
    internal static IReadOnlyList<ListingSection> CreateListing(HostEnv host, IReadOnlyList<Entry> entries)
    {
        var sections = new List<ListingSection>();
        var removable = entries.Where(entry => entry.Removable).ToList();
        void Group<T>(string title, string? note, IReadOnlyList<Entry> from, Func<Entry, T, ListingItem> describe)
            where T : Fate
        {
            var items = new List<ListingItem>();
            foreach (var entry in from)
            {
                if (entry.Fate is T fate)
                    items.Add(describe(entry, fate));
            }
            if (items.Count > 0)
                sections.Add(new(title, items, note));
        }

        Group<Fate.Live>("kept, in use:", null, entries,
            (entry, live) => new([Out.Field(host.Display(live.Dir)), $"({entry.Key})"]));
        Group<Fate.Unknown>("kept, project unknown:",
            "pen hasn't run there since it began recording projects: run any pen command in it to record it, or\n"
                + "remove it by hand",
            entries, (entry, _) => DescribeUnknown(host, entry));
        Group<Fate>("kept, sessions that haven't ended:",
            "their protected copies may be the only good ones of the project's git files",
            [.. entries.Where(entry => !entry.Removable && entry.Status is Status.Moved or Status.Missing)],
            (entry, fate) => DescribeUnended(host, entry, fate));
        Group<Fate.Moved>("to remove, moved:", "the dir now belongs to another project", removable,
            (entry, moved) => new(
                [Out.Field(host.Display(moved.Dir)), $"({entry.Key}, now {moved.CurrentKey})"],
                DescribeContents(entry)));
        Group<Fate.Missing>("to remove, missing:",
            "the dir is gone: if it's on a volume that isn't mounted, mount it and run pen clean --stale again\n"
                + "instead",
            removable,
            (entry, missing) => new([Out.Field(host.Display(missing.Dir)), $"({entry.Key})"], DescribeContents(entry)));
        return sections;
    }

    /// <summary>Describes an unknown key, with the commands that remove what it has by hand.</summary>
    private static ListingItem DescribeUnknown(HostEnv host, Entry entry)
    {
        var commands = new List<string>();
        if (entry.Volumes.Count > 0)
            commands.Add($"docker volume rm {string.Join(' ', entry.Volumes)}");
        if (entry.Images.Count > 0)
            commands.Add($"docker image rm {string.Join(' ', entry.Images)}");
        if (entry.RuntimeDir is not null)
            commands.Add($"rm -r {Quote(host.Display(entry.RuntimeDir))}");
        return new([entry.Key], commands);
    }

    /// <summary>
    /// Describes a moved or missing key kept for its open sessions: which still run, where the others' protected
    /// copies are, and how to have those ended or remove them by hand.
    /// </summary>
    /// <remarks>
    /// <para>pen clean is the command named, since it ends a project's abandoned sessions and changes nothing else
    /// unless the user agrees. pen clean --stale itself never ends them: that checks git in the recorded dir, which
    /// now belongs to another project or isn't there. Only the abandoned sessions are offered for removal: a running
    /// session's Pen still needs its files to end it, and the rest of the key then goes the usual way.</para>
    /// <para>An abandoned session's agent may still be running (after a hangup compose may have left it), and a
    /// session is also kept open when its end couldn't remove its containers, so the command removes them before the
    /// files only Pen could end them from. compose down finds the stack by its labels, without the session's
    /// compose.yaml, but leaves the agent, which compose run started, so that goes first by name, and the proxy with
    /// it, which compose down has been seen to leave after Docker restarted it. Each line but the
    /// last ends in &amp;&amp;, so pasted it runs as one command that stops at the first failure.</para>
    /// </remarks>
    private static ListingItem DescribeUnended(HostEnv host, Entry entry, Fate fate)
    {
        var (columns, advice) = fate switch
        {
            Fate.Moved moved => (
                (string[])[Out.Field(host.Display(moved.Dir)), $"({entry.Key}, now {moved.CurrentKey})"],
                "make its old dir the project again (move what's there now aside, and the project back) and run\n"
                    + "pen clean there, which ends its sessions and restores the files (answer n to keep its\n"
                    + "sandbox); or remove the sessions' containers and files (copy what you need from any\n"
                    + "protected copies first; this skips Pen's check of the project's .git) and run pen clean\n"
                    + "--stale again, as one command:"),
            Fate.Missing missing => ((string[])[Out.Field(host.Display(missing.Dir)), $"({entry.Key})"],
                "if you moved the project, move it back (or if it's on a volume that isn't mounted, mount it) and\n"
                    + "run pen clean there, which ends its sessions and restores the files (answer n to keep its\n"
                    + "sandbox); if it's really gone, remove the sessions' containers and files (copy what you\n"
                    + "need from any protected copies first; this skips Pen's check of the project's .git) and\n"
                    + "run pen clean --stale again, as one command:"),
            _ => throw new ArgumentException("only a moved or missing key is kept for its sessions", nameof(fate)),
        };
        var lines = new List<string>();
        var stacks = new List<string>();
        var abandoned = new List<string>();
        foreach (var open in entry.OpenSessions)
        {
            if (open.Running)
            {
                lines.Add(open.Unreadable
                    ? $"{Out.Field(host.Display(open.Session.Path))} can't be read: check its permissions, then run "
                        + "pen clean --stale again"
                    : $"{Out.Field(open.Session.Container)} is still running: exit it first");
                continue;
            }
            // proxy-dind, like the proxy, has a restart policy, and binds the project.
            var proxyDind = File.Exists(open.Session.DockerMarker) ? $" {Quote(open.Session.ProxyDindContainer)}" : "";
            stacks.Add($"docker rm -f {Quote(open.Session.Container)}{proxyDind} {Quote(open.Session.ProxyContainer)} "
                + $"&& docker compose -p {Quote(open.Session.ComposeProject)} down -t 1 --remove-orphans -v &&");
            abandoned.Add(Quote(host.Display(open.Session.Path)));
            if (open.HasProtectedCopies)
                lines.Add($"{Out.Field(host.Display(open.Session.ProtectedDir))} (manifest.json lists them)");
        }
        if (abandoned.Count == 0)
        {
            lines.Add("then run pen clean --stale again");
        }
        else
        {
            lines.Add(advice);
            lines.AddRange(stacks);
            lines.Add($"rm -rf {string.Join(' ', abandoned)} && pen clean --stale");
        }
        return new(columns, lines);
    }

    /// <summary>Describes the volumes and images a key to remove has, as a line nested under it.</summary>
    /// <returns>The line, or none when it has neither.</returns>
    private static IReadOnlyList<string> DescribeContents(Entry entry)
    {
        var parts = new List<string>();
        if (entry.Volumes.Count > 0)
            parts.Add(string.Join(", ", entry.Volumes));
        if (entry.Images.Count > 0)
            parts.Add(string.Join(", ", entry.Images));
        return parts.Count == 0 ? [] : [string.Join("; ", parts)];
    }

    /// <summary>Quotes <paramref name="text"/> for a shell, unless it needs none.</summary>
    /// <remarks>A leading ~/ stays outside the quotes, so the shell still expands it.</remarks>
    internal static string Quote(string text)
    {
        if (text.All(c => char.IsAsciiLetterOrDigit(c) || "/~._-".Contains(c)))
            return text;
        return text.StartsWith("~/", StringComparison.Ordinal) ? "~/" + Shell.Quote(text[2..]) : Shell.Quote(text);
    }

    /// <summary>Removes one moved or missing key: its volumes, then its images, then its runtime dir.</summary>
    /// <returns>Whether all of it went; a failure is reported.</returns>
    /// <remarks>
    /// <para>
    /// It runs under project.lock exclusive, and only with no session that is or may be open, running or not: one
    /// could have opened since the listing. The runtime dir goes only once the rest has, so a failed key stays listed.
    /// </para>
    /// <para>
    /// The runtime dir holds the sandbox home, which the agent wrote, so it goes with <see cref="TreeRemover"/>,
    /// which removes a link in it and never follows one, and only once Docker shows none of the key's agent or dind
    /// containers is left to write there.
    /// </para>
    /// </remarks>
    internal static bool Remove(HostEnv host, Entry entry)
    {
        var runtimeDir = entry.RuntimeDir ?? host.GetRuntimeDir(entry.Key);
        using var projectLock = FileLock.TryTake(SessionRegistry.GetProjectLockFile(runtimeDir), exclusive: true);
        var open = projectLock is null ? [] : FindOpenSessions(entry.Key, runtimeDir);
        if (projectLock is null || open.Any(session => session.Running && !session.Unreadable))
        {
            Out.Warning($"skipping {entry.Key}: a session, pen sign, pen clean, or pen worktree add or remove " +
                "is running in it");
            return false;
        }
        if (open.Any(session => session.Unreadable))
        {
            Out.Warning($"skipping {entry.Key}: a session dir can't be read", hint: "check its permissions");
            return false;
        }
        if (open.Count > 0)
        {
            Out.Warning($"skipping {entry.Key}: it has a session that hasn't ended");
            return false;
        }

        if (PathChecks.ExistsOrIsLink(host.GetSandboxHomeDir(entry.Key)) && !HasNoHomeWriters(entry.Key))
            return false;
        if (!TryRemove(entry.Key, "volume", entry.Volumes) || !TryRemove(entry.Key, "image", entry.Images))
            return false;
        try
        {
            LayerContext.RemoveAllIn(runtimeDir);
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Out.Error($"couldn't remove {host.Display(runtimeDir)}: {Out.Describe(error)}");
            return false;
        }
        // The home goes first. Pen's records of it go even when it couldn't be removed in full, since a manifest of a
        // home missing some of its paths would mask them at the next refresh, while with none the next start adopts
        // what's left; the rest of the runtime dir stays. A home the remover refused is untouched, so they stay.
        var home = host.GetSandboxHomeDir(entry.Key);
        if (PathChecks.ExistsOrIsLink(home) && !TryRemoveTree(host, home, out var refused))
        {
            if (!refused)
                TryRemoveRecords(host, entry.Key, runtimeDir);
            return false;
        }
        if (!TryRemoveTree(host, runtimeDir, out _))
            return false;
        Out.WriteLine($"removed {entry.Key}");
        return true;
    }

    /// <summary>Checks that none of <paramref name="key"/>'s agent, dind or proxy containers is left.</summary>
    /// <returns>Whether none is; one that is, or a docker ps that fails, is reported.</returns>
    private static bool HasNoHomeWriters(string key)
    {
        try
        {
            var writers = Docker.ListHomeWriters(key);
            if (writers.Count == 0)
                return true;
            Out.Warning($"skipping {key}: {Docker.DescribeWriting(writers, "its")}",
                hint: $"remove {(writers.Count == 1 ? "it" : "them")} with docker rm -f {string.Join(' ', writers)}");
        }
        catch (PenException error)
        {
            Out.Warning($"skipping {key}: {error.Message}", error.Details, error.Hint);
        }
        return false;
    }

    /// <summary>Removes Pen's records of <paramref name="key"/>'s sandbox home from <paramref name="runtimeDir"/>.
    /// </summary>
    /// <returns>Whether they're gone (or there were none); what couldn't be removed is reported.</returns>
    private static bool TryRemoveRecords(HostEnv host, string key, string runtimeDir)
    {
        IReadOnlyList<string> records;
        try
        {
            records = HomeAdmission.ListRecords(runtimeDir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Out.Error($"couldn't list Pen's records of {key}'s sandbox home: {Out.Describe(error)}");
            return false;
        }
        var failures = HomeAdmission.RemoveRecords(host, records);
        if (failures.Count == 0)
            return true;
        Out.Error($"couldn't remove all of Pen's records of {key}'s sandbox home:",
            [
                .. failures.Select(failure =>
                    $"{Out.Field(host.Display(failure.Path))}: {Out.Describe(failure.Error)}"),
            ]);
        return false;
    }

    /// <summary>Removes <paramref name="runtimeDir"/>, a runtime dir or the sandbox home in one, from the state root
    /// with <see cref="TreeRemover"/>.</summary>
    /// <returns>Whether it's gone (or wasn't there); what couldn't be removed is reported. <c>refused</c> is set when
    /// the remover refused it, so nothing of it was removed.</returns>
    private static bool TryRemoveTree(HostEnv host, string runtimeDir, out bool refused)
    {
        refused = false;
        IReadOnlyList<TreeRemovalFailure> failures;
        try
        {
            failures = TreeRemover.Remove(runtimeDir, host.StateRoot, host.Home);
        }
        catch (ArgumentException refusal)
        {
            Out.Error(
                $"can't remove {Out.Field(host.Display(runtimeDir))}: {TreeRemover.DescribeRefusal(refusal)}");
            refused = true;
            return false;
        }
        if (failures.Count == 0)
            return true;
        Out.Error($"couldn't remove all of {Out.Field(host.Display(runtimeDir))}:",
            [
                .. failures.Select(failure =>
                    $"{Out.Field(host.Display(failure.Path))}: {Out.Describe(failure.Error)}"),
            ]);
        return false;
    }

    /// <summary>Removes a key's volumes or images with docker <paramref name="kind"/> rm.</summary>
    /// <returns>Whether they went (or there were none); a failure is reported.</returns>
    private static bool TryRemove(string key, string kind, IReadOnlyList<string> names)
    {
        if (names.Count == 0)
            return true;
        var result = Proc.Capture("docker", [kind, "rm", .. names]);
        if (result.ExitStatus.ExitCode == 0)
            return true;
        Out.Error($"couldn't remove {key}'s {kind}s: {Docker.DescribeError(result.StandardError)}");
        return false;
    }

    /// <summary>Lists the volumes whose names start with pen-.</summary>
    private static List<string> ListVolumes()
    {
        var result = Proc.Capture("docker", ["volume", "ls", "-q", "--filter", "name=^pen-"]);
        if (result.ExitStatus.ExitCode != 0)
            throw new PenException(Docker.DescribeFailure("volume ls", result.StandardError, daemonQuery: true));
        return SplitLines(result.StandardOutput);
    }

    /// <summary>Lists the images whose repositories start with pen-, as repository:tag.</summary>
    private static List<string> ListImages()
    {
        var result = Proc.Capture("docker",
            ["image", "ls", "--format", "{{.Repository}}:{{.Tag}}", "--filter", "reference=pen-*"]);
        if (result.ExitStatus.ExitCode != 0)
            throw new PenException(Docker.DescribeFailure("image ls", result.StandardError, daemonQuery: true));
        return SplitLines(result.StandardOutput);
    }

    /// <summary>Splits docker's output into its non-empty lines, trimmed.</summary>
    private static List<string> SplitLines(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>A project key: pen-&lt;clean name&gt;-&lt;8 hex&gt; (<see cref="Project.ComputeKey"/>).</summary>
    [GeneratedRegex("^pen-[a-z0-9_-]+-[0-9a-f]{8}$")]
    private static partial Regex KeyPattern();

    /// <summary>What follows a key in a project layer's name: a worktree's hash, if any, and the tag.</summary>
    [GeneratedRegex("^(-[0-9a-f]{8})?:(latest|[0-9a-f]{16})$")]
    private static partial Regex LayerSuffix();

    /// <summary>A tools image: pen-tools:&lt;16 hex&gt;.</summary>
    [GeneratedRegex(@"^pen-tools:[0-9a-f]{16}\z")]
    private static partial Regex ToolsTag();
}

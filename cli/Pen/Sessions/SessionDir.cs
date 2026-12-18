using System.Globalization;
using System.Text.Json;
using Pen.Egress;
using Pen.GitProtection;
using Pen.Masking;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Control;
using Pen.Shared.Egress;
using Pen.Tools;

namespace Pen.Sessions;

/// <summary>
/// One session's directory, sessions/&lt;id&gt; under the project's runtime dir, and the files in it.
/// </summary>
/// <remarks>
/// It holds the session's lock, its gate and attach files, the generated compose.yaml, the proxy's proxy.json, the env
/// compose needs, the records pen ps and the session-end check read, and the proxy's event log, which outlives the
/// session.
/// </remarks>
internal sealed class SessionDir(string projectKey, string path)
{
    public string Path { get; } = path;

    /// <summary>Gets the session's ID, the directory's name.</summary>
    public string Id { get; } = System.IO.Path.GetFileName(path);

    public string ProjectKey => projectKey;

    /// <summary>Gets the project's runtime dir: a session's dir is &lt;runtime dir&gt;/sessions/&lt;id&gt;.</summary>
    public string RuntimeDir => System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(Path)!)!;

    /// <summary>Gets the name of the session's compose project, &lt;key&gt;-&lt;id&gt;.</summary>
    public string ComposeProject => $"{projectKey}-{Id}";

    public string Container => $"{ComposeProject}-agent";

    /// <summary>Gets the name of the dind container, in a docker session.</summary>
    public string DindContainer => $"{ComposeProject}-dind";

    /// <summary>Gets the name of the ports service's container, when ports are forwarded.</summary>
    public string PortsContainer => $"{ComposeProject}-ports";

    /// <summary>Gets the path of compose.yaml, whose presence marks the session open.</summary>
    public string ComposeFile => GetPath("compose.yaml");

    /// <summary>
    /// Gets the path of the compose override: mounts over the project mount, dind's and the ports service's settings.
    /// </summary>
    public string OverrideFile => GetPath("session.yaml");

    /// <summary>Gets the name of the proxy's container.</summary>
    public string ProxyContainer => $"{ComposeProject}-proxy";

    /// <summary>
    /// Gets the path of the dir holding proxy.json, which the proxy's container mounts read-only at /etc/pen-proxy.
    /// </summary>
    /// <remarks>The dir, not the file, is mounted, so a proxy.json replaced through a rename is what it sees.</remarks>
    public string ProxyConfigDir => GetPath("proxy");

    /// <summary>Gets the path of proxy.json, the proxy's settings and the policy it starts with
    /// (<see cref="ProxyConfigFile"/>).</summary>
    public string ProxyConfigPath => System.IO.Path.Combine(ProxyConfigDir, "proxy.json");

    /// <summary>Gets the name of the container of dind's git filter, in a docker session (proxy-dind).</summary>
    public string ProxyDindContainer => $"{ComposeProject}-proxy-dind";

    /// <summary>
    /// Gets the path of the dir holding proxy-dind's proxy.json, which its container mounts read-only at
    /// /etc/pen-proxy: there only in a docker session whose proxy runs the git filter.
    /// </summary>
    public string ProxyDindConfigDir => GetPath("proxy-dind");

    /// <summary>Gets the path of proxy-dind's proxy.json (<see cref="ProxyConfigFile.ForDind"/>).</summary>
    public string ProxyDindConfigPath => System.IO.Path.Combine(ProxyDindConfigDir, "proxy.json");

    /// <summary>Gets the path of the marker <see cref="AgentRunner"/> writes once compose up has started proxy-dind.
    /// </summary>
    public string ProxyDindStartedMarker => GetPath("proxy-dind-started");

    /// <summary>Tells whether the session runs proxy-dind: a docker session whose proxy runs the git filter.</summary>
    public bool HasProxyDind => IsDocker && File.Exists(ProxyDindConfigPath);

    /// <summary>
    /// Gets the path of the marker <see cref="AgentRunner"/> writes once compose up has started the session's proxy.
    /// </summary>
    /// <remarks>
    /// Before it's there, a missing proxy container is one not created yet, which reads proxy.json when it starts;
    /// after, one that was removed, leaving the session without a network. Only Pen writes it: the session dir isn't
    /// mounted into any container.
    /// </remarks>
    public string ProxyStartedMarker => GetPath("proxy-started");

    /// <summary>
    /// Gets the path of the marker the session's own pen keeps while it holds the agent paused because the session's
    /// proxy isn't ready (<see cref="ProxyLiveness"/>), for pen ps and pen attach.
    /// </summary>
    public string ProxyPausedMarker => GetPath("proxy-paused");

    /// <summary>
    /// Gets the path of the marker a session's end writes when its check couldn't finish (the check of the working
    /// tree, or a docker session's full .git check), keeping the session open for the next pen command to check again.
    /// </summary>
    /// <remarks>
    /// Its containers are gone by then, so the next end only checks again and closes the session. Its name is the one
    /// older Pens wrote for the check of the working tree, so the sessions they left are read the same way.
    /// </remarks>
    public string EndCheckPendingMarker => GetPath("tree-check-pending");

    /// <summary>
    /// Gets the path of the marker a session's end keeps from before it removes the session's containers until its
    /// check is over, so a session start in a project that check covers refuses meanwhile.
    /// </summary>
    /// <remarks>
    /// A check that can't finish writes <see cref="EndCheckPendingMarker"/> before this is deleted, so there's never a
    /// moment with neither. One a killed Pen leaves stays until the next end of the session deletes it; only
    /// <see cref="EndCheckPendingMarker"/> words that end's output.
    /// </remarks>
    public string EndCheckRunningMarker => GetPath("tree-check-running");

    /// <summary>
    /// Gets the path of the marker a docker session's end writes when it keeps the session open, its check not
    /// pending, for the copies of protected files it couldn't put back because the project dir or the git dir it
    /// started with outside it isn't the directory the session pinned any more: it lists those dirs, for pen ps.
    /// </summary>
    /// <remarks>
    /// Each later end of the session writes it again or deletes it, and it goes with the session's files.
    /// </remarks>
    public string KeptForCopiesMarker => GetPath("copies-kept");

    /// <summary>Writes <see cref="KeptForCopiesMarker"/>, listing <paramref name="replaced"/>.</summary>
    public void WriteKeptForCopies(IEnumerable<string> replaced) =>
        File.WriteAllText(KeptForCopiesMarker, string.Concat(replaced.Select(dir => dir + "\0")));

    /// <summary>Reads the dirs <see cref="KeptForCopiesMarker"/> lists.</summary>
    /// <returns>The dirs, or null when the session isn't kept for its copies or the marker can't be read.</returns>
    public IReadOnlyList<string>? ReadKeptForCopies()
    {
        try
        {
            return File.ReadAllText(KeptForCopiesMarker).Split('\0')[..^1];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Gets the path of the dir the proxy writes its event log to, which outlives the session.</summary>
    public string EventsDir => GetPath("events");

    /// <summary>Reads the session's proxy.json.</summary>
    /// <returns>Its settings, or null when it's missing, unreadable, or not what Pen writes.</returns>
    public ProxyConfigFile? ReadProxyConfig()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(ProxyConfigPath),
                ProxyConfigJson.Default.ProxyConfigFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Tells whether the session's proxy.json names a path for start.sh to make read-only
    /// (<see cref="ProxyConfigFile.ProtectSettings"/>), so its proxy keeps a <see cref="ProtectRecord"/>.</summary>
    /// <returns>Whether it does: false where it names none, as one an older Pen wrote, or can't be read.</returns>
    /// <remarks>Read apart from <see cref="ReadProxyConfig"/>, whose strict reading refuses the proxy.json of a
    /// project outside a repo, which pen writes with no git dir for the watcher.</remarks>
    public bool ReadProtectsPaths()
    {
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllBytes(ProxyConfigPath));
            return config.RootElement.ValueKind is JsonValueKind.Object
                && config.RootElement.TryGetProperty("Protect", out var protect)
                && protect.ValueKind is JsonValueKind.Object
                && protect.TryGetProperty("Paths", out var paths)
                && paths.ValueKind is JsonValueKind.Array
                && paths.EnumerateArray().Any(path => path.ValueKind is JsonValueKind.Object
                    && path.TryGetProperty("Kind", out var kind)
                    && kind.ValueKind is JsonValueKind.String
                    && kind.GetString() == ProxyConfigFile.ReadOnlyKind);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>Writes the session's proxy.json, replacing it whole through a rename.</summary>
    /// <remarks>
    /// The proxy reads it only when it starts, so one restarting meanwhile reads the old file or the new one, never
    /// a mix. The dir is the host user's alone; the proxy, which runs as that user, reads it.
    /// </remarks>
    public void WriteProxyConfig(ProxyConfigFile config)
    {
        var temporary = System.IO.Path.Combine(ProxyConfigDir, "proxy.json.tmp");
        File.Delete(temporary);
        File.WriteAllBytes(temporary,
            JsonSerializer.SerializeToUtf8Bytes(config, ProxyConfigJson.Default.ProxyConfigFile));
        File.Move(temporary, ProxyConfigPath, overwrite: true);
    }

    /// <summary>Writes proxy-dind's proxy.json, once, at the start: it holds no policy, so nothing changes it.
    /// </summary>
    public void WriteProxyDindConfig(ProxyConfigFile config) =>
        File.WriteAllBytes(ProxyDindConfigPath,
            JsonSerializer.SerializeToUtf8Bytes(config, ProxyConfigJson.Default.ProxyConfigFile));

    /// <summary>Reads what the session's proxy enforces now, from its proxy.json.</summary>
    /// <returns>
    /// The policy pen last set; with no proxy.json, or one that can't be read, nothing allowed or denied. It records
    /// the tool domains the session started with.
    /// </returns>
    /// <remarks>
    /// The session's end only reports from it, so a damaged file doesn't fail the end.
    /// </remarks>
    public EgressPolicy ReadEgress()
    {
        try
        {
            if (ReadProxyConfig() is { } config)
                return config.Policy.ToPolicy();
        }
        catch (ArgumentException)
        {
            // An entry pen wouldn't write: reported as nothing allowed.
        }
        return new([], open: false, deny: [], toolDomains: []);
    }

    /// <summary>Reads the proxy's event log, oldest first: events.jsonl.1, then events.jsonl.</summary>
    /// <returns>Its lines, read as they're enumerated, within <see cref="EventLogReader"/>'s limits; a missing file
    /// adds none.</returns>
    /// <remarks>Each file is opened only if it's a regular file, never through a link.</remarks>
    public IEnumerable<string> ReadEventLines()
    {
        foreach (var name in new[] { EventLogFiles.Previous, EventLogFiles.Current })
        {
            using var handle = Native.OpenRegularNoFollow(System.IO.Path.Combine(EventsDir, name));
            if (handle is null)
                continue;
            // Unbuffered: the reader reads in large blocks of its own.
            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 0);
            foreach (var line in EventLogReader.ReadLines(stream))
                yield return line;
        }
    }

    /// <summary>Reads the proxy's record of the session's protected paths from its events dir
    /// (<see cref="ProtectRecord"/>), the list of those that lost their protection while it ran.</summary>
    /// <returns>The reading, which tells a record that's missing, can't be read, is damaged or may lack a loss from one
    /// that lists no loss.</returns>
    /// <remarks>The file is opened only if it's a regular file, never through a link, and read only if it's no
    /// larger than a record can be. Anything at <see cref="ProtectRecord.IncompleteMarkerName"/>, or a name there that
    /// can't be looked at, makes it <see cref="ProtectRecordOutcome.Incomplete"/>.</remarks>
    public ProtectRecordReading ReadProtectRecord()
    {
        var reading = ReadProtectRecordFile();
        var marker = System.IO.Path.Combine(EventsDir, ProtectRecord.IncompleteMarkerName);
        if (reading.Outcome is ProtectRecordOutcome.Read or ProtectRecordOutcome.Missing
            && !(Native.Stat(marker, follow: false, out var unmarked) is null && unmarked))
        {
            return new(ProtectRecordOutcome.Incomplete, reading.Record);
        }
        return reading;
    }

    /// <summary>Reads <see cref="ProtectRecord.FileName"/> alone, for <see cref="ReadProtectRecord"/>.</summary>
    private ProtectRecordReading ReadProtectRecordFile()
    {
        var path = System.IO.Path.Combine(EventsDir, ProtectRecord.FileName);
        if (Native.Stat(path, follow: false, out var missing) is null && missing)
            return ProtectRecordReading.Missing;
        using var handle = Native.OpenRegularNoFollow(path);
        if (handle is null)
            return ProtectRecordReading.Unreadable;
        try
        {
            // pen-proxy replaces the record through a rename, so the open file doesn't change while it's read.
            var size = RandomAccess.GetLength(handle);
            if (size > ProtectRecord.MaxBytes)
                return new(ProtectRecordOutcome.Damaged, null);
            var bytes = new byte[size];
            var length = 0;
            int read;
            while (length < bytes.Length && (read = RandomAccess.Read(handle, bytes.AsSpan(length), length)) > 0)
                length += read;
            return ProtectRecordReading.Parse(bytes.AsSpan(0, length));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ProtectRecordReading.Unreadable;
        }
    }

    /// <summary>
    /// Tells whether the proxy's event log has rotated, so the events at the start of the session may be gone: it keeps
    /// only <see cref="EventLogFiles.Current"/> and the file before it.
    /// </summary>
    public bool HasRotatedEventLog() => File.Exists(System.IO.Path.Combine(EventsDir, EventLogFiles.Previous));

    /// <summary>Gets the path of the session's lock, which its Pen holds exclusive while it runs.</summary>
    public string LockFile => GetPath("session.lock");

    /// <summary>
    /// Gets the path of the lock pen allow and pen deny hold exclusive while they choose the next policy revision,
    /// rewrite proxy.json and have the proxy apply the policy.
    /// </summary>
    /// <remarks>
    /// Nothing else takes it, and a session's presence goes by compose.yaml, not by it. Deleting the session's files
    /// deletes it with the rest.
    /// </remarks>
    public string AclLockFile => GetPath("acl.lock");

    /// <summary>
    /// Gets the path of the session's gate: each pen attach holds it shared while it runs, and a Pen ending the
    /// session after its own Pen died holds it exclusive through the end.
    /// </summary>
    /// <remarks>
    /// Written at the start, before compose.yaml, and deleted after it, so an open session that supports attaching
    /// always has it. It's only ever taken as it is (<see cref="Platform.FileLock.TryTakeExisting"/>), never created
    /// again.
    /// </remarks>
    public string AttachGateFile => GetPath("attach.lock");

    /// <summary>
    /// Gets the path of the dir of attach files, one per pen attach, each held exclusive by its own
    /// (<see cref="AttachFile"/>).
    /// </summary>
    public string AttachDir => GetPath("attach");

    /// <summary>
    /// Gets the path of the marker of a session that supports attaching: one started by an older Pen has none.
    /// </summary>
    /// <remarks>Written and deleted along with the gate.</remarks>
    public string AttachableMarker => GetPath("attachable");

    /// <summary>Gets the path of the env compose runs with, one NAME=value per line.</summary>
    public string EnvFile => GetPath("session.env");

    /// <summary>Gets the path of the file that's present when the session started in a repo.</summary>
    /// <remarks>It holds the repo's common git dir; empty, from an older Pen, means PROJECT_DIR/.git.</remarks>
    public string StartedWithGit => GetPath("started-with-git");

    /// <summary>
    /// Gets the path of the list of submodule repos in the common git dir at the start that the session takes as the
    /// submodules' own: those every session open then listed too (<see cref="ModuleBaseline"/>).
    /// </summary>
    /// <remarks>
    /// Each path is NUL-terminated; the session-end check quarantines any others. It goes after compose.yaml when the
    /// session's files are deleted, so an open session started in a repo always has it.
    /// </remarks>
    public string ModulesFile => GetPath("modules");

    /// <summary>
    /// Gets the path of the list of the nested clones' .git the session's git filter serves
    /// (<see cref="NestedExports"/>), each with its device, inode and birth time at the start.
    /// </summary>
    /// <remarks>
    /// Each is the device, the inode and the birth time (nanoseconds since the Unix epoch), each followed by a space,
    /// then the path, NUL-terminated. The session-end check leaves one that's still that directory where it is.
    /// </remarks>
    public string ServedReposFile => GetPath("served-repos");

    /// <summary>
    /// Gets the path of the directories the session's end may change things in, which a path inside another session's
    /// project could lead elsewhere from: the project dir and the common dirs outside it the session serves, each with
    /// its device, inode and birth time at the start (<see cref="GitProtection.TrustedRoot"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each is the device, the inode and the birth time (nanoseconds since the Unix epoch, or "-" where the file system
    /// gives none), each followed by a space, then the path, NUL-terminated.
    /// </para>
    /// <para>
    /// Every session this Pen starts has it, docker or not, and the Pens before had none: one without it came from a
    /// Pen whose sessions' end checked .git in full, which it still gets (<see cref="NeedsFullCheck"/>). It goes after
    /// compose.yaml when the session's files are deleted, so an open session started by this Pen always has it.
    /// </para>
    /// </remarks>
    public string TrustedRootsFile => GetPath("trusted-roots");

    /// <summary>
    /// Gets the path of the list of the linked worktrees' .git files the session's watcher keeps by their content
    /// (<see cref="WorktreeExports"/>), each with what it held at the start.
    /// </summary>
    /// <remarks>
    /// Each is the path, NUL-terminated, then the content, NUL-terminated (neither holds a NUL). The session-end check
    /// leaves one that still holds just that where it is.
    /// </remarks>
    public string ServedWorktreesFile => GetPath("served-worktrees");

    /// <summary>
    /// Gets the path of where a linked worktree host Git adds to the project while a session without Docker-in-Docker
    /// runs may lead for the session-end check to keep it (<see cref="Sessions.HostWorktreeDirs"/>).
    /// </summary>
    /// <remarks>
    /// Each common dir is "common " and its path, NUL-terminated; each directory of symlinks, "links " and its path,
    /// NUL-terminated.
    /// </remarks>
    public string HostWorktreeDirsFile => GetPath("host-worktree-dirs");

    /// <summary>
    /// Gets the path of what could make host Git run a program in each common dir outside the project a docker session
    /// serves, at its start (<see cref="CommonDirScan"/>), for its end check to report what's new.
    /// </summary>
    /// <remarks>
    /// The host user's home, NUL-terminated; then for each common dir its path, NUL-terminated, and its items'
    /// fingerprints (<see cref="CommonDirScan.Fingerprint"/>), separated by spaces, NUL-terminated.
    /// </remarks>
    public string ServedCommonDirsFile => GetPath("served-common-dirs");

    /// <summary>
    /// Gets the path of the hooks in each git dir inside the project that a docker session's containers in dind can
    /// reach past the git filter (its own .git and each served clone's), and in their module repos, at its start
    /// (<see cref="CommonDirScan.TakeHooks"/>), for its end check to move aside what's new or changed.
    /// </summary>
    /// <remarks>
    /// For each git dir its path, NUL-terminated, and its hooks' fingerprints
    /// (<see cref="CommonDirScan.Fingerprint"/>), separated by spaces, NUL-terminated.
    /// </remarks>
    public string ServedHooksFile => GetPath("served-hooks");

    /// <summary>
    /// Gets the path of the copies of the symlinks linked worktrees' gitdirs go through, a directory for each directory
    /// holding them, which the agent's container mounts read-only at that directory's path
    /// (<see cref="WorktreeExports.LinkDirs"/>).
    /// </summary>
    public string WorktreeLinksDir => GetPath("worktree-links");

    /// <summary>
    /// Gets the path of the copies of the protected files, and their manifest (<see cref="ProtectedFiles"/>).
    /// </summary>
    public string ProtectedDir => GetPath("protected");

    /// <summary>Gets the path of the manifest of the protected files' copies.</summary>
    public string ProtectedManifest => System.IO.Path.Combine(ProtectedDir, "manifest.json");

    /// <summary>
    /// Gets the path of the manifest, once the files in it have been put back and their copies deleted.
    /// </summary>
    public string RestoredManifest => GetPath("restored-manifest.json");

    /// <summary>
    /// Gets the path of the list of the paths the session protects (<see cref="MaskPlan.ProtectedDirs"/>,
    /// <see cref="MaskPlan.ProtectedFiles"/> and <see cref="MaskPlan.MissingProtectedFiles"/>), each as it was at the
    /// start, for its end to report what became of it (<see cref="ProtectedPathsAtStart"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each is NUL-terminated: "dir ", then a directory's device, inode and birth time (nanoseconds since the Unix
    /// epoch, or "-" where the file system gives none), each followed by a space, then the path; "missing " and the
    /// path for a file that didn't exist; or "file ", then its device, inode, birth time and content
    /// (<see cref="ProtectedFileState.Content"/>), each followed by a space, then the path. Each path is relative to
    /// the project dir.
    /// </para>
    /// <para>
    /// It lists every path proxy.json makes read-only, so a session whose proxy keeps a record of them always has
    /// one. A session that protects nothing has none, as has one an older Pen started: neither gets a report. It goes
    /// after compose.yaml when the session's files are deleted, so a retry of an open session's end reports the same.
    /// </para>
    /// </remarks>
    public string ProtectedFilesRecord => GetPath("protected-files");

    /// <summary>
    /// Gets the path of when the session's proxy container last started, by Docker's clock (its State.StartedAt, as
    /// docker inspect gives it), which the session's end reads once the agent's container is gone, before it removes
    /// the proxy's: a <see cref="ProtectRecord"/> written before then wasn't written by the proxy's last run.
    /// </summary>
    /// <remarks>
    /// Docker's restart of the proxy fails once the agent's container is gone (it shares its PID namespace), which
    /// leaves StartedAt as it was, so the time read then is the last run's. It's written only for a session that
    /// protects paths, and kept, like <see cref="ProtectedFilesRecord"/>, until after compose.yaml, so a retry of an
    /// end that removed the proxy's container reads the same time.
    /// </remarks>
    public string ProxyLastStartFile => GetPath("proxy-last-start");

    /// <summary>
    /// Gets the path of the marker that an end of the session has reported what its protected paths went through
    /// (<see cref="Masking.ProtectReport"/>), so an end that only checks again, after one that couldn't finish, reports
    /// them only where the end before was stopped before it did.
    /// </summary>
    public string ProtectReportedMarker => GetPath("protect-reported");

    /// <summary>Writes when the session's proxy container last started, as docker inspect gave it.</summary>
    public void WriteProxyLastStart(string startedAt) => File.WriteAllText(ProxyLastStartFile, startedAt + "\n");

    /// <summary>Reads when the session's proxy container last started (<see cref="ProxyLastStartFile"/>).</summary>
    /// <returns>The time, in nanoseconds since the Unix epoch, or null where it wasn't recorded, can't be read or is
    /// no time a container that ran has.</returns>
    public long? ReadProxyLastStart()
    {
        string text;
        try
        {
            text = File.ReadAllText(ProxyLastStartFile).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return ProxyRunEvents.TryParseTime(text, out var nanoseconds) ? nanoseconds : null;
    }

    /// <summary>
    /// Gets the path of the files mounted over what the session hides and replaces (<see cref="Masking.MaskFiles"/>).
    /// </summary>
    public string MasksDir => GetPath("masks");

    /// <summary>
    /// Gets the path of the home seed staged for the session (<see cref="Configuration.SeedStaging"/>), which it
    /// mounts read-only at /etc/pen/seed.
    /// </summary>
    public string SeedDir => GetPath("seed");

    /// <summary>Gets the path of the command run in the sandbox, for pen ps.</summary>
    /// <remarks>Each argument is NUL-terminated; empty means a shell.</remarks>
    public string CommandFile => GetPath("command");

    /// <summary>Gets the path of when the session started, in UTC, for pen ps.</summary>
    public string StartedFile => GetPath("started");

    /// <summary>Gets the path of the ports forwarded from the host's 127.0.0.1, one per line, for pen ps.</summary>
    public string PortsFile => GetPath("ports");

    /// <summary>Gets the path of the session's tools, as name:version, one per line, for pen ps.</summary>
    public string ToolsFile => GetPath("tools");

    /// <summary>Gets the path of the domains the session's tools brought, one per line.</summary>
    /// <remarks>
    /// Rewriting its allowlist keeps them, whether they came from a flag no later command knows about or from a
    /// recipe a later Pen has changed. Only what the session started with, never read again from .pen/.
    /// </remarks>
    public string ToolDomainsFile => GetPath("tool-domains");

    /// <summary>Gets the path of the hosts the session alone allows or denies, as pen watch's answers granted them
    /// (<see cref="EgressGrants"/>).</summary>
    /// <remarks>
    /// In the session dir itself, which no container mounts, so only Pen writes it; the proxy sees the grants only in
    /// the policy of its proxy.json. Rewriting the session's policy keeps them, and they end with the session.
    /// </remarks>
    public string EgressGrantsFile => GetPath("egress-grants");

    /// <summary>
    /// Gets the path of the marker of a docker session, whose compose calls all pass --profile docker.
    /// </summary>
    /// <remarks>
    /// Written before compose.yaml, so an open session that has none isn't a docker session. It decides the stack's
    /// wiring (dind and proxy-dind); the session-end bookkeeping goes by <see cref="NeedsFullCheck"/>.
    /// </remarks>
    public string DockerMarker => GetPath("docker");

    /// <summary>Tells whether this is a docker session (<see cref="DockerMarker"/>).</summary>
    public bool IsDocker => File.Exists(DockerMarker);

    /// <summary>
    /// Tells whether the session keeps the session-end bookkeeping: protected copies, the session-end .git check, the
    /// "git wasn't checked" states and pausing for host Git. A docker session does, since containers its agent starts
    /// in Docker-in-Docker can reach the git dirs past the git filter, and so does one started by a Pen without the git
    /// filter's records (<see cref="TrustedRootsFile"/>), whose agent may have written them directly.
    /// </summary>
    /// <remarks>Every other session's git dirs were served by the git filter throughout.</remarks>
    public bool NeedsFullCheck => IsDocker || !File.Exists(TrustedRootsFile);

    public string GetPath(string name) => System.IO.Path.Combine(Path, name);

    /// <summary>Checks whether the session's files are still there, so its stack may be up.</summary>
    public bool IsOpen() => File.Exists(ComposeFile);

    public void WriteCommand(IReadOnlyList<string> command) =>
        File.WriteAllText(CommandFile, string.Concat(command.Select(argument => argument + "\0")));

    /// <summary>Reads the command run in the sandbox.</summary>
    /// <returns>The command, or null for a session started by a Pen that didn't record it.</returns>
    public string[]? ReadCommand() =>
        File.Exists(CommandFile) ? File.ReadAllText(CommandFile).Split('\0')[..^1] : null;

    /// <summary>Writes the submodule repos the session takes as the submodules' own.</summary>
    public void WriteModules(IEnumerable<string> repos) =>
        File.WriteAllText(ModulesFile, string.Concat(repos.Select(repo => repo + "\0")));

    /// <summary>Reads the submodule repos the session took as the submodules' own at its start.</summary>
    /// <returns>The repos, or null for a session started by a Pen that didn't record them.</returns>
    public string[]? ReadModules() =>
        File.Exists(ModulesFile) ? File.ReadAllText(ModulesFile).Split('\0')[..^1] : null;

    /// <summary>Writes the nested clones' .git the session serves, as they were pinned at the start.</summary>
    /// <remarks>Each has a birth time: <see cref="NestedExports.Plan"/> refuses a clone without one.</remarks>
    public void WriteServedRepos(IEnumerable<PinnedDir> gitDirs) =>
        File.WriteAllText(ServedReposFile, string.Concat(gitDirs.Select(gitDir =>
            string.Create(CultureInfo.InvariantCulture,
                $"{gitDir.Device} {gitDir.Inode} {gitDir.BirthTime} {gitDir.Path}\0"))));

    /// <summary>Reads the nested clones' .git the session served.</summary>
    /// <returns>
    /// Each one as pinned at the start, by its path; none for a session that recorded none. An entry that can't be
    /// read, or has no birth time, is left out, so the session-end check doesn't keep that clone.
    /// </returns>
    public IReadOnlyDictionary<string, PinnedDir> ReadServedRepos()
    {
        Dictionary<string, PinnedDir> served = new(StringComparer.Ordinal);
        if (!File.Exists(ServedReposFile))
            return served;
        foreach (var entry in File.ReadAllText(ServedReposFile).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(' ', 4);
            var invariant = CultureInfo.InvariantCulture;
            if (parts.Length == 4
                && ulong.TryParse(parts[0], NumberStyles.None, invariant, out var device)
                && ulong.TryParse(parts[1], NumberStyles.None, invariant, out var inode)
                && long.TryParse(parts[2], NumberStyles.AllowLeadingSign, invariant, out var birthTime))
            {
                served[parts[3]] = new(parts[3], parts[3], device, inode, birthTime);
            }
        }
        return served;
    }

    /// <summary>Writes the directories the session's end may change things in, as they were pinned at the start.
    /// </summary>
    public void WriteTrustedRoots(IEnumerable<PinnedDir> dirs) =>
        File.WriteAllText(TrustedRootsFile, string.Concat(dirs.Select(dir =>
        {
            var birthTime = dir.BirthTime?.ToString(CultureInfo.InvariantCulture) ?? "-";
            return string.Create(CultureInfo.InvariantCulture, $"{dir.Device} {dir.Inode} {birthTime} {dir.Path}\0");
        })));

    /// <summary>Reads the directories the session's end may change things in.</summary>
    /// <returns>
    /// Each one as pinned at the start, by its path; or null for a session that recorded none, whose end opens each
    /// as named. An entry that can't be read is left out, and its directory opened as named.
    /// </returns>
    public IReadOnlyDictionary<string, PinnedDir>? ReadTrustedRoots()
    {
        if (!File.Exists(TrustedRootsFile))
            return null;
        Dictionary<string, PinnedDir> pinned = new(StringComparer.Ordinal);
        foreach (var entry in File.ReadAllText(TrustedRootsFile).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(' ', 4);
            var invariant = CultureInfo.InvariantCulture;
            long? birthTime = null;
            if (parts.Length == 4 && parts[2] != "-")
            {
                if (!long.TryParse(parts[2], NumberStyles.AllowLeadingSign, invariant, out var birth))
                    continue;
                birthTime = birth;
            }
            if (parts.Length == 4
                && ulong.TryParse(parts[0], NumberStyles.None, invariant, out var device)
                && ulong.TryParse(parts[1], NumberStyles.None, invariant, out var inode))
            {
                pinned[parts[3]] = new(parts[3], parts[3], device, inode, birthTime);
            }
        }
        return pinned;
    }

    /// <summary>Writes the linked worktrees' .git files the session keeps, with what each held at the start.</summary>
    public void WriteServedWorktrees(IEnumerable<ServedWorktree> worktrees) =>
        File.WriteAllText(ServedWorktreesFile,
            string.Concat(worktrees.Select(worktree => $"{worktree.GitFile}\0{worktree.Content}\0")));

    /// <summary>Reads the linked worktrees' .git files the session kept.</summary>
    /// <returns>What each held at the start, by its path; none for a session that recorded none.</returns>
    public IReadOnlyDictionary<string, string> ReadServedWorktrees()
    {
        Dictionary<string, string> served = new(StringComparer.Ordinal);
        if (!File.Exists(ServedWorktreesFile))
            return served;
        var fields = File.ReadAllText(ServedWorktreesFile).Split('\0');
        for (var i = 0; i + 1 < fields.Length; i += 2)
            served[fields[i]] = fields[i + 1];
        return served;
    }

    /// <summary>Writes where a linked worktree host Git adds while the session runs may lead to be kept.</summary>
    public void WriteHostWorktreeDirs(HostWorktreeDirs dirs) =>
        File.WriteAllText(HostWorktreeDirsFile, string.Concat(
            dirs.CommonDirs.Select(dir => $"{CommonDirTag}{dir}\0").Concat(
                dirs.LinkDirs.Select(dir => $"{LinkDirTag}{dir}\0"))));

    /// <summary>Reads where a linked worktree host Git added while the session ran may lead to be kept.</summary>
    /// <returns>What the session recorded; none for a session that recorded none.</returns>
    public HostWorktreeDirs ReadHostWorktreeDirs()
    {
        if (!File.Exists(HostWorktreeDirsFile))
            return HostWorktreeDirs.None;
        List<string> commonDirs = [];
        List<string> linkDirs = [];
        foreach (var entry in File.ReadAllText(HostWorktreeDirsFile).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.StartsWith(CommonDirTag, StringComparison.Ordinal))
                commonDirs.Add(entry[CommonDirTag.Length..]);
            else if (entry.StartsWith(LinkDirTag, StringComparison.Ordinal))
                linkDirs.Add(entry[LinkDirTag.Length..]);
        }
        return new(commonDirs, linkDirs);
    }

    /// <summary>Writes the paths the session protects, as they were at its start.</summary>
    public void WriteProtectedPaths(ProtectedPathsAtStart paths) =>
        File.WriteAllText(ProtectedFilesRecord, string.Concat(
            paths.Dirs.Select(FormatProtectedDir).Concat(paths.Files.Select(FormatProtectedFile))));

    /// <summary>Formats one directory's entry of <see cref="ProtectedFilesRecord"/>, NUL-terminated.</summary>
    private static string FormatProtectedDir(ProtectedDirRecord dir)
    {
        var birthTime = dir.BirthTime?.ToString(CultureInfo.InvariantCulture) ?? "-";
        return string.Create(CultureInfo.InvariantCulture,
            $"{DirTag}{dir.Device} {dir.Inode} {birthTime} {dir.RelativePath}\0");
    }

    /// <summary>Formats one entry of <see cref="ProtectedFilesRecord"/>, NUL-terminated.</summary>
    private static string FormatProtectedFile(ProtectedFileRecord file)
    {
        if (file.AtStart is not { } state)
            return $"{MissingTag}{file.RelativePath}\0";
        var birthTime = state.BirthTime?.ToString(CultureInfo.InvariantCulture) ?? "-";
        return string.Create(CultureInfo.InvariantCulture,
            $"{FileTag}{state.Device} {state.Inode} {birthTime} {state.Content} {file.RelativePath}\0");
    }

    /// <summary>Reads the paths the session protected, as they were at its start.</summary>
    /// <returns>
    /// Each file and each directory, in the order written; or null for a session that recorded none, which protected
    /// nothing or was started by an older Pen. An entry that can't be read is left out.
    /// </returns>
    public ProtectedPathsAtStart? ReadProtectedPaths()
    {
        if (!File.Exists(ProtectedFilesRecord))
            return null;
        List<ProtectedFileRecord> files = [];
        List<ProtectedDirRecord> dirs = [];
        foreach (var entry in File.ReadAllText(ProtectedFilesRecord).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (ParseProtectedFile(entry) is { } file)
                files.Add(file);
            else if (ParseProtectedDir(entry) is { } dir)
                dirs.Add(dir);
        }
        return new(files, dirs);
    }

    /// <summary>Parses one directory's entry of <see cref="ProtectedFilesRecord"/>, without its NUL.</summary>
    /// <returns>The entry, or null if it isn't one or can't be read.</returns>
    internal static ProtectedDirRecord? ParseProtectedDir(string entry)
    {
        if (!entry.StartsWith(DirTag, StringComparison.Ordinal))
            return null;
        var parts = entry[DirTag.Length..].Split(' ', 4);
        var invariant = CultureInfo.InvariantCulture;
        if (parts.Length != 4 || parts[3].Length == 0
            || !ulong.TryParse(parts[0], NumberStyles.None, invariant, out var device)
            || !ulong.TryParse(parts[1], NumberStyles.None, invariant, out var inode))
        {
            return null;
        }
        long? birthTime = null;
        if (parts[2] != "-")
        {
            if (!long.TryParse(parts[2], NumberStyles.AllowLeadingSign, invariant, out var birth))
                return null;
            birthTime = birth;
        }
        return new(parts[3], device, inode, birthTime);
    }

    /// <summary>Parses one entry of <see cref="ProtectedFilesRecord"/>, without its NUL.</summary>
    /// <returns>The entry, or null if it can't be read.</returns>
    internal static ProtectedFileRecord? ParseProtectedFile(string entry)
    {
        if (entry.StartsWith(MissingTag, StringComparison.Ordinal))
            return entry.Length > MissingTag.Length ? new(entry[MissingTag.Length..], null) : null;
        if (!entry.StartsWith(FileTag, StringComparison.Ordinal))
            return null;
        var parts = entry[FileTag.Length..].Split(' ', 5);
        var invariant = CultureInfo.InvariantCulture;
        long? birthTime = null;
        if (parts.Length != 5 || parts[4].Length == 0
            || !ulong.TryParse(parts[0], NumberStyles.None, invariant, out var device)
            || !ulong.TryParse(parts[1], NumberStyles.None, invariant, out var inode)
            || !IsProtectedContent(parts[3]))
        {
            return null;
        }

        if (parts[2] != "-")
        {
            if (!long.TryParse(parts[2], NumberStyles.AllowLeadingSign, invariant, out var birth))
                return null;
            birthTime = birth;
        }
        return new(parts[4], new(device, inode, birthTime, parts[3]));
    }

    /// <summary>Tells whether <paramref name="content"/> is a <see cref="ProtectedFileState.Content"/>.</summary>
    private static bool IsProtectedContent(string content)
    {
        const string Hashed = "sha256:";
        if (content.StartsWith(Hashed, StringComparison.Ordinal))
        {
            var hex = content.AsSpan(Hashed.Length);
            return hex.Length == 64 && !hex.ContainsAnyExcept("0123456789abcdef");
        }

        const string Sized = "size:";
        var parts = content.StartsWith(Sized, StringComparison.Ordinal) ? content[Sized.Length..].Split(':') : [];
        return parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>What starts a missing file's entry in <see cref="ProtectedFilesRecord"/>.</summary>
    private const string MissingTag = "missing ";

    /// <summary>What starts an existing file's entry in <see cref="ProtectedFilesRecord"/>.</summary>
    private const string FileTag = "file ";

    /// <summary>What starts a directory's entry in <see cref="ProtectedFilesRecord"/>.</summary>
    private const string DirTag = "dir ";

    /// <summary>What starts a common dir's entry in <see cref="HostWorktreeDirsFile"/>.</summary>
    private const string CommonDirTag = "common ";

    /// <summary>What starts a directory of symlinks' entry in <see cref="HostWorktreeDirsFile"/>.</summary>
    private const string LinkDirTag = "links ";

    /// <summary>Writes what could make host Git run a program in each common dir the session serves, now.</summary>
    /// <param name="home">The host user's home, which the end check expands includes of ~/ paths with too.</param>
    /// <param name="commonDirs">The common dirs, real paths.</param>
    public void WriteServedCommonDirs(string home, IEnumerable<string> commonDirs) =>
        File.WriteAllText(ServedCommonDirsFile, home + "\0" + string.Concat(commonDirs.Select(dir =>
            $"{dir}\0{string.Join(' ', CommonDirScan.Take(dir, home).Items.Select(CommonDirScan.Fingerprint))}\0")));

    /// <summary>Reads what the session recorded of the common dirs it served at its start.</summary>
    /// <returns>Each common dir with its record; none for a session that recorded none.</returns>
    public IReadOnlyList<CommonDirBaseline> ReadServedCommonDirs()
    {
        if (!File.Exists(ServedCommonDirsFile))
            return [];
        var fields = File.ReadAllText(ServedCommonDirsFile).Split('\0');
        List<CommonDirBaseline> baselines = [];
        for (var i = 1; i + 1 < fields.Length; i += 2)
        {
            baselines.Add(new(fields[i], fields[0],
                fields[i + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)));
        }
        return baselines;
    }

    /// <summary>Writes the hooks in each git dir inside the project that containers in dind can reach past the git
    /// filter, now.</summary>
    /// <param name="gitDirs">The git dirs, real paths.</param>
    public void WriteServedHooks(IEnumerable<string> gitDirs) =>
        File.WriteAllText(ServedHooksFile, string.Concat(gitDirs.Select(dir =>
            $"{dir}\0{string.Join(' ', CommonDirScan.TakeHooks(dir).Items.Select(CommonDirScan.Fingerprint))}\0")));

    /// <summary>Reads what the session recorded of the hooks in the git dirs inside the project at its start.</summary>
    /// <returns>Each git dir's hooks' fingerprints; none for a session that recorded none.</returns>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> ReadServedHooks()
    {
        Dictionary<string, IReadOnlySet<string>> hooks = new(StringComparer.Ordinal);
        if (!File.Exists(ServedHooksFile))
            return hooks;
        var fields = File.ReadAllText(ServedHooksFile).Split('\0');
        for (var i = 0; i + 1 < fields.Length; i += 2)
        {
            hooks[fields[i]] =
                fields[i + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        }
        return hooks;
    }

    public void WriteStarted(DateTime utc) =>
        File.WriteAllText(StartedFile, utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

    public void WritePorts(IReadOnlyList<int> ports) =>
        File.WriteAllText(PortsFile,
            string.Concat(ports.Select(port => port.ToString(CultureInfo.InvariantCulture) + "\n")));

    /// <summary>Reads the ports forwarded from the host.</summary>
    /// <returns>The ports; none for a session started by a Pen that didn't record them.</returns>
    public IReadOnlyList<int> ReadPorts()
    {
        if (!File.Exists(PortsFile))
            return [];
        return [.. File.ReadAllLines(PortsFile)
            .Select(line => int.TryParse(line, CultureInfo.InvariantCulture, out var port) ? port : 0)
            .Where(port => port > 0)];
    }

    /// <summary>Writes the session's tools and the domains they brought.</summary>
    public void WriteTools(IEnumerable<ToolSpec> tools, IEnumerable<string> domains)
    {
        File.WriteAllText(ToolsFile, string.Concat(tools.Select(tool => tool + "\n")));
        File.WriteAllText(ToolDomainsFile, string.Concat(domains.Select(domain => domain + "\n")));
    }

    /// <summary>Reads the session's tools.</summary>
    /// <returns>The tools; none for a session started by a Pen that didn't record them.</returns>
    public string[] ReadTools() => File.Exists(ToolsFile) ? File.ReadAllLines(ToolsFile) : [];

    /// <summary>Reads the domains the session's tools brought.</summary>
    /// <returns>The domains; none for a session started by a Pen that didn't record them.</returns>
    public string[] ReadToolDomains() => File.Exists(ToolDomainsFile) ? File.ReadAllLines(ToolDomainsFile) : [];

    /// <summary>Reads the hosts the session alone allows or denies.</summary>
    /// <returns>The grants, each list without an entry that isn't one exact host name
    /// (<see cref="EgressGrants.IsGrantable"/>); none when the file is missing, unreadable or damaged.</returns>
    public EgressGrants ReadEgressGrants()
    {
        try
        {
            if (!File.Exists(EgressGrantsFile))
                return EgressGrants.None;
            return JsonSerializer.Deserialize(File.ReadAllBytes(EgressGrantsFile),
                EgressGrantsJson.Default.EgressGrants)?.Validated() ?? EgressGrants.None;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or NotSupportedException)
        {
            return EgressGrants.None;
        }
    }

    /// <summary>Writes the hosts the session alone allows or denies, replacing the file whole through a rename.
    /// </summary>
    public void WriteEgressGrants(EgressGrants grants)
    {
        var temporary = EgressGrantsFile + ".tmp";
        File.Delete(temporary);
        File.WriteAllBytes(temporary,
            JsonSerializer.SerializeToUtf8Bytes(grants, EgressGrantsJson.Default.EgressGrants));
        File.Move(temporary, EgressGrantsFile, overwrite: true);
    }

    /// <summary>Reads whether the session started in a repo, and its common git dir.</summary>
    /// <returns>
    /// Whether it started in a repo, and the common git dir it started with, or null when it didn't start in one
    /// or its Pen didn't record the dir.
    /// </returns>
    public GitAtStart ReadGit()
    {
        if (!File.Exists(StartedWithGit))
            return new(false, null);
        var common = File.ReadAllText(StartedWithGit).TrimEnd('\n');
        return new(true, common.Length == 0 ? null : common);
    }

    /// <summary>Reads the project's main checkout as its runtime dir records it.</summary>
    /// <returns>The main checkout, or null if that can't be read.</returns>
    public string? ReadRepoDir()
    {
        var sessions = System.IO.Path.GetDirectoryName(Path);
        var runtime = sessions is null ? null : System.IO.Path.GetDirectoryName(sessions);
        if (runtime is null)
            return null;
        try
        {
            return File.ReadAllText(System.IO.Path.Combine(runtime, ProjectRuntime.ProjectDirFile)).TrimEnd('\n');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reads when the session started.</summary>
    /// <returns>The time, in UTC, or null when it wasn't recorded or can't be read.</returns>
    public DateTime? ReadStarted()
    {
        if (!File.Exists(StartedFile))
            return null;
        var styles = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;
        return DateTime.TryParse(File.ReadAllText(StartedFile).Trim(), CultureInfo.InvariantCulture, styles,
            out var started)
            ? started
            : null;
    }

    /// <summary>Reads the env compose runs with; none when the file is missing.</summary>
    public Dictionary<string, string> ReadEnv()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(EnvFile))
            return env;
        foreach (var line in File.ReadAllLines(EnvFile))
        {
            var equals = line.IndexOf('=');
            if (equals > 0)
                env[line[..equals]] = line[(equals + 1)..];
        }
        return env;
    }
}

/// <summary>Whether a session started in a repo, and the common git dir it started with.</summary>
/// <param name="StartedWithGit">Whether it started in a repo.</param>
/// <param name="CommonGitDir">
/// The common git dir, or null when it didn't start in a repo or its Pen didn't record the dir.
/// </param>
internal sealed record GitAtStart(bool StartedWithGit, string? CommonGitDir);

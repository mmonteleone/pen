using System.Globalization;
using System.Security.Cryptography;
using Pen.Configuration;
using Pen.GitProtection;
using Pen.Masking;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Control;

namespace Pen.Sessions;

/// <summary>
/// Creates a new session's directory and writes its files, compose.yaml last; deletes them if that fails, and when
/// the session has ended.
/// </summary>
/// <remarks>
/// An instance writes one project's sessions, so a write takes only what differs per session. Deleting needs only
/// the session's dir, and teardown and recovery have no project to hand, so those members are static.
/// </remarks>
internal sealed class SessionFiles(HostEnv host, Project project, TimeProvider clock)
{
    private const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Where the proxy's container mounts the session's events dir (compose.yaml).</summary>
    internal const string ProxyEventsDir = "/var/log/pen-proxy";

    /// <summary>The revision of the policy a session starts with; each pen allow or pen deny sets a higher one.
    /// </summary>
    internal const long FirstPolicyRevision = 1;

    private string RuntimeDir => host.GetRuntimeDir(project.Key);

    /// <summary>
    /// Gets what tells whether a directory is on an overlay file system, null when that can't be found out
    /// (<see cref="Native.IsOnOverlay"/> unless a test gives another).
    /// </summary>
    internal Func<string, bool?> IsOnOverlay { get; init; } = Native.IsOnOverlay;

    /// <summary>
    /// Gets what copies a directory up from an overlay's lower layer (<see cref="Native.CopyUpDirectory"/> unless a
    /// test gives another).
    /// </summary>
    internal Action<string> CopyUp { get; init; } = Native.CopyUpDirectory;

    /// <summary>
    /// Gets the repos the session serves that are projects of their own, in path order, each of whose runtime dirs
    /// exists: a docker session's writing holds each one's worktree-admin.lock shared too.
    /// </summary>
    internal IReadOnlyList<Project> Served { get; init; } = [];

    /// <summary>Creates a new session's directory, with a random ID no other session has.</summary>
    public SessionDir CreateDir()
    {
        var sessions = Path.Combine(RuntimeDir, "sessions");
        while (true)
        {
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
            var path = Path.Combine(sessions, id);
            if (Directory.Exists(path))
                continue;
            Directory.CreateDirectory(path, Dir700);
            return new SessionDir(project.Key, path);
        }
    }

    /// <summary>Takes a new session's lock, which the caller holds until the session has ended.</summary>
    /// <exception cref="InvalidOperationException">The lock is taken: nothing else takes a new session's.</exception>
    public static FileLock TakeLock(SessionDir session) =>
        FileLock.TryTake(session.LockFile, exclusive: true)
            ?? throw new InvalidOperationException("new session's lock is taken");

    /// <summary>
    /// Writes a new session's files: in a docker session the protected files' copies, then the env, the records pen ps
    /// and a docker session's end check read, and the stack's files, compose.yaml last. If that fails, they're deleted
    /// (<see cref="WriteOrDelete"/>).
    /// </summary>
    /// <returns>The env compose runs with.</returns>
    /// <exception cref="PenException">
    /// pen worktree add or remove held worktree-admin.lock too long, or a file can't be written.
    /// </exception>
    /// <remarks>
    /// The caller holds the new session's lock. A docker session's writing holds worktree-admin.lock shared
    /// (<see cref="SessionPause"/>), so the protected files and module list aren't saved from a worktree entry being
    /// made or deleted, and the session doesn't open while pen worktree add or remove has the repo's docker sessions
    /// paused. It holds each served repo's (<see cref="Served"/>) shared too, taken after its own, so what it saves of
    /// those repos isn't saved while pen worktree add or remove runs there, and one that runs there next finds the
    /// session open (<see cref="SessionRegistry.RefuseWorktreeAdminWhileServed"/>). Any other session saves neither,
    /// and isn't paused.
    /// </remarks>
    public IReadOnlyDictionary<string, string> Write(
        SessionDir session,
        SessionRequest request,
        Preparation prepared,
        IReadOnlyList<int> forwarded)
    {
        // Inside, so a refusal at the limit deletes the session's dir too.
        return WriteOrDelete(session, () =>
        {
            using var adminLock = request.Docker ? SessionPause.TakeShared(RuntimeDir, clock, "not starting") : null;
            using var servedLocks = request.Docker ? SessionPause.TakeSharedForServing(host, Served, clock) : null;
            return WriteAll(session, request, prepared, forwarded);
        });
    }

    /// <summary>
    /// Writes a new session's files with <paramref name="write"/>, deleting them if that fails: without compose.yaml
    /// the session never opened and nothing ran in it.
    /// </summary>
    /// <param name="session">The new session, whose lock this holds.</param>
    /// <param name="write">Writes the session's files, compose.yaml last.</param>
    /// <returns>What <paramref name="write"/> returns.</returns>
    internal static T WriteOrDelete<T>(SessionDir session, Func<T> write)
    {
        try
        {
            return write();
        }
        catch
        {
            try
            {
                Delete(session);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Not open, so the next run here deletes what's left once it's old (SessionRecovery).
            }
            throw;
        }
    }

    /// <summary>Deletes an ended session's files, except the proxy's event log (events/).</summary>
    internal static void Delete(SessionDir session)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(session.Path))
        {
            if (entry == session.EventsDir || entry == session.LockFile
                || entry == session.ComposeFile || entry == session.RestoredManifest
                || entry == session.StartedWithGit || entry == session.ModulesFile
                || entry == session.ServedReposFile || entry == session.ServedWorktreesFile
                || entry == session.HostWorktreeDirsFile || entry == session.TrustedRootsFile
                || entry == session.ProtectedFilesRecord || entry == session.ProxyLastStartFile
                || entry == session.DockerMarker
                || entry == session.AttachGateFile || entry == session.AttachableMarker)
            {
                continue;
            }

            if (entry == session.AttachDir)
                DeleteAttachDir(session);
            else if (Directory.Exists(entry))
                Directory.Delete(entry, recursive: true);
            else
                File.Delete(entry);
        }
        // compose.yaml marks the session open, so it goes last but for the lock, the gate and the marker that it
        // supports attaching, the docker marker, and the records of what it vouched for, the module repos it listed,
        // the repos it served, the directories it pinned and the files it protected: an open session always has those,
        // so a retry of its end stops the same containers, keeps the same repos and gets the same check and report; and
        // when its proxy last started, which an end that removed the proxy's container read first.
        File.Delete(session.ComposeFile);
        File.Delete(session.DockerMarker);
        File.Delete(session.RestoredManifest);
        File.Delete(session.StartedWithGit);
        File.Delete(session.ModulesFile);
        File.Delete(session.ServedReposFile);
        File.Delete(session.ServedWorktreesFile);
        File.Delete(session.HostWorktreeDirsFile);
        File.Delete(session.TrustedRootsFile);
        File.Delete(session.ProtectedFilesRecord);
        File.Delete(session.ProxyLastStartFile);
        File.Delete(session.AttachableMarker);
        File.Delete(session.AttachGateFile);
        File.Delete(session.LockFile);
    }

    /// <summary>Deletes the session's attach dir, leaving it if a pen attach running there makes that fail.</summary>
    /// <remarks>
    /// Deleting a held attach file is fine: its holder deletes it again when it exits. One made meanwhile keeps the
    /// dir, which then goes with the ended session's dir (<see cref="SessionRecovery"/>).
    /// </remarks>
    private static void DeleteAttachDir(SessionDir session)
    {
        try
        {
            Directory.Delete(session.AttachDir, recursive: true);
        }
        catch (IOException) { }
    }

    /// <summary>
    /// Writes the files mounted over what's hidden and replaced, and lists every mount over the project.
    /// </summary>
    /// <returns><paramref name="protection"/>, then the mask mounts (<see cref="MaskFiles.Write"/>).</returns>
    internal static IReadOnlyList<Mount> WriteMasks(
        SessionDir session,
        IReadOnlyList<Mount> protection,
        MaskPlan masks) =>
        [.. protection, .. MaskFiles.Write(session.MasksDir, masks)];

    /// <summary>
    /// Writes the session's files, compose.yaml last; <see cref="Write"/> deletes them if this throws.
    /// </summary>
    /// <returns>The env compose runs with.</returns>
    private Dictionary<string, string> WriteAll(
        SessionDir session,
        SessionRequest request,
        Preparation prepared,
        IReadOnlyList<int> forwarded)
    {
        ProtectedFiles.RequireSessionDirOutside(session, prepared.Mounts, project.Dir);
        // A docker session's protected files and module list, by the open docker sessions found again and their lists
        // read again: one that opened between the preparation's read and its scan could have made a repo the scan
        // found.
        if (request.Docker)
        {
            ModuleBaseline.NarrowAndSave(new(
                Session: session,
                Mounts: prepared.Mounts,
                Chosen: prepared.Modules,
                Open: SessionRegistry.FindOpenFullyChecked(session.ProjectKey, RuntimeDir),
                CommonGitDir: project.CommonGitDir,
                Dir: project.Dir));
        }
        StageSeed(session);
        var env = BuildEnv(session, prepared);
        File.WriteAllLines(session.EnvFile, env.Select(variable => $"{variable.Key}={variable.Value}"));
        WriteRecords(session, request, prepared, forwarded);
        var dind = request.Docker ? new DindService(session.DindContainer, DindService.GetAlias(project.Dir)) : null;
        WriteStackFiles(session, dind, prepared, forwarded);
        return env;
    }

    /// <summary>
    /// Stages the home seed into the session's dir, which the session mounts in its place, and shows the warnings.
    /// </summary>
    /// <remarks>
    /// sync-seed.sh copies the staged seed into the home inside the sandbox: Pen never writes into the home from the
    /// host. The session dir is deleted at the end, staged seed and all. Problems with the seed only warn; the start
    /// fails only if the staged seed's dir can't be created (a full disk, say).
    /// </remarks>
    private void StageSeed(SessionDir session)
    {
        var staging = new SeedStaging(host, SandboxTrees.Find(host), SeedLimits.Default, project.Dir, project.RepoDir);
        foreach (var warning in staging.Stage(session.SeedDir).Warnings)
            Out.Warning(warning);
    }

    /// <summary>Builds the env compose runs with, which compose.yaml interpolates.</summary>
    private Dictionary<string, string> BuildEnv(SessionDir session, Preparation prepared)
    {
        var uid = prepared.Rootless ? "0" : host.Uid.ToString(CultureInfo.InvariantCulture);
        var gid = prepared.Rootless ? "0" : host.Gid.ToString(CultureInfo.InvariantCulture);
        return new(StringComparer.Ordinal)
        {
            ["PROJECT_DIR"] = project.Dir,
            ["PEN_PROJECT"] = project.Key,
            ["PEN_UID"] = uid,
            ["PEN_GID"] = gid,
            ["NUGET_PACKAGES"] = host.NuGetPackages,
            ["PEN_IMAGE"] = prepared.Image,
            ["PEN_SEED"] = session.SeedDir,
            ["PEN_HOME"] = host.GetSandboxHomeDir(project.Key),
            ["PEN_NUGET"] = host.NuGetCacheDir,
            ["PEN_NUGET_SCRATCH"] = host.NuGetScratchDir,
            ["PEN_DIND_VOLUME"] = SessionRunner.GetDindVolumeName(project),
            ["PEN_PROXY_IMAGE"] = prepared.ProxyImage,
            ["PEN_PROXY_FEATURES"] = string.Join(',', CreateProxyConfig(prepared).Features),
            ["PEN_DIND_ANCHOR"] = ChooseDindAnchor(uid, gid),
            // Whether another project's open session encloses this one, whose agent could race what the agent's
            // container runs by path in the project (the codegraph tool doesn't index then).
            ["PEN_ENCLOSED"] = SessionRegistry.FindEnclosing(host, project.Key, project.Dir).Count > 0 ? "1" : "0",
        };
    }

    /// <summary>Chooses the user of dind's anchor, uid:gid: the agent's, unless that's root, which the anchor can't be
    /// without capabilities (rootless Docker's container root, which is the host user, needs no user of its own to
    /// reach the project).</summary>
    internal static string ChooseDindAnchor(string uid, string gid) => uid == "0" ? "65534:65534" : $"{uid}:{gid}";

    /// <summary>Makes the session's proxy.json, with the policy it starts with and what it protects.</summary>
    private static ProxyConfigFile CreateProxyConfig(Preparation prepared) =>
        ProxyConfigFile.ForSession(ProxyEventsDir, prepared.Egress, FirstPolicyRevision,
            prepared.Files.ToWatcherSettings(), prepared.Files.ToGitFilterSettings(),
            prepared.Masks.ToProtectSettings());

    /// <summary>
    /// Writes the session's records for pen ps and the stack: the docker marker, and its ports, tools, command and
    /// start time; what its end check goes by; and what pen attach needs: the gate, the attach dir and the marker that
    /// it supports attaching.
    /// </summary>
    private void WriteRecords(
        SessionDir session,
        SessionRequest request,
        Preparation prepared,
        IReadOnlyList<int> forwarded)
    {
        if (request.Docker)
            File.WriteAllText(session.DockerMarker, "");
        session.WritePorts(forwarded);
        session.WriteTools(prepared.Tools, prepared.Egress.ToolDomains);
        session.WriteCommand(request.Command);
        session.WriteStarted(clock.GetUtcNow().UtcDateTime);
        // Every session's end moves aside a repo in the project that isn't one it started with: the nested clones it
        // served, while each is the same directory, and the linked worktrees' .git files, while each holds what it
        // held at the start.
        session.WriteServedRepos(prepared.Files.Nested.GitDirs);
        session.WriteServedWorktrees(prepared.Files.Worktrees.Worktrees);
        // And the common git dir it started with, which a docker session's module baseline records with its list; and
        // where a linked worktree host Git adds meanwhile may lead to be kept, which a docker session's end moves.
        if (!request.Docker && project.CommonGitDir is { } commonGitDir)
            File.WriteAllText(session.StartedWithGit, commonGitDir + "\n");
        if (prepared.Files.HostWorktrees.CommonDirs.Count > 0)
            session.WriteHostWorktreeDirs(prepared.Files.HostWorktrees);
        if (request.Docker)
            WriteEndCheckRecords(session, prepared);
        // And the directories the end may change things in, which tell a session from a Pen whose sessions' end checked
        // .git in full (SessionDir.NeedsFullCheck).
        session.WriteTrustedRoots(PinTrustedRoots(PinProjectDir(), prepared));
        // Before compose.yaml, which marks the session open, so an open session started by this Pen has them all.
        File.WriteAllText(session.AttachGateFile, "");
        Directory.CreateDirectory(session.AttachDir, Dir700);
        File.WriteAllText(session.AttachableMarker, "");
    }

    /// <summary>
    /// Pins the directories the session's end may change things in: the project dir and the common dirs outside it
    /// the session serves.
    /// </summary>
    private static IEnumerable<PinnedDir> PinTrustedRoots(PinnedDir? projectDir, Preparation prepared)
    {
        if (projectDir is not null)
            yield return projectDir;
        foreach (var common in prepared.Files.Worktrees.CommonDirs)
            yield return common.Dir;
    }

    /// <summary>
    /// Pins the project dir as one the session's end may change things in, copying it up first where it's on an
    /// overlay file system.
    /// </summary>
    /// <returns>The pin, or null if it isn't a directory.</returns>
    /// <exception cref="PenException">
    /// It's on an overlay file system and couldn't be copied up, or whether it's on one can't be found out.
    /// </exception>
    /// <remarks>
    /// A directory still in an overlay's lower layer is copied up by the first change below it, which gives it the
    /// upper layer's birth time, so the end would take it for another put in its place and change nothing in it. Once
    /// copied up, its birth time and inode stay as they are. The project dir is a real path, so its last component
    /// isn't followed.
    /// </remarks>
    internal PinnedDir? PinProjectDir()
    {
        switch (IsOnOverlay(project.Dir))
        {
            case true:
                try
                {
                    CopyUp(project.Dir);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Native.CopyUpDirectory's own messages say what stopped it.
                    var reason = exception is UnauthorizedAccessException denied
                        ? Out.DescribePermissionDenied(denied)
                        : exception.Message;
                    throw new PenException($"not starting: {Out.Field(project.Dir)} is on an overlay file system " +
                        $"and pen couldn't copy it up ({reason}), so it couldn't tell at the session's end whether " +
                        "it was replaced");
                }
                break;
            case null:
                throw new PenException($"not starting: pen can't tell whether {Out.Field(project.Dir)} is on an " +
                    "overlay file system, where it would have to copy it up to tell at the session's end whether " +
                    "it was replaced");
        }
        return Native.Stat(project.Dir, follow: false) is { IsDirectory: true } status
            ? new(project.Dir, ".", status.Device, status.Inode, status.BirthTime)
            : null;
    }

    /// <summary>
    /// Writes what only a docker session's end check goes by, besides the protected files and module list: what could
    /// make host Git run a program in each common dir outside the project, and the hooks of the git dirs inside it.
    /// </summary>
    /// <remarks>
    /// Containers the agent starts in Docker-in-Docker can reach the git dirs in the project past the git filter,
    /// through a non-recursive bind of the project, and a privileged one can write the common dirs outside it that
    /// proxy-dind binds read-only. Written before compose up, so before any of those containers.
    /// </remarks>
    private void WriteEndCheckRecords(SessionDir session, Preparation prepared)
    {
        // The end check reports what's new that could make host Git run a program in each common dir outside the
        // project.
        if (prepared.Files.Worktrees.CommonDirs.Count > 0)
        {
            session.WriteServedCommonDirs(host.Home,
                prepared.Files.Worktrees.CommonDirs.Select(common => common.Dir.Path));
        }
        // And moves aside a hook that's new or changed in the git dirs inside the project: a main checkout's .git and
        // each served clone's.
        var git = Path.Combine(project.Dir, ".git");
        string[] gitDirs =
        [
            .. Directory.Exists(git) && !PathChecks.IsLink(git) ? [git] : Array.Empty<string>(),
            .. prepared.Files.Nested.GitDirs.Select(gitDir => gitDir.Path),
        ];
        if (gitDirs.Length > 0)
            session.WriteServedHooks(gitDirs);
    }

    /// <summary>
    /// Records each path the session protects as it is now, for its end to report one that isn't what it was: which
    /// directory each protected directory is (a placeholder made for it included), and which file each protected file
    /// is and what it holds, or that it's missing (<see cref="SessionDir.ProtectedFilesRecord"/>).
    /// </summary>
    /// <exception cref="PenException">A protected path isn't the one the plan found, or can't be read.</exception>
    /// <remarks>
    /// Taken once the plan's paths have been looked at again (<see cref="MaskPlan.ThrowIfChanged()"/>), just before the
    /// mounts are written. A session that protects nothing writes none.
    /// </remarks>
    private void WriteProtectedPaths(SessionDir session, MaskPlan masks)
    {
        if (masks.ProtectedDirs.Count + masks.ProtectedFiles.Count + masks.MissingProtectedFiles.Count == 0)
            return;
        var files = masks.ProtectedFiles.Select(file => new ProtectedFileRecord(file.RelativePath, ReadProtected(file)))
            .Concat(masks.MissingProtectedFiles.Select(missing => new ProtectedFileRecord(missing.RelativePath, null)))
            .OrderBy(file => file.RelativePath, StringComparer.Ordinal);
        var dirs = masks.ProtectedDirs.Select(ReadProtectedDir)
            .OrderBy(dir => dir.RelativePath, StringComparer.Ordinal);
        session.WriteProtectedPaths(new([.. files], [.. dirs]));
    }

    /// <summary>
    /// Reads which directory a protected directory is, reached from the project dir through descriptors, never through
    /// a symlink.
    /// </summary>
    /// <exception cref="PenException">It isn't the directory the plan found, or can't be looked at.</exception>
    private ProtectedDirRecord ReadProtectedDir(MaskedPath dir)
    {
        FileStatus? status;
        try
        {
            using var parent = Native.OpenParentBelow(null, project.Dir, dir.Path);
            status = Native.StatIn(parent, Path.GetFileName(dir.Path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PenException($"not starting: pen couldn't look at {Out.Field(dir.RelativePath)}/, which this " +
                $"session protects: {Out.Field(exception.Message)}");
        }

        if (status is { IsDirectory: true } found && found.Device == dir.Device && found.Inode == dir.Inode)
            return new(dir.RelativePath, found.Device, found.Inode, found.BirthTime);
        throw new PenException($"not starting: {Out.Field(dir.RelativePath)}/, which this session protects, is " +
            "another directory now: the project changed while the session was being prepared, so run pen again");
    }

    /// <summary>
    /// Reads which file a protected file is and what it holds, reached from the project dir through descriptors,
    /// never through a symlink.
    /// </summary>
    /// <exception cref="PenException">It isn't the file the plan found, or can't be read.</exception>
    private ProtectedFileState ReadProtected(MaskedPath file)
    {
        ProtectedFileState? state;
        try
        {
            using var parent = Native.OpenParentBelow(null, project.Dir, file.Path);
            using var handle = Native.OpenProtectedIn(parent, Path.GetFileName(file.Path), write: false);
            state = handle is null ? null : ProtectedFileState.Read(handle);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PenException($"not starting: pen couldn't read {Out.Field(file.RelativePath)}, which this " +
                $"session protects: {Out.Field(exception.Message)}");
        }

        if (state is not null && state.Device == file.Device && state.Inode == file.Inode)
            return state;
        throw new PenException($"not starting: {Out.Field(file.RelativePath)}, which this session protects, is " +
            "another file now: the project changed while the session was being prepared, so run pen again");
    }

    /// <summary>
    /// Copies the symlinks linked worktrees' gitdirs go through into the session's dir, a directory for each directory
    /// holding them, for the agent's container to mount read-only where those are.
    /// </summary>
    /// <returns>The agent's mounts of the copies.</returns>
    /// <remarks>
    /// The agent finds the symlinks its Git follows, but never the host's directory, which may hold others, and can't
    /// change what host Git follows. Each symlink leads to its worktree's entry, which the git filter serves.
    /// </remarks>
    private static List<Mount> WriteWorktreeLinks(SessionDir session, IReadOnlyList<WorktreeLinkDir> linkDirs)
    {
        if (linkDirs.Count == 0)
            return [];
        Directory.CreateDirectory(session.WorktreeLinksDir, Dir700);
        List<Mount> mounts = [];
        for (var i = 0; i < linkDirs.Count; i++)
        {
            var copy = Path.Combine(session.WorktreeLinksDir, i.ToString(CultureInfo.InvariantCulture));
            // Searchable by the agent, which may not be the host user's ID in its container.
            Directory.CreateDirectory(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead
                | UnixFileMode.OtherExecute);
            foreach (var link in linkDirs[i].Links)
                File.CreateSymbolicLink(Path.Combine(copy, link.Name), link.Target);
            mounts.Add(new(linkDirs[i].Path, ReadOnly: true, Source: copy));
        }
        return mounts;
    }

    /// <summary>
    /// Writes the stack's files: proxy.json (and proxy-dind's), the mask files and the record of the protected files,
    /// the copies of the symlinks linked worktrees' gitdirs go through, the override, the proxy's events dir and
    /// compose.yaml.
    /// </summary>
    private void WriteStackFiles(
        SessionDir session,
        DindService? dind,
        Preparation prepared,
        IReadOnlyList<int> forwarded)
    {
        // The proxy runs as the host user, or under rootless Docker as container root, which is the host user: both
        // dirs stay the host user's alone.
        Directory.CreateDirectory(session.ProxyConfigDir, Dir700);
        session.WriteProxyConfig(CreateProxyConfig(prepared));
        // In a docker session, proxy-dind serves dind what the proxy serves the agent, but the common dirs outside the
        // project read-only.
        if (dind is not null && prepared.Files.ToGitFilterSettings(forDind: true) is { } gitFilter)
        {
            Directory.CreateDirectory(session.ProxyDindConfigDir, Dir700);
            session.WriteProxyDindConfig(ProxyConfigFile.ForDind(gitFilter));
        }
        var ports = new PortForward(forwarded, session.PortsContainer, session.Container);
        // The mask plan was made before the image was ensured, and Docker would create a mount point that's gone since.
        prepared.Masks.ThrowIfChanged();
        prepared.Files.Submodules.ThrowIfChanged();
        prepared.Files.Nested.ThrowIfChanged();
        prepared.Files.Worktrees.ThrowIfChanged();
        WriteProtectedPaths(session, prepared.Masks);
        var mounts = WriteMasks(session, prepared.Mounts, prepared.Masks);
        var links = WriteWorktreeLinks(session, prepared.Files.Worktrees.LinkDirs);
        File.WriteAllText(session.OverrideFile,
            SessionCompose.GenerateOverride(mounts, prepared.Rootless, dind, ports,
                new(prepared.Files, links, prepared.Masks.ToProtectSettings())));
        // Last before compose.yaml: it outlives the session, so a start that fails before here leaves nothing.
        Directory.CreateDirectory(session.EventsDir, Dir700);
        // compose.yaml goes last: its presence is what marks a session as open.
        File.WriteAllText(session.ComposeFile, Embedded.ReadText("compose.yaml"));
    }
}

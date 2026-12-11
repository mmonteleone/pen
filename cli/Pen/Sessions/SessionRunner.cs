using System.Diagnostics;
using Pen.Egress;
using Pen.GitProtection;
using Pen.Masking;
using Pen.Platform;
using Pen.Projects;
using Pen.Tools;

namespace Pen.Sessions;

/// <summary>
/// Runs a session: takes and keeps its locks, ends abandoned ones, prepares its protections, publishes it, runs the
/// agent, stops what could write and checks Git.
/// </summary>
/// <param name="context">The project and both configs.</param>
/// <param name="answers">Where approvals of .pen/ come from.</param>
/// <param name="catalog">The recipes tools come from.</param>
/// <param name="clock">The clock for the start time, waits and how long ended sessions' files are kept.</param>
internal sealed class SessionRunner(ProjectContext context, Answers answers, RecipeCatalog catalog, TimeProvider clock)
{
    private Project Project => context.Project;

    private string RuntimeDir => context.Host.GetRuntimeDir(Project.Key);

    /// <summary>Runs <paramref name="request"/>'s command in the project's sandbox, then ends the session.</summary>
    /// <returns>The command's exit code, or 1 when the agent couldn't be started; a refusal throws.</returns>
    /// <remarks>
    /// The steps, in this order: ensure the runtime dir; take the project and worktree locks; end abandoned sessions;
    /// prepare and approve; take the dind lock; choose the ports, create the dind volume, the sandbox home and the
    /// shared NuGet dirs; hold the signals; warn and claim the init hint; create and lock the session dir; write its
    /// files; run the agent; end.
    /// The project and worktree locks, the dind lock, the signal handling and the session's lock are all held until
    /// the end (teardown and the Git check) has finished, and released in reverse order.
    /// </remarks>
    public int Run(SessionRequest request)
    {
        // Every session holds project.lock and its dir's worktree lock shared; pen clean holds the first exclusive, pen
        // sign the second.
        ProjectRuntime.EnsureRuntimeDir(context.Host, Project);
        using var locks = SessionRegistry.TakeForSession(RuntimeDir, Project);

        // A docker session's check that didn't finish vouches for nothing: starting another docker session now would
        // take the module repos there as its baseline, and its end would run git in the directory just warned about.
        // Any other session takes no baseline, and its end checks only the working tree, running no git but for the
        // signing reminder, which it skips.
        var recovered = SessionRecovery.FinishAbandoned(Project.Key, RuntimeDir, clock);
        if (request.Docker && !recovered.EveryCheckFinished)
            throw new PenException("not starting: deal with the warning above first");
        // A repo an earlier session's sandbox planted where its end couldn't look would be taken for one of the user's
        // here, and a plain clone served. A Pen rerunning that check at this moment holds the session's lock, so
        // recovery skips it and reports nothing: the marker itself says the check hasn't finished.
        if (recovered.AnyTreeCheckPending ||
            SessionRegistry.FindOpen(Project.Key, RuntimeDir).Any(open => File.Exists(open.TreeCheckPendingMarker)))
        {
            throw new PenException("not starting: pen couldn't check all of the project for repos an earlier " +
                "session's sandbox made", hint: "fix what the warning above names, then run pen again");
        }

        var prepared = new SessionPreparer(context, answers, catalog, clock).CheckApproveAndBuild(request);

        // One docker session per dir: each dir (the main checkout or a linked worktree) has its own dind volume, and
        // two daemons can't share one. A dind still using it (an earlier session's teardown failed) would be corrupted
        // by a second, so that's refused too.
        using var dindLock = request.DockerSource is { } dockerSource ? TakeDindLock(dockerSource) : null;

        // Ports already in use on the host: a --port is refused, a config port skipped. One taken between here and
        // compose run fails the run.
        var forwarded = Port.Choose(request.Ports, Port.IsTakenOnHost, warning => Out.Warning(warning));
        if (request.Docker)
            CreateDindVolume();
        EnsureSandboxHome(context.Host, Project.Key);
        EnsureNuGetCache(context.Host);
        // Before the seed is staged, so this session's dirs are among those its links mustn't lead into.
        ProjectRuntime.RecordSandboxDirs(RuntimeDir, Project, clock);

        // From here on Ctrl-C belongs to the agent, and a hangup still ends the session cleanly.
        using var signals = new SessionSignals(clock);

        // Past the refusals, so a session that won't start doesn't warn, and with signals held, so Ctrl-C can't end Pen
        // between the probe's create and delete.
        NestedExports.WarnIfIncludesMayFold(Project.Dir, Project.PenDir, prepared.CloneIncludes,
            warning => Out.Warning(warning), PathChecks.MayFoldCase);
        HooksPath.WarnIfWritable(Project, context.Host, warning => Out.Warning(warning), context.Host.GetVariable);
        HooksPath.WarnIfWritableInClones(Project, [.. prepared.Files.Nested.GitDirs.Select(gitDir => gitDir.Path)],
            context.Host, warning => Out.Warning(warning), context.Host.GetVariable);
        HooksPath.WarnIfWritableInWorktrees(Project, [.. prepared.Files.Worktrees.Worktrees
                .Where(worktree => worktree.RelativeGitFile != ".git")
                .Select(worktree => (Paths.GetParent(worktree.GitFile), worktree.CommonDir))],
            context.Host, warning => Out.Warning(warning), context.Host.GetVariable);
        foreach (var warning in EgressWarnings.ListForSession(context, catalog, prepared.Tools, prepared.Egress.Deny))
            Out.Warning(warning);
        // The case probe goes in .pen, so it too waits for the signals to be held.
        if (MaskMessages.FormatSummary(prepared.Masks) is { } summary)
            Out.WriteLine(summary);
        var maskWarnings =
            MaskMessages.ListWarnings(prepared.Masks, Project.PenDir, request.Docker, OperatingSystem.IsMacOS(),
                PathChecks.MayFoldCase);
        foreach (var warning in maskWarnings)
            Out.Warning(warning);
        // Last of the messages, past the refusals in the preparation and the locks, so a session that won't start
        // rarely uses up the hint.
        if (InitHint.TryClaim(Project.PenDir, RuntimeDir))
            Out.WriteLine(InitHint.Message);

        var files = new SessionFiles(context.Host, Project, clock);
        var session = files.CreateDir();
        using var sessionLock = SessionFiles.TakeLock(session);
        var env = files.Write(session, request, prepared, forwarded);
        // An empty command is still recorded as such (pen ps shows "(shell)"); the sandbox runs a login shell
        // matching the host's (InteractiveShell.For).
        var command = request.Command.Count > 0
            ? request.Command
            : InteractiveShell.For(context.Host.GetVariable("SHELL"));
        var agentEnv = AgentRunner.WithHostTerminal(context.User.Env, context.Host.GetVariable);
        var exitCode = new AgentRunner(
                session, env, signals, clock, () => ProxyLiveness.StartAll(session, env, clock))
            .Run(command, prepared.Token, agentEnv);

        // A docker session's check in the repo that didn't finish leaves its warning standing: no reminder, since that
        // runs git.
        if (recovered.EveryCheckFinished)
            EndAndRemind(session, clock);
        else
            SessionTeardown.End(session, clock);
        return exitCode;
    }

    /// <summary>Takes the dir's dind lock, for a docker session.</summary>
    /// <param name="source">What gave this session Docker, which the refusal names.</param>
    /// <returns>
    /// The lock; another docker session running in this dir, or a dind left over or still used by a session whose pen
    /// exited while shells are attached to it, throws.
    /// </returns>
    private FileLock TakeDindLock(DockerSource source)
    {
        var dindLock = FileLock.TryTake(SessionRegistry.GetDindLockFile(RuntimeDir, Project.Dir), exclusive: true)
            ?? throw new PenException(
                "another Docker session is running in this directory, and only one can run in each at a time " +
                $"(this session gets Docker from {DescribeDockerSource(source)})",
                // pen worktree add needs a Git repo.
                hint: Project.IsRepo
                    ? "run pen attach to open a shell in the running one, or start this session in a linked worktree " +
                        "(pen worktree add)"
                    : "run pen attach to open a shell in the running one");
        var volume = GetDindVolumeName(Project);
        var stale = Docker.ListContainersUsing(volume);
        if (stale.Count > 0)
        {
            dindLock.Dispose();
            // A session whose pen died runs on while shells are attached to it, its dind with it.
            if (SessionRegistry.FindRunning(Project.Key, RuntimeDir)
                    .FirstOrDefault(session => stale.Contains(session.DindContainer, StringComparer.Ordinal))
                is { } attached)
            {
                throw new PenException("a session with attached shells still uses this directory's Docker " +
                    $"(session {attached.Id})", hint: "exit its attached shells, then try again");
            }
            throw new PenException($"{string.Join(", ", stale)} still uses {volume}, left over from an " +
                "earlier session",
                hint: $"remove it with docker rm -f {string.Join(' ', stale)}, then try again");
        }
        return dindLock;
    }

    /// <summary>Describes what gave a session Docker, as the user would change it.</summary>
    private static string DescribeDockerSource(DockerSource source) => source switch
    {
        DockerSource.Flag => "--docker",
        DockerSource.ProjectConfig => "docker = true in .pen/config.toml",
        _ => throw new UnreachableException(),
    };

    /// <summary>Creates the dir's dind volume, for a docker session.</summary>
    private void CreateDindVolume()
    {
        var volume = GetDindVolumeName(Project);
        var result = Proc.Capture("docker", ["volume", "create", volume]);
        if (result.ExitStatus.ExitCode != 0)
            throw new PenException($"couldn't create volume {volume}: {Docker.DescribeError(result.StandardError)}");
    }

    /// <summary>Gets the name of the dind volume of <paramref name="project"/>'s dir.</summary>
    /// <returns>
    /// &lt;key&gt;_dind for the main checkout (or a plain dir) and &lt;key&gt;_dind-&lt;hash(dir)&gt; for a linked
    /// worktree, whose daemon is its own (as <see cref="Images.Image.GetProjectLayerName"/> names its layer).
    /// </returns>
    /// <remarks>
    /// <see cref="Commands.CleanCommand.IsDindVolumeOf"/> recognizes both forms, so pen clean removes every dir's.
    /// </remarks>
    internal static string GetDindVolumeName(Project project) =>
        project.Dir == project.RepoDir
            ? $"{project.Key}_dind"
            : $"{project.Key}_dind-{Project.HashPath(project.Dir)}";

    /// <summary>Creates the project's sandbox home, mode 700, unless something is there already.</summary>
    /// <exception cref="PenException">What's there is a symlink, or isn't a directory.</exception>
    /// <remarks>
    /// Compose binds it at /home/agent, and a bind follows a symlink at its source, so a link there would hand the
    /// agent whatever host dir it leads to. An existing home is left as it is: it's the agent's, and other sessions
    /// may be using it, so Pen writes nothing into it. Only the host user writes the runtime dir that holds it, and
    /// the caller holds project.lock, so pen clean can't remove it meanwhile.
    /// </remarks>
    internal static void EnsureSandboxHome(HostEnv host, string projectKey)
    {
        var home = host.GetSandboxHomeDir(projectKey);
        if (!PathChecks.ExistsOrIsLink(home))
        {
            Directory.CreateDirectory(home,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (PathChecks.IsLink(home))
        {
            throw new PenException($"not starting: the sandbox home {Out.Field(host.Display(home))} is a " +
                "symlink, and pen mounts only a real directory there: remove the link, and the next session " +
                "creates an empty home");
        }
        if (!Directory.Exists(home))
        {
            throw new PenException($"not starting: the sandbox home {Out.Field(host.Display(home))} " +
                "isn't a directory: move it aside, and the next session creates an empty home");
        }
    }

    /// <summary>
    /// Creates the NuGet cache and scratch dirs every sandbox shares, and the dirs above them up to ~/.cache/pen, mode
    /// 700, where they're missing.
    /// </summary>
    /// <exception cref="PenException">
    /// The host's NuGet folder is ~/.cache/pen, inside it or holds it, or one of the dirs Pen owns is a symlink or
    /// isn't a directory.
    /// </exception>
    /// <remarks>
    /// <para>
    /// When this call creates ~/.cache/pen, it's kept out of backups with <see cref="HostEnv.ExcludeFromBackups"/>
    /// (Time Machine on macOS), and a failure there only warns.
    /// </para>
    /// <para>
    /// Compose binds the two leaves, and a bind follows a symlink in its source, so a link at any of Pen's components
    /// would hand every sandbox whatever host dir it leads to. ~/.cache itself is the user's: it may be a link, and
    /// it's only created if it's missing, never changed. Sandboxes see only what's inside the leaves, so they can't
    /// replace a component; what they write inside them Pen never reads or changes.
    /// </para>
    /// </remarks>
    internal static void EnsureNuGetCache(HostEnv host)
    {
        RefuseHostNuGetFolderOverlappingCache(host);
        var userCache = Path.GetDirectoryName(host.CacheRoot)!;
        try
        {
            Directory.CreateDirectory(userCache);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PenException($"not starting: couldn't create {Out.Field(host.Display(userCache))}: " +
                Out.Describe(exception));
        }

        var createdRoot = EnsureCacheDir(host, host.CacheRoot);
        EnsureCacheDir(host, Path.GetDirectoryName(host.NuGetCacheDir)!);
        EnsureCacheDir(host, host.NuGetCacheDir);
        EnsureCacheDir(host, host.NuGetScratchDir);

        if (createdRoot && host.ExcludeFromBackups?.Invoke(host.CacheRoot) is { } problem)
        {
            Out.Warning($"couldn't exclude {Out.Field(host.Display(host.CacheRoot))} from Time Machine " +
                $"backups ({Out.Field(problem)})",
                hint: $"run tmutil addexclusion {Shell.Quote(host.CacheRoot)}");
        }
    }

    /// <summary>
    /// Refuses a host NuGet folder that is ~/.cache/pen, inside it, or holds it, by text and by real path: the
    /// sandbox writes in ~/.cache/pen, and it must never be the host's own cache.
    /// </summary>
    /// <exception cref="PenException">The host's NuGet folder overlaps ~/.cache/pen.</exception>
    private static void RefuseHostNuGetFolderOverlappingCache(HostEnv host)
    {
        var packages = host.NuGetPackages;
        var cacheRoot = host.CacheRoot;
        var realPackages = PathChecks.ResolveExisting(packages);
        var realCacheRoot = PathChecks.ResolveExisting(cacheRoot);
        if (!OverlapsIgnoringCase(cacheRoot, packages) && !OverlapsIgnoringCase(realCacheRoot, realPackages))
        {
            return;
        }
        throw new PenException($"not starting: NUGET_PACKAGES is {Out.Field(host.Display(packages))}, which " +
            $"overlaps {Out.Field(host.Display(cacheRoot))}, where sandboxes write their shared cache: point " +
            "NUGET_PACKAGES at a folder elsewhere");
    }

    /// <summary>
    /// Whether either path is the other or inside it, ignoring case: a case-insensitive volume names one folder
    /// both ways, and refusing too much is safe.
    /// </summary>
    private static bool OverlapsIgnoringCase(string first, string second)
    {
        var a = first.TrimEnd('/') + "/";
        var b = second.TrimEnd('/') + "/";
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) ||
            b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Creates one of Pen's own cache dirs, mode 700, unless something is there already.</summary>
    /// <param name="host">The host, for messages.</param>
    /// <param name="dir">The dir, whose parent exists and has been checked.</param>
    /// <returns>Whether this call created it.</returns>
    /// <exception cref="PenException">What's there is a symlink, or isn't a directory.</exception>
    private static bool EnsureCacheDir(HostEnv host, string dir)
    {
        var created = false;
        if (!PathChecks.ExistsOrIsLink(dir))
        {
            try
            {
                Directory.CreateDirectory(dir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new PenException($"not starting: couldn't create {Out.Field(host.Display(dir))}: " +
                    Out.Describe(exception));
            }
            created = true;
        }
        if (PathChecks.IsLink(dir))
        {
            throw new PenException($"not starting: {Out.Field(host.Display(dir))} is a symlink, and pen keeps " +
                "its shared caches only in real directories: remove the link, and the next session creates an " +
                "empty one");
        }
        if (!Directory.Exists(dir))
        {
            throw new PenException($"not starting: {Out.Field(host.Display(dir))} isn't a directory: move it " +
                "aside, and the next session creates an empty one");
        }
        return created;
    }

    /// <summary>Ends a session that's the only one this command is ending, and gives the signing reminder.</summary>
    /// <returns>How ending it went.</returns>
    /// <remarks>No other session's check is waiting on this one, so its own result decides the reminder.</remarks>
    internal static SessionEndResult EndAndRemind(SessionDir session, TimeProvider clock)
    {
        var result = SessionTeardown.End(session, clock);
        SessionRecovery.WriteSigningReminder(result);
        return result;
    }
}

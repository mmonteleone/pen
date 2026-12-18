using Pen.Configuration;
using Pen.Egress;
using Pen.GitProtection;
using Pen.Images;
using Pen.Masking;
using Pen.Platform;
using Pen.Projects;
using Pen.Tools;
using Pen.Trust;

namespace Pen.Sessions;

/// <summary>
/// Gets a session ready to start: checks the repo, settles its tools and what's approved, prepares the git protection
/// and what's hidden, builds its images and finds its token and egress.
/// </summary>
/// <param name="context">The project and both configs.</param>
/// <param name="answers">Where approvals of .pen/ come from.</param>
/// <param name="catalog">The recipes tools come from.</param>
/// <param name="clock">The clock for old review copies and the wait for another project layer build.</param>
internal sealed class SessionPreparer(
    ProjectContext context,
    Answers answers,
    RecipeCatalog catalog,
    TimeProvider clock)
{
    /// <summary>
    /// The repos cloned inside the project, and the linked worktrees inside it of repos outside it, that the repo check
    /// left to the git filter.
    /// </summary>
    private StartCheck _start = StartCheck.None;

    private Project Project => context.Project;

    private string RuntimeDir => context.Host.GetRuntimeDir(Project.Key);

    /// <summary>
    /// Checks the repo, settles the tools and asks for what .pen/ needs approved, prepares the mounts, plans what's
    /// hidden and replaced, builds the images when they aren't current, pulls Pen's proxy image when Docker hasn't got
    /// it, and finds the token and the allow and deny lists.
    /// </summary>
    /// <remarks>
    /// This creates what the mounts need in the project and its git dir, may ask for approval and save it, updates the
    /// token notice and may build images. A refusal throws. In a docker session the repo check and the planning each
    /// hold worktree-admin.lock shared (<see cref="SessionPause"/>), so neither reads a worktree entry pen worktree add
    /// or remove is making or deleting while it has the repo's docker sessions paused; the approval prompt between them
    /// doesn't.
    /// </remarks>
    public Preparation CheckApproveAndBuild(SessionRequest request)
    {
        using (TakeAdminLock(request.Docker))
            _start = RepoGuard.CheckAtStart(Project.Dir);
        var flagTools = AddImpliedAgent(request);
        // Tools that can't go together stop the session, whatever's approved.
        var tools = ToolSpec.Merge(catalog, context.User.Tools, context.ProjectConfig.Tools, flagTools);
        // Before anything below uses a setting from .pen/.
        var trust = new TrustGate(context, answers, catalog, clock).RequireForSession(flagTools);
        var (mounts, cloneIncludes, files, masks, modules) = Plan(request.Docker);
        var image = EnsureImage(tools);
        // From pen's build or the host's environment, never from .pen/; pulled before compose run, which would
        // otherwise pull it quietly.
        var proxyImage = ProxyImage.Resolve(context.Host);
        ProxyImage.EnsurePresent(proxyImage);
        // Under rootless Docker, the host user is container root: the agent runs as UID 0 (with no capabilities) on a
        // read-only root filesystem.
        var rootless = Docker.IsRootless();
        var owner = GitHub.FindProjectOwner(Project, context.ProjectConfig);
        var token = GitHub.SelectTokenAndUpdateNotice(owner, context.User, RuntimeDir, context.Host);
        var egress = EgressPolicyResolver.ForSessionStart(context, trust, tools, catalog);
        return new()
        {
            Tools = tools,
            Mounts = mounts,
            CloneIncludes = cloneIncludes,
            Files = files,
            Masks = masks,
            Modules = modules,
            Image = image,
            ProxyImage = proxyImage,
            Rootless = rootless,
            Token = token,
            Egress = egress,
        };
    }

    /// <summary>
    /// Plans the git-protection mounts, what the proxy watches and serves and what's hidden and replaced, and in a
    /// docker session which module repos it takes as the submodules' own, holding worktree-admin.lock shared.
    /// </summary>
    /// <param name="docker">
    /// Whether it's a docker session, whose end check puts the files it saves back and checks the repos it serves.
    /// </param>
    private (IReadOnlyList<Mount> Mounts, IReadOnlyList<string> CloneIncludes, ProxyFilePlan Files, MaskPlan Masks,
        ModuleChoice Modules) Plan(bool docker)
    {
        using var adminLock = TakeAdminLock(docker);
        // The git filter serves a main checkout's .git, or a linked worktree's common dir, and the submodules'
        // checkouts in the index of each worktree it serves in the project; the .git of each repo cloned inside the
        // project; and the common dir of each linked worktree inside it of a repo outside it. How many is checked,
        // and the clones and worktrees are, before anything is made for any.
        var isMainCheckout = Project is { IsRepo: true, IsWorktree: false };
        var own = Project.IsWorktree ? RepoScan.ResolveLinkedWorktree(Project.GitDir, Project.Dir) : null;
        var entries = isMainCheckout ? ProxyFilePlan.FindEntriesInside(Project.Dir, Project.GitDir) : [];
        var gitlinks = ReadGitlinks(isMainCheckout, own, entries);
        ProxyFilePlan.RequireWithinCap(Project.Dir, isMainCheckout, gitlinks.Count, _start.Clones.Count,
            _start.Worktrees.Select(worktree => worktree.CommonDir).Append(own?.CommonDir).OfType<string>()
                .Distinct(StringComparer.Ordinal).Count());
        var nested = NestedExports.Plan(Project.Dir, _start.Clones, gitlinks);
        var worktrees = WorktreeExports.Plan(Project.Dir, own, _start.Worktrees, gitlinks);
        worktrees.RefuseInContainerDirs(Project.Dir);
        // The clones' config includes, and the common dirs', get the project's own protection, outside the git dirs
        // the filter serves.
        var planner = new MountPlanner(Project.Dir, context.Host.Home,
            [.. nested.GitDirs.Select(gitDir => gitDir.Path)],
            [.. worktrees.Worktrees.Where(worktree => worktree.RelativeGitFile != ".git")], checkedAtEnd: docker);
        var mounts = planner.EnsureTargetsAndPlan();
        var submodules = isMainCheckout || own is not null
            ? SubmoduleExports.Plan(Project.Dir, gitlinks)
            : SubmoduleExports.None;
        submodules.RefuseMountsInCheckouts(Project.Dir, mounts);
        var files = ProxyFilePlan.For(Project, submodules, nested, worktrees, [.. entries.Select(entry => entry.Name)]);
        // A docker session's containers in dind could forge an entry in a common dir past the git filter.
        if (!docker)
            files = files with { HostWorktrees = worktrees.HostWorktreeDirs };
        // A hide, [replace] or protect that can't be used stops the session here, before anything is made for it but
        // the placeholders of protected directories that are missing.
        var masks = new MaskPlanner(Project.Dir, Project.CommonGitDir, [.. mounts.Select(mount => mount.Path)],
            [.. context.User.Hide, .. context.ProjectConfig.Hide],
            context.ProjectConfig.Replacements,
            servedPaths: files.ServedInTree)
        {
            Protect = ProtectEntry.Merge(context.User.Protect, context.ProjectConfig.Protect),
        }.Plan();
        ProxyFileWiring.ThrowIfProtectTooLong(masks.ToProtectSettings());
        // A docker session's end check takes as the submodules' own only the module repos listed. The open docker
        // sessions are found just before the module scan: no other session's agent can make a module repo.
        var modules = docker && Project.IsRepo
            ? ModuleBaseline.ChooseAtStart(SessionRegistry.FindOpenFullyChecked(Project.Key, RuntimeDir),
                Project.CommonGitDir, Project.Dir)
            : ModuleChoice.None;
        return (mounts, planner.CloneIncludes, files, masks, modules);
    }

    /// <summary>
    /// Reads the gitlinks the git filter serves checkouts for: in a main checkout's index and the indexes of its linked
    /// worktrees inside the project (<paramref name="entries"/>), each relative to the project; or in the index of the
    /// linked worktree the project is (<paramref name="own"/>). None elsewhere.
    /// </summary>
    private IReadOnlySet<string> ReadGitlinks(
        bool isMainCheckout, LinkedWorktree? own, IReadOnlyList<(string Name, string Dir)> entries)
    {
        if (own is not null)
            return SubmoduleExports.ReadGitlinks(Project.Dir, own.Entry, own.CommonDir);
        HashSet<string> gitlinks = new(StringComparer.Ordinal);
        if (!isMainCheckout)
            return gitlinks;
        gitlinks.UnionWith(SubmoduleExports.ReadGitlinks(Project.Dir, Project.GitDir));
        foreach (var (name, dir) in entries)
        {
            var entry = Path.Combine(Project.GitDir, "worktrees", name);
            var at = Path.GetRelativePath(Project.Dir, dir);
            foreach (var gitlink in SubmoduleExports.ReadGitlinks(Project.Dir, entry, Project.GitDir))
                gitlinks.Add($"{at}/{gitlink}");
        }
        return gitlinks;
    }

    /// <summary>
    /// Takes worktree-admin.lock shared for a docker session, refusing it if the lock is held exclusive too long.
    /// </summary>
    /// <returns>The lock, or null for any other session, which pen worktree add and remove don't pause.</returns>
    private SessionPause.AdminLock? TakeAdminLock(bool docker) =>
        docker ? SessionPause.TakeShared(RuntimeDir, clock, "not starting") : null;

    /// <summary>Adds the agent the command's first word names to the --tool list.</summary>
    /// <returns>
    /// The --tool list, with the agent added unless a tool from user config, .pen/ or --tool already names it.
    /// </returns>
    /// <remarks>A command naming an agent brings it, like --tool, so it needs no approval.</remarks>
    private IReadOnlyList<ToolSpec> AddImpliedAgent(SessionRequest request)
    {
        var flagTools = request.FlagTools;
        var implied = ToolSpec.FindImpliedAgent(request.Command, catalog,
            [.. context.User.Tools, .. context.ProjectConfig.Tools, .. flagTools]);
        if (implied is { } agent)
            return [.. flagTools, agent];
        return flagTools;
    }

    /// <summary>Ensures pen:latest, the tools image on it and the project layer on that are built.</summary>
    /// <returns>The project layer, or the tools image when the project has none.</returns>
    private string EnsureImage(IReadOnlyList<ToolSpec> tools)
    {
        Image.EnsureCurrent();
        var toolsImage = ToolsImage.Ensure(tools, catalog);
        return Image.EnsureProjectLayer(context.Host, Project, clock, baseImage: toolsImage) ?? toolsImage;
    }
}

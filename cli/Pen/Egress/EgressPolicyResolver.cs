using Pen.Configuration;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Egress;
using Pen.Sessions;
using Pen.Tools;
using Pen.Trust;

namespace Pen.Egress;

/// <summary>
/// Resolves what a session's proxy allows and denies: at session start, for pen allow's listing, and for a live
/// update of a running session.
/// </summary>
/// <remarks>
/// Each entry point takes its tools' domains from its own source, which decides what a tool can add: the tools
/// selected for the session starting, the configured tools approved now, or the domains a running session recorded
/// when it started. The allow lists merge the defaults, the user's allow, the project's allow as
/// <see cref="TrustGate.SelectAllowedDomains"/> takes it and those tool domains; the deny list merges the user's and
/// the project's deny, all of it, since deny needs no approval. A running session's own grants
/// (<see cref="EgressGrants"/>) join both; a session starting has none.
/// </remarks>
internal static class EgressPolicyResolver
{
    /// <summary>Resolves the policy of a session starting now.</summary>
    /// <param name="context">The project and both configs.</param>
    /// <param name="trust">The approvals the trust gate required for the session.</param>
    /// <param name="sessionTools">The tools selected for the session, merged and canonical.</param>
    /// <param name="catalog">The recipes that say which domains a tool brings.</param>
    public static EgressPolicy ForSessionStart(
        ProjectContext context,
        TrustStore trust,
        IReadOnlyList<ToolSpec> sessionTools,
        RecipeCatalog catalog)
    {
        var toolDomains = ToolSpec.ListDomains(sessionTools, catalog);
        // The same project domains pen allow applies live: what the gate let through, never on the user's "*" alone.
        var projectAllow = TrustGate.SelectAllowedDomains(context.User, context.ProjectConfig, trust);
        return Merge(context.User, context.ProjectConfig, projectAllow, toolDomains, EgressGrants.None);
    }

    /// <summary>Resolves what a session started now would be allowed and denied, for pen allow's listing.</summary>
    /// <remarks>
    /// The tools are the user's and the project's approved ones, with no --tool or implied agent. Only approved
    /// domains and tools from .pen/ count, so an unapproved domain there stays listed.
    /// </remarks>
    public static EgressPolicy ForListing(ProjectContext context, RecipeCatalog catalog)
    {
        var store = TrustStore.For(context.Host, context.Project);
        var approved = TrustGate.SelectAllowedDomains(context.User, context.ProjectConfig, store);
        var toolDomains = ToolSpec.ListDomains(
            context.User.Tools.Concat(store.SelectApprovedTools(context.ProjectConfig.Tools, catalog)),
            catalog);
        return Merge(context.User, context.ProjectConfig, approved, toolDomains, EgressGrants.None);
    }

    /// <summary>
    /// Resolves what <paramref name="session"/>, started in <paramref name="projectDir"/>, gets now, reading the
    /// config files.
    /// </summary>
    /// <remarks>
    /// The tools' domains are the ones it started with (tool-domains), so a tools entry added to either config file
    /// since adds nothing. The hosts the session alone allows join the allow sources, and those it denies the deny
    /// list (<see cref="SessionDir.ReadEgressGrants"/>), so deny still beats every allow, the session's own included.
    /// </remarks>
    /// <exception cref="PenException">A config file can't be read or parsed.</exception>
    public static EgressPolicy ForRunningSession(
        HostEnv host,
        SessionDir session,
        string projectDir,
        RecipeCatalog catalog) =>
        ForRunningSession(host, session, projectDir, catalog, session.ReadEgressGrants());

    /// <summary>
    /// Resolves what <paramref name="session"/>, started in <paramref name="projectDir"/>, gets with
    /// <paramref name="grants"/> as its own allows and denies, reading the config files.
    /// </summary>
    /// <param name="host">The host user's environment.</param>
    /// <param name="session">The session, whose tool domains count.</param>
    /// <param name="projectDir">The directory it started in, whose .pen/ counts.</param>
    /// <param name="catalog">The recipes the config files' tools come from.</param>
    /// <param name="grants">The session's own allows and denies, each an exact host name.</param>
    /// <exception cref="PenException">A config file can't be read or parsed.</exception>
    internal static EgressPolicy ForRunningSession(
        HostEnv host,
        SessionDir session,
        string projectDir,
        RecipeCatalog catalog,
        EgressGrants grants)
    {
        var user = ConfigLoader.LoadUser(host.ConfigDir, host.Display(host.ConfigDir), catalog);
        var projectConfig = ConfigLoader.LoadProject(Path.Combine(projectDir, ".pen"),
            Out.Field(Path.Combine(projectDir, ".pen")), catalog);
        var approved = TrustGate.SelectAllowedDomains(user, projectConfig,
            TrustStore.Load(host.GetRuntimeDir(session.ProjectKey), projectDir));
        // The file is plain text a bad line can sit in; one that isn't a domain is left out, not fatal.
        string[] toolDomains = [.. session.ReadToolDomains().Where(EgressDomains.IsValidDomain)];
        return Merge(user, projectConfig, approved, toolDomains, grants.Validated());
    }

    /// <summary>Merges the allow sources and the deny lists.</summary>
    /// <param name="user">The user's config.</param>
    /// <param name="projectConfig">The project's config.</param>
    /// <param name="projectAllow">The project's allow entries a session may take.</param>
    /// <param name="toolDomains">The tools' domains, from the entry point's own source.</param>
    /// <param name="grants">A running session's own allows and denies, validated; none for the others.</param>
    private static EgressPolicy Merge(
        UserConfiguration user,
        ProjectConfiguration projectConfig,
        IReadOnlyList<string> projectAllow,
        IReadOnlyList<string> toolDomains,
        EgressGrants grants)
    {
        IEnumerable<string>[] sources = [Allowlist.ParseList(Embedded.ReadText("proxy/allowlist.txt")), user.Allow,
            projectAllow, toolDomains, grants.Allow];
        var deny = EgressDomains.Merge(Allowlist.MergeDeny(user, projectConfig), grants.Deny);
        return FromSources(sources, deny, toolDomains);
    }

    /// <summary>Merges <paramref name="allowSources"/> into a policy with the merged <paramref name="deny"/>.</summary>
    /// <param name="allowSources">The allow entries, in order, <paramref name="toolDomains"/> among them.</param>
    /// <param name="deny">The merged deny list.</param>
    /// <param name="toolDomains">The tools' domains, as the policy records them.</param>
    internal static EgressPolicy FromSources(
        IEnumerable<string>[] allowSources,
        IReadOnlyList<string> deny,
        IReadOnlyList<string> toolDomains) =>
        new(EgressDomains.MergeNamed(allowSources), EgressDomains.Merge(allowSources).Contains(EgressDomains.AnyDomain),
            deny, toolDomains);
}

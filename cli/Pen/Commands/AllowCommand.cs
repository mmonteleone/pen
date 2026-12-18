using System.Globalization;
using Pen.Configuration;
using Pen.Egress;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;
using Pen.Shared.Egress;
using Pen.Tools;
using Pen.Trust;

namespace Pen.Commands;

/// <summary>
/// Runs pen allow: adds domains to allow in a config.toml and applies them to running sessions, or lists the
/// recently blocked domains.
/// </summary>
/// <param name="host">The host user's environment.</param>
/// <param name="startDir">The directory Pen was started in, where the project is.</param>
/// <param name="catalog">The recipes that say which domains a tool brings.</param>
/// <param name="clock">The clock waits for another pen allow or pen deny are timed by.</param>
internal sealed class AllowCommand(HostEnv host, StartDir startDir, RecipeCatalog catalog, TimeProvider clock)
{
    /// <summary>Adds <paramref name="domains"/> to allow and applies them to running sessions.</summary>
    /// <param name="domains">The domains to allow (lowercased), or <see cref="EgressDomains.AnyDomain"/>.</param>
    /// <param name="global">
    /// Add to the user's config.toml and apply to every project's sessions (--global), rather than to .pen/ and
    /// the sessions started in this directory.
    /// </param>
    /// <returns>0, or 1 when applying to a running session failed; a failure to add throws.</returns>
    public int Run(IReadOnlyList<string> domains, bool global)
    {
        var target = EgressTarget.Resolve(host, startDir, global);
        target.PrepareProjectAndRecover(host, clock);
        var addition = AddAllowed(host, target, domains, catalog);
        EgressMessages.WriteAdded(addition, domains);
        EgressMessages.WriteGlobHint("allow", startDir, addition);
        WarnIfDenied(host, catalog, target.CurrentProject?.PenDir, ".pen/" + ConfigLoader.FileName, domains);

        var results = target.ApplyToRunningSessions(host, new SessionAclUpdater(host, catalog, clock));
        return results.Any(result => result is AclUpdateResult.Failed) ? 1 : 0;
    }

    /// <summary>
    /// Adds <paramref name="domains"/> to allow, as <see cref="EgressTarget.AddToConfig"/> does, approving them for
    /// the project when <paramref name="target"/> is its .pen/.
    /// </summary>
    /// <returns>The file, as messages name it, and the domains that weren't in its allow yet.</returns>
    /// <remarks>
    /// The user typed them, so they're approved, also if they were already in the file;
    /// <see cref="EgressDomains.AnyDomain"/> too.
    /// </remarks>
    internal static ConfigAddition AddAllowed(
        HostEnv host,
        EgressTarget target,
        IReadOnlyList<string> domains,
        RecipeCatalog catalog)
    {
        var addition = target.AddToConfig(host, ConfigListKey.Allow, domains, catalog);
        if (target is EgressTarget.InProject { Project: var project })
            TrustStore.For(host, project).ApproveDomains(domains);
        return addition;
    }

    /// <summary>Warns about each of <paramref name="domains"/> a deny in the user's config.toml or the project's
    /// still covers.</summary>
    /// <param name="host">The host user's environment.</param>
    /// <param name="catalog">The recipes the config files' tools come from.</param>
    /// <param name="penDir">The project's .pen/, whose config.toml counts; null for the user's alone.</param>
    /// <param name="penWhere">The project's config.toml, as messages name it.</param>
    /// <param name="domains">The domains just allowed.</param>
    /// <returns>Whether it warned: a deny covers one of them, so it still wins.</returns>
    /// <remarks>A config file that can't be read now is left out: applying to a running session reports it.</remarks>
    internal static bool WarnIfDenied(
        HostEnv host,
        RecipeCatalog catalog,
        string? penDir,
        string penWhere,
        IReadOnlyList<string> domains)
    {
        var denies = new List<ConfigDenyList>();
        try
        {
            denies.Add(new(host.Display(host.UserConfigPath),
                ConfigLoader.LoadUser(host.ConfigDir, host.Display(host.ConfigDir), catalog).Deny));
            if (penDir is not null)
                denies.Add(new(penWhere, ConfigLoader.LoadProject(penDir, ".pen", catalog).Deny));
        }
        catch (PenException)
        {
            // The loaders' refusals are the only statement of a readable config, so a refusal here means "warn from
            // what could be read": the warning is advisory, and applying to a running session reports the failure.
        }

        var lines = FormatDenyWins(denies, domains);
        foreach (var line in lines)
            Out.Warning(line);
        return lines.Count > 0;
    }

    /// <summary>Formats the warning for each of <paramref name="domains"/> a deny list covers.</summary>
    /// <param name="denies">Each config file's deny list, with the file as messages name it.</param>
    /// <param name="domains">The domains just allowed.</param>
    /// <returns>One line per covered domain, naming the files whose deny covers it.</returns>
    /// <remarks><see cref="EgressDomains.AnyDomain"/> is left out: deny is meant to narrow it.</remarks>
    internal static IReadOnlyList<string> FormatDenyWins(
        IReadOnlyList<ConfigDenyList> denies,
        IReadOnlyList<string> domains)
    {
        var lines = new List<string>();
        var sets = denies.Select(file => (file.Where, Deny: new DomainSet(file.Deny))).ToList();
        foreach (var domain in domains.Where(domain => domain != EgressDomains.AnyDomain))
        {
            var by = sets.Where(file => file.Deny.Covers(domain)).Select(file => file.Where).ToList();
            if (by.Count > 0)
                lines.Add($"{domain} is also denied by {string.Join(" and ", by)}; deny wins");
        }
        return lines;
    }

    /// <summary>Formats pen allow --defaults: the built-in allowlist from its first section on.</summary>
    /// <remarks>
    /// The section comments stay, since they say why each domain is there; the header about the file's format goes.
    /// </remarks>
    internal static string FormatDefaults()
    {
        var lines = Embedded.ReadText("proxy/allowlist.txt").Split('\n');
        var first = Array.FindIndex(lines, line => line.StartsWith("# ---", StringComparison.Ordinal));
        return string.Join('\n', lines[Math.Max(first, 0)..]).TrimEnd('\n') + "\n";
    }

    /// <summary>
    /// Runs pen allow without domains: lists what the project's sessions had blocked and isn't allowed now, apart
    /// from it what nothing pen allow adds would let through, what deny covers now, and what its running sessions
    /// alone allow (pen watch's answers), on stdout; then the pen allow line for the first of them on stderr, as a
    /// hint.
    /// </summary>
    /// <param name="context">The project and both configs, which say what a session would be allowed.</param>
    /// <returns>0.</returns>
    public int ListBlocked(ProjectContext context)
    {
        var project = context.Project;
        var runtimeDir = host.GetRuntimeDir(project.Key);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        // The listing only reads the proxies' event logs and runs no git, so a check that didn't finish only warns.
        _ = SessionRecovery.FinishAbandoned(project.Key, runtimeDir, clock);

        var policy = EgressPolicyResolver.ForListing(context, catalog);
        var found = BlockedDomainQuery.Find(project.Key, runtimeDir, policy);
        var granted = EgressMessages.CreateGrantSections(
            SessionRegistry.FindRunning(project.Key, runtimeDir), GrantKind.Allow);
        if (found.NotAllowed.Count == 0 && found.Unreachable.Count == 0 && found.Denied.Count == 0)
        {
            Out.Note("nothing blocked in this project's sessions (last 7 days) that isn't allowed now");
            Out.WriteListing(granted);
            return 0;
        }

        List<ListingSection> sections = [];
        List<string> allowable = [];
        if (found.NotAllowed.Count > 0)
        {
            var (section, shown) = ListHosts("blocked in this project's sessions, newest first:", found.NotAllowed);
            sections.Add(section);
            allowable = [.. shown.Select(entry => entry.Host).Where(EgressDomains.IsValidDomain)];
        }
        if (found.Unreachable.Count > 0)
        {
            sections.Add(ListHosts(
                $"blocked in this project's sessions ({Allowlist.DescribeUnreachable(found.Open)}), newest first:",
                found.Unreachable).Section);
        }
        // No pen allow line for these: deny beats every allow, so it wouldn't let them through.
        if (found.Denied.Count > 0)
        {
            sections.Add(ListHosts("denied by config, blocked in this project's sessions, newest first:", found.Denied)
                .Section);
        }
        sections.AddRange(granted);
        Out.WriteListing(sections);
        if (allowable.Count > 0)
        {
            Out.Note("to allow the blocked domains listed:",
                hint: $"pen allow {string.Join(' ', allowable)}   (add --global for all projects)");
        }
        return 0;
    }

    /// <summary>
    /// Lists the newest of <paramref name="hosts"/> under <paramref name="title"/>, each with when it was last blocked.
    /// </summary>
    /// <returns>The section, and the hosts it shows.</returns>
    /// <remarks>Only the newest few: the agent decides how many there are.</remarks>
    private static (ListingSection Section, List<BlockedHost> Shown) ListHosts(
        string title, IReadOnlyList<BlockedHost> hosts)
    {
        var shown = hosts.Take(Allowlist.MaxListed).ToList();
        List<ListingItem> items =
        [
            .. shown.Select(entry => new ListingItem(
            [
                Allowlist.FormatShownHost(entry.Host),
                entry.Last == DateTimeOffset.MinValue
                    ? ""
                    : entry.Last.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            ])),
        ];
        if (hosts.Count > shown.Count)
            items.Add(new([$"… and {hosts.Count - shown.Count} more"]));
        return (new(title, items), shown);
    }
}

/// <summary>One config file's deny list, for <see cref="AllowCommand.FormatDenyWins"/>.</summary>
/// <param name="Where">The config.toml, as messages name it.</param>
/// <param name="Deny">Its deny list.</param>
internal sealed record ConfigDenyList(string Where, IReadOnlyList<string> Deny);

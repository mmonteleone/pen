using System.Diagnostics;
using Pen.Platform;
using Pen.Shared.Egress;

namespace Pen.Trust;

/// <summary>What a project's .pen/ asks for that isn't approved.</summary>
/// <param name="Domains">
/// The allow domains nothing approves yet, and <see cref="EgressDomains.AnyDomain"/> when it's unapproved.
/// </param>
/// <param name="Docker">Whether docker = true needs approving.</param>
/// <param name="GitHubOwner">The github_owner that needs approving, or null.</param>
/// <param name="OriginOwner">The owner of origin, shown next to that github_owner, or null when it has none.</param>
/// <param name="Layer">The .pen/ that a .pen/Dockerfile builds from, when it needs approving, or null.</param>
/// <remarks>ports isn't in it: forwarded ports only publish to the host's loopback.</remarks>
internal sealed record TrustRequest(
    IReadOnlyList<string> Domains,
    bool Docker,
    string? GitHubOwner,
    string? OriginOwner,
    LayerRequest? Layer)
{
    /// <summary>How many domains a prompt lists.</summary>
    /// <remarks>An agent could add thousands to bury one, or the rest.</remarks>
    public const int MaxListedDomains = 20;

    /// <summary>How many tools a prompt lists.</summary>
    /// <remarks>A recipe with multiple = true takes any number of versions.</remarks>
    public const int MaxListedTools = 20;

    /// <summary>Tools in .pen/ not approved, and not also named by the user's config or --tool.</summary>
    public IReadOnlyList<ToolRequest> Tools { get; init; } = [];

    /// <summary>The allow domains nothing approves yet.</summary>
    /// <remarks>
    /// Without an init accessor, so <see cref="NamedDomains"/>, taken from it once, can't fall out of step.
    /// </remarks>
    public IReadOnlyList<string> Domains { get; } = Domains;

    /// <summary>How many items a one-line summary names.</summary>
    public const int MaxSummarized = 10;

    /// <summary>Whether nothing needs approving.</summary>
    public bool IsEmpty => Domains.Count == 0 && !Docker && GitHubOwner is null && Layer is null && Tools.Count == 0;

    /// <summary>How many items it holds: each domain, "*" and tool, docker, the github_owner and the layer.</summary>
    public int Count =>
        Domains.Count + Tools.Count + (Docker ? 1 : 0) + (GitHubOwner is null ? 0 : 1) + (Layer is null ? 0 : 1);

    /// <summary>Whether <see cref="EgressDomains.AnyDomain"/> needs approving: open egress.</summary>
    public bool AnyDomain => Domains.Contains(EgressDomains.AnyDomain);

    /// <summary>
    /// The domains listed a line each: all but <see cref="EgressDomains.AnyDomain"/>, which has its own.
    /// </summary>
    private IReadOnlyList<string> NamedDomains { get; } =
        [.. Domains.Where(domain => domain != EgressDomains.AnyDomain)];

    private int HiddenDomainCount => Math.Max(NamedDomains.Count - MaxListedDomains, 0);
    private int HiddenToolCount => Math.Max(Tools.Count - MaxListedTools, 0);

    /// <summary>
    /// Formats one line for each item, saying what it grants, for a prompt, with what's nested under an item (a
    /// layer's Dockerfile) on lines of its own indented 2 spaces.
    /// </summary>
    /// <remarks>
    /// The values come from .pen/, so they're escaped. Tools and domains come last, each with a limit, so a
    /// long list can't push another item out of sight; past it there's a count, and how to see them.
    /// </remarks>
    public IEnumerable<string> FormatLines()
    {
        foreach (var grant in DescribeGrants())
            yield return grant;
        foreach (var tool in Tools.Take(MaxListedTools))
            yield return FormatToolLine(tool);
        if (HiddenToolCount > 0)
            yield return $"… and {HiddenToolCount} more tools: pen trust --list shows them all";
        foreach (var domain in NamedDomains.Take(MaxListedDomains))
            yield return FormatDomainLine(domain);
        if (HiddenDomainCount > 0)
            yield return $"… and {HiddenDomainCount} more domains: pen trust --list shows them all";
        if (HasNamedDomainBesideAny)
            yield return NamedBesideAnyLine;
    }

    /// <summary>Formats every item, with no limit, for pen trust --list, as <see cref="FormatLines"/> does.</summary>
    public IEnumerable<string> FormatAllLines()
    {
        foreach (var line in DescribeGrants())
            yield return line;
        foreach (var tool in Tools)
            yield return FormatToolLine(tool);
        foreach (var domain in NamedDomains)
            yield return FormatDomainLine(domain);
        if (HasNamedDomainBesideAny)
            yield return NamedBesideAnyLine;
    }

    /// <summary>Names the items on one line, escaped, cut after <see cref="MaxSummarized"/> with a count.</summary>
    /// <remarks>In the order <see cref="FormatLines"/> takes.</remarks>
    public string FormatSummary()
    {
        var shown = string.Join(", ", NameItems().Take(MaxSummarized));
        return Count > MaxSummarized ? $"{shown} and {Count - MaxSummarized} more" : shown;
    }

    private IEnumerable<string> NameItems()
    {
        if (AnyDomain)
            yield return "allow *";
        if (Layer is not null)
            yield return ".pen/Dockerfile";
        if (Docker)
            yield return "docker = true";
        if (GitHubOwner is not null)
            yield return $"github_owner = {Out.Field(GitHubOwner)}";
        foreach (var tool in Tools)
            yield return $"tool {Out.Field(tool.Tool.ToString())}";
        foreach (var domain in NamedDomains)
            yield return $"allow {Out.Field(domain)}";
    }

    /// <summary>The question to approve, which says so when it covers items not listed.</summary>
    public string Question
    {
        get
        {
            var hidden = new List<string>();
            if (HiddenToolCount > 0)
                hidden.Add($"{HiddenToolCount} tools");
            if (HiddenDomainCount > 0)
                hidden.Add($"{HiddenDomainCount} domains");
            if (hidden.Count == 0)
                return "approve these?";
            return $"approve all of these, with the {string.Join(" and ", hidden)} not listed?";
        }
    }

    /// <summary>
    /// Whether <see cref="EgressDomains.AnyDomain"/> is asked for beside domains by name, so the prompt says what that
    /// means.
    /// </summary>
    /// <remarks>
    /// Taken from the whole request when another directory's approvals take part of it, so the prompt for the rest
    /// still says it when "*" or every named domain is among the part taken and a domain is left.
    /// </remarks>
    public bool HasNamedDomainBesideAny { get; init; } =
        Domains.Contains(EgressDomains.AnyDomain) && Domains.Any(domain => domain != EgressDomains.AnyDomain);

    /// <summary>
    /// Said after the domains when <see cref="EgressDomains.AnyDomain"/> is requested beside named ones.
    /// </summary>
    internal const string NamedBesideAnyLine =
        "domains allowed by name reach private addresses too, which * alone doesn't";

    private static string FormatDomainLine(string domain) => $"allow {Out.Field(domain)}: the sandbox can reach it";

    /// <summary>
    /// The line for <see cref="EgressDomains.AnyDomain"/>, which isn't a domain the sandbox can reach.
    /// </summary>
    internal const string AnyDomainLine = "allow *: open egress. * allows ANY domain for this project's sessions "
        + "(raw IPs and names that resolve to private addresses stay blocked)";

    private static string FormatToolLine(ToolRequest request)
    {
        var domains = string.Join(", ", request.Domains.Select(Out.Field));
        var name = Out.Field(request.Tool.ToString());
        if (!request.IsNew)
            return $"tool {name} now brings more domains: the sandbox can reach {domains}";
        if (domains.Length == 0)
            return $"tool {name}: sessions run with it installed";
        return $"tool {name}: sessions run with it installed, and the sandbox can reach {domains}";
    }

    /// <summary>
    /// Describes <see cref="EgressDomains.AnyDomain"/> and the items other than tools and domains, one line each (the
    /// layer's followed by its text, indented).
    /// </summary>
    /// <remarks>"*" comes first, never among the domains a long list cuts.</remarks>
    private IEnumerable<string> DescribeGrants()
    {
        if (AnyDomain)
            yield return AnyDomainLine;
        if (Layer is not null)
        {
            foreach (var line in DescribeLayer(Layer))
                yield return line;
        }
        if (Docker)
            yield return "docker = true: sessions get their own Docker daemon, running privileged";
        if (GitHubOwner is not null)
        {
            var origin = OriginOwner is not null
                ? $"origin's owner is {Out.Field(OriginOwner)})"
                : "origin has no GitHub owner)";
            yield return $"github_owner = {Out.Field(GitHubOwner)}: sessions get this owner's GitHub token ("
                + origin;
        }
    }

    /// <summary>
    /// Describes what approving <paramref name="layer"/> grants, then, indented, where its copy is and its Dockerfile
    /// if known.
    /// </summary>
    /// <remarks>The live .pen/ may already say something else than the copy, which was hashed.</remarks>
    private static List<string> DescribeLayer(LayerRequest layer)
    {
        switch (layer)
        {
            case LayerRequest.Uncheckable(var problem):
                return [$".pen/Dockerfile can't be approved: {Out.Field(problem)}"];
            case LayerRequest.Unapproved unapproved:
                var grant = ".pen/Dockerfile (new or changed): sessions run in " +
                    "the image it builds, and its build steps can use "
                    + "everything in .pen/ except config.toml and reach the network directly, past the proxy.";
                if (unapproved.Dockerfile is null)
                    return [grant + " pen trust shows it."];
                List<string> lines = [grant];
                if (unapproved.CopyDir is { } copyDir)
                {
                    lines.Add($"  The rest of what's being approved is in {Out.Field(copyDir)} " +
                        "until you answer, a copy made with this hash. " +
                        "Read that, not .pen/, which may have changed since.");
                }
                lines.AddRange(unapproved.Dockerfile.Split('\n').Select(line => "  " + line));
                return lines;
            default:
                throw new UnreachableException();
        }
    }
}

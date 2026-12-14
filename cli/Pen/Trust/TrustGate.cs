using System.Diagnostics;
using Pen.Configuration;
using Pen.Egress;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Egress;
using Pen.Tools;

namespace Pen.Trust;

/// <summary>Decides what a project's .pen/ asks for that isn't approved, and asks the user before a session.</summary>
/// <remarks>
/// <para>
/// Settings from .pen/ reach the token lookup, the allowlist and docker build only once approved in the directory's
/// <see cref="TrustStore"/>, since the agent can write a .pen/ (in a worktree inside the project) for the next session
/// to run with, and can keep changing it while the user looks. The clock says when an abandoned review copy is old
/// enough to delete.
/// </para>
/// <para>
/// Before asking, it copies in what one other directory of the repo approved (<see cref="FindInherited"/>). An agent
/// can make a worktree's .pen/ identical to settings approved elsewhere, but that grants nothing not already approved
/// together: items come from a single store, and only one that approves everything this directory's store holds.
/// </para>
/// </remarks>
internal sealed class TrustGate(ProjectContext context, Answers answers, RecipeCatalog catalog, TimeProvider clock)
{
    /// <summary>The heading above the list of what .pen/ asks for.</summary>
    internal const string UnapprovedHeading = ".pen/ asks for things you haven't approved:";

    /// <summary>How many lines of a .pen/Dockerfile a prompt shows.</summary>
    internal const int MaxShownLines = 60;

    /// <summary>How many characters of each .pen/Dockerfile line a prompt shows.</summary>
    internal const int MaxShownLineLength = 200;

    /// <summary>The domains the embedded default allowlist names, read once: it's part of the binary.</summary>
    private static readonly string[] DefaultDomains =
        [.. Allowlist.ParseList(Embedded.ReadText("proxy/allowlist.txt"))];

    /// <summary>Finds what's in the project config and .pen/ that nothing approves yet.</summary>
    /// <returns>
    /// What the defaults, the user's config, <paramref name="flagTools"/> (pen --tool, which needs no approval) and
    /// <paramref name="store"/> don't cover; empty when nothing needs approving.
    /// </returns>
    public TrustRequest FindUnapproved(TrustStore store, IReadOnlyList<ToolSpec> flagTools)
    {
        var domains = FindUnapprovedDomains(store);
        var origin = ReadOriginOwner(context.Project);
        var owner = FindUnapprovedOwner(store, origin);
        var docker = context.ProjectConfig.Docker == true && !store.Docker;
        return new(domains, docker, owner, origin, FindUnapprovedLayer(context.Project, store))
        {
            Tools = FindUnapprovedTools(context.ProjectConfig, context.User.Tools.Concat(flagTools), store, catalog),
        };
    }

    /// <summary>Finds the project's allow domains that the defaults, user allow and store don't cover.</summary>
    /// <remarks>What <see cref="SelectAllowedDomains"/> leaves out, each once.</remarks>
    private List<string> FindUnapprovedDomains(TrustStore store)
    {
        var covers = CoversProjectDomain(context.User, store);
        return [.. context.ProjectConfig.Allow.Distinct().Where(domain => !covers(domain))];
    }

    /// <summary>Selects the entries of the project's allow that a session's allowlist may take.</summary>
    /// <returns>
    /// Those approved in <paramref name="store"/>, or covered by the defaults and the user's allow without asking, in
    /// order; the rest are what a prompt asks for. Session start and live apply both take these.
    /// </returns>
    /// <remarks>The project's allow is agent-writable.</remarks>
    internal static IReadOnlyList<string> SelectAllowedDomains(
        UserConfiguration user,
        ProjectConfiguration projectConfig,
        TrustStore store) =>
        [.. projectConfig.Allow.Where(CoversProjectDomain(user, store))];

    /// <summary>Tells whether a project allow entry needs no approval now.</summary>
    /// <remarks>
    /// <para>A domain counts when the defaults or the user's allow name it, as written or under a wildcard, or the
    /// store approves it. The user's <see cref="EgressDomains.AnyDomain"/> doesn't count for it: a domain allowed by
    /// name reaches private addresses, which open egress doesn't, so it covers only the project's own "*".</para>
    /// <para>The project's "*" counts when the user's allow has it too, or it's approved; an approved one covers
    /// no other entry (<see cref="TrustStore.CoversDomain"/>).</para>
    /// </remarks>
    private static Func<string, bool> CoversProjectDomain(UserConfiguration user, TrustStore store)
    {
        var named = new DomainSet(EgressDomains.MergeNamed(DefaultDomains, user.Allow));
        var userOpen = EgressDomains.Merge(user.Allow).Contains(EgressDomains.AnyDomain);
        return domain =>
            (domain == EgressDomains.AnyDomain ? userOpen : named.Covers(domain))
            || store.CoversDomain(domain);
    }

    /// <summary>Finds the project's github_owner when it needs approving.</summary>
    /// <returns>
    /// The github_owner, or null when there's none, it's origin's owner (ignoring case) or it's approved.
    /// </returns>
    /// <remarks><paramref name="origin"/> is null when there's no origin owner or it can't be read.</remarks>
    private string? FindUnapprovedOwner(TrustStore store, string? origin)
    {
        if (context.ProjectConfig.GitHubOwner is not { } owner)
            return null;
        if (string.Equals(owner, origin, StringComparison.OrdinalIgnoreCase) || store.CoversOwner(owner))
            return null;
        return owner;
    }

    /// <summary>Finds the project's tools that need an approval.</summary>
    /// <returns>Each tool that's new at its version, or brings domains not approved for it.</returns>
    /// <remarks>
    /// One the user also names (<paramref name="namedByUser"/>: the user's config and pen --tool) isn't among them,
    /// since this session has it anyway. Nor is it approved: without the flag, or taken out of the user's config, the
    /// entry in .pen/ asks as any other. An approval covers the tool at its version and the domains shown for it, each
    /// recorded apart from the store's allow domains, so a recipe that later brings another domain asks again, and one
    /// that drops a domain doesn't.
    /// </remarks>
    public static IReadOnlyList<ToolRequest> FindUnapprovedTools(
        ProjectConfiguration projectConfig,
        IEnumerable<ToolSpec> namedByUser,
        TrustStore store,
        RecipeCatalog catalog)
    {
        var named = namedByUser.ToHashSet();
        var requests = new List<ToolRequest>();
        foreach (var tool in projectConfig.Tools.Where(t => !named.Contains(t)))
        {
            var isNew = !store.CoversTool(tool);
            var domains = ToolSpec.ListDomains([tool], catalog).Distinct(StringComparer.Ordinal)
                .Where(domain => isNew || !store.CoversToolDomain(tool, domain))
                .ToList();
            if (isNew || domains.Count > 0)
                requests.Add(new(tool, isNew, domains));
        }
        return requests;
    }

    /// <summary>Finds whether the .pen/ a .pen/Dockerfile builds from needs approving.</summary>
    /// <returns>
    /// Null when there's no Dockerfile or the hash of .pen/ is the approved one; otherwise the new hash, or the problem
    /// that means .pen/ has none.
    /// </returns>
    /// <remarks>It's the same check as before a build.</remarks>
    public static LayerRequest? FindUnapprovedLayer(Project project, TrustStore store)
    {
        if (!HasDockerfile(project))
            return null;
        return PenDirHash.Compute(project.PenDir) switch
        {
            PenDirHashResult.NoHash(var problem) => new LayerRequest.Uncheckable(problem),
            PenDirHashResult.Hashed(var hash) when hash == store.LayerHash => null,
            PenDirHashResult.Hashed(var hash) => new LayerRequest.Unapproved(hash),
            _ => throw new UnreachableException(),
        };
    }

    /// <summary>Whether <paramref name="project"/> has a .pen/Dockerfile, or a symlink by that name.</summary>
    /// <remarks>A dangling symlink counts too.</remarks>
    public static bool HasDockerfile(Project project)
    {
        var dockerfile = Path.Combine(project.PenDir, "Dockerfile");
        return File.Exists(dockerfile) || PathChecks.IsLink(dockerfile);
    }

    /// <summary>Gets the GitHub owner of the project's origin remote.</summary>
    /// <returns>The owner, or null if there's no GitHub origin or git config can't be read.</returns>
    /// <remarks>Null makes any github_owner in .pen/ count as differing from origin, so it needs approval.</remarks>
    private static string? ReadOriginOwner(Project project)
    {
        try
        {
            return GitHub.ReadOriginOwner(project);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lets a session start once nothing new is asked for, or it's approved in another directory of the repo, or the
    /// user approves it now.
    /// </summary>
    /// <param name="flagTools">The tools pen --tool names, and the agent the command implies.</param>
    /// <returns>The approvals the session starts with, including any copied or given now.</returns>
    /// <exception cref="PenException">When it isn't approved: the session doesn't start.</exception>
    /// <remarks>
    /// A layer is checked on a private copy (<see cref="WithReviewedLayer"/>) even without a terminal, since only the
    /// copy's hash may match another directory's. Without a terminal, anything left to ask refuses the session.
    /// </remarks>
    public TrustStore RequireForSession(IReadOnlyList<ToolSpec> flagTools)
    {
        var store = TrustStore.For(context.Host, context.Project);
        var request = FindUnapproved(store, flagTools);
        if (request.IsEmpty)
            return store;
        RequireCheckable(request);

        using var review = request.Layer is not null
            ? LayerContext.TakeForReviewRemovingAbandoned(context.Host, context.Project, clock)
            : null;
        if (review is not null)
            request = WithReviewedLayer(request, review, store, showCopy: true);
        if (request.IsEmpty)
            return store;
        RequireCheckable(request);

        var inheritance = TakeInherited(request, store, review);
        var rest = inheritance.Rest;
        if (rest.IsEmpty)
            return Record(store, inheritance);
        if (!answers.IsTerminal)
        {
            throw CreateUnapprovedRefusal(rest, "not starting without a terminal to ask on",
                "review them with pen trust, or approve them with pen trust --yes");
        }

        WriteRequest(rest);
        if (!Out.Confirm(rest.Question, answers))
            throw new PenException("not starting: nothing approved");
        return Record(store, inheritance);
    }

    /// <summary>
    /// Records <paramref name="inheritance"/>'s whole request in <paramref name="store"/>'s file, if it still takes
    /// what it was found to from another directory.
    /// </summary>
    /// <returns>The store as written.</returns>
    /// <exception cref="PenException">When it doesn't: then nothing is recorded.</exception>
    /// <remarks>
    /// Another Pen may have written this directory's store since it was read, as a prompt can wait for hours. What's
    /// copied in may sit only beside what its store approves too, so the check runs again on the file as it is, under
    /// the lock its write holds (<see cref="TrustStore.TryApprove"/>). A change is refused rather than asked about
    /// again.
    /// </remarks>
    internal static TrustStore Record(TrustStore store, Inheritance inheritance)
    {
        if (store.TryApprove(inheritance.Request, inheritance.HoldsFor, out var written))
            return written;
        throw new PenException("approvals for this directory changed while pen was checking them", hint: "try again");
    }

    /// <summary>
    /// Takes off <paramref name="request"/> what one other directory of the repo approved
    /// (<see cref="FindInherited"/>), saying where.
    /// </summary>
    /// <param name="request">What isn't approved, with its layer taken from <paramref name="review"/>.</param>
    /// <param name="store">This directory's approvals, which <paramref name="request"/> was found against.</param>
    /// <param name="review">The private copy the layer was taken from; null when the request has no layer.</param>
    /// <returns>
    /// What was found, with what still needs approving. Nothing is recorded: <see cref="Record"/> records the whole
    /// request.
    /// </returns>
    /// <remarks>The other directory's path is Pen's own record, but escaped all the same.</remarks>
    internal Inheritance TakeInherited(TrustRequest request, TrustStore store, LayerContext? review)
    {
        var runtimeDir = context.Host.GetRuntimeDir(context.Project.Key);
        var reviewedHash = review?.Result is PenDirHashResult.Hashed(var hash) ? hash : null;
        var others = TrustStore.LoadOthers(runtimeDir, context.Project.Dir);
        var found = FindInherited(request, store, others, reviewedHash);
        if (found is not null)
            Out.WriteLine($"approved in {Out.Field(found.Dir)}: {found.Inherited.FormatSummary()}");
        return new(request, found, others, reviewedHash);
    }

    /// <summary>Finds the one other store that approves the most of <paramref name="request"/>.</summary>
    /// <param name="request">What isn't approved in <paramref name="store"/>.</param>
    /// <param name="store">This directory's approvals.</param>
    /// <param name="others">The repo's other directories' stores (<see cref="TrustStore.LoadOthers"/>).</param>
    /// <param name="reviewedHash">
    /// The hash of the private copy the request's layer was taken from, or null: the layer counts only when it's that
    /// hash, never one of the live .pen/.
    /// </param>
    /// <returns>The split by that store, or null when none approves any of it.</returns>
    /// <remarks>
    /// <para>
    /// Items match by content, each exactly as this directory would approve it: a domain as written or under an
    /// approved wildcard, with "*" and named domains apart; a tool at its version along with every domain the request
    /// asks for it; the github_owner; docker; and the layer by its hash.
    /// </para>
    /// <para>
    /// Items never come from two stores, so a worktree can't pair "*" approved in one directory with a github_owner
    /// approved in another. Nor can it build that pair up here over two sessions: a store counts only when it
    /// approves everything this directory's store holds, its layer aside when it gives the new one. So after the copy
    /// this directory's store approves nothing that store doesn't, except what the user approved here when asked. That
    /// holds while other Pens write the store too only because <see cref="Record"/> finds it again before writing.
    /// </para>
    /// <para>
    /// Ties go to the store whose directory comes first in ordinal order, so the same stores always give the same
    /// split.
    /// </para>
    /// </remarks>
    internal static InheritedApprovals? FindInherited(
        TrustRequest request,
        TrustStore store,
        IEnumerable<TrustStore> others,
        string? reviewedHash)
    {
        InheritedApprovals? best = null;
        foreach (var other in others.OrderBy(other => other.Dir, StringComparer.Ordinal))
        {
            var split = Split(request, other, reviewedHash);
            if (split.Inherited.IsEmpty)
                continue;
            if (!other.ApprovesAllOf(store, exceptLayer: split.Inherited.Layer is not null))
                continue;
            if (best is null || split.Inherited.Count > best.Inherited.Count)
                best = split;
        }
        return best;
    }

    /// <summary>Splits <paramref name="request"/> by what <paramref name="other"/> approves.</summary>
    /// <remarks>
    /// <para>A tool counts as one item: approved at its version with every domain asked for it, or not at all.</para>
    /// <para>
    /// The rest still says what "*" beside domains by name means when the request asks for both and the rest for
    /// either.
    /// </para>
    /// </remarks>
    internal static InheritedApprovals Split(TrustRequest request, TrustStore other, string? reviewedHash)
    {
        var domains = request.Domains.ToLookup(other.CoversDomain);
        var tools = request.Tools.ToLookup(tool =>
            other.CoversTool(tool.Tool) && tool.Domains.All(domain => other.CoversToolDomain(tool.Tool, domain)));
        var docker = request.Docker && other.Docker;
        var owner = request.GitHubOwner is { } asked && other.CoversOwner(asked) ? asked : null;
        var layer = request.Layer is LayerRequest.Unapproved { Hash: var hash }
            && reviewedHash is not null && hash == reviewedHash && hash == other.LayerHash
                ? request.Layer
                : null;

        var inherited = new TrustRequest([.. domains[true]], docker, owner, request.OriginOwner, layer)
        {
            Tools = [.. tools[true]],
        };
        var rest = new TrustRequest(
            [.. domains[false]],
            request.Docker && !docker,
            owner is null ? request.GitHubOwner : null,
            request.OriginOwner,
            layer is null ? request.Layer : null)
        {
            Tools = [.. tools[false]],
            HasNamedDomainBesideAny = request.HasNamedDomainBesideAny && domains[false].Any(),
        };
        return new(other.Dir, inherited, rest);
    }

    /// <summary>
    /// Makes the refusal of <paramref name="request"/>: <paramref name="refusal"/> and what isn't approved, then
    /// <paramref name="hint"/>.
    /// </summary>
    /// <remarks>A layer's Dockerfile isn't in it: pen trust shows that.</remarks>
    internal static PenException CreateUnapprovedRefusal(TrustRequest request, string refusal, string hint)
    {
        if (request.Layer is LayerRequest.Unapproved { Hash: var hash })
            request = request with { Layer = new LayerRequest.Unapproved(hash) };
        return new($"{refusal}: {UnapprovedHeading}", details: [.. request.FormatLines()], hint: hint);
    }

    /// <summary>Writes <paramref name="request"/> to stderr, ahead of the question that approves it.</summary>
    internal static void WriteRequest(TrustRequest request) =>
        Out.Note(UnapprovedHeading, [.. request.FormatLines()]);

    /// <summary>Takes <paramref name="request"/>'s layer from the private copy in <paramref name="review"/>.</summary>
    /// <returns>The request with the copy's hash, its Dockerfile to show, or no layer if the copy's approved.</returns>
    /// <remarks>
    /// <paramref name="request"/> was found on the live .pen/, and <paramref name="review"/> is kept until the user
    /// answers; with <paramref name="showCopy"/> the prompt points the user at the copy to read the rest of it there.
    /// The hash that would be approved and the text shown are the same bytes, whatever .pen/ turns into while the user
    /// reads, so a swap can't get approved unseen.
    /// </remarks>
    internal static TrustRequest WithReviewedLayer(
        TrustRequest request,
        LayerContext review,
        TrustStore store,
        bool showCopy) =>
        request with { Layer = FindUnapprovedCopy(review, store, showCopy) };

    /// <summary>Finds whether the private copy in <paramref name="review"/> needs approving.</summary>
    /// <returns>Null when its hash is the approved one; otherwise its hash and Dockerfile, or its problem.</returns>
    private static LayerRequest? FindUnapprovedCopy(LayerContext review, TrustStore store, bool showCopy)
    {
        switch (review.Result)
        {
            case PenDirHashResult.NoHash(var problem):
                return new LayerRequest.Uncheckable(problem);
            case PenDirHashResult.Hashed(var hash) when hash == store.LayerHash:
                return null;
            case PenDirHashResult.Hashed(var hash):
                var dockerfile = FormatDockerfile(Path.Combine(review.Dir, "Dockerfile"));
                return new LayerRequest.Unapproved(hash, dockerfile, showCopy ? review.Dir : null);
            default:
                throw new UnreachableException();
        }
    }

    /// <summary>Formats the Dockerfile at <paramref name="path"/> for the prompt, cut short.</summary>
    /// <remarks>
    /// Its lines are escaped, as it's the agent's, and what's cut is counted. Only what's shown depends on reading it:
    /// the hash that's approved was taken already.
    /// </remarks>
    private static string FormatDockerfile(string path)
    {
        string? text;
        try
        {
            text = Native.ReadRegularFile(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"(couldn't be read to show here: {Out.Describe(exception)})";
        }
        if (text is null)
            return "(too large to show here)";

        var lines = text.TrimEnd('\n').Split('\n');
        var shown = lines.Take(MaxShownLines).Select(FormatDockerfileLine).ToList();
        if (lines.Length > MaxShownLines)
            shown.Add($"… and {lines.Length - MaxShownLines} more lines");
        return string.Join('\n', shown);
    }

    /// <summary>Formats one Dockerfile line for the prompt, escaped, cut at <see cref="MaxShownLineLength"/>.</summary>
    private static string FormatDockerfileLine(string line)
    {
        if (line.Length <= MaxShownLineLength)
            return "| " + Out.Field(line);
        return $"| {Out.Field(line[..MaxShownLineLength])} ...cut: " +
            $"{line.Length - MaxShownLineLength} more characters on this line";
    }

    /// <summary>Throws when <paramref name="request"/>'s layer can't be approved at all.</summary>
    /// <exception cref="PenException">When .pen/ has no hash, saying why.</exception>
    internal static void RequireCheckable(TrustRequest request)
    {
        if (request.Layer is LayerRequest.Uncheckable(var problem))
        {
            throw new PenException("can't approve .pen/, which a .pen/Dockerfile " +
                $"would build from: {problem}", hint: "fix that, then try again");
        }
    }
}

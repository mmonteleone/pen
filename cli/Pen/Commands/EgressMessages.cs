using Pen.CommandLine;
using Pen.Egress;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;

namespace Pen.Commands;

/// <summary>What pen allow and pen deny both say about the domains they add.</summary>
internal static class EgressMessages
{
    /// <summary>Says which of <paramref name="domains"/> were added, and which were there already.</summary>
    public static void WriteAdded(ConfigAddition addition, IReadOnlyList<string> domains)
    {
        var skipped = domains.Except(addition.Added).ToList();
        if (addition.Added.Count > 0)
            Out.WriteLine($"added to {addition.Where}: {string.Join(' ', addition.Added)}");
        if (skipped.Count > 0)
            Out.WriteLine($"already in {addition.Where}: {string.Join(' ', skipped)}");
    }

    /// <summary>
    /// Says why applying the change to the running <paramref name="session"/> failed; nothing when it was applied.
    /// </summary>
    public static void WriteUpdate(SessionDir session, AclUpdateResult result)
    {
        if (result is AclUpdateResult.Failed { Reason: var reason, Hint: var hint })
            Out.Error($"couldn't apply it to the running session {session.ComposeProject}: {reason}", hint: hint);
    }

    /// <summary>
    /// Says how many running sessions took the change, and where they run (<paramref name="where"/>, empty for every
    /// project's); nothing when none did.
    /// </summary>
    /// <param name="applied">How many took it.</param>
    /// <param name="where">Where they run, as " in this directory", or empty.</param>
    public static void WriteApplied(int applied, string where)
    {
        if (applied <= 0)
            return;
        var sessions = applied == 1 ? "session" : "sessions";
        Out.WriteLine($"applied to {applied} running {sessions}{where}");
    }

    /// <summary>Lists what each of <paramref name="sessions"/> alone allows or denies, as pen watch's answers granted
    /// it: a section per session that has any.</summary>
    /// <returns>The sections, in the sessions' order; none when no session has a grant of that kind.</returns>
    public static IReadOnlyList<ListingSection> CreateGrantSections(IReadOnlyList<SessionDir> sessions, GrantKind kind)
    {
        var sections = new List<ListingSection>();
        foreach (var session in sessions)
        {
            var hosts = session.ReadEgressGrants().Of(kind);
            if (hosts.Count == 0)
                continue;
            var title = kind == GrantKind.Allow
                ? $"allowed in the running session {session.ComposeProject} alone, until it ends:"
                : $"denied in the running session {session.ComposeProject} alone, until it ends:";
            sections.Add(new(title, [.. hosts.Select(host => new ListingItem([Out.Field(host)]))]));
        }
        return sections;
    }

    /// <summary>
    /// Says, when an added argument of pen <paramref name="command"/> is also the name of a file or directory in
    /// the start directory, that the shell may have expanded an unquoted *, and where the names went.
    /// </summary>
    /// <param name="command">The subcommand.</param>
    /// <param name="startDir">The start directory; no hint when it couldn't be read.</param>
    /// <param name="addition">What was added, and to which file.</param>
    /// <remarks>The domains are still added: a file and a domain can share a name.</remarks>
    public static void WriteGlobHint(string command, StartDir startDir, ConfigAddition addition)
    {
        if (startDir.Dir is { } dir && FormatGlobHint(command, dir, addition.Added, addition.Where) is { } hint)
            Out.WriteLine(hint);
    }

    /// <summary>
    /// Formats <see cref="WriteGlobHint"/>'s hint for <paramref name="domains"/>, added to <paramref name="where"/>
    /// (the config file as messages name it), in the start directory <paramref name="dir"/>.
    /// </summary>
    /// <returns>The hint, or null when no argument is named like one, or the directory can't be listed.</returns>
    /// <remarks>Names are compared ignoring case, since the parser lowercased the arguments.</remarks>
    internal static string? FormatGlobHint(
        string command,
        string dir,
        IReadOnlyList<string> domains,
        string where)
    {
        var matches = domains.Where(domain => ShellGlob.NamesEntry(dir, domain)).ToList();
        if (matches.Count == 0)
            return null;
        var one = matches.Count == 1;
        var what = one ? "names a file here" : "name files here";
        var were = one ? "it was" : "they were";
        var them = one ? "it" : "them";
        var notDomains = one ? "it isn't a domain" : "they aren't domains";
        return $"{string.Join(' ', matches.Select(Out.Field))} {what}: {ShellGlob.FormatAdvice(command)}; " +
            $"{were} added to {where}: remove {them} there if {notDomains}";
    }
}

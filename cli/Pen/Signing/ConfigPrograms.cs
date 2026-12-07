using System.Text;
using Pen.Shared.Text;

namespace Pen.Signing;

/// <summary>
/// The filter drivers and configured hooks a repo's config names, as <c>git config -z --list</c> shows them,
/// and the settings that turn each one off.
/// </summary>
/// <param name="FilterDrivers">The names of the filter drivers (filter.&lt;name&gt;.*), in the order found.</param>
/// <param name="Hooks">
/// The names in hook.&lt;name&gt;.* settings, in the order found: hooks named in config, and hook events.
/// </param>
/// <remarks>
/// <para>
/// A filter driver runs a program on each file it applies to (git-lfs's, say) and gets the file's content, which an
/// agent may have written. Git 2.54 and later also run hooks named in config (hook.&lt;name&gt;.command, for each
/// hook.&lt;name&gt;.event), which core.hooksPath=/dev/null doesn't turn off.
/// </para>
/// <para>
/// The settings go to Git through GIT_CONFIG_COUNT, GIT_CONFIG_KEY_&lt;n&gt; and GIT_CONFIG_VALUE_&lt;n&gt;, never
/// -c, which splits at the first "=" and so can't name a driver or hook like "a=b". Git takes a key's subsection as
/// everything between its first and last dot, so a name with dots in it works too.
/// </para>
/// </remarks>
internal sealed record ConfigPrograms(IReadOnlyList<string> FilterDrivers, IReadOnlyList<string> Hooks)
{
    /// <summary>
    /// The arguments that make <c>git config</c> list every setting it reads, for <see cref="Parse"/>.
    /// </summary>
    /// <remarks>
    /// Not --get-regexp: with a UTF-8 locale, Git's regex doesn't match a key with a name that isn't valid UTF-8, so
    /// such a hook or filter driver would go unlisted while Git still runs it.
    /// </remarks>
    public static IReadOnlyList<string> ListArgs { get; } = ["config", "-z", "--list"];

    /// <summary>Gets the programs of a config that names none.</summary>
    public static ConfigPrograms None { get; } = new([], []);

    /// <summary>
    /// Gets Git's hook events, as githooks(5) lists them for Git 2.56: hook.&lt;event&gt;.enabled=false turns off
    /// every hook of the event, in Git 2.55 and later, without naming any.
    /// </summary>
    /// <remarks>
    /// That switch doesn't stand alone. Config that makes the event's name a hook's name too (a
    /// hook.&lt;event&gt;.command or hook.&lt;event&gt;.parallel) turns it into that hook's own switch, Git 2.54 has
    /// no such switch at all, and a later Git may add events. So every hook the config names is turned off by name as
    /// well (<see cref="Hooks"/>).
    /// </remarks>
    public static IReadOnlyList<string> HookEvents { get; } =
    [
        "applypatch-msg", "pre-applypatch", "post-applypatch", "pre-commit", "pre-merge-commit",
        "prepare-commit-msg", "commit-msg", "post-commit", "pre-rebase", "post-checkout", "post-merge", "pre-push",
        "pre-receive", "update", "proc-receive", "post-receive", "post-update", "reference-transaction",
        "push-to-checkout", "pre-auto-gc", "post-rewrite", "sendemail-validate", "fsmonitor-watchman",
        "p4-changelist", "p4-prepare-changelist", "p4-post-changelist", "p4-pre-submit", "post-index-change",
    ];

    /// <summary>
    /// Gets the settings that turn everything off, in order: a filter driver's clean, smudge and process empty and
    /// required false, then hook.&lt;name&gt;.enabled false for every hook event (<see cref="HookEvents"/>) and every
    /// other name in <see cref="Hooks"/>.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> Overrides =>
    [
        .. FilterDrivers.SelectMany(driver => new KeyValuePair<string, string>[]
        {
            new($"filter.{driver}.clean", ""),
            new($"filter.{driver}.smudge", ""),
            new($"filter.{driver}.process", ""),
            new($"filter.{driver}.required", "false"),
        }),
        .. HookEvents.Concat(Hooks.Except(HookEvents, StringComparer.Ordinal))
            .Select(hook => new KeyValuePair<string, string>($"hook.{hook}.enabled", "false")),
    ];

    /// <summary>
    /// Parses what <c>git config</c> printed for <see cref="ListArgs"/>: for each setting its key, then a newline and
    /// its value if it has one, then a NUL.
    /// </summary>
    /// <returns>Each driver and hook name once, in the order first found.</returns>
    /// <exception cref="PenException">
    /// The output doesn't end in a NUL, or a filter driver or hook setting's key isn't valid UTF-8, so its name can't
    /// be passed back to Git as it is.
    /// </exception>
    /// <remarks>
    /// Keys are matched without regard to case, as Git lowercases a section's name; a subsection's name keeps its
    /// case, as Git compares it exactly. A key with no subsection (hook.jobs) names nothing. A key in another section
    /// isn't decoded, so one that isn't valid UTF-8 there doesn't matter.
    /// </remarks>
    public static ConfigPrograms Parse(ReadOnlySpan<byte> output)
    {
        var drivers = new List<string>();
        var hooks = new List<string>();
        while (!output.IsEmpty)
        {
            var end = output.IndexOf((byte)0);
            if (end < 0)
                throw new PenException("git's list of config settings ended part way through an entry");
            var entry = output[..end];
            output = output[(end + 1)..];
            var newline = entry.IndexOf((byte)'\n');
            var rawKey = newline < 0 ? entry : entry[..newline];
            var names = FindSection(rawKey) switch
            {
                "filter" => drivers,
                "hook" => hooks,
                _ => null,
            };
            if (names is null)
                continue;
            var key = StrictUtf8.DecodeOrNull(rawKey)
                ?? throw new PenException("a filter driver or hook is named in git's config by a name that isn't " +
                    "valid UTF-8, so pen can't turn it off", hint: "rename it in the config, then try again");
            if (FindName(key) is { } name && !names.Contains(name, StringComparer.Ordinal))
                names.Add(name);
        }
        return new(drivers, hooks);
    }

    /// <summary>Finds which of the sections read here a key is in, without decoding the rest of it.</summary>
    /// <returns>"filter" or "hook", or null for any other section.</returns>
    private static string? FindSection(ReadOnlySpan<byte> key)
    {
        var dot = key.IndexOf((byte)'.');
        if (dot < 0)
            return null;
        var section = key[..dot];
        if (Ascii.EqualsIgnoreCase(section, "filter"u8))
            return "filter";
        return Ascii.EqualsIgnoreCase(section, "hook"u8) ? "hook" : null;
    }

    /// <summary>Finds a key's subsection: everything between its first and last dot.</summary>
    /// <returns>The subsection, or null for a key with none.</returns>
    private static string? FindName(string key)
    {
        var first = key.IndexOf('.', StringComparison.Ordinal);
        var last = key.LastIndexOf('.');
        return last == first ? null : key[(first + 1)..last];
    }
}

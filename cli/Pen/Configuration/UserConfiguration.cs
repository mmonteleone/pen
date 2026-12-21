using Pen.Homes;
using Pen.Masking;
using Pen.Tools;

namespace Pen.Configuration;

/// <summary>The settings in the user's ~/.config/pen/config.toml, which may be missing.</summary>
/// <remarks>
/// <see cref="ConfigParser.ParseUser"/> makes one. Every collection is the configuration's own read-only copy, so
/// no consumer can change what another sees. A class rather than a record: the tokens and env values are secrets,
/// and a generated ToString would print them.
/// </remarks>
internal sealed class UserConfiguration
{
    /// <summary>The settings of a missing or empty file.</summary>
    public static UserConfiguration Empty { get; } = new([], [], [], [], [], [], []);

    /// <summary>Creates the settings, taking its own copies of the collections.</summary>
    public UserConfiguration(
        IEnumerable<string> allow,
        IEnumerable<string> deny,
        IEnumerable<ToolSpec> tools,
        IEnumerable<HidePattern> hide,
        IEnumerable<ProtectEntry> protect,
        IEnumerable<KeyValuePair<string, string>> gitHubTokens,
        IEnumerable<KeyValuePair<string, string>> env)
    {
        Allow = [.. allow];
        Deny = [.. deny];
        Tools = [.. tools];
        Hide = [.. hide];
        Protect = [.. protect];
        GitHubTokens = new Dictionary<string, string>(gitHubTokens, StringComparer.Ordinal).AsReadOnly();
        Env = [.. env];
    }

    /// <summary>Gets the extra allowed domains, or "*" for any domain name, in lowercase and file order.</summary>
    public IReadOnlyList<string> Allow { get; }
    /// <summary>Gets the denied domains, in lowercase and file order. A deny beats every allow.</summary>
    public IReadOnlyList<string> Deny { get; }
    /// <summary>Gets tools = ["name", "name:version", …], validated against the recipes and canonical.</summary>
    public IReadOnlyList<ToolSpec> Tools { get; }
    /// <summary>Gets hide = [patterns]: what the sandbox sees as empty, in file order.</summary>
    public IReadOnlyList<HidePattern> Hide { get; }
    /// <summary>Gets protect = [paths]: what the sandbox sees read-only, in file order without duplicates.</summary>
    public IReadOnlyList<ProtectEntry> Protect { get; }
    /// <summary>Gets the [github] tokens, keyed by lowercased owner and compared ordinally.</summary>
    public IReadOnlyDictionary<string, string> GitHubTokens { get; }
    /// <summary>Gets the [env] values for the agent service, in file order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Env { get; }

    /// <summary>Gets [home].inherit: the paths under the user's home that every sandbox home inherits, in file order,
    /// none the same as another or inside another's.</summary>
    /// <remarks>Only user config holds them: a project's config that names [home] is refused.</remarks>
    public IReadOnlyList<HomeSelection> HomeInherit { get; init => field = [.. value]; } = [];
}

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Pen.Platform;

namespace Pen.Tools;

/// <summary>A set of recipes that tools can come from: in production, the embedded ones.</summary>
internal sealed partial class RecipeCatalog
{
    public const string Root = "tools/";
    public const string SettingsFile = "tool.toml";
    public const string InstallFile = "install.sh";

    private static readonly Lazy<RecipeCatalog> EmbeddedCatalog = new(() =>
        FromFiles(Pen.Platform.Embedded.ListUnder(Root)
            .Select(path => KeyValuePair.Create(path, Pen.Platform.Embedded.ReadText(path)))));

    /// <summary>Gets the catalog of every recipe embedded in the binary.</summary>
    /// <remarks>A malformed recipe throws, which unit tests catch before it ships.</remarks>
    public static RecipeCatalog Embedded => EmbeddedCatalog.Value;

    private readonly FrozenDictionary<string, Recipe> _byName;

    private RecipeCatalog(SortedDictionary<string, Recipe> recipes)
    {
        _byName = recipes.ToFrozenDictionary(StringComparer.Ordinal);
        Recipes = [.. recipes.Values];
    }

    /// <summary>Gets the recipes, in name order.</summary>
    public IReadOnlyList<Recipe> Recipes { get; }

    /// <summary>Tries to get the recipe called <paramref name="name"/>.</summary>
    public bool TryGet(string name, [MaybeNullWhen(false)] out Recipe recipe) => _byName.TryGetValue(name, out recipe);

    /// <summary>Loads a catalog from files named by their paths under tools/.</summary>
    /// <remarks>
    /// A recipe is a directory of flat files: its tool.toml and install.sh, and any others install.sh reads, each
    /// named by <see cref="FileNameRegex"/>. Anything else there is an error.
    /// </remarks>
    public static RecipeCatalog FromFiles(IEnumerable<KeyValuePair<string, string>> files)
    {
        var settings = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        var others = new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.Ordinal);
        foreach (var (path, text) in files)
        {
            var parts = path.StartsWith(Root, StringComparison.Ordinal) ? path[Root.Length..].Split('/') : [];
            if (parts.Length != 2 || !NameRegex().IsMatch(parts[0]))
            {
                throw new PenException($"{path}: not part of a recipe (tools/<name>/{SettingsFile}, " +
                    $"{InstallFile} and other files beside them, with a lowercase name)");
            }

            var (name, file) = (parts[0], parts[1]);
            if (file == SettingsFile)
            {
                settings[name] = text;
                continue;
            }
            if (file == InstallFile)
            {
                scripts[name] = text;
                continue;
            }
            if (!FileNameRegex().IsMatch(file))
            {
                throw new PenException($"{path}: a recipe's file name has to be lowercase letters, digits, " +
                    "dots, dashes and underscores, starting with a letter or digit");
            }
            if (!others.TryGetValue(name, out var list))
                others[name] = list = [];
            list.Add(new(file, text));
        }

        var recipes = new SortedDictionary<string, Recipe>(StringComparer.Ordinal);
        foreach (var (name, text) in settings)
        {
            if (!scripts.TryGetValue(name, out var script))
                throw new PenException($"{Root}{name}/{InstallFile} is missing");
            if (!script.StartsWith("#!", StringComparison.Ordinal))
                throw new PenException($"{Root}{name}/{InstallFile} must start with #!");
            recipes[name] = Recipe.Parse(name, text, script, others.GetValueOrDefault(name) ?? []);
        }
        foreach (var name in scripts.Keys.Concat(others.Keys))
        {
            if (!settings.ContainsKey(name))
                throw new PenException($"{Root}{name}/{SettingsFile} is missing");
        }
        return new RecipeCatalog(recipes);
    }

    /// <summary>Checks whether <paramref name="name"/> has the form of a recipe's name.</summary>
    internal static bool IsName(string name) => NameRegex().IsMatch(name);

    /// <summary>Gets the recipes that listings and messages offer: the ones that aren't hidden.</summary>
    public IEnumerable<Recipe> Offered => Recipes.Where(r => !r.Hidden);

    /// <summary>Describes what can be asked for, for a message.</summary>
    public string DescribeAvailable() => Offered.Any()
        ? $"available: {string.Join(", ", Offered.Select(r => r.Name))}"
        : "none are available yet";

    /// <summary>What pen tools says when no recipe is offered.</summary>
    internal const string NoneAvailable = "no tools are available yet";

    /// <summary>Lists what pen tools prints: the offered agents, then tools, each with its default.</summary>
    /// <returns>A section for each group that has any, or none when no recipe is offered.</returns>
    public IReadOnlyList<ListingSection> CreateListing()
    {
        List<ListingSection> sections = [];
        if (Offered.Where(r => r.IsAgent).ToList() is { Count: > 0 } agents)
            sections.Add(new("agents:", [.. agents.Select(DescribeItem)]));
        if (Offered.Where(r => !r.IsAgent).ToList() is { Count: > 0 } tools)
            sections.Add(new("tools:", [.. tools.Select(DescribeItem)]));
        return sections;
    }

    /// <summary>Describes a recipe for pen tools: its name and its default.</summary>
    private static ListingItem DescribeItem(Recipe recipe) =>
        new([recipe.Name,
            $"default {recipe.Default}{(recipe.Multiple ? ", several versions can be installed together" : "")}"]);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*\z")]
    private static partial Regex NameRegex();

    /// <summary>Matches the name of a recipe's file other than tool.toml and install.sh.</summary>
    /// <remarks>
    /// Conservative, as each name becomes a path in the build context and under /pen-recipe: lowercase, so no two
    /// differ only in case, which a case-insensitive checkout folds into one file; not starting with a dot, so no
    /// hidden file (the build embeds none), "." or ".."; and nothing a script would have to quote (no slash, space,
    /// quote or glob character).
    /// </remarks>
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]*\z")]
    private static partial Regex FileNameRegex();
}

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Pen.Platform;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;

namespace Pen.Configuration;

/// <summary>
/// Reads TOML the way every Pen file does (config.toml, a recipe's tool.toml, a detected toolchain file), and
/// checks the values Pen's TOML files share.
/// </summary>
internal static partial class TomlReader
{
    // Names Pen sets itself, or that would steer the sandbox around its proxy.
    private static readonly HashSet<string> ReservedEnv = new(StringComparer.OrdinalIgnoreCase)
    {
        "PROJECT_DIR", "NUGET_PACKAGES", "NUGET_SCRATCH", "GH_TOKEN", "GITHUB_TOKEN", "HOME", "USER", "LOGNAME",
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY", "DOCKER_HOST",
    };

    // Besides every LD_ name, the names on glibc's list for setuid programs that point it at files to load code
    // from, read or write. A config's env reaches the container's env, where the entrypoint's bash starts as root
    // and glibc would act on them before the script could unset them, so a file the agent wrote could run or be
    // read as root. The list's other names carry values rather than paths (GLIBC_TUNABLES, LOCALDOMAIN,
    // RES_OPTIONS, NIS_PATH and the MALLOC_ knobs) and stay allowed, as does TMPDIR: root's default, /tmp, is the
    // agent's to write already.
    private static readonly HashSet<string> LoaderEnv = new(StringComparer.OrdinalIgnoreCase)
    {
        "GCONV_PATH", "GETCONF_DIR", "HOSTALIASES", "LOCPATH", "MALLOC_TRACE", "NLSPATH", "RESOLV_HOST_CONF", "TZDIR",
    };

    /// <summary>Parses TOML text into its untyped table; errors call the file <paramref name="displayPath"/>.</summary>
    internal static TomlTable ParseToml(string text, string displayPath) =>
        TryParseToml(text, displayPath, out var table, out var error) ? table : throw new PenException(error);

    /// <summary>
    /// Parses TOML text into its untyped table, or says why it can't, calling the file
    /// <paramref name="displayPath"/>. Diagnostics and model errors come back as false; a <c>TomlException</c> from
    /// the syntax parser itself could still escape, so callers that must not throw catch it.
    /// </summary>
    internal static bool TryParseToml(
        string text,
        string displayPath,
        [NotNullWhen(true)] out TomlTable? table,
        [NotNullWhen(false)] out string? error)
    {
        // Validating the syntax tree first enforces the whole TOML spec (a key or table defined twice, say), with
        // line numbers; the model built afterwards would quietly let the last definition win.
        var document = SyntaxParser.Parse(text, displayPath, validate: true);
        foreach (var diagnostic in document.Diagnostics)
        {
            if (diagnostic.Kind == Tomlyn.Syntax.DiagnosticMessageKind.Error)
            {
                table = null;
                error = $"{displayPath}:{diagnostic.Span.Start.Line + 1}: {Out.Field(diagnostic.Message)}";
                return false;
            }
        }
        try
        {
            table = TomlSerializer.Deserialize(text, TomlContext.Default.TomlTable) ?? [];
            error = null;
            return true;
        }
        catch (TomlException exception)
        {
            // Tomlyn reports a model it can't build only by throwing.
            table = null;
            error = $"{displayPath}: {Out.Field(exception.Message)}";
            return false;
        }
    }

    /// <summary>
    /// Tells whether no config may set an environment variable, because it's Pen's own or it points glibc at files
    /// as root, with <paramref name="reason"/> saying which as the end of a sentence that starts with the name.
    /// </summary>
    internal static bool IsReservedEnv(string name, [NotNullWhen(true)] out string? reason)
    {
        if (ReservedEnv.Contains(name)
            || name.StartsWith("PEN_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("GIT_CONFIG", StringComparison.OrdinalIgnoreCase))
        {
            reason = "is set by pen and can't be overridden";
            return true;
        }

        if (LoaderEnv.Contains(name) || name.StartsWith("LD_", StringComparison.OrdinalIgnoreCase))
        {
            reason = "would point glibc at files while the sandbox starts as root, so it can't be set";
            return true;
        }

        reason = null;
        return false;
    }

    /// <summary>Returns <paramref name="value"/> as a table, or throws <paramref name="error"/>'s exception.</summary>
    internal static TomlTable RequireTable(object value, string key, Func<string, PenException> error) =>
        value as TomlTable ?? throw error($"{key} must be a table ([{key}])");

    /// <summary>
    /// Returns <paramref name="value"/> as a non-empty string, or throws <paramref name="error"/>'s exception.
    /// </summary>
    internal static string RequireString(object value, string key, Func<string, PenException> error) =>
        value is string text && text.Length > 0
            ? text
            : throw error($"{key} must be a non-empty string (in quotes)");

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})\z")]
    internal static partial Regex OwnerRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    internal static partial Regex EnvNameRegex();
}

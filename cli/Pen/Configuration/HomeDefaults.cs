using System.Text;
using Pen.Platform;

namespace Pen.Configuration;

/// <summary>Creates ~/.config/pen/defaults/, which holds the Git identity every sandbox home starts with.</summary>
/// <remarks>
/// <para>
/// Its .gitconfig is rendered once, from the embedded template <see cref="GitConfigTemplate"/> and the host's
/// global Git identity as it was then, and never rewritten: a user changes the sandbox identity with a .gitconfig in
/// the seed, which takes precedence. The template isn't among <see cref="FilesPrefix"/>'s files, which every sandbox
/// home gets as they are, since it has to be filled in first.
/// </para>
/// <para>
/// <see cref="DefaultsStaging"/> stages the defaults layer of a sandbox home from these and the embedded files.
/// </para>
/// </remarks>
internal static class HomeDefaults
{
    /// <summary>The prefix of the embedded files every sandbox home gets as they are, laid out like a home.</summary>
    public const string FilesPrefix = "templates/home-defaults/";

    /// <summary>The embedded template of ~/.config/pen/defaults/.gitconfig.</summary>
    public const string GitConfigTemplate = "templates/defaults/.gitconfig";

    /// <summary>The name of the Git identity's file in <see cref="HostEnv.DefaultsDir"/>, and in a home.</summary>
    public const string GitConfigName = ".gitconfig";

    /// <summary>Creates the defaults dir, with its .gitconfig rendered from <paramref name="identity"/>, when the dir
    /// is missing.</summary>
    /// <param name="host">The host.</param>
    /// <param name="identity">Gives the identity; called only when the dir is created.</param>
    /// <returns>Whether it created the dir. An existing one, or a symlink there, is never changed, even where its
    /// .gitconfig has been removed.</returns>
    public static bool EnsureExists(HostEnv host, Func<GitIdentity> identity)
    {
        var defaults = host.DefaultsDir;
        if (PathChecks.ExistsOrIsLink(defaults))
            return false;

        // Built next to it, then renamed, so a failure never leaves a dir without its .gitconfig.
        var staging = defaults + ".tmp-" + Environment.ProcessId;
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        try
        {
            var known = identity();
            File.WriteAllText(Path.Combine(staging, GitConfigName),
                BuildGitConfig(Embedded.ReadText(GitConfigTemplate), known.Name, known.Email));
            Directory.Move(staging, defaults);
        }
        catch (IOException) when (PathChecks.ExistsOrIsLink(defaults))
        {
            // Another Pen created it first.
            RemoveStaging(staging);
            return false;
        }
        catch
        {
            RemoveStaging(staging);
            throw;
        }
        return true;
    }

    /// <summary>Removes the dir <see cref="EnsureExists"/> built, if it can; one left behind is removed next time.
    /// </summary>
    private static void RemoveStaging(string staging)
    {
        try
        {
            Directory.Delete(staging, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Its failure is the one the caller reports.
        }
    }

    /// <summary>Builds the defaults' .gitconfig from its template.</summary>
    /// <returns>
    /// The template with its @NAME@ and @EMAIL@ lines replaced by the identity, or by commented-out examples where
    /// it's unknown.
    /// </returns>
    internal static string BuildGitConfig(string template, string? name, string? email)
    {
        var builder = new StringBuilder();
        foreach (var line in template.Split('\n'))
        {
            if (line.Contains("@NAME@"))
                builder.Append(IdentityLine("name", name, "Your Name"));
            else if (line.Contains("@EMAIL@"))
                builder.Append(IdentityLine("email", email, "you@example.com"));
            else
                builder.Append(line);
            builder.Append('\n');
        }
        return builder.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>Formats one [user] line: the value quoted, or the example commented out if there's no value.</summary>
    private static string IdentityLine(string key, string? value, string example) =>
        value is { Length: > 0 } ? $"\t{key} = {Quote(value)}" : $"#\t{key} = {example}";

    /// <summary>Quotes a git config value, with \ and " escaped.</summary>
    internal static string Quote(string value) =>
        "\""
            + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            + "\"";
}

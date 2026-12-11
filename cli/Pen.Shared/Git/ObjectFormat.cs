using System.Diagnostics.CodeAnalysis;
using Pen.Shared.Text;

namespace Pen.Shared.Git;

/// <summary>A repository's object ID format, which sets the size of each object ID in its index.</summary>
internal sealed class ObjectFormat
{
    /// <summary>SHA-1, with 20-byte object IDs: Git's default.</summary>
    public static readonly ObjectFormat Sha1 = new("sha1", 20);

    /// <summary>SHA-256, with 32-byte object IDs.</summary>
    public static readonly ObjectFormat Sha256 = new("sha256", 32);

    private ObjectFormat(string name, int hashSize)
    {
        Name = name;
        HashSize = hashSize;
    }

    /// <summary>Gets the name extensions.objectFormat gives the format.</summary>
    public string Name { get; }

    /// <summary>Gets the size of an object ID in bytes.</summary>
    public int HashSize { get; }

    /// <summary>Tells a git dir's object format from the bytes of the config file directly in it, as Git does.
    /// </summary>
    /// <param name="config">The config file's bytes.</param>
    /// <param name="path">The config file's path, for messages.</param>
    /// <param name="format">
    /// The format: SHA-1 unless the repo is format version 1 and extensions.objectFormat names another.
    /// </param>
    /// <param name="error">Why the format can't be told.</param>
    /// <returns>False if the config can't be parsed, or sets a value Git refuses.</returns>
    /// <remarks>
    /// Git reads the version and the extension from that one file, without following includes, and the last value of
    /// each decides. It refuses a repo where any extension value isn't a format's name exactly. With no
    /// core.repositoryformatversion, Git ignores extensions and the format is SHA-1; version 0 with the extension set
    /// is refused; version 1 honors it; Git refuses later versions. Git also reads other spellings of a number, such
    /// as 01 or -1, which are refused here rather than followed. A missing config is SHA-1, as it is to Git, which the
    /// caller that reads the file decides.
    /// </remarks>
    public static bool TryParse(
        byte[] config,
        string path,
        [NotNullWhen(true)] out ObjectFormat? format,
        [NotNullWhen(false)] out string? error)
    {
        format = null;
        var source = $"the git config file {Fields.Escape(path)}";
        if (!GitConfigFile.TryParse(config, source, out var entries, out error, out _))
            return false;

        string? version = null;
        ObjectFormat? named = null;
        foreach (var entry in entries)
        {
            if (entry is { Section: "core", Subsection: null, Key: "repositoryformatversion" })
            {
                version = entry.Value;
                continue;
            }
            if (entry is not { Section: "extensions", Subsection: null, Key: "objectformat" })
                continue;
            named = FromName(entry.Value);
            if (named is null)
            {
                error = $"the git config file {Fields.Escape(path)} sets extensions.objectFormat to " +
                    $"{Fields.Escape(entry.Value)}, which isn't a format git knows";
                return false;
            }
        }

        switch (version)
        {
            case null:
                format = Sha1;
                return true;
            case "0" when named is null:
                format = Sha1;
                return true;
            case "0":
                error = $"the git config file {Fields.Escape(path)} sets extensions.objectFormat in a repo of format " +
                    "version 0, which git refuses";
                return false;
            case "1":
                format = named ?? Sha1;
                return true;
            default:
                error = $"the git config file {Fields.Escape(path)} sets core.repositoryFormatVersion to " +
                    $"{Fields.Escape(version)}, not 0 or 1";
                return false;
        }
    }

    private static ObjectFormat? FromName(string name) => name switch
    {
        "sha1" => Sha1,
        "sha256" => Sha256,
        _ => null,
    };
}

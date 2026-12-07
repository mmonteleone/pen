using System.Diagnostics.CodeAnalysis;
using System.Text;
using Pen.Platform;
using Pen.Shared.Git;

namespace Pen.GitProtection;

/// <summary>Reads git config files from disk and parses them with <see cref="GitConfigFile"/>.</summary>
internal static class GitConfigReader
{
    /// <summary>Parses the entries in <paramref name="text"/>.</summary>
    /// <returns>The entries, in file order.</returns>
    /// <exception cref="PenException">It isn't what git would read.</exception>
    public static IReadOnlyList<GitConfigFile.Entry> Parse(string text) =>
        Parse(Encoding.UTF8.GetBytes(text), "git config");

    /// <summary>Parses the entries in a file's bytes, which <paramref name="source"/> names in the message.</summary>
    /// <returns>The entries, in file order.</returns>
    /// <exception cref="PenException">
    /// It isn't what git would read; the message names <paramref name="source"/>.
    /// </exception>
    public static IReadOnlyList<GitConfigFile.Entry> Parse(byte[] bytes, string source) =>
        GitConfigFile.TryParse(bytes, source, out var entries, out var error, out var hint)
            ? entries
            : throw new PenException(error, hint: hint);

    /// <summary>Parses the entries of the file at <paramref name="path"/>.</summary>
    /// <returns>The entries, in file order; none if the file is missing.</returns>
    /// <exception cref="PenException">The file can't be read or parsed.</exception>
    public static IReadOnlyList<GitConfigFile.Entry> ParseFile(string path) =>
        TryParseFile(path, out var entries, out var error, out var hint)
            ? entries
            : throw new PenException(error, hint: hint);

    /// <summary>
    /// Parses the entries of the file at <paramref name="path"/>, as <see cref="ParseFile"/> does, giving none if
    /// it's missing and otherwise what <see cref="ParseFile"/> refuses with.
    /// </summary>
    /// <returns>Whether it could be read and parsed, or is missing.</returns>
    /// <remarks>Only a read or parse failure is false; any other exception propagates on purpose.</remarks>
    public static bool TryParseFile(
        string path,
        [NotNullWhen(true)] out IReadOnlyList<GitConfigFile.Entry>? entries,
        [NotNullWhen(false)] out string? error,
        out string? hint)
    {
        byte[]? bytes;
        try
        {
            bytes = Native.ReadRegularBytes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            entries = [];
            error = null;
            hint = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            entries = null;
            error = $"can't read the git config file {Out.Field(path)}";
            hint = "fix its permissions, then try again";
            return false;
        }
        if (bytes is null)
        {
            entries = null;
            error = "can't read the git config file " +
                $"{Out.Field(path)}: it isn't a regular file of a reasonable size";
            hint = null;
            return false;
        }
        var source = $"the git config file {Out.Field(path)}";
        return GitConfigFile.TryParse(bytes, source, out entries, out error, out hint);
    }
}

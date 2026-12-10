using System.Diagnostics.CodeAnalysis;
using Pen.Shared.Git;
using Pen.Shared.Text;

namespace Pen.Proxy.GitFilter;

/// <summary>Reads a git dir's object format (<see cref="ObjectFormat"/>) from the config file directly in it.</summary>
internal static class GitDirObjectFormat
{
    /// <summary>Reads a git dir's object format from the config file directly in it, as Git does
    /// (<see cref="ObjectFormat.TryParse"/>).</summary>
    /// <param name="files">What reads the config.</param>
    /// <param name="gitDir">
    /// A git dir with its own config: a repo's .git, a bare repo, or a submodule's under modules/. Pass a linked
    /// worktree's common dir, which holds the config.
    /// </param>
    /// <param name="format">The format.</param>
    /// <param name="error">Why the format can't be told.</param>
    /// <returns>False if the config can't be read or parsed, or sets a value Git refuses.</returns>
    /// <remarks>
    /// A missing config is SHA-1, as it is to Git; a config that's a symlink, isn't a regular file, is over
    /// <see cref="GitDirFiles.MaxLength"/> or changes while it's read is refused.
    /// </remarks>
    public static bool TryRead(
        IGitDirFiles files,
        string gitDir,
        [NotNullWhen(true)] out ObjectFormat? format,
        [NotNullWhen(false)] out string? error)
    {
        var path = Path.Combine(gitDir, "config");
        format = null;
        var read = files.Read(path, GitDirFiles.MaxLength);
        switch (read.Status)
        {
            case GitDirFileStatus.Missing:
                format = ObjectFormat.Sha1;
                error = null;
                return true;
            case GitDirFileStatus.AccessDenied or GitDirFileStatus.Failed:
                error = $"can't read the git config file {Fields.Escape(path)}";
                return false;
        }
        if (!read.IsRead)
        {
            error = $"can't read the git config file {Fields.Escape(path)}: " +
                "it isn't a regular file of a reasonable size";
            return false;
        }
        return ObjectFormat.TryParse(read.Bytes, path, out format, out error);
    }
}

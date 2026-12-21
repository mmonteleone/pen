using Pen.Homes;
using Pen.Platform;

namespace Pen.Configuration;

/// <summary>Stages the defaults layer of a sandbox home: Pen's embedded agent files, the same in every repo whatever
/// tools it has, and the Git identity in ~/.config/pen/defaults/.gitconfig.</summary>
/// <remarks>
/// <para>
/// The .gitconfig is the only file read from the host. It's reached from ~/.config/pen, opened as named as Pen's
/// config is, through descriptors that follow no symlink at defaults or .gitconfig: Pen renders a regular file there,
/// and a symlink in its place, which could lead into a tree a sandbox writes or to the config that holds tokens, is
/// never followed. Such a link is <see cref="SourceProblem.UnsafeLink"/>, and anything else that can't be read in
/// full is unknown too, never absent, so a refresh never takes the identity away for a path it couldn't read. Only
/// a missing defaults dir or .gitconfig is absence.
/// </para>
/// <para>
/// Everything is written into a directory Pen makes for it, private to the user, for <see cref="StagedLayer.Read"/>.
/// </para>
/// </remarks>
internal static class DefaultsStaging
{
    /// <summary>The largest .gitconfig staged; a larger one is <see cref="SourceProblem.StagingLimit"/>.</summary>
    internal const int MaxGitConfigBytes = 1024 * 1024;

    private const UnixFileMode PrivateDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Stages the layer into <paramref name="destination"/>, which it creates and which must not exist yet.
    /// </summary>
    /// <param name="host">The host, whose <see cref="HostEnv.DefaultsDir"/> holds the .gitconfig.</param>
    /// <param name="destination">Where to stage the layer, in a directory that exists.</param>
    /// <returns>The layer as staged, each path that couldn't be staged in full unknown in it.</returns>
    /// <exception cref="IOException">The destination exists already, or can't be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The destination can't be created.</exception>
    public static StagedLayer Stage(HostEnv host, string destination)
    {
        MakeNewDirectory(destination);

        var problems = new Dictionary<string, SourceProblem>(StringComparer.Ordinal);
        foreach (var resource in Embedded.ListUnder(HomeDefaults.FilesPrefix))
        {
            var relative = resource[HomeDefaults.FilesPrefix.Length..];
            try
            {
                WriteNew(destination, relative, Embedded.ReadBytes(resource), executable: false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problems[relative] = SourceProblem.Unreadable;
            }
        }
        if (StageGitConfig(host, destination) is { } problem)
            problems[HomeDefaults.GitConfigName] = problem;
        return StagedLayer.Read(HomeLayer.Defaults, destination, problems);
    }

    /// <summary>Makes <paramref name="destination"/>, private to the user, in its existing parent.</summary>
    /// <exception cref="IOException">Something has its name already (a symlink included, never followed), or its
    /// parent can't be opened.</exception>
    private static void MakeNewDirectory(string destination)
    {
        using var parent = Native.OpenDirectoryToSearch(Paths.GetParent(destination))
            ?? throw new IOException($"{Paths.GetParent(destination)} can't be opened");
        if (!Native.MakeDirectoryIn(parent, Path.GetFileName(destination), PrivateDirectory))
            throw new IOException($"{destination} exists already");
    }

    /// <summary>Copies ~/.config/pen/defaults/.gitconfig into <paramref name="destination"/>, if it's there.
    /// </summary>
    /// <returns>Null once it's copied or confirmed missing; otherwise why it couldn't be.</returns>
    private static SourceProblem? StageGitConfig(HostEnv host, string destination)
    {
        try
        {
            return CopyGitConfig(host, destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Gone between its look and its open (FileNotFoundException) is a change too, not absence.
            return exception is FileNotFoundException ? SourceProblem.ChangedDuringCopy : SourceProblem.Unreadable;
        }
    }

    private static SourceProblem? CopyGitConfig(HostEnv host, string destination)
    {
        using var config = Native.OpenDirectoryToSearch(host.ConfigDir);
        if (config is null)
            return PathChecks.ExistsOrIsLink(host.ConfigDir) ? SourceProblem.Unreadable : null;

        var name = Path.GetFileName(host.DefaultsDir);
        var dirStatus = Native.StatIn(config, name, out var dirMissing);
        if (dirStatus is not { } found)
            return dirMissing ? null : SourceProblem.Unreadable;
        if (found.IsSymlink)
            return SourceProblem.UnsafeLink;
        using var defaults = Native.OpenDirectoryIn(config, name);
        if (defaults is null || Native.StatOpenFile(defaults) is not { } opened || !HomeTree.IsSame(opened, found))
            return SourceProblem.Unreadable;

        var fileStatus = Native.StatIn(defaults, HomeDefaults.GitConfigName, out var fileMissing);
        if (fileStatus is not { } file)
            return fileMissing ? null : SourceProblem.Unreadable;
        if (file.IsSymlink)
            return SourceProblem.UnsafeLink;
        if (!file.IsRegularFile)
            return SourceProblem.Unreadable;
        using var source = Native.OpenProtectedIn(defaults, HomeDefaults.GitConfigName, write: false);
        if (source is null || Native.StatOpenFile(source) is not { } now || !HomeTree.IsSame(now, file))
            return SourceProblem.ChangedDuringCopy;
        var bytes = HomeFiles.ReadBounded(source, MaxGitConfigBytes);
        if (bytes.Length > MaxGitConfigBytes)
            return SourceProblem.StagingLimit;
        WriteNew(destination, HomeDefaults.GitConfigName, bytes, HomeFiles.IsExecutable(now));
        return null;
    }

    /// <summary>Writes a new file at <paramref name="relative"/> in <paramref name="destination"/>, with any missing
    /// directories on the way, all private to the user.</summary>
    private static void WriteNew(string destination, string relative, byte[] bytes, bool executable)
    {
        var path = Path.Combine(destination, relative);
        Directory.CreateDirectory(Paths.GetParent(path), PrivateDirectory);
        using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = executable ? PrivateFile | UnixFileMode.UserExecute : PrivateFile,
        });
        file.Write(bytes);
    }
}

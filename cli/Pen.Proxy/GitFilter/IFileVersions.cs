namespace Pen.Proxy.GitFilter;

/// <summary>
/// Takes the versions of a git dir's files that the server checked whole as it put them in place, to serve their
/// bytes by the IDs they were given.
/// </summary>
/// <remarks>
/// A checked rename onto a git dir's index gives the index's path a new ID for the new version
/// (<see cref="NodeIds.TryNewVersion"/>) and hands the bytes it checked here, with the gate and the stripes of the
/// rename's paths held. So an implementation must not take the export's gate or stripes, and must not keep the
/// caller waiting.
/// </remarks>
internal interface IFileVersions
{
    /// <summary>Takes a new version of a file.</summary>
    /// <param name="version">The version, whose bytes are no one else's now.</param>
    /// <returns>
    /// Whether it serves the version that was replaced, and will forget that ID with
    /// <see cref="NodeIds.ForgetVersion"/> once nothing reads it; if not, the server forgets it now.
    /// </returns>
    public bool Add(FileVersion version);
}

/// <summary>A version of a file the server checked as it put it in place.</summary>
/// <param name="Path">The file's path relative to the export root, with '/' between names.</param>
/// <param name="Id">The ID the file's path has for this version.</param>
/// <param name="ReplacedId">
/// The ID of the version it replaced, now known as superseded, or null if the path had no file before.
/// </param>
/// <param name="Content">The bytes checked, which are what the file holds.</param>
internal sealed record FileVersion(string Path, ulong Id, ulong? ReplacedId, byte[] Content);

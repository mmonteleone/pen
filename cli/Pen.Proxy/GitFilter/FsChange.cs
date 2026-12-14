namespace Pen.Proxy.GitFilter;

/// <summary>How a change to an export ended.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Attributes">
/// When the status is <see cref="FsStatus.Ok"/>: the changed or new entry's attributes after the change, or a removed
/// entry's as they were. Empty otherwise.
/// </param>
/// <param name="Refusal">
/// Why the rules refused the change, when the status is <see cref="FsStatus.Refused"/> and the refusal is worth
/// reporting, or <see cref="FsStatus.Exists"/> for a rename onto an object the rules keep (see
/// <see cref="ExportFileSystem.RenameAsync"/>); null for one Git meets routinely, and for any other status.
/// </param>
internal readonly record struct FsChange(FsStatus Status, FsAttributes Attributes, FsRefusal? Refusal = null);

using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>What pins a pinned export's root (a nested clone's <c>.git</c>) to the directory pen-mount mounted the
/// filter over: its device and inode, and its birth time where the file system records one.</summary>
/// <remarks>
/// <para>
/// ext4 gives a directory made right after another is removed the removed one's inode, so the birth time is what
/// tells the agent's <c>.git</c>, made where the host removed a clone, from the clone's.
/// </para>
/// <para>
/// Where the file system records none, the device and inode alone pin it, which holds only where the file system never
/// gives a new directory a removed one's inode number: Docker in a VM sharing a macOS file system (OrbStack's file
/// sharing records no birth time). pen allows that only there
/// (<see cref="Configuration.GitFilterOptions.RequireBirthTime"/>); anywhere else
/// <see cref="GitFilterHandoff.ReadPins"/> refuses a pin with no birth time.
/// </para>
/// </remarks>
/// <param name="File">The root's device and inode.</param>
/// <param name="BirthTime">When it was made, UTC, or null where its file system doesn't say.</param>
internal readonly record struct RootPin(FileId File, DateTime? BirthTime)
{
    /// <summary>Tells whether <paramref name="stat"/> is of the pinned directory.</summary>
    public bool Matches(FileStat stat) => stat.File == File && (BirthTime is null || stat.BirthTime == BirthTime);
}

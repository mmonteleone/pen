namespace Pen.Homes;

/// <summary>Which directory a repo's sandbox home is, so a manifest or pending record is only ever applied to the
/// home it was written for.</summary>
/// <param name="Device">The device it's on, when it was written.</param>
/// <param name="Inode">Its inode number.</param>
/// <param name="BirthTime">When it was created, in nanoseconds since the Unix epoch, or null where the file system
/// doesn't say.</param>
internal sealed record HomeIdentity(ulong Device, ulong Inode, long? BirthTime)
{
    /// <summary>Tells whether <paramref name="current"/>, the home as it is now, is the directory this names.</summary>
    /// <remarks>
    /// The device isn't compared: a record outlives reboots, and btrfs, device-mapper and NVMe can number a file
    /// system's device anew at each boot. The inode is, and the birth time where both have one, which tells a home
    /// made again where one was removed under a reused inode number. Where there's no birth time, a home made again
    /// under the same inode number can't be told; one under another is still refused, since a record applied to the
    /// wrong home would take each file it follows that's missing there as one the home deleted.
    /// </remarks>
    public bool Names(HomeIdentity current) =>
        Inode == current.Inode
        && (BirthTime is null || current.BirthTime is null || BirthTime == current.BirthTime);
}

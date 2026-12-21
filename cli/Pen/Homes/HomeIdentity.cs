namespace Pen.Homes;

/// <summary>Which directory a repo's sandbox home is, so a manifest or pending record is only ever applied to the
/// home it was written for.</summary>
/// <param name="Device">The device it's on.</param>
/// <param name="Inode">Its inode number on that device.</param>
/// <param name="BirthTime">When it was created, in nanoseconds since the Unix epoch, or null where the file system
/// doesn't say.</param>
internal sealed record HomeIdentity(ulong Device, ulong Inode, long? BirthTime);

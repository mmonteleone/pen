namespace Pen.Shared.Control;

/// <summary>Which mount protects a path in the agent's mount namespace, as pen-proxy found it on top there.</summary>
/// <param name="UniqueId">The mount's ID that's never reused while the machine runs (Linux 6.8's
/// <c>STATX_MNT_ID_UNIQUE</c>), or null where the kernel gives none.</param>
/// <param name="Id">The mount's ID as the mount table lists it, which Linux gives the next mount made once this one
/// is gone.</param>
/// <param name="Device">The device of the file or directory at the mount's root, major:minor.</param>
/// <param name="Inode">Its inode.</param>
/// <param name="Birth">Its birth time, "seconds.nanoseconds", or null where its file system records none.</param>
internal sealed record ProtectMountIdentity(ulong? UniqueId, long Id, string Device, ulong Inode, string? Birth)
{
    /// <summary>Tells whether <paramref name="now"/>, the mount found at the path later, is this one.</summary>
    /// <returns>True where it is; false where it's another mount, or another file under one; null where that can't
    /// be told: the same file under a mount with the same ID, with no unique ID to tell a mount made again in its
    /// place, which Linux gives the freed ID.</returns>
    public bool? IsSameAs(ProtectMountIdentity now)
    {
        if (Device != now.Device || Inode != now.Inode
            || (Birth is not null && now.Birth is not null && Birth != now.Birth))
        {
            return false;
        }
        if (UniqueId is { } unique && now.UniqueId is { } nowUnique)
            return unique == nowUnique;
        return Id == now.Id ? null : false;
    }
}

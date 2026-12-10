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
/// Where the file system records none, the device and inode alone pin it, which assumes the file system doesn't give a
/// new directory a removed one's inode number. OrbStack's file sharing, which records no birth time, doesn't. On a
/// native Linux host, the CLI refuses a clone on a file system without birth times, since it pins each clone by its
/// birth time too. Docker in a VM sharing a host file system that does reuse inode numbers, and reports no birth time,
/// would let a <c>.git</c> made in a removed clone's place pass as the clone here; the session-end check on the host,
/// which compares birth times, still moves it aside before Pen runs host Git.
/// </para>
/// </remarks>
/// <param name="File">The root's device and inode.</param>
/// <param name="BirthTime">When it was made, UTC, or null where its file system doesn't say.</param>
internal readonly record struct RootPin(FileId File, DateTime? BirthTime)
{
    /// <summary>Tells whether <paramref name="stat"/> is of the pinned directory.</summary>
    public bool Matches(FileStat stat) => stat.File == File && (BirthTime is null || stat.BirthTime == BirthTime);
}

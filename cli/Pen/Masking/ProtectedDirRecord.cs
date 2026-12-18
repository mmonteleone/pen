using Pen.Platform;

namespace Pen.Masking;

/// <summary>A directory protect names, as a session found it at its start (a placeholder it made included), for its
/// end to tell whether it's still that directory.</summary>
/// <param name="RelativePath">Its path in the project, /-separated, without a trailing '/'. Pass it through
/// <see cref="Out.Field"/> before printing it.</param>
/// <param name="Device">Its device.</param>
/// <param name="Inode">Its inode number on that device.</param>
/// <param name="BirthTime">Its birth time, in nanoseconds since the Unix epoch, or null where the file system gives
/// none.</param>
internal sealed record ProtectedDirRecord(string RelativePath, ulong Device, ulong Inode, long? BirthTime);

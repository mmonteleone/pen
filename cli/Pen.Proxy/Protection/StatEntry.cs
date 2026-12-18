using Pen.Proxy.Platform;

namespace Pen.Proxy.Protection;

/// <summary>Stats what's at <paramref name="path"/> in pen-proxy's container, without following a symlink there, as
/// <see cref="Native.TryStatEntry"/> does.</summary>
/// <returns>False where nothing is there or it can't be stat'ed.</returns>
internal delegate bool StatEntry(string path, out EntryStat entry);

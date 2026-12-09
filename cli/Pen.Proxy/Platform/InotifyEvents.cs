using System.Runtime.InteropServices;

namespace Pen.Proxy.Platform;

/// <summary>Reads the events an inotify instance's <c>read</c> returns: each a <c>struct inotify_event</c> (the watch,
/// the mask, the cookie and the name's padded length, in the host's byte order) and the name, padded with NULs.
/// </summary>
internal static class InotifyEvents
{
    /// <summary>The size of <c>struct inotify_event</c> before its name.</summary>
    public const int HeaderBytes = 16;

    /// <summary>Reads the first event in <paramref name="events"/>, moving past it.</summary>
    /// <param name="events">What's left of what <c>read</c> returned.</param>
    /// <param name="watch">The watch it's about, or -1 for <see cref="InotifyMask.QueueOverflow"/>.</param>
    /// <param name="mask">What happened.</param>
    /// <param name="name">The entry's name in the watched directory, without its NULs; empty for an event about the
    /// directory itself.</param>
    /// <returns>False when no whole event is left.</returns>
    public static bool TryReadNext(
        ref ReadOnlySpan<byte> events, out int watch, out InotifyMask mask, out ReadOnlySpan<byte> name)
    {
        watch = 0;
        mask = InotifyMask.None;
        name = default;
        if (events.Length < HeaderBytes)
            return false;
        var length = MemoryMarshal.Read<uint>(events[12..]);
        if (length > (uint)(events.Length - HeaderBytes))
            return false;
        watch = MemoryMarshal.Read<int>(events);
        mask = (InotifyMask)MemoryMarshal.Read<uint>(events[4..]);
        name = events.Slice(HeaderBytes, (int)length);
        var end = name.IndexOf((byte)0);
        if (end >= 0)
            name = name[..end];
        events = events[(HeaderBytes + (int)length)..];
        return true;
    }
}

namespace Pen.Sessions;

/// <summary>How a proxy's container ended between two of its runs, by Docker's events.</summary>
/// <param name="Statuses">The statuses it exited with, in order.</param>
/// <param name="OutOfMemory">Whether the kernel killed a process in it for reaching its memory limit.</param>
internal sealed record ProxyExits(IReadOnlyList<int> Statuses, bool OutOfMemory);

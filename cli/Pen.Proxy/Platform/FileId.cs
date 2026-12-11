namespace Pen.Proxy.Platform;

/// <summary>Names one file on the machine: its device and inode numbers.</summary>
/// <param name="Device">st_dev.</param>
/// <param name="Inode">st_ino.</param>
internal readonly record struct FileId(ulong Device, ulong Inode);

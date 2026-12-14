using System.Runtime.InteropServices;

namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>
/// The FUSE request and reply layouts pen-proxy reads and writes, as linux/fuse.h defines them for protocol 7.31.
/// </summary>
/// <remarks>
/// Each struct is blittable, with the kernel's field order and sizes, and is read from and written to the device's
/// bytes with <see cref="MemoryMarshal"/> in the machine's own byte order, which is the kernel's. A request is an
/// <see cref="InHeader"/>, then the opcode's fixed part, then any names (each ending in NUL) or data. A reply is an
/// <see cref="OutHeader"/>, then its body, or the header alone with a negative errno.
/// </remarks>
internal static class FuseLayout
{
    /// <summary>The protocol's major version.</summary>
    public const uint KernelMajor = 7;

    /// <summary>The newest minor version pen-proxy speaks: what it replies with when the kernel offers more.</summary>
    public const uint MaxMinor = 31;

    /// <summary>
    /// The oldest minor version pen-proxy speaks: from it on the kernel takes the 64-byte <see cref="InitOut"/>.
    /// </summary>
    public const uint MinMinor = 23;

    /// <summary>Where a <see cref="Dirent"/>'s name starts.</summary>
    public const int DirentNameOffset = 24;

    /// <summary>The <see cref="GetAttrIn.Flags"/> bit saying <see cref="GetAttrIn.Fh"/> is an open file's.</summary>
    public const uint GetAttrFh = 1;

    /// <summary>Gets the room a <see cref="Dirent"/> with a name of a length takes: rounded up to 8 bytes.</summary>
    /// <param name="nameLength">The name's length in bytes.</param>
    public static int DirentSize(int nameLength) => (DirentNameOffset + nameLength + 7) & ~7;

    /// <summary>fuse_in_header: what every request starts with.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct InHeader
    {
        public uint Length;
        public uint Opcode;
        public ulong Unique;
        public ulong NodeId;
        public uint Uid;
        public uint Gid;
        public uint Pid;
        public uint Padding;
    }

    /// <summary>fuse_out_header: what every reply starts with.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OutHeader
    {
        public uint Length;
        public int Error;
        public ulong Unique;
    }

    /// <summary>fuse_init_in, as far as protocol 7.31 has it; a newer kernel sends more, which is ignored.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct InitIn
    {
        public uint Major;
        public uint Minor;
        public uint MaxReadahead;
        public uint Flags;
    }

    /// <summary>fuse_init_out: 64 bytes, its last 32 unused.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    public struct InitOut
    {
        public uint Major;
        public uint Minor;
        public uint MaxReadahead;
        public uint Flags;
        public ushort MaxBackground;
        public ushort CongestionThreshold;
        public uint MaxWrite;
        public uint TimeGran;
        public ushort MaxPages;
        public ushort MapAlignment;
    }

    /// <summary>fuse_attr: a file's attributes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Attr
    {
        public ulong Ino;
        public ulong Size;
        public ulong Blocks;
        public ulong ATime;
        public ulong MTime;
        public ulong CTime;
        public uint ATimeNsec;
        public uint MTimeNsec;
        public uint CTimeNsec;
        public uint Mode;
        public uint NLink;
        public uint Uid;
        public uint Gid;
        public uint RDev;
        public uint BlkSize;
        public uint Padding;
    }

    /// <summary>fuse_entry_out: a name's node, and how long the name and attributes may be cached.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EntryOut
    {
        public ulong NodeId;
        public ulong Generation;
        public ulong EntryValid;
        public ulong AttrValid;
        public uint EntryValidNsec;
        public uint AttrValidNsec;
        public Attr Attr;
    }

    /// <summary>fuse_attr_out: attributes, and how long they may be cached.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct AttrOut
    {
        public ulong AttrValid;
        public uint AttrValidNsec;
        public uint Dummy;
        public Attr Attr;
    }

    /// <summary>fuse_forget_in: FORGET's references given back.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ForgetIn
    {
        public ulong NLookup;
    }

    /// <summary>fuse_batch_forget_in: how many <see cref="ForgetOne"/> follow.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BatchForgetIn
    {
        public uint Count;
        public uint Dummy;
    }

    /// <summary>fuse_forget_one: one node's references given back in a BATCH_FORGET.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ForgetOne
    {
        public ulong NodeId;
        public ulong NLookup;
    }

    /// <summary>fuse_getattr_in.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GetAttrIn
    {
        public uint Flags;
        public uint Dummy;
        public ulong Fh;
    }

    /// <summary>fuse_setattr_in: which attributes to set (<see cref="Valid"/>) and their values.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SetAttrIn
    {
        public uint Valid;
        public uint Padding;
        public ulong Fh;
        public ulong Size;
        public ulong LockOwner;
        public ulong ATime;
        public ulong MTime;
        public ulong CTime;
        public uint ATimeNsec;
        public uint MTimeNsec;
        public uint CTimeNsec;
        public uint Mode;
        public uint Unused4;
        public uint Uid;
        public uint Gid;
        public uint Unused5;
    }

    /// <summary>fuse_mknod_in, followed by the name.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MknodIn
    {
        public uint Mode;
        public uint RDev;
        public uint Umask;
        public uint Padding;
    }

    /// <summary>fuse_mkdir_in, followed by the name.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MkdirIn
    {
        public uint Mode;
        public uint Umask;
    }

    /// <summary>fuse_rename_in, followed by the old and new names.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RenameIn
    {
        public ulong NewDir;
    }

    /// <summary>fuse_rename2_in, followed by the old and new names.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Rename2In
    {
        public ulong NewDir;
        public uint Flags;
        public uint Padding;
    }

    /// <summary>fuse_link_in, followed by the new name.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LinkIn
    {
        public ulong OldNodeId;
    }

    /// <summary>fuse_open_in.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OpenIn
    {
        public uint Flags;
        public uint Unused;
    }

    /// <summary>fuse_create_in, followed by the name.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CreateIn
    {
        public uint Flags;
        public uint Mode;
        public uint Umask;
        public uint Padding;
    }

    /// <summary>fuse_open_out.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OpenOut
    {
        public ulong Fh;
        public uint OpenFlags;
        public uint Padding;
    }

    /// <summary>fuse_fsync_in, for FSYNC and FSYNCDIR.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FsyncIn
    {
        public ulong Fh;
        public uint FsyncFlags;
        public uint Padding;
    }

    /// <summary>fuse_release_in.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ReleaseIn
    {
        public ulong Fh;
        public uint Flags;
        public uint ReleaseFlags;
        public ulong LockOwner;
    }

    /// <summary>fuse_read_in, for READ and READDIR.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ReadIn
    {
        public ulong Fh;
        public ulong Offset;
        public uint Size;
        public uint ReadFlags;
        public ulong LockOwner;
        public uint Flags;
        public uint Padding;
    }

    /// <summary>fuse_write_in, followed by the data.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WriteIn
    {
        public ulong Fh;
        public ulong Offset;
        public uint Size;
        public uint WriteFlags;
        public ulong LockOwner;
        public uint Flags;
        public uint Padding;
    }

    /// <summary>fuse_write_out.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WriteOut
    {
        public uint Size;
        public uint Padding;
    }

    /// <summary>fuse_kstatfs, which is STATFS's whole reply (fuse_statfs_out).</summary>
    [StructLayout(LayoutKind.Sequential, Size = 80)]
    public struct StatfsOut
    {
        public ulong Blocks;
        public ulong BFree;
        public ulong BAvail;
        public ulong Files;
        public ulong FFree;
        public uint BSize;
        public uint NameLen;
        public uint FrSize;
    }

    /// <summary>fuse_access_in.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct AccessIn
    {
        public uint Mask;
        public uint Padding;
    }

    /// <summary>fuse_dirent, without its name, which follows and is padded to 8 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Dirent
    {
        public ulong Ino;
        public ulong Off;
        public uint NameLen;
        public uint Type;
    }
}

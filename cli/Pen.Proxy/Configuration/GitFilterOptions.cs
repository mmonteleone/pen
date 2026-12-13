using System.ComponentModel.DataAnnotations;

namespace Pen.Proxy.Configuration;

/// <summary>What the git filter serves, and the limits it holds each export's caches to.</summary>
/// <remarks><c>ProxyOptionsLoader</c> checks what an attribute can't: the exports and each time span.</remarks>
internal sealed class GitFilterOptions
{
    /// <summary>The longest <see cref="KeptDescriptorIdleTimeout"/>, <see cref="RacyListingWindow"/>,
    /// <see cref="UntrustedListingLifetime"/> and <see cref="ExportCheckInterval"/> allowed.</summary>
    public static readonly TimeSpan MaxTimeSpan = TimeSpan.FromMinutes(1);

    /// <summary>The shortest <see cref="KeptDescriptorIdleTimeout"/> allowed.</summary>
    /// <remarks>
    /// The sweeper runs every half timeout on a timer of whole milliseconds, so a timeout far shorter would round its
    /// period to zero, which runs it once and never again. A kept descriptor serves the writes Git makes to a file it
    /// just created, which come in a burst, so a second loses nothing.
    /// </remarks>
    public static readonly TimeSpan MinKeptDescriptorIdleTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The shortest <see cref="RacyListingWindow"/> allowed.</summary>
    /// <remarks>
    /// Some file systems keep times to the second (ext3, HFS+ and many network and VM shares), so a listing made in
    /// the same second as a change can have the change's time and miss it. A shorter window would keep such a listing.
    /// </remarks>
    public static readonly TimeSpan MinRacyListingWindow = TimeSpan.FromSeconds(1);

    /// <summary>The shortest <see cref="ExportCheckInterval"/> allowed.</summary>
    public static readonly TimeSpan MinExportCheckInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest <see cref="SnapshotPatience"/> allowed.</summary>
    /// <remarks>Each lookup that waits for a whole version may wait this long.</remarks>
    public static readonly TimeSpan MaxSnapshotPatience = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the directories the git filter serves, each over a FUSE connection start.sh mounted:
    /// at least one when the git filter runs, with no root given twice.</summary>
    public IReadOnlyList<GitFilterExport> Exports { get; set; } = [];

    /// <summary>Gets or sets whether each pinned export's root must have a birth time, which pins it with its device
    /// and inode: true where the file system may give a directory made right after another is removed the removed
    /// one's inode (ext4 does at once), so that a <c>.git</c> made in a removed clone's place could pass for it.
    /// </summary>
    /// <remarks>pen sets it false only where Docker runs in a VM over a macOS file system, which never reuses an
    /// inode number, and whose file sharing records no birth time (OrbStack's).</remarks>
    public bool RequireBirthTime { get; set; } = true;

    /// <summary>Gets or sets how many write descriptors an export keeps open for files the server created; past it,
    /// a new file's descriptor isn't kept.</summary>
    [Range(1, 65536)]
    public int MaxKeptDescriptors { get; set; } = 512;

    /// <summary>Gets or sets how long a kept write descriptor may go unused before it's closed.</summary>
    /// <remarks>From <see cref="MinKeptDescriptorIdleTimeout"/> to <see cref="MaxTimeSpan"/>, which
    /// <c>ProxyOptionsLoader</c> checks.</remarks>
    public TimeSpan KeptDescriptorIdleTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets the largest index, in bytes, a rename may put in place of a git dir's index: every
    /// new index is read whole to be checked. Snapshots read an index or packed-refs up to this size.</summary>
    /// <remarks>Git's index takes about 100 bytes a file, so the default fits a working tree of over two million
    /// files.</remarks>
    [Range(1 << 20, 1 << 30)]
    public int MaxIndexSize { get; set; } = 1 << 28;

    /// <summary>Gets or sets how many directories' names an export keeps listed; past it, the cache starts over.
    /// </summary>
    [Range(1, 1_000_000)]
    public int MaxCachedDirectories { get; set; } = 4096;

    /// <summary>Gets or sets how far a directory's modification time must be behind the moment it was listed for
    /// the listing to be kept: at least the coarsest step a file system takes its times in, plus any difference
    /// between pen-proxy's clock and the one that stamps the times. A snapshot's stat stands for its content only once
    /// the file's change time was this far behind the read, by the same rule. Where stats can't be trusted, as on a
    /// VM's file sharing, a listing is kept for <see cref="UntrustedListingLifetime"/> instead, and no stat stands for
    /// a snapshot's content.</summary>
    /// <remarks>From <see cref="MinRacyListingWindow"/> to <see cref="MaxTimeSpan"/>, which
    /// <c>ProxyOptionsLoader</c> checks.</remarks>
    public TimeSpan RacyListingWindow { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets or sets how long a directory's listing is kept for lookups where the file system's stats can't be
    /// trusted to show the host's changes (a VM's file sharing, whose directory times can stay as first read while the
    /// host adds entries). A lookup of a name the kept listing lacks still looks at the disk, and a directory listed
    /// from its start is listed afresh, so this bounds only how long a name the host removed or respelled can still be
    /// found as the listing had it.</summary>
    /// <remarks>From zero, which keeps no listing, to <see cref="MaxTimeSpan"/>, which <c>ProxyOptionsLoader</c>
    /// checks.</remarks>
    public TimeSpan UntrustedListingLifetime { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets how long a lookup of a file Git replaces by rename keeps reading it while it's missing
    /// or doesn't look whole, before going on with what it finds: a VM's file sharing can show a file the host
    /// replaced missing, empty or cut short for about a tenth of a second.</summary>
    /// <remarks>From zero to <see cref="MaxSnapshotPatience"/>, which <c>ProxyOptionsLoader</c> checks.</remarks>
    public TimeSpan SnapshotPatience { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>Gets or sets how many superseded versions of one file an export keeps serving to those still
    /// reading them; past it, the oldest goes.</summary>
    [Range(1, 64)]
    public int MaxSupersededVersions { get; set; } = 4;

    /// <summary>Gets or sets the most bytes of snapshots every export together holds, current and superseded versions
    /// (each with a small fixed amount for its bookkeeping) and the reads under way; a version that doesn't fit is
    /// served from its path.</summary>
    /// <remarks>The default, 64 MiB, keeps the heap's most within .NET's cap of 75% of the proxy container's 1 GiB
    /// memory limit (768 MiB) with room to spare: the buffers (<see cref="MaxBufferPairs"/>: 64 MiB, or 96 MiB on a
    /// kernel with 64 KiB pages), the snapshots, a rename's check of two indexes of <see cref="MaxIndexSize"/>
    /// (512 MiB) and what serving takes besides (about 40 MiB) come to about 680 to 710 MiB. An index larger than it,
    /// of over about half a million files, is served from its path.</remarks>
    [Range(1 << 20, int.MaxValue)]
    public int MaxSnapshotBytes { get; set; } = 1 << 26;

    /// <summary>Gets or sets how many FUSE requests an export serves at once; the kernel queues the rest.</summary>
    /// <remarks>Each request is served in a pair of buffers from the pool every export shares
    /// (<see cref="MaxBufferPairs"/>), held only while it's answered.</remarks>
    [Range(1, 256)]
    public int MaxConcurrentRequests { get; set; } = 16;

    /// <summary>Gets or sets how many FUSE requests every export together holds buffers for at once; a request
    /// read while all are out waits for a pair, in the kernel's queue.</summary>
    /// <remarks>A pair is allocated when first needed and kept: one buffer for a request, a mebibyte (the largest
    /// write) and a page, and one for a reply, as large as the largest read the kernel can ask for (a mebibyte, or two
    /// on a kernel with 64 KiB pages that can't be told the largest). So the default holds up to about 64 MiB, or 96
    /// MiB with 64 KiB pages.</remarks>
    [Range(1, 1024)]
    public int MaxBufferPairs { get; set; } = 32;

    /// <summary>Gets or sets how often the git filter looks at its exports: at the mount on top at each mounted
    /// export's root in its target's mount namespace, and at the root of each export start.sh didn't mount (no
    /// directory was there). Once a mount on top isn't the filter's own, or an unmounted root is a directory again,
    /// pen-proxy fails, so Docker restarts it and start.sh mounts the filter there.</summary>
    /// <remarks>From <see cref="MinExportCheckInterval"/> to <see cref="MaxTimeSpan"/>, which
    /// <c>ProxyOptionsLoader</c> checks.</remarks>
    public TimeSpan ExportCheckInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets how many files an export's FUSE connection keeps open; past it, an open or create fails
    /// with ENFILE.</summary>
    /// <remarks>Each file open only to read holds a host descriptor until it's closed, so every export's
    /// <see cref="MaxOpenFiles"/> and <see cref="MaxKeptDescriptors"/> together must fit under the process's
    /// descriptor limit, which pen-proxy raises to its hard limit at start and checks them against
    /// (<c>DescriptorBudget</c>).</remarks>
    [Range(1, 65536)]
    public int MaxOpenFiles { get; set; } = 4096;
}

using System.ComponentModel.DataAnnotations;

namespace Pen.Proxy.Configuration;

/// <summary>Limits the git filter holds each export's caches to.</summary>
/// <remarks><c>ProxyOptionsLoader</c> checks what an attribute can't: each time span.</remarks>
internal sealed class GitFilterOptions
{
    /// <summary>The longest <see cref="KeptDescriptorIdleTimeout"/> and <see cref="RacyListingWindow"/> allowed.
    /// </summary>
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

    /// <summary>Gets or sets how many write descriptors an export keeps open for files the server created; past it,
    /// a new file's descriptor isn't kept.</summary>
    [Range(1, 65536)]
    public int MaxKeptDescriptors { get; set; } = 512;

    /// <summary>Gets or sets how long a kept write descriptor may go unused before it's closed.</summary>
    /// <remarks>From <see cref="MinKeptDescriptorIdleTimeout"/> to <see cref="MaxTimeSpan"/>, which
    /// <c>ProxyOptionsLoader</c> checks.</remarks>
    public TimeSpan KeptDescriptorIdleTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets the largest index, in bytes, a rename may put in place of a git dir's index: every
    /// new index is read whole to be checked.</summary>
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
    /// between pen-proxy's clock and the one that stamps the times (a VM's file sharing).</summary>
    /// <remarks>From <see cref="MinRacyListingWindow"/> to <see cref="MaxTimeSpan"/>, which
    /// <c>ProxyOptionsLoader</c> checks.</remarks>
    public TimeSpan RacyListingWindow { get; set; } = TimeSpan.FromSeconds(2);
}

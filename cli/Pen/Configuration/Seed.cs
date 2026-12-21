using Pen.Platform;

namespace Pen.Configuration;

/// <summary>Creates the home seed, ~/.config/pen/home/: sandbox-wide agent config laid out like $HOME.</summary>
/// <remarks>
/// It's the highest of a sandbox home's layers. A session that starts while its repo's home is idle stages a private
/// copy of it (<see cref="SeedStaging"/>) and refreshes the home from the host (<see cref="Homes.HomeRefresher"/>):
/// a file that still matches what Pen last installed follows the seed, and one the sandbox changed or deleted stays
/// as the sandbox left it. A new seed is empty: what Pen supplies itself is in <see cref="HomeDefaults"/>, and
/// anything the user puts in the seed takes precedence over it and over the files [home].inherit selects.
/// </remarks>
internal static class Seed
{
    /// <summary>Creates the seed, empty, when it's missing.</summary>
    /// <returns>Whether it created the seed; an existing one, or a symlink there, is never changed.</returns>
    public static bool EnsureExists(HostEnv host)
    {
        var seed = host.SeedDir;
        if (PathChecks.ExistsOrIsLink(seed))
            return false;
        Directory.CreateDirectory(seed);
        return true;
    }
}

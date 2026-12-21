using Pen.Platform;

namespace Pen.Configuration;

/// <summary>Creates the home seed, ~/.config/pen/home/: sandbox-wide agent config laid out like $HOME.</summary>
/// <remarks>
/// Each session stages a copy of it in its own dir (<see cref="SeedStaging"/>), mounted read-only at /etc/pen/seed
/// and copied into the project's home by sync-seed.sh. Seed files replace their copies there at each start (only
/// mcpServers, for .claude.json); everything else in the home is the agent's. A new seed is empty: what Pen supplies
/// itself is in <see cref="HomeDefaults"/>, and anything the user puts in the seed takes precedence over it.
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

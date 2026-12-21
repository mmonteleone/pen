using Pen.Platform;

namespace Pen.Configuration;

/// <summary>Creates the user's ~/.config/pen/ on first run, from the embedded templates.</summary>
internal static class UserConfigInitializer
{
    /// <summary>
    /// Creates ~/.config/pen/ and, each only when missing, its config.toml (600) from the template, the home seed
    /// (see <see cref="Seed"/>) and the defaults dir (see <see cref="HomeDefaults"/>), and says so in one line.
    /// </summary>
    /// <remarks>
    /// <paramref name="identity"/> gives the git user.name and user.email for the defaults' .gitconfig and is called
    /// only when the defaults dir is created; Pen passes <see cref="GitIdentity.ReadFromHost"/>. Never rewrites an
    /// existing file, and adds no config.toml next to a legacy config (<see cref="ConfigLoader"/> reports that). The
    /// defaults dir is created quietly, beside a seed an older Pen created too, and only warned of where it can't be.
    /// </remarks>
    public static void EnsureExists(HostEnv host, Func<GitIdentity> identity)
    {
        var createdDir = EnsureConfigDir(host);
        var createdConfig = EnsureUserConfigFile(host);
        var createdSeed = Seed.EnsureExists(host);
        EnsureDefaults(host, identity);
        ReportCreated(host, createdDir, createdConfig, createdSeed);
    }

    /// <summary>Creates the defaults dir if it can, or warns: it's optional, and sandbox homes go without its Git
    /// identity while it's missing, so a config dir Pen can't write (one a dotfiles manager keeps read-only, say)
    /// doesn't stop the command.</summary>
    private static void EnsureDefaults(HostEnv host, Func<GitIdentity> identity)
    {
        try
        {
            HomeDefaults.EnsureExists(host, identity);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var defaults = Out.Field(host.Display(host.DefaultsDir));
            Out.Warning(
                $"couldn't create {defaults}/, so sandbox homes get no default Git identity",
                [Out.Describe(exception)],
                $"make {Out.Field(host.Display(host.ConfigDir))}/ writable, or add {defaults}/" +
                $"{HomeDefaults.GitConfigName} yourself");
        }
    }

    private static bool EnsureConfigDir(HostEnv host)
    {
        if (Directory.Exists(host.ConfigDir))
            return false;
        Directory.CreateDirectory(host.ConfigDir,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return true;
    }

    private static bool EnsureUserConfigFile(HostEnv host)
    {
        var legacy = Path.Combine(host.ConfigDir, ConfigLoader.LegacyName);
        if (File.Exists(host.UserConfigPath) || File.Exists(legacy))
            return false;
        CreateFromTemplate(host.UserConfigPath, "templates/" + ConfigLoader.FileName,
            UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return true;
    }

    /// <summary>Says what was created: only the outermost of the dir, config.toml and seed.</summary>
    private static void ReportCreated(HostEnv host, bool createdDir, bool createdConfig, bool createdSeed)
    {
        if (createdDir)
        {
            Out.WriteLine($"created {host.Display(host.ConfigDir)}/: add " +
                $"GitHub tokens to {host.Display(host.UserConfigPath)}");
        }
        else if (createdConfig)
        {
            Out.WriteLine($"created {host.Display(host.UserConfigPath)}: add GitHub tokens there");
        }
        else if (createdSeed)
        {
            Out.WriteLine($"created {host.Display(host.SeedDir)}/, the home seed: " +
                "sandbox-wide agent config, copied into every project's sandbox home");
        }
    }

    private static void CreateFromTemplate(string path, string template, UnixFileMode mode)
    {
        try
        {
            using var file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = mode,
            });
            using var source = Embedded.Open(template);
            source.CopyTo(file);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another Pen created it first.
        }
    }
}

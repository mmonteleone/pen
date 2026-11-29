using Pen.GitProtection;
using Pen.Platform;
using Pen.Projects;

namespace Pen.Commands;

/// <summary>Runs pen home: prints the project's sandbox home on the host, and warns of Git repos in it.</summary>
/// <remarks>
/// It only reads: it never creates the home or the runtime dir, takes no lock and runs no Git, so it works while
/// sessions run there and whatever state the user or project config is in. Sessions may be writing in the home, so
/// the repo scan (<see cref="HomeRepoScan"/>) is a tripwire, as it is at session end.
/// </remarks>
internal sealed class HomeCommand(HostEnv host, Project project)
{
    /// <summary>Writes the home's path to stdout, then any note or warning about it to stderr.</summary>
    /// <returns>0, also when the home doesn't exist yet or the scan finds something.</returns>
    public int Run()
    {
        var home = host.GetSandboxHomeDir(project.Key);
        // Pen's own path, as it is for scripts: of what the project contributes, only the key is in it, and that's
        // [a-z0-9_-].
        Out.WriteStdout(home + "\n");
        var shown = Out.Field(host.Display(home));
        var status = Native.Stat(home, follow: false, out var missing);
        if (missing)
        {
            Out.WriteLine($"{shown} doesn't exist yet: a session here creates it");
            return 0;
        }
        if (status is null)
        {
            Out.WriteLine($"{shown} couldn't be checked, so nothing was checked in it");
            return 0;
        }
        if (status.Value.IsSymlink)
        {
            Out.WriteLine($"{shown} is a symlink, so nothing was checked: remove the link, and the next session " +
                "creates an empty home");
            return 0;
        }
        if (!status.Value.IsDirectory)
        {
            Out.WriteLine($"{shown} isn't a directory, so nothing was checked: move it aside, and the next " +
                "session creates an empty home");
            return 0;
        }
        WarnOfRepos(home);
        return 0;
    }

    /// <summary>Writes the warning about what the repo scan finds in <paramref name="home"/>, if anything.</summary>
    /// <remarks>A scan that fails only warns: the path is printed already, and the scan is only a tripwire.</remarks>
    private static void WarnOfRepos(string home)
    {
        IReadOnlyList<string> lines;
        try
        {
            lines = HomeRepoScan.FormatWarning(home, HomeRepoScan.Scan(home));
        }
        catch (Exception error)
        {
            lines = [$"pen: the sandbox home's repo check couldn't finish: {Out.Describe(error)}"];
        }
        foreach (var line in lines)
            Out.WriteRaw(line);
    }
}

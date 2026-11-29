using Pen.Platform;

namespace Pen.IntegrationTests.Harness;

/// <summary>A throwaway project under the real HOME, with its key, runtime dirs and full cleanup.</summary>
/// <remarks>
/// It's under the real HOME so that checks of what the sandbox sees under the host's home root mean something.
/// Cleanup removes the state of the resolved key and every key pen made for its path, under the real HOME and
/// each throwaway HOME it was told about: containers, networks, volumes, images and runtime dirs (with their sandbox
/// homes).
/// </remarks>
internal sealed class IntegrationProject : IDisposable
{
    private readonly List<string> _homes = [IntegrationEnvironment.RealHome];
    private string? _key;

    private IntegrationProject(string dir)
    {
        Dir = dir;
        Hash = Files.HashPath(dir);
    }

    /// <summary>Gets the project's real path.</summary>
    public string Dir { get; }

    /// <summary>Gets the hash pen puts at the end of the project's key.</summary>
    public string Hash { get; }

    /// <summary>Gets the project key, once <see cref="ResolveKey"/> has found it.</summary>
    /// <exception cref="InvalidOperationException">No session has fixed the key yet.</exception>
    public string Key => _key ?? throw new InvalidOperationException($"no project key resolved for {Dir} yet");

    /// <summary>Creates a git repo with one empty commit, like a fixture project (.pen-integration.*).</summary>
    /// <remarks>If git fails, the directory is deleted before the error is thrown: nothing tracks it yet.</remarks>
    /// <returns>The project.</returns>
    public static IntegrationProject CreateRepo()
    {
        var project = CreateEmpty(".pen-integration.");
        try
        {
            project.RunGit("init", "-q");
            project.RunGit(
                "-c", "user.name=integration", "-c", "user.email=integration@example.invalid",
                "-c", "commit.gpgsign=false",
                "commit", "-q", "--allow-empty", "-m", "init");
        }
        catch
        {
            // Git's error is the one to report; one from the deletion would only hide it.
            new Cleanup().Run(() => Files.DeleteTree(project.Dir));
            throw;
        }
        return project;
    }

    /// <summary>Creates an empty directory that isn't a repo.</summary>
    /// <param name="prefix">The start of its directory's name under the real HOME.</param>
    /// <returns>The project.</returns>
    public static IntegrationProject CreateEmpty(string prefix) =>
        new(Files.CreateUniqueDir(IntegrationEnvironment.RealHome, prefix));

    /// <summary>Creates a directory, not a repo, at a given path, e.g. in a fixture's scratch directory.</summary>
    /// <param name="path">The directory, as a real path; its parent must exist.</param>
    /// <returns>The project.</returns>
    public static IntegrationProject CreateAt(string path)
    {
        Directory.CreateDirectory(path);
        return new(path);
    }

    /// <summary>Has cleanup also remove the project's state under a throwaway HOME.</summary>
    /// <param name="home">The HOME pen ran with.</param>
    public void CleanUpUnder(string home) => _homes.Add(home);

    /// <summary>Finds the runtime dirs pen made for this path under a HOME (pen-*-hash).</summary>
    /// <param name="home">The HOME.</param>
    /// <returns>Their paths.</returns>
    public IReadOnlyList<string> FindRuntimeDirs(string home)
    {
        var stateRoot = Path.Combine(home, ".local", "state", "pen");
        if (!Directory.Exists(stateRoot))
            return [];
        return [.. Directory.EnumerateDirectories(stateRoot, $"pen-*-{Hash}").Order(StringComparer.Ordinal)];
    }

    /// <summary>Fixes <see cref="Key"/> from the one runtime dir a session made under a HOME.</summary>
    /// <param name="home">The HOME pen ran with.</param>
    /// <returns>The key.</returns>
    /// <exception cref="InvalidOperationException">There isn't exactly one such runtime dir.</exception>
    public string ResolveKey(string home)
    {
        var dirs = FindRuntimeDirs(home);
        if (dirs.Count != 1)
            throw new InvalidOperationException($"expected one runtime dir for {Dir} under {home}, found {dirs.Count}");
        _key = Path.GetFileName(dirs[0]);
        return _key;
    }

    /// <summary>Gets the newest session dir under a runtime dir, as ls -td sessions/*/ | head -1 does.</summary>
    /// <param name="runtimeDir">The project's runtime dir.</param>
    /// <returns>The session dir.</returns>
    public static string FindLastSession(string runtimeDir) =>
        new DirectoryInfo(Path.Combine(runtimeDir, "sessions")).EnumerateDirectories()
            .OrderByDescending(dir => dir.LastWriteTimeUtc).First().FullName;

    /// <summary>Runs host git in the project with the user's own config.</summary>
    /// <param name="args">Git's arguments.</param>
    /// <returns>Git's stdout.</returns>
    /// <exception cref="InvalidOperationException">Git exited non-zero.</exception>
    public string RunGit(params string[] args) => IntegrationGit.Run(Dir, args);

    /// <summary>Removes the project's state under every HOME it knows, and the project.</summary>
    /// <remarks>Every step runs even if an earlier one fails; the first error is thrown at the end.</remarks>
    public void Dispose()
    {
        var cleanup = new Cleanup();
        foreach (var key in FindKeys(cleanup))
            ForgetKey(key, cleanup);
        cleanup.Run(() => Files.DeleteTree(Dir));
        cleanup.ThrowIfFailed();
    }

    /// <summary>Finds every key this project's state is under: the resolved one, those of its runtime dirs under each
    /// HOME.</summary>
    /// <param name="cleanup">Keeps the error if a HOME can't be read.</param>
    /// <returns>The keys, without duplicates.</returns>
    public IReadOnlyList<string> FindKeys(Cleanup cleanup)
    {
        List<string> keys = [];
        if (_key != null)
            keys.Add(_key);
        foreach (var home in _homes.Distinct())
            cleanup.Run(() => keys.AddRange(FindRuntimeDirs(home).Select(dir => Path.GetFileName(dir))));
        return [.. keys.Distinct()];
    }

    /// <summary>Removes a key's Docker state, then its runtime dir under each HOME.</summary>
    /// <remarks>
    /// The runtime dir holds the sandbox home, which the agent wrote, so it goes with pen's TreeRemover, confined to
    /// that HOME's ~/.local/state/pen; the containers that could write there are gone first.
    /// </remarks>
    private void ForgetKey(string key, Cleanup cleanup)
    {
        cleanup.Run(() => Docker.RemoveKey(key));
        foreach (var home in _homes.Distinct())
        {
            var stateRoot = Path.Combine(home, ".local", "state", "pen");
            var runtimeDir = Path.Combine(stateRoot, key);
            cleanup.Run(() =>
            {
                RefuseToRemoveWhileInUseOrNotOurs(key, runtimeDir);
                Files.RemoveSessionTree(runtimeDir, stateRoot);
            });
        }
    }

    /// <summary>Throws unless it's safe to remove a key's runtime dir: no container of the key is left, and its
    /// project-dir record is missing or names this project.</summary>
    /// <param name="key">The key.</param>
    /// <param name="runtimeDir">The runtime dir to remove.</param>
    /// <exception cref="InvalidOperationException">A container is left, docker can't say, or the dir is another
    /// project's (a key is only an 8-hex hash).</exception>
    private void RefuseToRemoveWhileInUseOrNotOurs(string key, string runtimeDir)
    {
        var left = Docker.ListContainerNames(key);
        if (left.Count > 0)
        {
            throw new InvalidOperationException($"not removing {runtimeDir}: container(s) {string.Join(", ", left)} "
                + "could still write there");
        }
        var record = Path.Combine(runtimeDir, "project-dir");
        if (!File.Exists(record))
            return;
        var recorded = File.ReadAllText(record).Trim();
        if (recorded.Length > 0 && (Native.RealPath(recorded) ?? recorded) != (Native.RealPath(Dir) ?? Dir))
            throw new InvalidOperationException($"not removing {runtimeDir}: it records project {recorded}, not {Dir}");
    }
}

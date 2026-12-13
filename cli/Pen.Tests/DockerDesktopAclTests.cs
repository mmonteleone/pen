using System.Diagnostics;

namespace Pen.Tests;

/// <summary>
/// Docker Desktop for Mac puts <c>user:&lt;you&gt; deny delete</c> on the host directory under a bind and leaves it
/// once the container is gone, which keeps a session's end check from moving that directory aside. At a session's end
/// the check removes exactly that entry from a directory it can't move otherwise, reports it, and moves it; every
/// other entry stays. These use real ACLs on macOS, which <c>chmod -N</c> clears once each test is done.
/// </summary>
public sealed class DockerDesktopAclTests : IDisposable
{
    private readonly TempDir _t = new();

    public void Dispose()
    {
        if (OperatingSystem.IsMacOS())
            Sh(_t.Path, "chmod -R -N .");
        _t.Dispose();
    }

    private static void SkipUnlessMacOS() =>
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "only macOS has the extended ACLs Docker Desktop for Mac leaves");

    /// <summary>The ACL entry Docker Desktop leaves, for this user, in chmod's syntax.</summary>
    private static string ExactEntry => $"user:{UserName()} deny delete";

    private static string UserName() => Sh("/", "id -un").Trim();

    private static string Sh(string dir, string script)
    {
        var psi = new ProcessStartInfo("sh", ["-c", script])
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var result = Process.RunAndCaptureText(psi);
        Assert.True(result.ExitStatus.ExitCode == 0, $"{script}: {result.StandardError}");
        return result.StandardOutput;
    }

    private static void AddEntry(string dir, string entry) => Sh(dir, $"chmod +a '{entry}' .");

    /// <summary>Lists <paramref name="dir"/>'s ACL entries as ls shows them, without their indexes.</summary>
    private static List<string> Entries(string dir) =>
        [.. Sh(dir, "ls -led .").Split('\n').Skip(1).Where(line => line.Length > 0)
            .Select(line => line[(line.IndexOf(':', StringComparison.Ordinal) + 2)..])];

    /// <summary>Removes Docker Desktop's entry from <paramref name="dir"/> as the end check does.</summary>
    private static int RemoveFrom(string dir)
    {
        using var parent = TrustedRoot.AsNamed(Paths.GetParent(dir)).OpenParentBelow(dir);
        return Native.RemoveOwnDenyDeleteIn(parent, Path.GetFileName(dir));
    }

    /// <summary>A session without Docker-in-Docker that started in <paramref name="repo"/>, served nothing else and
    /// pinned it, as its start records it.</summary>
    private SessionDir TreeSession(string repo)
    {
        var session = new SessionDir("pen-test-12345678", _t.Sub("runtime", "sessions", "12345678"));
        File.WriteAllText(session.StartedWithGit, Path.Combine(repo, ".git") + "\n");
        session.WriteServedRepos([]);
        session.WriteServedWorktrees([]);
        var found = Native.Stat(repo, follow: false) ?? throw new InvalidOperationException("no stat");
        session.WriteTrustedRoots([new(repo, repo, found.Device, found.Inode, found.BirthTime)]);
        return session;
    }

    /// <summary>A docker session that started in <paramref name="repo"/>, as its start records it.</summary>
    private SessionDir DockerSession(string repo)
    {
        var git = Path.Combine(repo, ".git");
        var session = new SessionDir("pen-test-12345678", _t.Sub("runtime", "sessions", "abcdef01"));
        var mounts = new MountPlanner(repo, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan();
        File.WriteAllText(session.StartedWithGit, git + "\n");
        session.WriteModules([]);
        ProtectedFiles.Save(session, mounts, repo, [], []);
        return session;
    }

    [Fact]
    public void TheExactEntryGoes_AndTheOthersStay()
    {
        SkipUnlessMacOS();
        var dir = _t.Sub("d");
        AddEntry(dir, "group:everyone deny delete");
        AddEntry(dir, $"user:{UserName()} allow delete");
        AddEntry(dir, "user:daemon deny delete");
        var others = Entries(dir);
        AddEntry(dir, ExactEntry);
        Assert.Equal(4, Entries(dir).Count);

        Assert.Equal(1, RemoveFrom(dir));

        Assert.Equal(others, Entries(dir));
    }

    /// <summary>
    /// An entry like Docker Desktop's but with more permissions, or a flag, isn't Docker Desktop's: it stays. (chmod
    /// merges a second deny for the same user into the first, so each is alone.)
    /// </summary>
    [Theory]
    [InlineData("deny delete,write")]
    [InlineData("deny delete,file_inherit")]
    [InlineData("deny delete,directory_inherit")]
    [InlineData("deny delete,delete_child")]
    [InlineData("allow delete")]
    public void AnEntryForThisUserThatIsntExactlyDenyDelete_Stays(string rule)
    {
        SkipUnlessMacOS();
        var dir = _t.Sub("d");
        AddEntry(dir, $"user:{UserName()} {rule}");
        var before = Entries(dir);

        Assert.Equal(0, RemoveFrom(dir));

        Assert.Equal(before, Entries(dir));
        Assert.Single(before);
    }

    [Fact]
    public void AnInheritedEntry_Stays()
    {
        SkipUnlessMacOS();
        var parent = _t.Sub("p");
        AddEntry(parent, $"user:{UserName()} deny delete,directory_inherit,limit_inherit");
        var dir = Directory.CreateDirectory(Path.Combine(parent, "c")).FullName;
        Assert.Equal([$"user:{UserName()} inherited deny delete"], Entries(dir));

        Assert.Equal(0, RemoveFrom(dir));

        Assert.Equal([$"user:{UserName()} inherited deny delete"], Entries(dir));
    }

    [Fact]
    public void ADirectoryWithNoAcl_OrASymlink_IsLeftAlone()
    {
        SkipUnlessMacOS();
        var dir = _t.Sub("d");
        AddEntry(dir, ExactEntry);
        var link = Path.Combine(_t.Path, "link");
        File.CreateSymbolicLink(link, dir);

        Assert.Equal(0, RemoveFrom(_t.Sub("plain")));
        Assert.Equal(0, RemoveFrom(link));

        Assert.Equal([ExactEntry], Entries(dir));
    }

    [Fact]
    public void OffMacOS_NothingIsRemoved()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "macOS removes Docker Desktop's entry");

        Assert.Equal(0, RemoveFrom(_t.Sub("d")));
    }

    /// <summary>
    /// The entry Docker Desktop left on a repo's .git (a nested clone renamed during a session, say) keeps the rename
    /// from going through until it's removed: both of a session's end checks remove it, record it and move the repo
    /// aside.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheEndCheck_RemovesDockerDesktopsEntry_AndMovesTheRepoAside(bool docker)
    {
        SkipUnlessMacOS();
        var repo = Git.Repo(_t.Sub("repo"));
        var session = docker ? DockerSession(repo) : TreeSession(repo);
        var planted = Git.Repo(Path.Combine(repo, "vendor", "lib2"));
        var gitDir = Path.Combine(planted, ".git");
        AddEntry(gitDir, ExactEntry);
        Assert.ThrowsAny<IOException>(() => Directory.Move(gitDir, gitDir + ".probe"));

        var check = docker ? GitCheck.RunAtSessionEnd(repo, session) : GitCheck.RunOnTreeAtSessionEnd(repo, session);

        Assert.Null(check.Failure);
        var moved = Assert.Single(check.Moved.OfType<Quarantined.Moved>(), moved => moved.From == gitDir);
        Assert.Equal([new AclRemoval(gitDir)], check.AclRemovals);
        Assert.False(Directory.Exists(gitDir));
        Assert.Empty(Entries(moved.To));
        Assert.Equal("removed a deny delete ACL (Docker Desktop leaves one) from vendor/lib2/.git so it could be " +
            "moved aside", GitCheckWording.AclRemoved(repo, gitDir));
    }

    /// <summary>Another deny delete entry stops the rename too, and the check leaves it, failing to move the repo.
    /// </summary>
    [Fact]
    public void TheEndCheck_LeavesAnotherDenyDeleteEntry_AndCantMoveTheRepo()
    {
        SkipUnlessMacOS();
        var repo = Git.Repo(_t.Sub("repo"));
        var session = TreeSession(repo);
        var gitDir = Path.Combine(Git.Repo(Path.Combine(repo, "vendor", "lib2")), ".git");
        AddEntry(gitDir, "group:everyone deny delete");

        var check = GitCheck.RunOnTreeAtSessionEnd(repo, session);

        Assert.NotNull(check.Failure);
        Assert.Contains(check.Moved, quarantined => quarantined is Quarantined.Failed { From: var from }
            && from == gitDir);
        Assert.Empty(check.AclRemovals);
        Assert.Equal(["group:everyone deny delete"], Entries(gitDir));
    }

    /// <summary>A check that isn't at a session's end (pen sign's, say) removes nothing: a session may still run.
    /// </summary>
    [Fact]
    public void ACheckWithoutASession_LeavesDockerDesktopsEntry()
    {
        SkipUnlessMacOS();
        var repo = Git.Repo(_t.Sub("repo"));
        var gitDir = Path.Combine(Git.Repo(Path.Combine(repo, "vendor", "lib2")), ".git");
        AddEntry(gitDir, ExactEntry);

        var check = GitCheck.RunWithoutSession(repo, startedWithGit: true, commonGitDir: null, modulesAtStart: null);

        Assert.Contains(check.Moved, quarantined => quarantined is Quarantined.Failed { From: var from }
            && from == gitDir);
        Assert.Empty(check.AclRemovals);
        Assert.Equal([ExactEntry], Entries(gitDir));
    }
}

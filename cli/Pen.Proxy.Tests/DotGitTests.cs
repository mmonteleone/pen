using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class DotGitTests
{
    /// <summary>
    /// Asks git whether it would check out a file by this name, with both of its .git protections on.
    /// </summary>
    private static bool GitAccepts(string name)
    {
        using var t = new TempDir();
        var repo = t.Sub("repo");
        Directory.CreateDirectory(repo);
        Git.Run(repo, "init", "-q");
        try
        {
            Git.Run(repo, "-c", "core.protectHFS=true", "-c", "core.protectNTFS=true", "update-index", "--add",
                "--cacheinfo", $"100644,e69de29bb2d1d6434b8b29ae775ad8c2e48c5391,{name}");
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData(".git")]
    [InlineData(".GIT")]
    [InlineData(".Git")]
    [InlineData(".gIT")]
    [InlineData(".git.")]
    [InlineData(".git...")]
    [InlineData(".git ")]
    [InlineData(".GIT . .")]
    [InlineData("git~1")]
    [InlineData("GIT~1")]
    [InlineData("Git~1. ")]
    [InlineData("\u200C.git")]
    [InlineData(".\u200Dgit")]
    [InlineData(".g\u200Eit")]
    [InlineData(".gi\u200Ft")]
    [InlineData(".git\u202A")]
    [InlineData(".\u202Bg\u202Ci\u202Dt\u202E")]
    [InlineData(".G\u206AI\u206BT\u206C\u206D\u206E\u206F")]
    [InlineData("\uFEFF.git\uFEFF")]
    [InlineData(".git:stream")] // an NTFS alternate data stream of .git
    [InlineData(".git::$INDEX_ALLOCATION")]
    [InlineData("git~1:x")]
    [InlineData(".git\\x")] // a backslash separates on NTFS
    [InlineData("x\\.git")]
    [InlineData("x\\y\\GIT~1 .")]
    public void SpellingsOfDotGitAreFound(string name)
    {
        Assert.True(DotGit.IsDotGit(name));
        Assert.False(GitAccepts(name));
    }

    [Theory]
    [InlineData(".github")]
    [InlineData(".gitignore")]
    [InlineData(".gitmodules")]
    [InlineData(".gitattributes")]
    [InlineData("git")]
    [InlineData(".git2")]
    [InlineData(".gitx")]
    [InlineData(".git.x")]
    [InlineData(".git x")]
    [InlineData(".git-")]
    [InlineData("..git")]
    [InlineData("x.git")]
    [InlineData("_git")]
    [InlineData(".gi")]
    [InlineData("git~2")]
    [InlineData("git~10")]
    [InlineData("git~1x")]
    [InlineData("gi~1")]
    [InlineData("x\\git")]
    [InlineData(".g\u0131t")] // a dotless i
    [InlineData(".\uFF47it")] // a fullwidth g
    [InlineData(".git\u0301")] // a combining accent makes another letter
    [InlineData(".git\u200C.")] // HFS+ doesn't trim the dot, and NTFS doesn't ignore the joiner
    [InlineData(".git\u00A0")] // a no-break space isn't one NTFS trims
    [InlineData(".git\U0001F600")]
    public void NearMissesAreAllowed(string name)
    {
        Assert.False(DotGit.IsDotGit(name));
        Assert.True(GitAccepts(name));
    }

    // Names git can't be asked about: it reads arguments only up to a NUL, and refuses these others for other reasons.
    [Theory]
    [InlineData(".git\0x", true)]
    [InlineData("x\0.git", false)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    public void NamesGitCantBeAskedAboutFollowItsRules(string name, bool isDotGit) =>
        Assert.Equal(isDotGit, DotGit.IsDotGit(name));

    // Git's HFS+ check ends a name at malformed text, so what comes before it is the whole name. A lone surrogate is
    // malformed UTF-16. These can't be theory data, which mangles them.
    [Fact]
    public void MalformedTextEndsTheNameAsInGit()
    {
        Assert.True(DotGit.IsDotGit(".git\uD800"));
        Assert.True(DotGit.IsDotGit(".GIT\u200C\uDC00x"));
        Assert.False(DotGit.IsDotGit(".gi\uD800t"));
        Assert.False(DotGit.IsDotGit("\uD800.git"));
    }
}

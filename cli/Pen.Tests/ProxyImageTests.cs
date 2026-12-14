namespace Pen.Tests;

public class ProxyImageTests
{
    private const string Published = "ghcr.io/owner/pen-proxy@sha256:0123456789abcdef";

    [Fact]
    public void TheBakedReferenceIsValid() => Assert.True(ProxyImage.IsValidReference(ProxyImage.Baked));

    [Fact]
    public void WithoutAnOverride_TheBakedReferenceIsUsed()
    {
        using var t = new TempDir();
        Assert.Equal(ProxyImage.Baked, ProxyImage.Resolve(t.Host()));
        Assert.Equal("pen-proxy:1-abc", ProxyImage.Resolve(null, "pen-proxy:1-abc"));
    }

    [Fact]
    public void PenProxyImageFromTheHostEnvironmentOverridesIt()
    {
        using var t = new TempDir();
        var host = t.Host() with { Variables = new Dictionary<string, string> { [ProxyImage.Variable] = Published } };
        Assert.Equal(Published, ProxyImage.Resolve(host));
    }

    [Fact]
    public void AnEmptyOverrideCountsAsUnset() =>
        Assert.Equal("pen-proxy:dev", ProxyImage.Resolve("", "pen-proxy:dev"));

    [Theory]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData(" ghcr.io/owner/pen-proxy:1")]
    [InlineData("ghcr.io/owner/pen-proxy:1 ")]
    [InlineData("--help")]
    [InlineData("-q")]
    [InlineData("a b")]
    [InlineData("a\nb")]
    [InlineData("a\u001b[31m")]
    [InlineData("ghcr.io/owner/pen-proxy:$(id)")]
    public void AnInvalidOverrideIsRefused_NotIgnored(string value)
    {
        var e = Assert.Throws<PenException>(() => ProxyImage.Resolve(value, "pen-proxy:dev"));
        Assert.StartsWith("PEN_PROXY_IMAGE isn't a valid image reference", e.Message);
        Assert.DoesNotContain("\n", e.Message);
        Assert.DoesNotContain("\u001b", e.Message);
    }

    [Fact]
    public void AnOverlongOverrideIsRefused() =>
        Assert.Throws<PenException>(() => ProxyImage.Resolve("a" + new string('b', 512), "pen-proxy:dev"));

    [Theory]
    [InlineData("pen-proxy:0.1.0-56a5fe26cbaa")]
    [InlineData("localhost:5000/pen-proxy:dev")]
    [InlineData("ghcr.io/owner/pen-proxy:0.2.0@sha256:0123456789abcdef")]
    public void ValidReferencesAreAccepted(string reference) =>
        Assert.Equal(reference, ProxyImage.Resolve(reference, "pen-proxy:dev"));

    [Fact]
    public void AnInvalidBakedReferenceIsRefused() =>
        Assert.Contains("built into pen", Assert.Throws<PenException>(() => ProxyImage.Resolve(null, "-x")).Message);

    [Theory]
    [InlineData("proxy_image = \"evil.example/pen-proxy:1\"")]
    [InlineData("[proxy]\nimage = \"evil.example/pen-proxy:1\"")]
    [InlineData("[env]\nPEN_PROXY_IMAGE = \"evil.example/pen-proxy:1\"")]
    public void PenConfigCantChooseTheImage(string text) =>
        Assert.Throws<PenException>(() => ConfigParser.ParseProject(text, ".pen/config.toml", RecipeCatalog.Embedded));

    [Theory]
    [InlineData("pen-proxy:dev", true)]
    [InlineData("ghcr.io/owner/pen-proxy:1", false)]
    [InlineData("owner/pen-proxy:1", false)]
    public void OnlyAReferenceWithoutARepositoryPathIsALocalBuild(string reference, bool local) =>
        Assert.Equal(local, ProxyImage.IsLocalBuild(reference));
}

[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH; Console and the environment are process-wide
public class ProxyImagePullTests
{
    private const string Published = "ghcr.io/owner/pen-proxy@sha256:0123456789abcdef";

    private const string MissingThenPulled = """
        case "$1" in
          image) echo "Error response from daemon: No such image: $5" >&2; exit 1 ;;
          pull) echo "$3" ;;
        esac

        """;

    private static string[] Calls(TempDir t) => File.ReadAllLines(Path.Combine(t.Path, "calls"));

    private static string CaptureStderr(Action action)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try { action(); }
        finally { Console.SetError(stderr); }
        return captured.ToString();
    }

    [Fact]
    public void APresentImageIsNotPulled()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "echo sha256:present\n");
        Assert.Equal("", CaptureStderr(() => ProxyImage.EnsurePresent(Published)));
        Assert.Equal([$"image inspect --format {{{{.Id}}}} {Published}"], Calls(t));
    }

    [Fact]
    public void AMissingImageIsPulled_SayingSo()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, MissingThenPulled);
        var stderr = CaptureStderr(() => ProxyImage.EnsurePresent(Published));
        Assert.Equal([$"image inspect --format {{{{.Id}}}} {Published}", $"pull --quiet {Published}"], Calls(t));
        Assert.Equal($"pen: pulling Pen's proxy image {Published}\n", stderr);
    }

    [Fact]
    public void AFailedPullIsAnError_WithDockersReason()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, """
            case "$1" in
              image) echo "Error response from daemon: No such image: $5" >&2; exit 1 ;;
              pull) echo "Error response from daemon: manifest unknown" >&2; exit 1 ;;
            esac

            """);
        string message = "";
        CaptureStderr(() => message = Assert.Throws<PenException>(() => ProxyImage.EnsurePresent(Published)).Message);
        Assert.Equal($"docker pull {Published} failed: Error response from daemon: manifest unknown", message);
    }

    [Fact]
    public void AMissingLocalBuildIsAnError_NotPulled()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, MissingThenPulled);
        var e = Assert.Throws<PenException>(() => ProxyImage.EnsurePresent("pen-proxy:dev"));
        Assert.Contains("isn't here, and it's built locally", e.Message);
        Assert.Contains("cli/install.sh", e.Text());
        Assert.Equal(["image inspect --format {{.Id}} pen-proxy:dev"], Calls(t));
    }

    [Fact]
    public void WhenDockerCantBeAsked_NothingIsPulled()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, """
            echo "Cannot connect to the Docker daemon at unix:///var/run/docker.sock." >&2
            exit 1

            """);
        var e = Assert.Throws<PenException>(() => ProxyImage.EnsurePresent(Published));
        Assert.Contains("is Docker running?", e.Message);
        Assert.Single(Calls(t));
    }

    [Fact]
    public void TheProcessEnvironmentIsntReadDirectly()
    {
        using var t = new TempDir();
        var before = Environment.GetEnvironmentVariable(ProxyImage.Variable);
        Environment.SetEnvironmentVariable(ProxyImage.Variable, "evil.example/pen-proxy:1");
        try
        {
            Assert.Equal(ProxyImage.Baked, ProxyImage.Resolve(t.Host()));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProxyImage.Variable, before);
        }
    }
}

namespace Pen.Tests;

[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH; Console and the environment are process-wide
public class UpgradeCommandTests
{
    [Theory]
    [InlineData("pen-proxy:0.1.0-dev")]
    [InlineData("ghcr.io/owner/pen-proxy@sha256:0123456789abcdef")]
    public void TheComposePull_SetsPenProxyImage_AndFetchesOnlyTheDindImage(string proxyImage)
    {
        using var t = new TempDir();
        // Records the variable compose interpolates the proxy's image from, and the compose.yaml it reads.
        using var fake = new FakeDocker(t, """
            printf '%s\n' "${PEN_PROXY_IMAGE-unset}" > proxy-image
            cat > compose.yaml

            """);
        var stdout = Console.Out;
        Console.SetOut(new StringWriter());
        try
        {
            UpgradeCommand.PullDindImage(proxyImage);
        }
        finally
        {
            Console.SetOut(stdout);
        }

        Assert.Equal(["compose --profile docker -f - -p pen-upgrade pull dind"],
            File.ReadAllLines(Path.Combine(t.Path, "calls")));
        Assert.Equal(proxyImage, File.ReadAllText(Path.Combine(t.Path, "proxy-image")).TrimEnd('\n'));
        Assert.Contains("${PEN_PROXY_IMAGE:?", File.ReadAllText(Path.Combine(t.Path, "compose.yaml")));
    }
}

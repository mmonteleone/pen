namespace Pen.Tests;

/// <summary>How a writer's removal goes when a stop's escalation is removing the container already.</summary>
[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH
public class DockerRemoveWriterTests
{
    private const string Container = "pen-test-agent";

    [Fact]
    public void ARemovalInProgress_IsWaitedFor()
    {
        using var t = new TempDir();
        // The first two removals are refused while the other one runs; the third finds it done.
        using var fake = new FakeDocker(t, $$"""
            case "$1" in
              rm)
                echo x >> refused
                if [ "$(wc -l < refused)" -le 2 ]; then
                  echo 'Error response from daemon: removal of container {{Container}} is already in progress' >&2
                  exit 1
                fi ;;
              *) exit 99 ;;
            esac
            """);

        Docker.RemoveWriter(Container);

        Assert.Equal(string.Concat(Enumerable.Repeat($"rm -f {Container}\n", 3)),
            File.ReadAllText(Path.Combine(t.Path, "calls")));
    }

    [Fact]
    public void AnotherRefusal_IsNotRetried()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, """
            case "$1" in
              rm) echo 'Error response from daemon: cannot remove container' >&2; exit 1 ;;
              ps) echo still-present ;;
              *) exit 99 ;;
            esac
            """);

        var error = Assert.Throws<PenException>(() => Docker.RemoveWriter(Container));

        Assert.Contains($"couldn't establish that {Container} has stopped", error.Message);
        Assert.Equal($"rm -f {Container}\nps -a --filter name=^/{Container}$ --format {{{{.Names}}}}\n",
            File.ReadAllText(Path.Combine(t.Path, "calls")));
    }

    [Theory]
    [InlineData("Error response from daemon: removal of container x is already in progress", true)]
    [InlineData("Error response from daemon: cannot remove container \"x\": could not kill container: tried to kill "
        + "container, but did not receive an exit event", true)]
    [InlineData("Error response from daemon: cannot remove container x", false)]
    [InlineData("", false)]
    public void RecognizesARemovalInProgress(string stderr, bool expected) =>
        Assert.Equal(expected, Docker.IsRemovalInProgress(stderr));
}

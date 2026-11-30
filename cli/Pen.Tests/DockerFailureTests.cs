namespace Pen.Tests;

public class DockerFailureTests
{
    [Fact]
    public void AQueryFailure_AlwaysAsksIfDockerIsRunning()
    {
        Assert.Equal("docker ps failed: is Docker running? boom",
            Docker.DescribeFailure("ps", "boom\n", daemonQuery: true));
    }

    [Fact]
    public void AnEmptyQueryFailure_IsJustTheQuestion()
    {
        Assert.Equal("docker info failed: is Docker running?", Docker.DescribeFailure("info", "", daemonQuery: true));
    }

    [Theory]
    [InlineData("error during connect: Get \"http://docker/v1.43/containers/json\": EOF")]
    public void AnUnreachableDaemon_AsksIfDockerIsRunning_EvenForAChange(string error)
    {
        Assert.Equal($"docker volume rm v failed: is Docker running? {error}",
            Docker.DescribeFailure("volume rm v", error));
    }

    [Fact]
    public void WhenDockerAlreadyAsks_PenDoesntAskAgain()
    {
        const string error = "Cannot connect to the Docker daemon at tcp://127.0.0.1:1. Is the docker daemon running?";
        const string socket = "failed to connect to the docker API at unix:///tmp/x.sock; check if the path is correct "
            + "and if the daemon is running: dial unix /tmp/x.sock: connect: no such file or directory";
        Assert.Equal($"docker ps failed: {socket}", Docker.DescribeFailure("ps", socket, daemonQuery: true));
        Assert.Equal($"docker volume rm v failed: {error}", Docker.DescribeFailure("volume rm v", error));
        Assert.Equal($"docker ps failed: {error}", Docker.DescribeFailure("ps", error, daemonQuery: true));
    }

    [Theory]
    [InlineData("Error response from daemon: dial unix docker.raw.sock: connect: connection refused")]
    [InlineData("Error response from daemon: Cannot connect to the Docker daemon at unix:///x/docker.sock")]
    [InlineData("failed to connect to /var/run/docker.sock: connect: no such file or directory")]
    public void ADaemonThatCantBeReached_AsksEvenInARefusalShape(string error)
    {
        Assert.Equal($"docker volume rm v failed: is Docker running? {error}",
            Docker.DescribeFailure("volume rm v", error));
    }

    [Theory]
    [InlineData("Error response from daemon: unix:///var/run/docker.sock: connection reset by the proxy")]
    [InlineData("Error response from daemon: container disconnected from docker.sock bind")]
    public void ARefusalMentioningTheSocket_OrConnectionInPassing_DoesNotAsk(string error)
    {
        Assert.Equal($"docker ps failed: {error}", Docker.DescribeFailure("ps", error, daemonQuery: true));
    }

    [Fact]
    public void TheSocketNamedWithAConnectionWord_IsNotUnreachableOnItsOwn()
    {
        const string error = "unix:///var/run/docker.sock: connection details were rejected";
        Assert.Equal($"docker volume rm v failed: {error}", Docker.DescribeFailure("volume rm v", error));
    }

    [Fact]
    public void ADeniedSocket_IsNotBlamedOnTheDaemonStopping()
    {
        const string error =
            "permission denied while trying to connect to the docker API at unix:///var/run/docker.sock";
        Assert.Equal($"docker ps failed: can't reach Docker's socket: {error}",
            Docker.DescribeFailure("ps", error, daemonQuery: true));
    }

    [Theory]
    [InlineData("Error response from daemon: remove v: volume is in use")]
    [InlineData("Error response from daemon: get pen-no-such-volume: no such volume")]
    [InlineData("Error response from daemon: No such image: pen-no-such-image:latest")]
    [InlineData("Error response from daemon: Container c is not paused")]
    [InlineData("Error response from daemon: conflict: unable to remove repository reference (must force)")]
    public void ARefusalFromARunningDaemon_NeverAsksIfDockerIsRunning(string error)
    {
        Assert.Equal($"docker volume rm v failed: {error}", Docker.DescribeFailure("volume rm v", error + "\n"));
        Assert.Equal($"docker ps failed: {error}", Docker.DescribeFailure("ps", error, daemonQuery: true));
    }
}

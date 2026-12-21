using System.Text.RegularExpressions;

namespace Pen.IntegrationTests;

/// <summary>
/// pen clean: refused while a session runs, asks first, and removes the project's sandbox home and volumes, a
/// leftover home and nuget volume among them.
/// </summary>
/// <remarks>Cleaning logging out of claude and codex is a manual check.</remarks>
public sealed class CleanTests(CleanTests.Fixture fixture) : IClassFixture<CleanTests.Fixture>
{
    [Fact(DisplayName = "pen clean refuses while a session is open")]
    public void RefusesWhileASessionIsOpen() =>
        AssertHas(fixture.WhileOpen, "refusing to clean while a session is running");

    [Fact(DisplayName = "...naming its agent container")]
    public void NamesTheAgentContainer() => AssertHas(fixture.WhileOpen, $"  {fixture.AgentName}");

    [Fact(DisplayName = "...and removes nothing")]
    public void RemovesNothingWhileOpen() => Assert.True(fixture.MarkerAfterRefusal);

    [Fact(DisplayName = "after docker rm -f, that session's pen finishes its end path")]
    public void PenFinishesItsEndPath() => Assert.Equal(0, fixture.ContainersAfterRemoval);

    [Fact(DisplayName = "pen clean asks before removing, echoing the answer read without a terminal")]
    public void AsksBeforeRemoving() => AssertHas(fixture.AnsweredNo, "pen: remove them? [y/N] n");

    [Fact(DisplayName = "answering no removes nothing")]
    public void NoRemovesNothing() =>
        Assert.Multiple(
            () => AssertHas(fixture.AnsweredNo, "nothing removed"),
            () => Assert.True(fixture.MarkerAfterNo, "the sandbox home's marker is gone"),
            () => Assert.True(fixture.LegacyVolumesAfterNo, "a leftover home or nuget volume is gone"));

    [Fact(DisplayName = "...having named the sandbox home and the volumes it would remove")]
    public void NamesWhatItRemoves() =>
        AssertHas(
            fixture.AnsweredNo,
            $"pen: this removes ~/.local/state/pen/{fixture.Key}/home, {fixture.Key}_home, {fixture.Key}_nuget:");

    [Fact(DisplayName = "answering yes removes the sandbox home, its record and volumes, the leftover ones too")]
    public void YesRemovesTheHomeAndVolumes() =>
        Assert.Multiple(
            () => AssertHas(
                fixture.AnsweredYes,
                $"removed ~/.local/state/pen/{fixture.Key}/home, {fixture.Key}_home, {fixture.Key}_nuget"),
            () => Assert.False(fixture.HomeAfterYes, "the sandbox home is still there"),
            () => Assert.True(fixture.ManifestBeforeYes, "no session recorded the home's manifest"),
            () => Assert.False(fixture.ManifestAfterYes, "the home's manifest is still there"),
            () => Assert.False(fixture.LegacyVolumesAfterYes, "a leftover home or nuget volume is still there"));

    [Fact(DisplayName = "...so the next session starts with a fresh home")]
    public void NextSessionHasAFreshHome() =>
        Assert.True(fixture.AfterClean.CapturedStdout == "fresh", fixture.AfterClean.Describe());

    [Fact(DisplayName = "...and leaves what a symlink in the home pointed to")]
    public void YesLeavesALinksTarget() =>
        Assert.True(fixture.LinkTargetAfterYes == "outside", $"the link's target reads {fixture.LinkTargetAfterYes}");

    [Fact(DisplayName = "run again, it finds nothing to clean")]
    public void SecondRunFindsNothing() =>
        AssertHas(fixture.Again, $"pen: nothing to clean: {fixture.Key} has no sandbox home or volumes");

    private static void AssertHas(CommandResult result, string text) =>
        Assert.True(result.Output.Contains(text, StringComparison.Ordinal), $"no \"{text}\"; {result.Describe()}");

    /// <summary>Leaves a marker and a symlink leading out in the sandbox home, and leftover home and nuget volumes
    /// (nothing makes them now), runs pen clean while a session is open, then answers no and yes once it has ended,
    /// and reads the marker again.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal string AgentName { get; private set; } = null!;

        internal CommandResult WhileOpen { get; private set; } = null!;

        internal bool MarkerAfterRefusal { get; private set; }

        internal int ContainersAfterRemoval { get; private set; }

        internal CommandResult AnsweredNo { get; private set; } = null!;

        internal bool MarkerAfterNo { get; private set; }

        internal bool LegacyVolumesAfterNo { get; private set; }

        internal CommandResult AnsweredYes { get; private set; } = null!;

        internal bool HomeAfterYes { get; private set; }

        internal bool ManifestBeforeYes { get; private set; }

        internal bool ManifestAfterYes { get; private set; }

        internal bool LegacyVolumesAfterYes { get; private set; }

        internal string? LinkTargetAfterYes { get; private set; }

        internal CommandResult Again { get; private set; } = null!;

        internal CommandResult AfterClean { get; private set; } = null!;

        private string SandboxHome => Path.Combine(RuntimeDir, "home");

        private string Marker => Path.Combine(SandboxHome, ".clean-marker");

        private string Manifest => Path.Combine(RuntimeDir, "home-manifest.json");

        protected override void Prepare()
        {
            // The link's target is a host path, outside the home and in this fixture's scratch dir: clean must
            // remove the link and leave what it points to.
            var outside = Path.Combine(Scratch, "outside");
            File.WriteAllText(outside, "outside");
            Cli.Run("run", "bash", "-c", $"echo kept >~/.clean-marker && ln -s '{outside}' ~/link-out")
                .RequireSuccess();
            Docker.Run("volume", "create", $"{Key}_home").RequireSuccess();
            Docker.Run("volume", "create", $"{Key}_nuget").RequireSuccess();
            var session = Track(Cli.Start("run", "sleep", "120"));
            var agentName = new Regex($"^{Key}-.*-agent$");
            if (!Polling.WaitForContainer(agentName.ToString()))
                throw new InvalidOperationException($"session didn't start: {session.OutputSoFar}");
            AgentName = Docker.ListRunningNames().First(agentName.IsMatch);
            WhileOpen = Cli.WithStdin("y\n").Run("clean");
            MarkerAfterRefusal = File.Exists(Marker);
            Docker.Run("rm", "-f", AgentName);
            session.WaitForExit();
            ContainersAfterRemoval = Docker.CountContainers(Key);

            AnsweredNo = Cli.WithStdin("n\n").Run("clean");
            MarkerAfterNo = File.Exists(Marker);
            LegacyVolumesAfterNo = LegacyVolumes.All(HasVolume);
            ManifestBeforeYes = File.Exists(Manifest);
            AnsweredYes = Cli.WithStdin("y\n").Run("clean").RequireSuccess();
            HomeAfterYes = Pen.Platform.PathChecks.ExistsOrIsLink(SandboxHome);
            ManifestAfterYes = File.Exists(Manifest);
            LegacyVolumesAfterYes = LegacyVolumes.Any(HasVolume);
            LinkTargetAfterYes = File.Exists(outside) ? File.ReadAllText(outside) : null;
            Again = Cli.WithStdin("y\n").Run("clean").RequireSuccess();
            AfterClean = Cli.Run("run", "bash", "-c", "cat ~/.clean-marker 2>/dev/null || echo fresh");
        }

        private string[] LegacyVolumes => [$"{Key}_home", $"{Key}_nuget"];

        private static bool HasVolume(string volume) => Docker.Run("volume", "inspect", volume).ExitCode == 0;
    }
}

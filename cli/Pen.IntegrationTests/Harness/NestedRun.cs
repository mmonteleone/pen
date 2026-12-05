namespace Pen.IntegrationTests.Harness;

/// <summary>Sets up a run inside a Pen session: it stops one without Docker, and when the session's dind can't see
/// HOME, says where <see cref="IntegrationEnvironment.RealHome"/> went and removes it at the end.</summary>
/// <remarks>
/// It's an assembly fixture (AssemblyInfo.cs), listed first so that its check runs before anything uses Docker. On a
/// machine that isn't a Pen session it does nothing.
/// </remarks>
public sealed class NestedRun : IAsyncLifetime
{
    /// <summary>Stops the run in a Pen session without Docker, and writes where HOME went if it moved.</summary>
    /// <returns>A completed task.</returns>
    public ValueTask InitializeAsync()
    {
        if (IntegrationEnvironment.IsInSessionWithoutDocker)
        {
            // An exception here would fail every test with it; one line and an exit say it once.
            Console.Error.WriteLine(
                "this Pen session has no Docker: run the integration tests in a pen --docker session");
            Environment.Exit(1);
        }
        if (IntegrationEnvironment.IsHomeRelocated)
        {
            Console.Error.WriteLine(
                $"HOME for this run is {IntegrationEnvironment.RealHome}: "
                + $"this Pen session's dind can't see {IntegrationEnvironment.StartHome}");
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Removes the HOME made for the run, if there is one, and says so if it's still there.</summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync()
    {
        if (!IntegrationEnvironment.IsHomeRelocated)
            return ValueTask.CompletedTask;
        var home = IntegrationEnvironment.RealHome;
        Files.DeleteTree(home);
        if (Path.Exists(home))
            Console.Error.WriteLine($"warning: couldn't remove {home}, the HOME made for this run");
        return ValueTask.CompletedTask;
    }
}

using Pen.CommandLine;
using Pen.Commands;
using Pen.Configuration;
using Pen.Platform;
using Pen.Projects;
using Pen.Tools;

// Pen drives Docker on macOS and Linux only.
[assembly: System.Runtime.Versioning.UnsupportedOSPlatform("windows")]

namespace Pen;

/// <summary>Pen's entry point: parses the command line and runs the command it asks for.</summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        Out.DetectTerminals();
        return RunGuarded(() => Run(args));
    }

    /// <summary>Runs <paramref name="run"/>, showing expected failures as errors.</summary>
    /// <returns>The exit code <paramref name="run"/> returned, or the failure's.</returns>
    /// <remarks>
    /// Only what no caller handled gets here; a session it interrupts is finished by the next run, as when Pen dies.
    /// Other exceptions are Pen's bugs and keep their stack traces.
    /// </remarks>
    internal static int RunGuarded(Func<int> run)
    {
        try
        {
            return run();
        }
        catch (PenException exception)
        {
            Out.Error(exception.Message, exception.Details, exception.Hint);
            return exception.ExitCode;
        }
        catch (UnauthorizedAccessException exception)
        {
            Out.Error(Out.DescribePermissionDenied(exception));
            return 1;
        }
        catch (IOException exception)
        {
            Out.Error(DescribeFileFailure(exception), hint: FileFailureHint);
            return 1;
        }
    }

    /// <summary>Describes a file error that nothing handled, for the user.</summary>
    /// <remarks>
    /// The exception's own text can't be shown: the AOT build (UseSystemResourceKeys) has it as a resource key.
    /// </remarks>
    internal static string DescribeFileFailure(IOException exception) =>
        $"a file operation failed ({exception.GetType().Name})";

    /// <summary>What to do about a file error that nothing handled.</summary>
    internal const string FileFailureHint =
        "check that the disk has space and the files under the project and ~/.config/pen are usable, then try again";

    /// <summary>Runs the command <paramref name="args"/> ask for.</summary>
    /// <remarks>
    /// Each step needs more than the one before, and each command runs as soon as it has what it needs: help and
    /// listings need only the embedded recipes (no host, config or project), pen ps, pen home (--explain reads the user
    /// config tolerantly, for its [home].inherit alone) and pen worktree list,
    /// add and remove (which resolve the project's directory but read no config), pen clean --stale, pen attach
    /// (which reads the user config tolerantly, for its [env] alone) and pen watch (which reads config only for an
    /// answer that applies a policy, so it shows and lets requests through or refuses them with a broken one) the host,
    /// pen upgrade, pen allow &lt;domain…&gt; and pen deny &lt;domain…&gt; the user config, the rest the project.
    /// Of the project commands, only a session, the pen allow and pen deny listings and pen trust load the project
    /// config; pen upgrade, pen allow &lt;domain…&gt; and pen deny &lt;domain…&gt; read it tolerantly or only to
    /// apply to running sessions. pen completion runs first too: it has to work without HOME, so its query reads the
    /// host only where it needs it, and it never leaves the start directory, which would create Pen's state dir.
    /// </remarks>
    private static int Run(string[] args)
    {
        var catalog = RecipeCatalog.Embedded;
        var clock = TimeProvider.System;
        var invocation = CommandParser.Parse(args, HostEnv.TryReadWorkingDirectory, catalog);
        switch (invocation)
        {
            case BuiltinInvocation builtin:
                CommandTree.InvokeBuiltin(builtin.ParseResult, Console.Out);
                return 0;
            case ToolsInvocation:
                if (catalog.CreateListing() is { Count: > 0 } listing)
                    Out.WriteListing(listing);
                else
                    Out.Note(RecipeCatalog.NoneAvailable);
                return 0;
            case ListDefaultDomainsInvocation:
                Out.WriteStdout(AllowCommand.FormatDefaults());
                return 0;
            case CompletionScriptInvocation script:
                return new CompletionScriptCommand(script.Shell).Run();
            case CompletionQueryInvocation query:
                return new CompletionQueryCommand(
                    HostEnv.FromProcess, HostEnv.TryReadWorkingDirectory, new CommandTree(() => null, catalog))
                    .Run(query.Words);
        }

        var host = HostEnv.FromProcess();
        var startDir = new StartDir(host.LeaveWorkingDirectory());
        switch (invocation)
        {
            case PsInvocation ps:
                return new PsCommand(host, clock).Run(ps.ShowHeader);
            case HomeInvocation { Explain: false }:
                return new HomeCommand(host, Project.Resolve(startDir.Get(), host)).Run();
            case HomeInvocation { Explain: true }:
                return new HomeExplainCommand(host, Project.Resolve(startDir.Get(), host), catalog).Run();
            case WorktreeListInvocation list:
                return new WorktreeListCommand(host, Project.Resolve(startDir.Get(), host)).Run(list.ShowHeader);
            case WorktreeAddInvocation add:
                return new WorktreeAddCommand(host, Project.Resolve(startDir.Get(), host), startDir.Get(), clock)
                    .Run(add);
            case WorktreeRemoveInvocation remove:
                return new WorktreeRemoveCommand(host, Project.Resolve(startDir.Get(), host), startDir.Get(), clock)
                    .Run(remove);
            case CleanStaleInvocation:
                return new CleanStaleCommand(host, ReadAnswersFromStdin()).Run();
            case AttachInvocation attach:
                return new AttachCommand(host, startDir, catalog, clock).Run(attach);
            case WatchInvocation watch:
                return new WatchCommand(host, startDir, ReadKeysFromStdin(), catalog, clock).Run(watch);
        }

        UserConfigInitializer.EnsureExists(host, GitIdentity.ReadFromHost);
        var user = ConfigLoader.LoadUser(host.ConfigDir, host.Display(host.ConfigDir), catalog);
        switch (invocation)
        {
            case UpgradeInvocation upgrade:
                return new UpgradeCommand(host, user, startDir, catalog, clock).Run(upgrade.NoCache);
            case AllowDomainsInvocation allow:
                return new AllowCommand(host, startDir, catalog, clock).Run(allow.Domains, allow.Global);
            case DenyDomainsInvocation deny:
                return new DenyCommand(host, startDir, catalog, clock).Run(deny.Domains, deny.Global);
        }

        var project = Project.Resolve(startDir.Get(), host);
        return invocation switch
        {
            RunInvocation run => new RunCommand(
                ProjectContext.Load(host, project, user, catalog), ReadAnswersFromStdin(), catalog, clock).Run(run),
            ListBlockedInvocation => new AllowCommand(host, startDir, catalog, clock)
                .ListBlocked(ProjectContext.Load(host, project, user, catalog)),
            ListDeniedInvocation => new DenyCommand(host, startDir, catalog, clock)
                .List(ProjectContext.Load(host, project, user, catalog)),
            TrustInvocation trust => new TrustCommand(
                ProjectContext.Load(host, project, user, catalog), ReadAnswersFromStdin(), catalog, clock)
                .Run(trust.Mode),
            InitInvocation => new InitCommand(host, project, catalog).Run(),
            SignInvocation sign => new SignCommand(host, project, clock).Run(sign.Base),
            CleanInvocation => new CleanCommand(host, project, ReadAnswersFromStdin(), clock).Run(),
            HomeResetInvocation reset => new HomeResetCommand(host, project, user.HomeInherit, clock).Run(reset.Path),
            _ => throw new InvalidOperationException($"unhandled invocation {invocation}"),
        };
    }

    /// <summary>Gets this process's stdin, and whether it's a terminal.</summary>
    private static Answers ReadAnswersFromStdin() => new(Console.In, Native.IsATty(0));

    /// <summary>Gets this process's stdin for one-key answers: on a terminal, each key press as a line of its own, read
    /// without echo; otherwise its lines.</summary>
    private static Answers ReadKeysFromStdin() =>
        Native.IsATty(0)
            ? new(new KeyPresses(() => Console.ReadKey(intercept: true)), IsTerminal: true)
            : ReadAnswersFromStdin();
}

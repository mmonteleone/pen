using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using Pen.Platform;
using Pen.Sessions;
using Pen.Shared.Egress;
using Pen.Tools;
using SclCommand = System.CommandLine.Command;

namespace Pen.CommandLine;

/// <summary>Pen's command line as a System.CommandLine tree: its subcommands, options, arguments and help.</summary>
/// <remarks>
/// Built for each parse, since the domain arguments' parsers close over the start directory (null when it can't be
/// read), for the advice on an argument named like a file there (<see cref="ShellGlob"/>). Values are checked as
/// they're parsed, with Pen's own messages. <see cref="CommandBoundary"/> reads its option and subcommand names from
/// here, so the two can't disagree.
/// </remarks>
internal sealed class CommandTree
{
    /// <summary>
    /// The width help is wrapped at when it doesn't go to a terminal, or to one narrower than
    /// <see cref="MinHelpWidth"/>.
    /// </summary>
    private const int DefaultHelpWidth = 80;

    /// <summary>The narrowest terminal whose width help is wrapped at.</summary>
    /// <remarks>
    /// System.CommandLine's wrapping fails or never finishes at a few columns, so a narrower terminal gets
    /// <see cref="DefaultHelpWidth"/>.
    /// </remarks>
    private const int MinHelpWidth = 40;

    /// <summary>The longer help each command has after the sections System.CommandLine writes.</summary>
    private readonly Dictionary<SclCommand, string> _details = [];

    public CommandTree(Func<string?> startDir, RecipeCatalog catalog)
    {
        Catalog = catalog;
        Root = new RootCommand(RootDescription) { HelpName = "pen" };
        // Never invoked: without an action, System.CommandLine refuses a command line with no subcommand.
        Root.SetAction(_ => 0);
        Root.Directives.Clear();
        _details[Root] = RootDetails;
        foreach (var option in Root.Options.Where(o => o is HelpOption or VersionOption).ToList())
            Root.Options.Remove(option);

        RootOptions = CreateRunOptions(
            catalog,
            "with Docker-in-Docker (or docker = true in .pen/config.toml)",
            "forward localhost:<n> to the sandbox (repeatable; or ports = [<n>, …] in .pen/config.toml)",
            "a tool or agent, as name or name:version (repeatable; or tools = […] in either config.toml); a " +
                "command named after an agent brings it: pen claude");
        RootCommandLine = CreateCommandLine("the command to run and its arguments");
        // The hidden argument would otherwise show in every subcommand's usage.
        RootCommandLine.Hidden = true;
        foreach (var option in RootOptions.All)
            Root.Options.Add(option);
        Root.Arguments.Add(RootCommandLine);

        Help = new HelpOption("--help", "-h") { Description = "show help and usage information" };
        // HelpOption always comes with its HelpAction.
        Help.Action = new DetailedHelpAction((HelpAction)Help.Action!, _details);
        Root.Options.Add(Help);
        Version = new VersionOption { Description = "show pen's version", Action = new VersionAction(Help) };
        Root.Options.Add(Version);

        Run = AddCommand("run", "run a command whose name matches a subcommand, e.g. pen run clean", RunDetails);
        RunOptions = CreateRunOptions(
            catalog,
            "give the session its own Docker daemon (one per checkout at a time: the main checkout and each " +
                "worktree can each run one); docker = true in .pen/config.toml does this for every session",
            "forward port <n> on the host's 127.0.0.1 to port <n> in the sandbox (repeatable); ports = [<n>, …] " +
                "in .pen/config.toml does this for every session. A server in the sandbox must listen on " +
                "0.0.0.0, not only localhost",
            "a tool or agent, as name or name:version (repeatable); tools = […] in either config.toml adds to " +
                "these, and pen tools shows what's available. The session runs with them installed, and can " +
                "reach the domains they need. A command named after an agent (pen claude, pen run claude) " +
                "brings that agent at its default version unless --tool or tools in either config.toml already " +
                "names it; to have an agent in a shell or behind another command, name it here or in tools");
        RunCommandLine = CreateCommandLine("the command to run and its arguments, passed to it unchanged");
        foreach (var option in RunOptions.All)
            Run.Options.Add(option);
        Run.Arguments.Add(RunCommandLine);
        Run.Validators.Add(result =>
        {
            if (result.GetResult(RunCommandLine) is not { Tokens.Count: > 0 })
                result.AddError("missing the command to run");
        });

        Attach = AddCommand("attach", "run a shell, or a command, in a running session", AttachDetails);
        // Zero or one value, so a missing one gets Pen's own message.
        AttachSession = new Option<string?>("--session")
        {
            Arity = ArgumentArity.ZeroOrOne,
            HelpName = "id",
            Description = "the session, by its ID in pen ps, from any directory; without it, the session running " +
                "in this directory or one it's in",
        };
        Attach.Options.Add(AttachSession);
        AttachCommandLine = CreateCommandLine("the command to run and its arguments, passed to it unchanged; " +
            "without one, an interactive shell");
        Attach.Arguments.Add(AttachCommandLine);
        Attach.Validators.Add(result =>
        {
            if (result.GetResult(AttachSession) is not { } session)
                return;
            if (session.Tokens.Count > 1)
                result.AddError("--session: give one session's ID");
            else if (session.Tokens is not [{ Value.Length: > 0 }])
                result.AddError(AttachSessionMissing);
        });

        Tools = AddCommand("tools", "list the agents and tools pen can install", ToolsDetails);

        Upgrade = AddCommand(
            "upgrade", "rebuild the base image, agents and tools; --no-cache skips the cache", UpgradeDetails);
        NoCache = AddFlag(Upgrade, "--no-cache", null, "rebuild without the build cache");

        Allow = AddCommand("allow",
            "allow domains in this project's sessions; with none, list blocked domains", AllowDetails);
        AllowDomains = AddDomains(Allow,
            "a domain to allow; .example.com also allows its subdomains, and '*' (quoted) any domain",
            allowStar: true, startDir);
        AllowGlobal = AddFlag(Allow, "--global", "-g", "add them to ~/.config/pen/config.toml instead, for every " +
            "project, and apply them to all running sessions");
        AllowDefaults = AddFlag(Allow, "--defaults", null, "list the domains pen allows out of the box");
        Allow.Validators.Add(ValidateAllow);

        Deny = AddCommand("deny",
            "deny domains, over every allow, applied to running sessions too; with none, list the denied domains",
            DenyDetails);
        DenyDomains = AddDomains(Deny, "a domain to deny; .example.com also denies its subdomains",
            allowStar: false, startDir);
        DenyGlobal = AddFlag(Deny, "--global", "-g", "add them to ~/.config/pen/config.toml instead, for every " +
            "project, and apply them to all running sessions");
        Deny.Validators.Add(result => ValidateGlobal(result, "deny", DenyGlobal, DenyDomains));

        Watch = AddCommand("watch",
            "approve blocked requests as they happen", WatchDetails);
        WatchAll = AddFlag(Watch, "--all", null, "watch every project's running sessions, from any directory");
        WatchNoAsk = AddFlag(Watch, "--no-ask", null,
            "only show, never asking: requests no rule allows are refused at once, as without pen watch");
        WatchNoNotify = AddFlag(Watch, "--no-notify", null,
            "don't ring the terminal's bell or send a desktop notification when a request waits");
        WatchVerbose = AddFlag(Watch, "--verbose", null,
            "show every request allowed too, not only those refused, unreachable or held");

        Init = AddCommand("init", "write a starting .pen/config.toml for this project", InitDetails);

        Trust = AddCommand("trust", "review and approve what this project's .pen/ asks for", TrustDetails);
        TrustYes = AddFlag(Trust, "--yes", "-y", "approve without asking, for scripts");
        TrustList = AddFlag(Trust, "--list", null, "list what needs approval, however long, and approve nothing");
        Trust.Validators.Add(result =>
        {
            if (result.GetResult(TrustYes) is not null && result.GetResult(TrustList) is not null)
                result.AddError("--yes and --list don't go together");
        });

        Ps = AddCommand("ps", "list sessions, in every project", PsDetails);
        Ps.Aliases.Add("ls");
        Ps.Aliases.Add("list");
        PsNoHeader = AddFlag(Ps, "--no-header", null, "leave out the table's header row");

        Home = AddCommand("home", "print this repo's sandbox home directory; --explain shows what Pen keeps in it",
            HomeDetails);
        // Never invoked: Pen runs pen home itself, but a command with subcommands needs an action to parse alone.
        Home.SetAction(_ => 0);
        HomeExplain = AddFlag(Home, "--explain", null, "instead, show what each path Pen manages there follows, " +
            "what the home changed or deleted, and what the next refresh would do, changing nothing");
        HomeReset = AddCommand(Home, "reset",
            "put back one path Pen manages in the home, discarding the home's own version", HomeResetDetails);
        HomeResetPath = new Argument<string?>("path")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "the path (required), relative to the sandbox home, as pen home --explain shows it",
        };
        HomeReset.Arguments.Add(HomeResetPath);
        HomeReset.Validators.Add(result =>
        {
            if (result.GetResult(HomeResetPath) is not { Tokens: [{ Value: var path }] })
                result.AddError("missing the path");
            else if (path.StartsWith('-'))
                result.AddError($"unknown option \"{path}\"");
        });

        Worktree = AddCommand("worktree",
            "manage this repo's worktrees from the host: pen worktree list, add or remove", WorktreeDetails);
        // Never invoked: the parser refuses pen worktree without a subcommand, with Pen's own message.
        Worktree.SetAction(_ => 0);
        WorktreeList = AddCommand(Worktree, "list",
            "list the main checkout and linked worktrees, with their branches and sessions", WorktreeListDetails);
        WorktreeList.Aliases.Add("ls");
        WorktreeListNoHeader = AddFlag(WorktreeList, "--no-header", null, "leave out the table's header row");
        WorktreeAdd = AddCommand(Worktree, "add",
            "create a linked worktree, pausing this repo's sessions for the Git calls", WorktreeAddDetails);
        WorktreeAddPath = new Argument<string?>("path")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "where to create it (required), beside the repo as ../<repo>-<branch>; it mustn't " +
                "exist yet",
        };
        WorktreeAddCommitIsh = new Argument<string?>("commit-ish")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "what to check out; without it, a branch named after the path, made from HEAD if it " +
                "doesn't exist, or HEAD detached with --detach",
        };
        WorktreeAdd.Arguments.Add(WorktreeAddPath);
        WorktreeAdd.Arguments.Add(WorktreeAddCommitIsh);
        // Zero or one value, so a missing one gets Pen's own message.
        WorktreeAddBranch = new Option<string?>("-b")
        {
            Arity = ArgumentArity.ZeroOrOne,
            HelpName = "branch",
            Description = "create this branch at <commit-ish> (or HEAD) and check it out, without tracking",
        };
        WorktreeAdd.Options.Add(WorktreeAddBranch);
        WorktreeAddDetach = AddFlag(WorktreeAdd, "--detach", null, "check out <commit-ish> (or HEAD) on no branch");
        WorktreeAdd.Validators.Add(ValidateWorktreeAdd);
        WorktreeRemove = AddCommand(Worktree, "remove",
            "remove a linked worktree, pausing this repo's sessions for the Git call", WorktreeRemoveDetails);
        WorktreeRemove.Aliases.Add("rm");
        WorktreeRemovePath = new Argument<string?>("path")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "the linked worktree to remove (required)",
        };
        WorktreeRemove.Arguments.Add(WorktreeRemovePath);
        WorktreeRemoveForce = AddFlag(WorktreeRemove, "--force", null,
            "remove it even with changes or untracked files, which are lost");
        WorktreeRemove.Validators.Add(ValidateWorktreeRemove);

        Sign = AddCommand("sign", "on the host: re-sign unpushed commits with your key", SignDetails);
        SignBase = new Argument<string?>("base")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "the commits after it, up to HEAD, are re-signed",
        };
        Sign.Arguments.Add(SignBase);
        Sign.Validators.Add(result =>
        {
            if (result.GetResult(SignBase) is { Tokens: [{ Value: var value }] } && value.StartsWith('-'))
                result.AddError($"unknown option \"{value}\"");
        });

        Clean = AddCommand("clean",
            "start this project's sandbox fresh; with --stale, clean up what's left behind", CleanDetails);
        CleanStale = AddFlag(Clean, "--stale", null, "instead, across every project, remove what projects you " +
            "have moved or deleted left behind (sandbox, project-layer images, approvals and logs) and tools " +
            "images built on an old base image");

        Completion = AddCommand(
            "completion", "print the tab completion script for bash, zsh or fish", CompletionDetails);
        // Never invoked: the parser refuses pen completion without a shell, with Pen's own message.
        Completion.SetAction(_ => 0);
        CompletionBash = AddCommand(Completion, "bash", "print the script for bash", CompletionScriptDetails);
        CompletionZsh = AddCommand(Completion, "zsh", "print the script for zsh", CompletionScriptDetails);
        CompletionFish = AddCommand(Completion, "fish", "print the script for fish", CompletionScriptDetails);
        CompletionQuery = AddCommand(Completion, "query", "print what the last word could be, for the scripts",
            CompletionQueryDetails);
        CompletionQuery.Hidden = true;
        CompletionQueryWords = new Argument<string[]>("word")
        {
            Arity = ArgumentArity.ZeroOrMore,
            Description = "every word after pen up to the cursor, after a --; the last, which may be empty, is the " +
                "one to complete",
        };
        CompletionQuery.Arguments.Add(CompletionQueryWords);
    }

    /// <summary>Gets the root command: running a command or a shell, and the subcommands under it.</summary>
    public RootCommand Root { get; }

    /// <summary>Gets the recipes --tool values are parsed against.</summary>
    public RecipeCatalog Catalog { get; }

    /// <summary>Gets the options for running given before the command (pen --docker claude).</summary>
    public RunOptionSet RootOptions { get; }

    /// <summary>Gets the command to run, everything from its name on.</summary>
    public Argument<string[]> RootCommandLine { get; }

    /// <summary>Gets the help option, -h or --help, in every command.</summary>
    public HelpOption Help { get; }

    public VersionOption Version { get; }

    /// <summary>Gets pen run: running a command whose name is also a subcommand's.</summary>
    public SclCommand Run { get; }

    /// <summary>Gets the options for running given after run (pen run --docker claude).</summary>
    public RunOptionSet RunOptions { get; }

    /// <summary>Gets pen run's command to run, everything from its name on.</summary>
    public Argument<string[]> RunCommandLine { get; }

    /// <summary>Gets pen attach: running a command, or a shell, in a running session.</summary>
    public SclCommand Attach { get; }

    /// <summary>Gets pen attach's --session: the session's ID, none or one.</summary>
    public Option<string?> AttachSession { get; }

    /// <summary>What's wrong when --session is given without its ID.</summary>
    public const string AttachSessionMissing = "--session: missing the session's ID";

    /// <summary>Gets pen attach's command to run, everything from its name on.</summary>
    public Argument<string[]> AttachCommandLine { get; }

    public SclCommand Tools { get; }

    public SclCommand Upgrade { get; }

    public Option<bool> NoCache { get; }

    public SclCommand Allow { get; }

    /// <summary>Gets pen allow's domains, lowercased and without duplicates.</summary>
    public Argument<string[]> AllowDomains { get; }

    public Option<bool> AllowGlobal { get; }

    public Option<bool> AllowDefaults { get; }

    public SclCommand Deny { get; }

    /// <summary>Gets pen deny's domains, lowercased and without duplicates.</summary>
    public Argument<string[]> DenyDomains { get; }

    public Option<bool> DenyGlobal { get; }

    /// <summary>Gets pen watch: showing running sessions' egress decisions and answering held requests.</summary>
    public SclCommand Watch { get; }

    public Option<bool> WatchAll { get; }

    public Option<bool> WatchNoAsk { get; }

    public Option<bool> WatchNoNotify { get; }

    public Option<bool> WatchVerbose { get; }

    public SclCommand Init { get; }

    public SclCommand Trust { get; }

    public Option<bool> TrustYes { get; }

    public Option<bool> TrustList { get; }

    /// <summary>Gets pen ps, also called pen ls and pen list.</summary>
    public SclCommand Ps { get; }

    public Option<bool> PsNoHeader { get; }

    /// <summary>Gets pen home: printing this repo's sandbox home on the host.</summary>
    public SclCommand Home { get; }

    /// <summary>Gets pen home --explain: showing what Pen manages in the home, changing nothing.</summary>
    public Option<bool> HomeExplain { get; }

    /// <summary>Gets pen home reset: putting back one path Pen manages in the home.</summary>
    public SclCommand HomeReset { get; }

    /// <summary>Gets pen home reset's path: required, though the parser takes none so Pen can say so.</summary>
    public Argument<string?> HomeResetPath { get; }

    /// <summary>Gets pen worktree, which only groups its subcommands.</summary>
    public SclCommand Worktree { get; }

    /// <summary>Gets pen worktree list (or ls): listing this repo's checkouts without running Git.</summary>
    public SclCommand WorktreeList { get; }

    public Option<bool> WorktreeListNoHeader { get; }

    /// <summary>Gets pen worktree add: making a linked worktree with the repo's sessions paused.</summary>
    public SclCommand WorktreeAdd { get; }

    /// <summary>Gets pen worktree add's path: required, though the parser takes none so Pen can say so.</summary>
    public Argument<string?> WorktreeAddPath { get; }

    /// <summary>Gets pen worktree add's commit-ish: none or one.</summary>
    public Argument<string?> WorktreeAddCommitIsh { get; }

    /// <summary>Gets pen worktree add's -b: the branch to create.</summary>
    public Option<string?> WorktreeAddBranch { get; }

    public Option<bool> WorktreeAddDetach { get; }

    /// <summary>Gets pen worktree remove (or rm): removing a linked worktree with the repo's sessions paused.</summary>
    public SclCommand WorktreeRemove { get; }

    /// <summary>Gets pen worktree remove's path: required, though the parser takes none so Pen can say so.</summary>
    public Argument<string?> WorktreeRemovePath { get; }

    public Option<bool> WorktreeRemoveForce { get; }

    public SclCommand Sign { get; }

    /// <summary>Gets pen sign's base: none or one.</summary>
    public Argument<string?> SignBase { get; }

    public SclCommand Clean { get; }

    public Option<bool> CleanStale { get; }

    /// <summary>Gets pen completion, which only groups its subcommands.</summary>
    public SclCommand Completion { get; }

    public SclCommand CompletionBash { get; }

    public SclCommand CompletionZsh { get; }

    public SclCommand CompletionFish { get; }

    /// <summary>Gets pen completion query, hidden: what the scripts run on each Tab.</summary>
    public SclCommand CompletionQuery { get; }

    /// <summary>Gets pen completion query's words: the command line to complete, without pen.</summary>
    public Argument<string[]> CompletionQueryWords { get; }

    /// <summary>Writes what a help or version request asks for to <paramref name="output"/>.</summary>
    /// <returns>The exit code: 0.</returns>
    /// <remarks>
    /// Nothing else is invoked through System.CommandLine. Synchronous invocation registers no signal handlers,
    /// and its exception handler is off, so Pen's own handling applies.
    /// </remarks>
    public static int InvokeBuiltin(ParseResult result, TextWriter output) =>
        result.Invoke(new InvocationConfiguration
        {
            Output = output,
            EnableDefaultExceptionHandler = false,
            ProcessTerminationTimeout = null,
        });

    /// <summary>Chooses the width help is wrapped at.</summary>
    /// <returns>
    /// The terminal's width when it's at least <see cref="MinHelpWidth"/>, otherwise <see cref="DefaultHelpWidth"/>.
    /// </returns>
    public static int ChooseHelpWidth(int? terminalWidth) =>
        terminalWidth >= MinHelpWidth ? terminalWidth.Value : DefaultHelpWidth;

    /// <summary>Checks whether <paramref name="result"/> shows help: -h or --help given before the command.</summary>
    /// <remarks>
    /// The parser's action is the last of help and version given, so help with version is help either way round.
    /// </remarks>
    public bool AsksForHelp(ParseResult result) =>
        result.Action is DetailedHelpAction || (IsVersion(result.Action) && result.GetResult(Help) is not null);

    /// <summary>Checks whether <paramref name="action"/> shows Pen's version.</summary>
    public static bool IsVersion(CommandLineAction? action) => action is VersionAction;

    private SclCommand AddCommand(string name, string description, string details) =>
        AddCommand(Root, name, description, details);

    private SclCommand AddCommand(SclCommand parent, string name, string description, string details)
    {
        var command = new SclCommand(name, description);
        parent.Subcommands.Add(command);
        _details[command] = details;
        return command;
    }

    /// <summary>
    /// Refuses pen worktree add without its path or -b's branch, with -b and --detach both, or with a value that
    /// starts with -: Git would take one passed on to its children as an option.
    /// </summary>
    private void ValidateWorktreeAdd(CommandResult result)
    {
        foreach (var argument in new Argument[] { WorktreeAddPath, WorktreeAddCommitIsh })
        {
            if (result.GetResult(argument) is { Tokens: [{ Value: var value }] } && value.StartsWith('-'))
            {
                result.AddError($"unknown option \"{value}\"");
                return;
            }
        }
        if (result.GetResult(WorktreeAddBranch) is { } branch)
        {
            if (branch.Tokens is not [{ Value: var name }])
            {
                result.AddError("-b: missing the branch");
                return;
            }
            if (name.StartsWith('-'))
            {
                result.AddError($"-b: a branch name can't start with -: \"{name}\"");
                return;
            }
            if (result.GetResult(WorktreeAddDetach) is not null)
            {
                result.AddError("-b and --detach don't go together");
                return;
            }
        }
        if (result.GetResult(WorktreeAddPath) is not { Tokens.Count: > 0 })
            result.AddError("missing the path");
    }

    /// <summary>
    /// Refuses pen worktree remove without its path, or with a path that starts with -: Git would take it as an
    /// option.
    /// </summary>
    private void ValidateWorktreeRemove(CommandResult result)
    {
        if (result.GetResult(WorktreeRemovePath) is not { Tokens: [{ Value: var path }] })
            result.AddError("missing the path");
        else if (path.StartsWith('-'))
            result.AddError($"unknown option \"{path}\"");
    }

    /// <summary>Creates --docker, --port and --tool for one place they can go.</summary>
    private static RunOptionSet CreateRunOptions(RecipeCatalog catalog, string docker, string port, string tool) => new(
        CreateFlag("--docker", "-d", docker),
        new Option<List<int>>("--port", "-p") { Description = port, HelpName = "n", CustomParser = ParsePorts },
        new Option<List<ToolSpec>>("--tool", "-t")
        {
            Description = tool,
            HelpName = "spec",
            CustomParser = result => ParseTools(result, catalog),
        },
        catalog);

    /// <summary>Creates the argument holding the command to run.</summary>
    /// <remarks>
    /// It takes at most 100,000 values, the most System.CommandLine allows (<see cref="ArgumentArity.ZeroOrMore"/>);
    /// the parser leaves any more unmatched.
    /// </remarks>
    private static Argument<string[]> CreateCommandLine(string description) => new("cmd")
    {
        Arity = ArgumentArity.ZeroOrMore,
        Description = description,
    };

    /// <summary>Creates an option that's on or off, given without a value.</summary>
    /// <remarks>
    /// Arity zero, since the default would take a following true or false as its value (pen -d false claude runs
    /// false claude).
    /// </remarks>
    private static Option<bool> CreateFlag(string name, string? alias, string description)
    {
        var flag = alias is null ? new Option<bool>(name) : new Option<bool>(name, alias);
        flag.Arity = ArgumentArity.Zero;
        flag.Description = description;
        return flag;
    }

    private static Option<bool> AddFlag(SclCommand command, string name, string? alias, string description)
    {
        var flag = CreateFlag(name, alias, description);
        command.Options.Add(flag);
        return flag;
    }

    /// <summary>Adds the domains argument of pen allow or pen deny (<paramref name="command"/>).</summary>
    private static Argument<string[]> AddDomains(
        SclCommand command,
        string description,
        bool allowStar,
        Func<string?> startDir)
    {
        var domains = new Argument<string[]>("domain")
        {
            Arity = ArgumentArity.ZeroOrMore,
            Description = description,
            CustomParser = result => ParseDomains(result, command.Name, allowStar, startDir),
        };
        command.Arguments.Add(domains);
        return domains;
    }

    /// <summary>
    /// Parses --port values into <paramref name="ports"/>, in order without duplicates, or says in
    /// <paramref name="error"/> what's wrong with the first value that isn't a port.
    /// </summary>
    public static bool TryParsePorts(
        IEnumerable<string> values,
        out IReadOnlyList<int> ports,
        [NotNullWhen(false)] out string? error)
    {
        var parsed = new List<int>();
        foreach (var value in values)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                || !Port.IsValid(port))
            {
                ports = [];
                error = $"--port: \"{value}\" isn't a port number (1 to 65535)";
                return false;
            }
            if (!parsed.Contains(port))
                parsed.Add(port);
        }
        ports = parsed;
        error = null;
        return true;
    }

    /// <summary>
    /// Parses --tool values into <paramref name="tools"/>, as given, or says in <paramref name="error"/> what's wrong
    /// with the first value that isn't a tool.
    /// </summary>
    public static bool TryParseTools(
        IEnumerable<string> values,
        RecipeCatalog catalog,
        out IReadOnlyList<ToolSpec> tools,
        [NotNullWhen(false)] out string? error)
    {
        var parsed = new List<ToolSpec>();
        foreach (var value in values)
        {
            if (!ToolSpec.TryParse(value, catalog, out var tool, out var invalid))
            {
                tools = [];
                error = $"--tool: {invalid}";
                return false;
            }
            parsed.Add(tool);
        }
        tools = parsed;
        error = null;
        return true;
    }

    private static List<int> ParsePorts(ArgumentResult result)
    {
        if (!TryParsePorts(result.Tokens.Select(token => token.Value), out var ports, out var error))
            result.AddError(error);
        return [.. ports];
    }

    private static List<ToolSpec> ParseTools(ArgumentResult result, RecipeCatalog catalog)
    {
        if (!TryParseTools(result.Tokens.Select(token => token.Value), catalog, out var tools, out var error))
            result.AddError(error);
        return [.. tools];
    }

    /// <summary>Parses the domain arguments of pen allow or pen deny (<paramref name="name"/>).</summary>
    private static string[] ParseDomains(ArgumentResult result, string name, bool allowStar, Func<string?> startDir)
    {
        var domains = new List<string>();
        foreach (var token in result.Tokens)
        {
            if (!TryReadDomain(name, token.Value, allowStar, startDir, out var domain, out var error))
            {
                result.AddError(error);
                return [];
            }
            if (!domains.Contains(domain))
                domains.Add(domain);
        }
        return [.. domains];
    }

    /// <summary>
    /// Reads one domain argument of pen allow or pen deny (<paramref name="name"/>) into <paramref name="domain"/>,
    /// lowercased, or says in <paramref name="error"/> why it's refused (an unknown option, or not a domain).
    /// </summary>
    /// <remarks>
    /// <see cref="EgressDomains.AnyDomain"/> is valid only with <paramref name="allowStar"/>: pen allow's, not pen
    /// deny's. An argument that isn't a domain but names an entry of the start directory gets the advice for a shell
    /// that expanded an unquoted *.
    /// </remarks>
    private static bool TryReadDomain(
        string name,
        string arg,
        bool allowStar,
        Func<string?> startDir,
        out string domain,
        [NotNullWhen(false)] out string? error)
    {
        domain = "";
        error = null;
        if (arg.StartsWith('-'))
        {
            error = $"unknown option \"{arg}\"";
            return false;
        }
        if (arg == EgressDomains.AnyDomain)
        {
            if (!allowStar)
            {
                error = "\"*\" would block everything; remove the allow entries instead";
                return false;
            }
            domain = arg;
            return true;
        }

        var lowered = arg.ToLowerInvariant();
        if (EgressDomains.IsValidDomain(lowered))
        {
            domain = lowered;
            return true;
        }
        error = $"\"{arg}\" isn't a domain (use " +
            "example.com, or .example.com to include its subdomains)";
        if (startDir() is { } dir && ShellGlob.NamesEntry(dir, arg))
            error += "; " + ShellGlob.FormatAdvice(name);
        return false;
    }

    /// <summary>Checks pen allow's options: --defaults alone, or --global with domains.</summary>
    private void ValidateAllow(CommandResult result)
    {
        if (result.GetResult(AllowDefaults) is { } defaults)
        {
            var alone = defaults.IdentifierTokenCount == 1 && result.GetResult(AllowGlobal) is null
                && result.GetResult(AllowDomains) is not { Tokens.Count: > 0 };
            if (!alone)
                result.AddError("--defaults takes nothing else");
            return;
        }
        ValidateGlobal(result, "allow", AllowGlobal, AllowDomains);
    }

    /// <summary>Checks that --global of pen allow or pen deny (<paramref name="name"/>) comes with domains.</summary>
    private static void ValidateGlobal(
        CommandResult result,
        string name,
        Option<bool> global,
        Argument<string[]> domains)
    {
        if (result.GetResult(global) is not null && result.GetResult(domains) is not { Tokens.Count: > 0 })
            result.AddError($"--global: missing the domains to {name}");
    }

    /// <summary>Writes System.CommandLine's help for the command, rewritten, then the command's longer help.</summary>
    /// <remarks>
    /// The width is the terminal's when the help goes to one (<see cref="ChooseHelpWidth"/>), otherwise
    /// <see cref="DefaultHelpWidth"/>, so help that's redirected or captured always looks the same. The longer help
    /// is wrapped at <see cref="DefaultHelpWidth"/> already. System.CommandLine's part is rendered into a buffer and
    /// rewritten (<see cref="HelpText.Rewrite"/>), its section titles styled when stdout is.
    /// </remarks>
    internal sealed class DetailedHelpAction(HelpAction help, IReadOnlyDictionary<SclCommand, string> details)
        : SynchronousCommandLineAction
    {
        public override bool ClearsParseErrors => true;

        public override int Invoke(ParseResult parseResult)
        {
            var output = parseResult.InvocationConfiguration.Output;
            var command = parseResult.CommandResult.Command;
            output.Write(HelpText.Rewrite(RenderSystemHelp(parseResult), color: Out.UsesColor(output)));
            if (details.TryGetValue(command, out var text))
                output.Write(text);
            return 0;
        }

        /// <summary>Renders System.CommandLine's help for the command, at the width it's written at.</summary>
        internal string RenderSystemHelp(ParseResult parseResult)
        {
            var configuration = parseResult.InvocationConfiguration;
            var output = configuration.Output;
            help.MaxWidth = ChooseHelpWidth(Out.ReadTerminalWidth(output));
            using var buffer = new StringWriter();
            configuration.Output = buffer;
            try
            {
                help.Invoke(parseResult);
            }
            finally
            {
                configuration.Output = output;
            }
            return buffer.ToString();
        }
    }

    /// <summary>Writes "pen" and Pen's version, or help when <paramref name="help"/> was given too.</summary>
    /// <remarks>
    /// A version request with anything else but help is a usage error: the parser checks that before invoking this.
    /// </remarks>
    private sealed class VersionAction(HelpOption help) : SynchronousCommandLineAction
    {
        public override bool ClearsParseErrors => true;

        public override int Invoke(ParseResult parseResult)
        {
            // CommandTree's constructor set the help option's action to a DetailedHelpAction, which is synchronous.
            if (parseResult.GetResult(help) is not null)
                return ((SynchronousCommandLineAction)help.Action!).Invoke(parseResult);
            var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            parseResult.InvocationConfiguration.Output.WriteLine("pen " + (version ?? "?"));
            return 0;
        }
    }

    private const string RootDescription = """
        Runs coding agents in a sandbox: a container that sees only this project, the
        tools it needs and the network domains you allow.

        pen [<options>]               interactive shell in this project's sandbox
                                      (your $SHELL if bash, zsh or fish, else bash)
        pen [<options>] <cmd…>        run a command in the sandbox, e.g. pen claude
        pen [<options>] run <cmd…>    same, for a command whose name matches a
                                      subcommand

        The options go before the command: everything from the command's name on is
        passed to it unchanged, so pen claude --help is Claude's help.
        """;

    private const string RootDetails = """
        pen <subcommand> --help shows more about one of them.
        pen allow --defaults lists the domains pen allows out of the box.

        """;

    private const string RunDetails = """
        pen [<options>] [<cmd…>]
        pen [<options>] run [<options>] [--] <cmd…>

        Runs a command in this project's sandbox, or an interactive shell when there's
        none (your $SHELL when it's bash, zsh or fish, otherwise bash), e.g. pen claude,
        pen codex, pen run npm ci. The options go before the command: everything from
        the command's name on is passed to it unchanged, so pen claude --help is
        Claude's help. Use pen run when the command's name is also one of pen's
        subcommands (pen run clean), and pen run -- for one whose name starts with a
        dash.

        Run it from a repo root. Ctrl-C goes to the command; the session ends when it
        exits, and pen then lists any domains the proxy blocked.

        """;

    private const string AttachDetails = """
        pen attach [--session <id>] [<cmd…>]

        Runs a command, or an interactive shell when there's none, in a running
        session's sandbox: in its agent's container, as the agent's user, with the
        same files, network and Docker. Everything from the command's name on is
        passed to it unchanged; use pen attach -- for one whose name starts with a
        dash. Its exit code is pen attach's. It gets the session's env and the [env]
        in ~/.config/pen/config.toml as it is now, and starts in this directory when
        that's in the session's, otherwise in the session's directory.

        Without --session, the session is the one running in this directory or one
        it's in; when there are several, pen lists them. --session takes an ID from
        pen ps, from any directory. The session runs on until its agent and every
        attached command have exited; a hangup or SIGTERM to pen attach is passed on
        to the command. If pen attach is killed outright, what it started can run on
        until the session ends.

        """;

    private const string ToolsDetails = """
        Lists the agents and tools that --tool and tools = […] in either config.toml can
        name, each with its default version.

        """;

    private const string UpgradeDetails = """
        Rebuilds the base image, always as a new image, then pulls a newer
        Docker-in-Docker image and, if Docker doesn't have it, Pen's proxy image. Agents
        and tools are built on the base, so all of them are rebuilt: the tools and
        agents in your config right away, and run in a project, the approved tools and
        .pen/Dockerfile there (see pen trust); any other set of tools, such as an agent
        a command brings, on its next use. A rebuild installs an agent or tool at latest
        at its newest release, and a pinned one at the version given.
        Logins and config are kept.

        """;

    private const string AllowDetails = """
        pen allow
        pen allow <domain…> [--global]
        pen allow --defaults

        With no arguments, lists domains the proxy blocked in this project's sessions
        (last 7 days) that still aren't allowed. With deny or open egress, it lists
        apart the raw IPs blocked (in open egress, any name blocked anyway, such as one
        that resolves to a private address) and the blocked hosts deny covers now.

        With domains, adds them to allow in .pen/config.toml (creating it if needed),
        approves them for this directory (see pen trust) and applies them to this
        project's running sessions. A leading dot (.example.com) also allows subdomains.
        pen allow '*', quoted so the shell doesn't expand it, allows any domain name
        (never a raw IP, nor a name that resolves to a private address); deny still
        wins over it (see pen deny).

        """;

    private const string DenyDetails = """
        pen deny
        pen deny <domain…> [--global]

        With no arguments, lists the denied domains, the config file each is in, and
        which of pen's defaults or the agents' and tools' domains each takes.

        With domains, adds them to deny in .pen/config.toml (creating it if needed) and
        applies them to this project's running sessions. Deny wins over every allow:
        the defaults, either config.toml, agents' and tools' domains, and '*'. A leading
        dot (.example.com) also denies subdomains; gist.github.com denies one host under
        an allowed .github.com.

        """;

    private const string WatchDetails = """
        pen watch [--all] [--no-ask] [--no-notify] [--verbose]

        Approves blocked requests on demand. While pen watch runs on a terminal, a
        request no rule allows waits up to 45 s for your answer instead of being
        refused, so the agent doesn't fail first. pen watch shows one at a time, rings
        the terminal's bell and sends a desktop notification (--no-notify turns both
        off). Press a key to answer, with no Enter:

          o  let this request through, changing nothing
          s  allow the host in this session until it ends
          p  add the host to allow in the session's .pen/config.toml and approve it
          g  add the host to allow in ~/.config/pen/config.toml
          d  deny the host in this session until it ends
          ⏎  (Enter) refuse this request

        The agent chooses the names it asks for, so read each in full before you allow
        it. Nobody answering in time, or quitting pen watch, refuses the request.

        pen watch also shows each request the proxy refuses, can't reach, or held for an
        answer: the time, the session, the method, host and port, and what happened and
        why. --verbose shows every request allowed too. It watches the sessions started
        in this directory, including later ones; --all watches every project's. With
        --no-ask, or when stdin isn't a terminal, it only shows.

        """;

    private const string InitDetails = """
        Writes .pen/config.toml for this project: a commented template of every project
        setting. Toolchains found in the project's files (global.json, go.mod,
        Cargo.toml, pom.xml, build.gradle and the like) are turned on in tools, and
        secret files found (.env files, keys and certificates, a secrets directory) in
        hide, each with a comment saying what it was found from; everything else stays
        commented. Files and directories host tools run or load (.vscode/, .mcp.json,
        .envrc and the like) are turned on in protect, and the others it knows are
        listed commented. It looks three directories deep at most, and skips dependency
        and build directories such as node_modules. .pen/ is per worktree, so a linked
        worktree gets its own.

        It never overwrites: if .pen/config.toml exists already, edit it instead. Review
        what it wrote, then commit it. The tools it turns on need your approval like any
        other change to .pen/: the next session asks, or run pen trust.

        """;

    private const string TrustDetails = """
        .pen/ can be written by an agent, so what it asks for needs your approval first:
        allow domains not already allowed, tools with the domains they bring,
        docker = true, a github_owner that differs from origin's, and a .pen/Dockerfile
        with the rest of .pen/ it builds from.
        pen trust lists what's new in this directory and asks, as a session would.
        --yes approves it without asking and --list only lists what needs approval, so
        the two don't go together. Approved values aren't asked about again; a changed
        .pen/Dockerfile or other file there is. Approvals are per directory, but Pen
        copies what one other checkout of the repo approved, when .pen/ asks for
        exactly that, and asks about the rest. --list copies nothing and only reports
        it on stderr.

        """;

    private const string PsDetails = """
        Lists the sessions of every project, those whose pen has exited before
        ending them included: the project's directory, the session's id (its
        containers are named pen-<dir>-<hash>-<id>-…), docker for a session with
        Docker-in-Docker, open for one whose egress is open (allow = ["*"]), its
        ports and tools, how long it has been running, and its command, in aligned
        columns on a terminal and separated by tabs when piped. An id is marked
        (paused) while its session is paused, (pen exited) once its pen has exited,
        and (N attached) while N pen attach commands run in it, in one mark where
        several apply, as in (pen exited, 1 attached). The table starts with a
        header row, which --no-header leaves out.

        """;

    private const string HomeDetails = """
        pen home
        pen home --explain
        pen home reset <path>

        Prints the host path of this repo's sandbox home, ~ in the sandbox:
        ~/.local/state/pen/<key>/home. A repo's linked worktrees and sessions share it.
        If no session has made it yet, pen says so and prints the path anyway. It
        warns about Git repos in the home and its agent config directories, and never
        creates or changes the home.

        With --explain, it shows what Pen manages in the home: which source each path
        follows (Pen's defaults, files [home].inherit selects from your home, or your
        seed in ~/.config/pen/home), what the home changed or deleted, which Pen keeps
        until pen home reset, and what the next refresh would do, staging the sources
        privately and removing them afterwards. It shows paths only, never what's in
        a file. It changes nothing, even with sessions running, and says when the
        refresh waits for them to end.

        The agent wrote everything there, so treat it as untrusted: keep host git, IDEs
        and Git-aware shell prompts out of it. To run a program named home in the
        sandbox, use pen run home.

        """;

    private const string HomeResetDetails = """
        Puts back one path Pen manages in this repo's sandbox home, as pen home
        --explain names it: the source's file in place of the home's own version or
        deletion, or, where no source has it any more, the home's copy removed and
        forgotten. For a directory the home deleted or replaced, what's missing below
        it comes back, and files the home made again there, or changed, are kept.

        As pen clean does, it first ends the repo's sessions whose Pen has exited. It
        refuses while a session of the repo still runs or can't be ended, or any of its
        containers is left, and where it can't read the path's sources in full, keeping
        the home's version. It never removes a directory with something in it, nor
        anything Pen doesn't manage.

        """;

    private const string WorktreeDetails = """
        pen worktree list
        pen worktree add <path> [-b <branch> | --detach] [<commit-ish>]
        pen worktree remove <path> [--force]

        Works on this repo's linked worktrees from the host, while sessions run: list
        reads Git's files instead of running Git, and add and remove pause the repo's
        sessions for their Git calls. To run a program named worktree in the sandbox,
        use pen run worktree.

        """;

    private const string WorktreeAddDetails = """
        Creates a linked worktree of this repo at <path>, as git worktree add does,
        while sessions run: Pen pauses every session in the repo (docker pause),
        checks the files they protect and the repo's .git, runs Git, then unpauses
        them, and a paused agent carries on where it was. It refuses while a session
        is starting or ending, or where Docker can't pause one.

        Put worktrees beside the repo (../<repo>-<branch>): Pen refuses a path inside
        a Git working tree, the repo's own included, or inside a directory a sandbox
        writes. Pen doesn't set up tracking; once the sessions have ended, use git
        branch --set-upstream-to. Filters, LFS and submodules are off for the
        checkout, so LFS files stay pointers (run git lfs pull in a session there).
        The checkout comes from refs an agent may have moved, so review it like any
        agent's work. Then start a session there: cd <path> && pen claude.

        """;

    private const string WorktreeRemoveDetails = """
        Removes a linked worktree of this repo, as git worktree remove does, while
        sessions run: Pen pauses every session in the repo (docker pause), checks the
        files they protect and the worktree, runs Git, then unpauses them. It refuses
        while a session runs in that worktree, while one is starting or ending in the
        repo, or where Docker can't pause one. It never removes the main checkout, nor
        a worktree with another checkout of the repo, or a directory a sandbox writes,
        inside it, nor one inside a directory another repo's sandbox writes.

        Without --force, Git refuses a worktree with changes or untracked files. If Git
        can't delete everything (an agent made a directory read-only, say), Pen removes
        what's left. Then it removes the worktree's Docker-in-Docker volume and
        approvals. The branch stays. A worktree whose directory is already gone has
        just its entry in .git/worktrees removed.

        """;

    private const string WorktreeListDetails = """
        Prints a header row (PATH, BRANCH, STATE; --no-header leaves it out), then a
        line for each checkout of this repo, the main checkout first, then its linked
        worktrees by path. Each line has the path, the branch ((detached) for a
        commit, (unknown) when HEAD can't be read) and the state, in aligned columns
        on a terminal and separated by tabs when piped:

          running     a session runs there, under a live pen (an open session
                      whose pen died, as pen ps shows, doesn't count)
          idle        no session runs there
          prunable    its directory is gone; pen worktree remove <path>, or git
                      worktree prune between sessions, removes the entry
          unreadable  its entry in .git/worktrees can't be read, so the entry's own
                      path is shown

        It works the same from the main checkout or any of its worktrees, and reads
        .git/worktrees as files, never running Git, so it's safe while sessions run.
        A session can rewrite the entries of worktrees made after it started, so treat
        what's shown as the agent's word. Control characters are shown escaped (\t,
        \n, \x1b), so a path or branch can't add a field or a line. Past 1000 entries
        it stops with a warning on stderr and still exits 0.

        """;

    private const string SignDetails = """
        Re-creates the commits in <base>..HEAD with your own signature, using your
        normal git signing setup, so agent commits (unsigned in the sandbox) can be
        pushed signed. Trees, authors and messages are kept; hashes change, and the
        old commits stay in the reflog. Runs on the host, not in the sandbox.

        <base> defaults to the branch's upstream (or origin/HEAD). pen refuses to
        rewrite commits that are already on a remote branch, and won't run while a
        session is open in this directory or pen clean runs. It doesn't refuse for a
        session in another worktree of the repo, but that session's agent can change
        what pen sign reads, so wait for it to end too.

        """;

    private const string CleanDetails = """
        pen clean
        pen clean --stale

        With no arguments, starts this project's sandbox fresh, after asking: removes
        its sandbox home in ~/.local/state/pen (agent logins and config, shell
        history) and its Docker-in-Docker images. The project's files,
        ~/.config/pen, the project's approvals (pen trust) and blocked-domain logs
        (pen allow), and the NuGet cache in ~/.cache/pen, which every project shares,
        are kept. A repo's linked worktrees share the sandbox, so it refuses while a
        session or pen sign runs in the main checkout or any of its worktrees.

        With --stale, projects still in use are listed and left alone. A project whose
        directory is gone may be on a volume that isn't mounted: mount it first.
        Projects pen hasn't run in since it began recording their directories are
        listed with the commands to remove them by hand, never removed. A project with
        an open session is skipped. What it would remove is listed on stderr, and it
        asks before removing any of it.

        """;

    private const string CompletionDetails = """
        pen completion bash
        pen completion zsh
        pen completion fish

        Prints a script that makes Tab complete pen's subcommands, options, agents,
        tools, session IDs and worktree paths. Turn it on with one line in your shell's
        startup file, then open a new shell:

          bash  in ~/.bashrc (~/.bash_profile on macOS):
                source /dev/stdin <<< "$(pen completion bash)"
          zsh   in ~/.zshrc, after compinit:
                source <(pen completion zsh)
          fish  in ~/.config/fish/config.fish:
                pen completion fish | source

        After the name of the command to run, Tab completes file names only: many
        programs' own completion runs the program, which would be here on the host,
        outside the sandbox. In bash 3.2, macOS's own, Tab also completes file names
        where pen has nothing to offer.

        To run a program named completion in the sandbox, use pen run completion.

        """;

    private const string CompletionScriptDetails = """
        pen completion --help says how to turn completion on with it.

        """;

    private const string CompletionQueryDetails = """
        pen completion query -- <word…>

        Prints files or none, what the shell should offer when no candidate follows,
        then a line for each candidate: the whole word, then a tab and its description.
        The scripts run it on each Tab. It changes nothing and starts no process.

        """;
}

/// <summary>--docker, --port and --tool, the options for running, at one place they can go.</summary>
/// <param name="Docker">--docker or -d.</param>
/// <param name="Port">--port or -p, repeatable; parsed in order without duplicates.</param>
/// <param name="Tool">--tool or -t, repeatable.</param>
/// <param name="Catalog">The recipes --tool values are parsed against.</param>
internal sealed record RunOptionSet(
    Option<bool> Docker,
    Option<List<int>> Port,
    Option<List<ToolSpec>> Tool,
    RecipeCatalog Catalog)
{
    public IReadOnlyList<Option> All => [Docker, Port, Tool];

    /// <summary>Gets the options that take a value, with how their values are checked.</summary>
    public IEnumerable<ValuedOption> Valued =>
    [
        new(Port, "--port: missing the port number",
            values => CommandTree.TryParsePorts(values, out _, out var error) ? null : error),
        new(Tool, "--tool: missing the tool (name or name:version)",
            values => CommandTree.TryParseTools(values, Catalog, out _, out var error) ? null : error),
    ];
}

/// <summary>An option for running that takes a value.</summary>
/// <param name="Option">The option.</param>
/// <param name="Missing">What's wrong when it's given without a value.</param>
/// <param name="FindError">Finds what's wrong with the values given, or returns null.</param>
internal sealed record ValuedOption(Option Option, string Missing, Func<IEnumerable<string>, string?> FindError);

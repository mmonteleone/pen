using System.CommandLine;
using Pen.Tools;

namespace Pen.CommandLine;

/// <summary>A valid command line: what Pen is asked to do, and only what that needs from the arguments.</summary>
/// <remarks>
/// <see cref="CommandParser.Parse"/> makes one from a parse it has validated. Each variant names one operation,
/// so a listing carries no domains and a run no subcommand's flags.
/// </remarks>
internal abstract record CliInvocation;

/// <summary>Runs a command, or a shell, in the project's sandbox: pen [options] [command], or pen run.</summary>
/// <param name="Command">The command to run in the sandbox, exactly as given; empty for a shell.</param>
/// <param name="Docker">Whether --docker was given, before the command or after run.</param>
/// <param name="Ports">The --port values, in order without duplicates.</param>
/// <param name="Tools">The --tool values, canonical.</param>
internal sealed record RunInvocation(
    IReadOnlyList<string> Command,
    bool Docker,
    IReadOnlyList<int> Ports,
    IReadOnlyList<ToolSpec> Tools) : CliInvocation;

/// <summary>pen attach: runs a command, or a shell, in a running session's agent container.</summary>
/// <param name="SessionId">The --session value, exactly as given; null to pick the session running here.</param>
/// <param name="Command">The command to run, exactly as given; empty for a shell.</param>
internal sealed record AttachInvocation(string? SessionId, IReadOnlyList<string> Command) : CliInvocation;

/// <summary>pen watch: shows running sessions' egress decisions as they're made, and asks about held requests.
/// </summary>
/// <param name="All">Whether --all was given: every project's running sessions, not only this directory's.</param>
/// <param name="NoAsk">Whether --no-ask was given: only show, never asking, so no proxy holds a request for it.
/// </param>
/// <param name="NoNotify">Whether --no-notify was given: no bell or desktop notification when a request waits.
/// </param>
/// <param name="Verbose">Whether --verbose was given: a line for every request allowed too, not only those refused,
/// unreachable or held.</param>
internal sealed record WatchInvocation(bool All, bool NoAsk, bool NoNotify, bool Verbose) : CliInvocation;

/// <summary>pen allow &lt;domain…&gt;: adds domains to allow and applies them to running sessions.</summary>
/// <param name="Domains">The domains, lowercased and without duplicates; never empty.</param>
/// <param name="Global">Whether --global was given: the user's config.toml instead of the project's.</param>
internal sealed record AllowDomainsInvocation(IReadOnlyList<string> Domains, bool Global) : CliInvocation;

/// <summary>pen deny &lt;domain…&gt;: adds domains to deny and applies them to running sessions.</summary>
/// <param name="Domains">The domains, lowercased and without duplicates; never empty.</param>
/// <param name="Global">Whether --global was given: the user's config.toml instead of the project's.</param>
internal sealed record DenyDomainsInvocation(IReadOnlyList<string> Domains, bool Global) : CliInvocation;

/// <summary>pen allow without domains: lists the recently blocked domains.</summary>
internal sealed record ListBlockedInvocation : CliInvocation;

/// <summary>pen deny without domains: lists the denied domains.</summary>
internal sealed record ListDeniedInvocation : CliInvocation;

/// <summary>pen allow --defaults: lists the domains Pen allows out of the box.</summary>
internal sealed record ListDefaultDomainsInvocation : CliInvocation;

/// <summary>pen trust: reviews, approves or lists what the project's .pen/ asks for.</summary>
/// <param name="Mode">Review (no flag), approve all (--yes) or list (--list).</param>
internal sealed record TrustInvocation(TrustMode Mode) : CliInvocation;

/// <summary>What pen trust does with what .pen/ asks for.</summary>
internal enum TrustMode
{
    /// <summary>Show it and approve it if the user agrees (pen trust).</summary>
    Review,

    /// <summary>Approve it without asking, for scripts (pen trust --yes).</summary>
    ApproveAll,

    /// <summary>List all of it, however long, and approve nothing (pen trust --list).</summary>
    List,
}

/// <summary>pen clean: starts this project's sandbox fresh.</summary>
internal sealed record CleanInvocation : CliInvocation;

/// <summary>
/// pen clean --stale: removes what moved or deleted projects and old upgrades left, in every project.
/// </summary>
internal sealed record CleanStaleInvocation : CliInvocation;

/// <summary>pen sign: re-signs unpushed commits on the host.</summary>
/// <param name="Base">The base given, exactly as given; null for the default one.</param>
internal sealed record SignInvocation(string? Base) : CliInvocation;

/// <summary>pen upgrade: rebuilds the base image, agents and tools.</summary>
internal sealed record UpgradeInvocation(bool NoCache) : CliInvocation;

/// <summary>pen ps, or pen ls: lists running sessions in every project.</summary>
/// <param name="ShowHeader">Whether the table starts with its header row: false for --no-header.</param>
internal sealed record PsInvocation(bool ShowHeader = true) : CliInvocation;

/// <summary>pen home: prints this repo's sandbox home on the host, or explains what Pen manages there.</summary>
/// <param name="Explain">Whether --explain was given.</param>
internal sealed record HomeInvocation(bool Explain = false) : CliInvocation;

/// <summary>pen home reset: puts back one path Pen manages in this repo's sandbox home.</summary>
/// <param name="Path">The path, exactly as given.</param>
internal sealed record HomeResetInvocation(string Path) : CliInvocation;

/// <summary>pen worktree list: lists this repo's main checkout and linked worktrees.</summary>
/// <param name="ShowHeader">Whether the table starts with its header row: false for --no-header.</param>
internal sealed record WorktreeListInvocation(bool ShowHeader = true) : CliInvocation;

/// <summary>pen worktree add: makes a linked worktree of this repo, pausing its sessions for Git.</summary>
/// <param name="Path">Where to make it, as given.</param>
/// <param name="Branch">The branch -b creates, or null.</param>
/// <param name="Detach">Whether --detach was given, for a detached HEAD.</param>
/// <param name="CommitIsh">The commit to check out, as given, or null for Git's default.</param>
internal sealed record WorktreeAddInvocation(string Path, string? Branch, bool Detach, string? CommitIsh)
    : CliInvocation;

/// <summary>pen worktree remove: removes a linked worktree of this repo, pausing its sessions for Git.</summary>
/// <param name="Path">The worktree, as given.</param>
/// <param name="Force">Whether --force was given, to remove it with changes or untracked files.</param>
internal sealed record WorktreeRemoveInvocation(string Path, bool Force) : CliInvocation;

/// <summary>pen tools: lists the agents and tools Pen can install.</summary>
internal sealed record ToolsInvocation : CliInvocation;

/// <summary>pen init: writes a starting .pen/config.toml.</summary>
internal sealed record InitInvocation : CliInvocation;

/// <summary>pen completion bash, zsh or fish: prints that shell's completion script.</summary>
internal sealed record CompletionScriptInvocation(CompletionShell Shell) : CliInvocation;

/// <summary>A shell Pen has a completion script for.</summary>
internal enum CompletionShell
{
    Bash,
    Zsh,
    Fish,
}

/// <summary>pen completion query: prints what the last word of a command line could be, for the scripts.</summary>
/// <param name="Words">
/// Every word after pen up to the cursor, exactly as given; the last, which may be empty, is the one to complete.
/// </param>
internal sealed record CompletionQueryInvocation(IReadOnlyList<string> Words) : CliInvocation;

/// <summary>Help or the version: pen --help, pen &lt;subcommand&gt; --help, pen --version.</summary>
/// <param name="ParseResult">
/// The parse to invoke (<see cref="CommandTree.InvokeBuiltin"/>) for what it asks for.
/// </param>
internal sealed record BuiltinInvocation(ParseResult ParseResult) : CliInvocation;

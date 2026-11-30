using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Pen.Platform;

namespace Pen.Signing;

/// <summary>Runs git on the host, with overrides that keep the repo's own config from running anything.</summary>
/// <remarks>
/// <para>
/// Every git call Pen makes on the host goes through here. Each one gets command-line overrides, which beat repo
/// config, so nothing in the repo's config runs a program on the host: no hooks (update-ref runs
/// reference-transaction), no fsmonitor, no pager, and no lazy fetch from a promisor remote for an object the
/// agent deleted. Replace refs are off too, so an object read by its hash is that object's own bytes. That doesn't
/// cover history walks: .git/info/grafts and .git/shallow can still change which parents one follows.
/// </para>
/// <para>
/// core.hooksPath doesn't cover the hooks Git 2.54 and later run from config (hook.&lt;name&gt;.command), so each
/// call also turns those off: every hook event by its switch, and every hook the config names by name, listed just
/// before the call by a <c>git config</c> that reads the config exactly as the call will (see
/// <see cref="Run(IEnumerable{string}, byte[], IReadOnlyDictionary{string, string})"/>).
/// </para>
/// </remarks>
/// <param name="dir">The repo to run in, or null for a call that reads only global config.</param>
/// <param name="config">Extra "-c key=value" pairs, already split (e.g. the signing settings).</param>
/// <param name="env">Extra environment for every call, such as another HOME, or null for none.</param>
internal sealed class HostGit(string? dir, IReadOnlyList<string> config, IReadOnlyDictionary<string, string>? env)
{
    /// <summary>The overrides in every call, after any -C &lt;dir&gt; and before every other argument.</summary>
    public static readonly IReadOnlyList<string> Overrides =
        ["-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", "--no-pager"];

    // Host env that would point git at another repo than the one named here, or (GIT_CONFIG_PARAMETERS, which Git
    // reads after GIT_CONFIG_COUNT) turn a hook or filter driver back on. GIT_CONFIG makes git config read only that
    // file while every other command reads the repo's config, so the hook listing would miss hooks that still run.
    private static readonly string[] ScrubbedEnv =
    [
        "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_NAMESPACE", "GIT_PAGER", "PAGER", "GIT_CONFIG_PARAMETERS",
        "GIT_CONFIG",
    ];

    private static readonly string[] ForcedEnv = ["GIT_NO_LAZY_FETCH", "GIT_NO_REPLACE_OBJECTS"];

    /// <summary>
    /// The settings in every call of a HostGit made by <see cref="WithoutFilters"/>, after the overrides: no tracking
    /// set up in .git/config for a branch Git creates, no submodules checked out, and the worktree's paths in
    /// .git/worktrees written absolute (relative ones make Git ≥2.48 add extensions.relativeWorktrees to
    /// .git/config).
    /// </summary>
    public static readonly IReadOnlyList<string> CheckoutSettings =
    [
        "-c", "branch.autoSetupMerge=false", "-c", "submodule.recurse=false", "-c", "worktree.useRelativePaths=false",
    ];

    /// <summary>
    /// The start of a <c>git log</c> that prints exactly the commits given one per line on stdin, in that order,
    /// without signature output or notes; a --format argument follows.
    /// </summary>
    public static readonly IReadOnlyList<string> LogEachArgs =
        ["log", "--no-walk=unsorted", "--stdin", "--no-show-signature", "--no-notes"];

    private readonly string? _dir = dir;
    private readonly IReadOnlyList<string> _config = config;
    private readonly IReadOnlyDictionary<string, string>? _env = env;

    /// <summary>
    /// Gets the filter drivers every call turns off, with <see cref="CheckoutSettings"/>, or null for a HostGit that
    /// isn't for a checkout (<see cref="WithoutFilters"/>).
    /// </summary>
    private IReadOnlyList<string>? FilterDrivers { get; init; }

    /// <summary>
    /// Gets the hooks every call turns off by name besides those its own config names (<see cref="WithHooksOff"/>).
    /// </summary>
    private IReadOnlyList<string> OtherHooks { get; init; } = [];

    /// <summary>Creates a HostGit for <paramref name="dir"/> with no extra settings or environment.</summary>
    public HostGit(string? dir)
        : this(dir, [], null)
    {
    }

    /// <summary>A HostGit for global-config reads: it runs from /, so no repo is discovered at all.</summary>
    public static HostGit Global { get; } = new(null);

    /// <summary>Creates a HostGit like this one with <paramref name="config"/> added after its own settings.</summary>
    /// <remarks>
    /// Git takes -c settings over the GIT_CONFIG_COUNT ones that turn hooks and filter drivers off, so
    /// <paramref name="config"/> mustn't name a hook or filter driver setting.
    /// </remarks>
    public HostGit WithConfig(IReadOnlyList<string> config) =>
        new(_dir, [.. _config, .. config], _env) { FilterDrivers = FilterDrivers, OtherHooks = OtherHooks };

    /// <summary>
    /// Creates a HostGit like this one for a checkout Pen makes while an agent may have written what's checked out:
    /// every filter driver in <paramref name="drivers"/> is off, and so are LFS smudging, tracking, submodules and
    /// relative worktree paths (<see cref="CheckoutSettings"/>). Hooks are off in every call.
    /// </summary>
    /// <param name="drivers">
    /// What <see cref="FindFilterDrivers"/> found in the config the call reads: run it in the same dir, since config
    /// differs by worktree (config.worktree, includeIf "onbranch:").
    /// </param>
    /// <remarks>
    /// GIT_NO_LAZY_FETCH stays set, so a checkout from a partial (blobless) clone fails rather than fetch the blobs it
    /// lacks.
    /// </remarks>
    public HostGit WithoutFilters(IReadOnlyList<string> drivers) =>
        new(_dir, _config, _env) { FilterDrivers = drivers, OtherHooks = OtherHooks };

    /// <summary>
    /// Creates a HostGit like this one whose calls also turn off, by name, <paramref name="hooks"/>: hooks named in
    /// config that a Git process the call starts reads in another dir.
    /// </summary>
    /// <param name="hooks">
    /// What <see cref="FindPrograms"/> found in that dir. git worktree remove, run from the main checkout, starts a
    /// git status in the worktree it removes, which reads that worktree's config.worktree and includeIf conditions,
    /// and can run post-index-change. Each call's own listing reads only the config of the dir it runs in.
    /// </param>
    public HostGit WithHooksOff(IReadOnlyList<string> hooks) =>
        new(_dir, _config, _env) { FilterDrivers = FilterDrivers, OtherHooks = hooks };

    /// <summary>
    /// Lists the filter drivers the config Git reads in this dir names, reading it as a checkout there would:
    /// includes followed, the worktree's own config.worktree and includeIf conditions for its branch included.
    /// </summary>
    /// <returns>What to pass to <see cref="WithoutFilters"/>, in the order found.</returns>
    /// <exception cref="PenException">Git couldn't read the config, or a name can't be passed back to it.</exception>
    public IReadOnlyList<string> FindFilterDrivers() => FindPrograms().FilterDrivers;

    /// <summary>
    /// Lists the filter drivers and hooks the config Git reads in this dir names, reading it as Git run there would,
    /// as <see cref="FindFilterDrivers"/> does.
    /// </summary>
    /// <returns>Their names, in the order found.</returns>
    /// <exception cref="PenException">Git couldn't read the config, or a name can't be passed back to it.</exception>
    public ConfigPrograms FindPrograms()
    {
        var result = WithoutFilters([]).Run(ConfigPrograms.ListArgs);
        if (!result.Ok)
            throw new PenException($"git config --list failed: {result.Stderr.Trim()}");
        return ConfigPrograms.Parse(result.Stdout);
    }

    /// <summary>Builds the full argument list for <c>git</c>.</summary>
    /// <returns>
    /// <c>-C</c> and the dir if there is one, then the overrides, the extra settings and the arguments.
    /// </returns>
    public IReadOnlyList<string> BuildArgs(IEnumerable<string> args)
    {
        var all = new List<string>();
        if (_dir is not null)
            all.AddRange(["-C", _dir]);
        all.AddRange(Overrides);
        if (FilterDrivers is not null)
            all.AddRange(CheckoutSettings);
        all.AddRange(_config);
        all.AddRange(args);
        return all;
    }

    /// <summary>Runs git with <paramref name="args"/>, capturing its output, with every hook in config off.</summary>
    /// <param name="args">The arguments after the overrides and extra settings.</param>
    /// <param name="stdin">What to write to git's stdin, or null to close it straight away.</param>
    /// <param name="env">Environment for this call only, or null for none.</param>
    /// <returns>
    /// git's exit code and output, whether it succeeded or not; or, without running it, a failure (exit code 128)
    /// whose stderr says why, if the hooks in its config couldn't be listed.
    /// </returns>
    /// <remarks>
    /// <para>
    /// First a <c>git config</c> lists the hooks the config names, with the same dir, settings and environment as the
    /// call, so it reads the same files, includes and includeIf conditions; reading config runs no hook. The call
    /// then turns off each one by name and every hook event by its switch (<see cref="ConfigPrograms.Overrides"/>).
    /// Listing for each call, not once, leaves only the moment between the two for a new hook name to appear in the
    /// config, and even then the event switches catch it unless that same change makes an event's name a hook's too
    /// (<see cref="ConfigPrograms.HookEvents"/>).
    /// </para>
    /// <para>
    /// There's no timeout or limit: git runs to its end, however long it takes and however much it writes (a
    /// cat-file of a large blob is held whole).
    /// </para>
    /// </remarks>
    public GitResult Run(
        IEnumerable<string> args,
        byte[]? stdin = null,
        IReadOnlyDictionary<string, string>? env = null)
    {
        if (!TryListHooks(env, out var hooks, out var failure))
            return failure;
        var output = Proc.CaptureBytes(CreateStartInfo(args, env, hooks), stdin);
        return new GitResult(output.ExitCode, output.Stdout, DecodeStderr(output.Stderr));
    }

    /// <summary>Runs git with <paramref name="args"/> and nothing on stdin, capturing its output.</summary>
    /// <returns>git's exit code and output, whether it succeeded or not.</returns>
    public GitResult Run(params string[] args) => Run((IEnumerable<string>)args);

    /// <summary>Runs git and reads its stdout, trimmed.</summary>
    /// <exception cref="PenException">git failed; the message has its error.</exception>
    public string ReadOutput(params string[] args)
    {
        var result = Run(args);
        if (!result.Ok)
            throw new PenException($"git {string.Join(' ', args)} failed: {result.Stderr.Trim()}");
        return result.Text.Trim();
    }

    /// <summary>Runs git and reads the non-empty lines of its stdout.</summary>
    /// <exception cref="PenException">git failed; the message names its subcommand and has its error.</exception>
    public IEnumerable<string> ReadLines(params string[] args)
    {
        var result = Run(args);
        if (!result.Ok)
            throw new PenException($"git {args[0]} failed: {result.Stderr.Trim()}");
        return result.Lines;
    }

    /// <summary>Encodes <paramref name="lines"/> for git's stdin, each ending in a newline.</summary>
    public static byte[] EncodeLines(IEnumerable<string> lines) =>
        Encoding.ASCII.GetBytes(string.Join('\n', lines) + "\n");

    /// <summary>Runs git and reads its stdout, if it succeeds.</summary>
    /// <returns>The trimmed stdout, or null when git fails (e.g. a config key that isn't set).</returns>
    public string? TryReadOutput(params string[] args)
    {
        var result = Run(args);
        return result.Ok ? result.Text.Trim() : null;
    }

    /// <summary>Reads a value from the global git config, following includes, never this repo's config.</summary>
    /// <returns>The value, or null if it isn't set.</returns>
    public string? ReadGlobalValue(string key) =>
        new HostGit(null, [], _env).TryReadOutput("config", "--global", "--includes", "--get", key);

    /// <summary>Checks whether a boolean in the global git config is true, following includes.</summary>
    /// <returns>True only if it's set and git reads it as true.</returns>
    public bool IsGlobalFlagOn(string key) =>
        new HostGit(null, [], _env).TryReadOutput("config", "--global", "--includes", "--type=bool", "--get", key)
            == "true";

    /// <summary>
    /// Lists the hooks the config a call with <paramref name="env"/> reads names, reading it as that call will.
    /// </summary>
    /// <param name="env">The call's own environment, or null for none.</param>
    /// <param name="hooks">The names in hook.&lt;name&gt;.* settings, hook events included.</param>
    /// <param name="failure">What to return for the call instead of running it, if they can't be listed.</param>
    /// <returns>Whether they were listed.</returns>
    private bool TryListHooks(
        IReadOnlyDictionary<string, string>? env,
        out IReadOnlyList<string> hooks,
        [NotNullWhen(false)] out GitResult? failure)
    {
        hooks = [];
        failure = null;
        var output = Proc.CaptureBytes(CreateStartInfo(ConfigPrograms.ListArgs, env, []), stdin: null);
        try
        {
            if (output.ExitCode != 0)
                throw new PenException(DecodeStderr(output.Stderr).Trim());
            hooks = ConfigPrograms.Parse(output.Stdout).Hooks;
            return true;
        }
        catch (PenException exception)
        {
            failure = new GitResult(128, [], "pen didn't run git: it couldn't list the hooks git's config names, " +
                $"to turn them off: {Out.Describe(exception)}\n");
            return false;
        }
    }

    /// <summary>Creates the start info for a call, with the environment every call needs.</summary>
    /// <param name="args">The arguments after the overrides and extra settings.</param>
    /// <param name="env">The call's own environment, or null for none.</param>
    /// <param name="hooks">The hooks the call's config names, to turn off by name.</param>
    private ProcessStartInfo CreateStartInfo(
        IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? env,
        IReadOnlyList<string> hooks)
    {
        var startInfo = Proc.CreateStartInfo("git", BuildArgs(args), _env);
        if (env is not null)
        {
            foreach (var (name, value) in env)
                startInfo.Environment[name] = value;
        }

        foreach (var name in ScrubbedEnv)
            startInfo.Environment.Remove(name);
        foreach (var name in ForcedEnv)
            startInfo.Environment[name] = "1";
        IReadOnlyList<string> allHooks = [.. hooks, .. OtherHooks.Except(hooks, StringComparer.Ordinal)];
        AddConfig(startInfo.Environment, new ConfigPrograms(FilterDrivers ?? [], allHooks).Overrides);
        // Belt and braces with lfs's own driver off: git-lfs reads this too.
        if (FilterDrivers is not null)
            startInfo.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        if (_dir is null)
            startInfo.WorkingDirectory = "/";
        return startInfo;
    }

    /// <summary>
    /// Adds <paramref name="settings"/> to <paramref name="environment"/>'s GIT_CONFIG_COUNT settings, after any
    /// already there, so they win over those and over every config file.
    /// </summary>
    /// <remarks>
    /// A GIT_CONFIG_COUNT that isn't a count (Git would refuse it) is replaced, along with what it counted.
    /// </remarks>
    private static void AddConfig(
        IDictionary<string, string?> environment,
        IReadOnlyList<KeyValuePair<string, string>> settings)
    {
        var first = environment.TryGetValue("GIT_CONFIG_COUNT", out var count)
            && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var inherited)
                ? inherited
                : 0;
        environment["GIT_CONFIG_COUNT"] = (first + settings.Count).ToString(CultureInfo.InvariantCulture);
        for (var index = 0; index < settings.Count; index++)
        {
            var number = (first + index).ToString(CultureInfo.InvariantCulture);
            environment["GIT_CONFIG_KEY_" + number] = settings[index].Key;
            environment["GIT_CONFIG_VALUE_" + number] = settings[index].Value;
        }
    }

    /// <summary>
    /// Decodes git's stderr as Process decodes a redirected stream by default on Unix: UTF-8, unless a byte order
    /// mark at the start says otherwise.
    /// </summary>
    private static string DecodeStderr(byte[] stderr)
    {
        using var reader = new StreamReader(new MemoryStream(stderr), Encoding.Default,
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}

/// <summary>The result of a git call: exit code, raw stdout, and stderr text.</summary>
internal sealed record GitResult(int ExitCode, byte[] Stdout, string Stderr)
{
    /// <summary>Whether git exited with 0.</summary>
    public bool Ok => ExitCode == 0;

    /// <summary>Stdout decoded as UTF-8.</summary>
    public string Text => Encoding.UTF8.GetString(Stdout);

    /// <summary>The non-empty lines of stdout.</summary>
    public IEnumerable<string> Lines => Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}

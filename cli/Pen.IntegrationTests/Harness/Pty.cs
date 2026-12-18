using System.Globalization;

namespace Pen.IntegrationTests.Harness;

/// <summary>Runs pen on a fresh pseudo-terminal through tests/pty-run.py, typing and hanging up on cue.</summary>
internal sealed class Pty
{
    private readonly List<(string Pattern, string Bytes, TimeSpan After)> _sends = [];

    /// <summary>Gets the regex after which the terminal is closed (SIGHUP to its foreground group), if any.</summary>
    public string? HangupOn { get; init; }

    /// <summary>Gets how long pty-run.py waits before it kills the command, if not its default of 120 s.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Gets the file pty-run.py writes pen's PID to once it has started, if any, to signal pen
    /// alone.</summary>
    public string? PidFile { get; init; }

    /// <summary>Gets the file the terminal's output is appended to as it comes, if any, to wait for it while pen
    /// runs.</summary>
    public string? LogFile { get; init; }

    /// <summary>
    /// Gets whether pen runs as a job of an interactive bash, as typed at a prompt, rather than as the terminal's
    /// session leader. Closing the terminal then hangs up bash, which passes SIGHUP on to pen's process group.
    /// </summary>
    public bool InAShell { get; init; }

    /// <summary>
    /// Gets the file pen's exit status is written to once it exits, if any. Pen then runs under an sh that outlives
    /// the terminal's hangup to write it, in pen's process group.
    /// </summary>
    public string? StatusFile { get; init; }

    /// <summary>
    /// Gets whether pen runs under an sh that, once pen exits, prints TERMINAL-RESTORED if the terminal's settings
    /// (stty -g) are as they were before pen started, or TERMINAL-CHANGED, then exits with pen's exit code.
    /// <see cref="PidFile"/> then gets that sh's PID, pen's parent's.
    /// </summary>
    public bool ChecksTerminal { get; init; }

    /// <summary>Writes bytes to the terminal once the output matches, in the order added.</summary>
    /// <param name="pattern">A Python regex for the output so far.</param>
    /// <param name="bytes">The bytes, with Python escapes such as \x03 for Ctrl-C.</param>
    /// <returns>This pty.</returns>
    public Pty SendOn(string pattern, string bytes) => SendOn(pattern, bytes, TimeSpan.Zero);

    /// <summary>Writes bytes to the terminal a while after the output first matches, in the order added.</summary>
    /// <param name="pattern">A Python regex for the output so far.</param>
    /// <param name="bytes">The bytes, with Python escapes such as \x03 for Ctrl-C.</param>
    /// <param name="after">How long after the output first matches they're written.</param>
    /// <returns>This pty.</returns>
    public Pty SendOn(string pattern, string bytes, TimeSpan after)
    {
        _sends.Add((pattern, bytes, after));
        return this;
    }

    /// <summary>Runs pen with these arguments on the terminal, with the pen's HOME and directory.</summary>
    /// <param name="pen">The pen.</param>
    /// <param name="args">Pen's arguments.</param>
    /// <returns>What the terminal showed, and how pen ended.</returns>
    public PtyResult Run(PenCli pen, params string[] args)
    {
        List<string> options = [Path.Combine(IntegrationEnvironment.RepoRoot, "tests", "pty-run.py")];
        foreach (var (pattern, bytes, after) in _sends)
        {
            if (after > TimeSpan.Zero)
            {
                options.AddRange(["--send-after", pattern,
                    after.TotalSeconds.ToString(CultureInfo.InvariantCulture), bytes]);
            }
            else
            {
                options.AddRange(["--send-on", pattern, bytes]);
            }
        }
        if (HangupOn != null)
            options.AddRange(["--hangup-on", HangupOn]);
        if (PidFile != null)
            options.AddRange(["--pid-file", PidFile]);
        if (LogFile != null)
            options.AddRange(["--log", LogFile]);
        if (TimeoutSeconds is { } seconds)
            options.AddRange(["--timeout", seconds.ToString(CultureInfo.InvariantCulture)]);
        var limit = TimeSpan.FromSeconds((TimeoutSeconds ?? 120) * 2 + 30);
        string[] shell = InAShell ? ["bash", "--norc", "--noprofile", "-i", "-c", "\"$@\"; :", "bash"] : [];
        // A trapped HUP is reset to the default in pen, unlike an ignored one.
        string[] status = StatusFile is { } file
            ? ["sh", "-c", "file=$1; shift; trap : HUP; \"$@\"; echo \"$?\" > \"$file\"", "sh", file]
            : [];
        string[] check = ChecksTerminal
            ? ["sh", "-c", """
                settings=$(stty -g)
                "$@"
                code=$?
                if [ "$(stty -g)" = "$settings" ]; then echo TERMINAL-RESTORED; else echo TERMINAL-CHANGED; fi
                exit "$code"
                """, "sh"]
            : [];
        string[] wrapped = [.. shell, .. status, .. check, IntegrationEnvironment.PenPath, .. args];
        var command = pen.Wrap("python3", [.. options, "--", .. wrapped]) with
        {
            Timeout = limit,
        };
        return PtyResult.Parse(command.Run());
    }
}

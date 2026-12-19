using System.Diagnostics;

namespace Pen.Tests;

/// <summary>
/// The completion scripts in real shells, typed to on a pseudo-terminal (tests/pty-run.py), with a stub pen on PATH
/// that logs its arguments and answers a query with fixed lines. Enter then runs the completed line, so the log shows
/// the words it came to.
/// </summary>
public class CompletionShellTests
{
    /// <summary>The shells, each as a name for <see cref="Start"/>.</summary>
    /// <remarks>The strict ones have options set that break a script that relies on the defaults.</remarks>
    public static readonly string[] Shells = ["bash", "bash strict", "zsh", "zsh strict", "zsh fpath", "fish"];

    /// <summary>
    /// What's typed before Tab, the candidate pen answers, the words it's asked about and the words the line has then.
    /// </summary>
    private static readonly (string Typed, string Candidate, string[] Words, string[] Completed)[] Cases =
    [
        ("pen wor", "worktree", ["wor"], ["worktree"]),
        ("pen allow ", "--global", ["allow", ""], ["allow", "--global"]),
        ("pen --tool g", "go", ["--tool", "g"], ["--tool", "go"]),
        ("pen --tool=g", "--tool=go", ["--tool=g"], ["--tool=go"]),
        ("pen --tool=", "--tool=go", ["--tool="], ["--tool=go"]),
        ("pen --tool:g", "--tool:go", ["--tool:g"], ["--tool:go"]),
        ("pen --tool go:1", "go:1.27", ["--tool", "go:1"], ["--tool", "go:1.27"]),
        ("pen --tool go:", "go:1.27", ["--tool", "go:"], ["--tool", "go:1.27"]),
        ("pen --tool go:1 --port=80 cl", "claude", ["--tool", "go:1", "--port=80", "cl"],
            ["--tool", "go:1", "--port=80", "claude"]),
        ("pen attach --session 12", "12ab34cd", ["attach", "--session", "12"], ["attach", "--session", "12ab34cd"]),
        ("pen attach --session=12", "--session=12ab34cd", ["attach", "--session=12"],
            ["attach", "--session=12ab34cd"]),
        ("pen worktree remove ../p", "../pen-x@1", ["worktree", "remove", "../p"],
            ["worktree", "remove", "../pen-x@1"]),
        ("pen worktree remove \"../p", "../pen-x", ["worktree", "remove", "../p"],
            ["worktree", "remove", "../pen-x"]),
        ("true; pen   --tool=g", "--tool=go", ["--tool=g"], ["--tool=go"]),
    ];

    public static TheoryData<string, int> ShellsAndCases
    {
        get
        {
            var data = new TheoryData<string, int>();
            foreach (var shell in Shells)
            {
                for (var i = 0; i < Cases.Length; i++)
                    data.Add(shell, i);
            }
            return data;
        }
    }

    public static TheoryData<string> EveryShell => new(Shells);

    [Theory]
    [MemberData(nameof(ShellsAndCases))]
    public void TheWordsReachTheQueryAsTyped_AndTheCandidateCompletesTheLine(string shell, int index)
    {
        var (typed, candidate, words, completed) = Cases[index];
        using var t = new TempDir();

        Type(t, shell, $"none\n{candidate}\ta: description\n", typed + "\t\r");

        Assert.Equal([FormatQuery(words), Format(completed)], ReadLog(t));
    }

    [Theory]
    [MemberData(nameof(EveryShell))]
    public void FilesOffersFileNames_AndNoneNothing(string shell)
    {
        using var files = new TempDir();
        Type(files, shell, "files\n", "pen claude a-fi\t\r", "a-file");
        Assert.Equal([FormatQuery("claude", "a-fi"), Format("claude", "a-file")], ReadLog(files));

        using var none = new TempDir();
        Type(none, shell, "none\n", "pen allow a-fi\t\r", "a-file");
        // Bash 3.2 has no way to turn file names off for one reply.
        var word = shell.StartsWith("bash") && !HasCompopt() ? "a-file" : "a-fi";
        Assert.Equal([FormatQuery("allow", "a-fi"), Format("allow", word)], ReadLog(none));
    }

    [Theory]
    [MemberData(nameof(EveryShell))]
    public void ARedirectionsFileIsStillCompleted(string shell)
    {
        using var t = new TempDir();
        Type(t, shell, "none\n", "pen ps >a-fi\t\r", "a-file");

        Assert.Equal(Format("ps"), ReadLog(t)[^1]);
        Assert.Equal("OUT\n", File.ReadAllText(Path.Combine(t.Path, "work", "a-file")));
    }

    /// <summary>Neither what pen printed nor what was typed is run, only put on the line.</summary>
    [Theory]
    [MemberData(nameof(EveryShell))]
    public void NothingPrintedOrTypedIsRunOnTab(string shell)
    {
        const string hostile = "$(touch PWNED)\tx: $(touch PWNED) `touch PWNED` %F{red}\n" +
            "`touch PWNED`/x\n(touch PWNED)\n${x:-$(touch PWNED)}/x\n";
        string[] typed =
        [
            "", "$(touch PWNED)", "$(touch PWNED)/x", "\"$(touch PWNED)/x", "`touch PWNED`/x",
            "\"a; (touch PWNED)/x", "'a; (touch PWNED)/x",
            "${x:-$(touch PWNED)}/x", "(touch PWNED)/x", "$(touch PWNED) x", "--tool=$(touch PWNED) ",
        ];
        foreach (var answer in new[] { "none\n" + hostile, "files\n", "none\n$(touch PWNED)\n", "$(touch PWNED)" })
        {
            using var t = new TempDir();
            // Ctrl-U drops each line. Zsh itself runs a substitution typed before Tab, in any command, unless Tab is
            // bound to complete-word, which leaves only the completion.
            var lines = string.Concat(typed.Select(word => $"pen run {word}\t\t\x15"));
            Type(t, shell, answer, lines + "pen done\r", "a-file", shell.StartsWith("zsh") ? "bindkey '^I' complete-word" : "");

            Assert.False(File.Exists(Path.Combine(t.Path, "work", "PWNED")), $"{shell}, answer {answer}");
            Assert.Contains(FormatQuery("run", ""), ReadLog(t));
            Assert.Equal(Format("done"), ReadLog(t)[^1]);
        }
    }

    /// <summary>
    /// make's own completion, which runs make and so the Makefile's $(shell), isn't asked after pen run make.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryShell))]
    public void AnotherProgramsCompletionIsntRun(string shell)
    {
        using var t = new TempDir();
        File.WriteAllText(Path.Combine(t.Sub("work"), "Makefile"), "X := $(shell touch RAN)\na-target:\n\ttrue\n");
        var makesOwn = shell.Split(' ')[0] switch
        {
            "bash" => "_own() { touch RAN; make -npq; }; complete -F _own make",
            "zsh" => "_own() { touch RAN; make -npq }; compdef _own make",
            _ => "complete -c make -a '(touch RAN; make -npq)'",
        };

        // Typed in an open quote too, where a ; or && would start a command of its own if the quote were dropped.
        string[] typed =
        [
            "make ", "make a-t", "\"fix it; make ", "'fix it; make ", "\"fix it && make ", "'fix it && make ",
        ];
        var lines = string.Concat(typed.Select(word => $"pen run {word}\t\t\x15"));
        Type(t, shell, "files\n", lines + "pen done\r", "a-file", makesOwn);

        Assert.False(File.Exists(Path.Combine(t.Path, "work", "RAN")));
        Assert.Contains(FormatQuery("run", "make", ""), ReadLog(t));
    }

    [Theory]
    [MemberData(nameof(EveryShell))]
    public void APenInTheProjectIsntRun_ThePenOnPathIs(string shell)
    {
        using var t = new TempDir();
        WriteExecutable(Path.Combine(t.Sub("work"), "pen"), "#!/bin/sh\ntouch RAN\necho none\n");

        Type(t, shell, "none\ngo\n", "./pen --tool g\t\x15pen done\r");

        Assert.False(File.Exists(Path.Combine(t.Path, "work", "RAN")));
        Assert.Equal([FormatQuery("--tool", "g"), Format("done")], ReadLog(t));
    }

    /// <summary>
    /// Bash 3.2 splits words only at spaces, though it still completes just the part after a : or =, and has no
    /// compopt: the function is called as it would be there, with nounset and errexit on, and leaves nothing behind.
    /// </summary>
    [Fact]
    public void TheBashScriptTakesWordsAsBash32SplitsThem()
    {
        RequireShell("bash");
        using var t = new TempDir();
        Prepare(t, "none\n--tool=go\ngo:1.27\n");
        File.WriteAllText(Path.Combine(t.Path, "run"), """
            set -eu
            source "$1"
            type compopt >/dev/null 2>&1 && enable -n compopt
            call() {
                COMP_LINE=$1 COMP_POINT=${#1} COMP_CWORD=$(($# - 3)) current=$2
                shift 2
                COMP_WORDS=("$@")
                _pen_complete pen "$current" pen
                echo "${COMPREPLY[*]-}"
            }
            call 'pen --tool=g' g pen --tool=g
            call 'pen --tool=' '' pen --tool=
            call 'pen --tool go:1' 1 pen --tool go:1
            state() { compgen -v | grep -v '^before$'; shopt || :; set +o; }
            before=$(state)
            call 'pen --tool=g' g pen --tool=g
            test "$before" = "$(state)"
            """);

        var startInfo = Proc.CreateStartInfo("bash",
            ["--norc", "--noprofile", Path.Combine(t.Path, "run"), Path.Combine(t.Path, "script")]);
        SetEnvironment(startInfo, t);
        var result = Process.RunAndCaptureText(startInfo, TimeSpan.FromSeconds(30));

        Assert.Equal("go\ngo\n1.27\ngo\n", result.StandardOutput);
        Assert.Equal("", result.StandardError);
        Assert.Equal(0, result.ExitStatus.ExitCode);
        Assert.Equal([FormatQuery("--tool=g"), FormatQuery("--tool="), FormatQuery("--tool", "go:1"),
            FormatQuery("--tool=g")], ReadLog(t));
    }

    private static string Format(params string[] words) => string.Concat(words.Select(word => $"<{word}>"));

    private static string FormatQuery(params string[] words) => Format(["completion", "query", "--", .. words]);

    private static string[] ReadLog(TempDir t) => File.ReadAllLines(Path.Combine(t.Path, "log"));

    private static void WriteExecutable(string path, string text)
    {
        File.WriteAllText(path, text);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Writes the stub pen, which answers a query with <paramref name="answer"/> and prints RAN on stderr for anything
    /// else.
    /// </summary>
    private static void Prepare(TempDir t, string answer)
    {
        t.Sub("home");
        File.WriteAllText(Path.Combine(t.Path, "answer"), answer);
        WriteExecutable(Path.Combine(t.Sub("bin"), "pen"), $$"""
            #!/bin/sh
            { for word in "$@"; do printf '<%s>' "$word"; done; echo; } >> '{{t.Path}}/log'
            if [ "$1" = completion ]; then cat '{{t.Path}}/answer'; else echo OUT; echo RAN >&2; fi
            """);
        File.WriteAllText(Path.Combine(t.Path, "script"), Embedded.ReadText("completion/pen.bash"));
    }

    private static void SetEnvironment(ProcessStartInfo startInfo, TempDir t)
    {
        startInfo.WorkingDirectory = t.Sub("work");
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.Environment["PATH"] = Path.Combine(t.Path, "bin") + ":" + Environment.GetEnvironmentVariable("PATH");
        startInfo.Environment["HOME"] = Path.Combine(t.Path, "home");
        startInfo.Environment["ZDOTDIR"] = t.Path;
        startInfo.Environment["TERM"] = "xterm";
        // Fish otherwise asks the terminal about itself first and waits for an answer pty-run.py doesn't give.
        startInfo.Environment["fish_features"] = "no-query-term";
    }

    /// <summary>
    /// Starts <paramref name="shell"/> in work/ with its completion script loaded, types <paramref name="keys"/> at its
    /// prompt and leaves it once pen has run.
    /// </summary>
    /// <param name="t">The directory everything is in.</param>
    /// <param name="shell">One of <see cref="Shells"/>.</param>
    /// <param name="answer">What the stub pen answers a query with.</param>
    /// <param name="keys">What's typed, ending with a line that runs pen.</param>
    /// <param name="file">A file to create in work/, or null.</param>
    /// <param name="setup">A line for the shell's startup file, after the completion script's.</param>
    private static void Type(
        TempDir t, string shell, string answer, string keys, string? file = null, string setup = "")
    {
        RequireShell(shell.Split(' ')[0]);
        Prepare(t, answer);
        if (file is not null)
            File.WriteAllText(Path.Combine(t.Sub("work"), file), "");

        var startInfo = Proc.CreateStartInfo("python3",
            [
                Path.Combine(SourceStyleTests.FindCliDir(), "..", "tests", "pty-run.py"), "--timeout", "60",
                "--send-on", "READY>", Escape(keys), "--send-on", "RAN", @"exit\r", "--",
                .. Start(t, shell, setup),
            ]);
        SetEnvironment(startInfo, t);
        if (shell == "fish")
            startInfo.Environment.Remove("ZDOTDIR");
        var result = Process.RunAndCaptureText(startInfo, TimeSpan.FromSeconds(90));
        Assert.True(result.ExitStatus.ExitCode == 0, $"{shell}: {result.StandardOutput}{result.StandardError}");
    }

    /// <summary>Escapes keys for pty-run.py, which reads Python escapes.</summary>
    private static string Escape(string keys) =>
        string.Concat(keys.Select(key => key is < ' ' or '\\' ? $"\\x{(int)key:x2}" : key.ToString()));

    /// <summary>Writes a shell's startup file, which loads the script as pen completion --help says to.</summary>
    /// <returns>The command that starts the shell with it.</returns>
    private static string[] Start(TempDir t, string shell, string setup)
    {
        var script = Path.Combine(t.Path, "script");
        File.WriteAllText(script, Embedded.ReadText($"completion/pen.{shell.Split(' ')[0]}"));
        var rc = Path.Combine(t.Path, ".zshrc");
        const string compinit = "autoload -Uz compinit; compinit -u -D";
        switch (shell)
        {
            case "bash":
            case "bash strict":
                var bashOptions = shell == "bash" ? "" : "set -euf; IFS=x; shopt -s nocasematch failglob";
                File.WriteAllText(rc,
                    $"PS1='READY> '\nsource /dev/stdin <<< \"$(cat '{script}')\"\n{setup}\n{bashOptions}\n");
                return [FindBash(), "--noprofile", "--rcfile", rc, "-i"];
            case "zsh":
            case "zsh strict":
                var zshOptions = shell == "zsh" ? "" : "setopt ksharrays shwordsplit nounset noglob kshglob globsubst";
                File.WriteAllText(rc,
                    $"PS1='READY> '\n{zshOptions}\n{compinit}\nsource <(cat '{script}')\n{setup}\n");
                return ["zsh", "-d", "-i"];
            case "zsh fpath":
                File.Copy(script, Path.Combine(t.Sub("functions"), "_pen"));
                File.WriteAllText(rc, $"PS1='READY> '\nfpath=('{t.Path}/functions' $fpath)\n{compinit}\n{setup}\n");
                return ["zsh", "-d", "-i"];
            default:
                File.WriteAllText(rc, $"""
                    function fish_prompt; echo -n 'READY> '; end
                    cat '{script}' | source
                    {setup}
                    """);
                return ["fish", "--no-config", "-C", $"source '{rc}'"];
        }
    }

    /// <summary>Finds the bash to test: macOS's own 3.2 there, which is the oldest the script has to work in.</summary>
    private static string FindBash() => OperatingSystem.IsMacOS() ? "/bin/bash" : "bash";

    private static bool HasCompopt() =>
        Process.RunAndCaptureText(FindBash(), ["-c", "type compopt"]).ExitStatus.ExitCode == 0;

    /// <summary>
    /// Skips the test where <paramref name="shell"/> or python3 isn't installed, but fails it in CI, which installs
    /// them all but fish on macOS.
    /// </summary>
    private static void RequireShell(string shell)
    {
        foreach (var program in new[] { shell, "python3" })
        {
            if ((Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
                .Any(dir => File.Exists(Path.Combine(dir, program))))
            {
                continue;
            }
            var mayBeMissing = Environment.GetEnvironmentVariable("CI") is not { Length: > 0 }
                || (program == "fish" && OperatingSystem.IsMacOS());
            Assert.True(mayBeMissing, $"{program} isn't installed");
            Assert.Skip($"{program} isn't installed");
        }
    }
}

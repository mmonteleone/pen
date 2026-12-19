using Pen.CommandLine;
using Pen.Platform;

namespace Pen.Commands;

/// <summary>Runs pen completion bash, zsh or fish: prints the shell's completion script.</summary>
internal sealed class CompletionScriptCommand(CompletionShell shell)
{
    /// <summary>Writes the script to stdout, as it's embedded.</summary>
    /// <returns>0.</returns>
    public int Run()
    {
        var name = shell switch
        {
            CompletionShell.Bash => "completion/pen.bash",
            CompletionShell.Zsh => "completion/pen.zsh",
            CompletionShell.Fish => "completion/pen.fish",
            _ => throw new InvalidOperationException($"no completion script for {shell}"),
        };
        Out.WriteStdout(Embedded.ReadText(name));
        return 0;
    }
}

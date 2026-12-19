namespace Pen.Tests;

public class KeyPressesTests
{
    private static ConsoleKeyInfo Key(char keyChar, ConsoleKey key, bool control = false) =>
        new(keyChar, key, shift: false, alt: false, control);

    /// <summary>Reads lines from <paramref name="keys"/> until the input ends.</summary>
    private static List<string> ReadAll(params ConsoleKeyInfo[] keys)
    {
        var queue = new Queue<ConsoleKeyInfo>(keys);
        var reader = new KeyPresses(() =>
            queue.TryDequeue(out var key) ? key : throw new InvalidOperationException("no more keys"));
        List<string> lines = [];
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines;
    }

    [Fact]
    public void EachPrintableKey_IsALineOfItsOwn()
    {
        Assert.Equal(["o", "S", "?"], ReadAll(
            Key('o', ConsoleKey.O), Key('S', ConsoleKey.S), Key('?', ConsoleKey.Oem2)));
    }

    [Fact]
    public void Enter_IsAnEmptyLine_WhicheverCharacterTheTerminalSends()
    {
        Assert.Equal(["", "", ""], ReadAll(
            Key('\r', ConsoleKey.Enter), Key('\n', ConsoleKey.Enter), Key('\n', default)));
    }

    [Fact]
    public void KeysWithNoCharacterOrAControlOne_AreSkipped()
    {
        Assert.Equal(["d"], ReadAll(
            Key('\0', ConsoleKey.UpArrow),
            Key('\u001b', ConsoleKey.Escape),
            Key('\t', ConsoleKey.Tab),
            Key('\0', ConsoleKey.F1),
            Key('d', ConsoleKey.D)));
    }

    [Fact]
    public void CtrlD_EndsTheInput_DroppingWhatFollows()
    {
        Assert.Equal(["o"], ReadAll(
            Key('o', ConsoleKey.O), Key('\u0004', ConsoleKey.D, control: true), Key('g', ConsoleKey.G)));
    }

    [Fact]
    public void AConsoleThatCantBeReadAsATerminal_EndsTheInput()
    {
        var reader = new KeyPresses(() => throw new InvalidOperationException("stdin is redirected"));
        Assert.Null(reader.ReadLine());
    }
}

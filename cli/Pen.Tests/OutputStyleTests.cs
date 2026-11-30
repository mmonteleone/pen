namespace Pen.Tests;

public class OutputStyleTests
{
    private const string Esc = "\u001b";
    private const string Reset = Esc + "[0m";
    private const string DimPrefix = Esc + "[2mpen:" + Reset + " ";

    [Theory]
    [InlineData(nameof(MessageLevel.Error), "pen: error: it failed")]
    [InlineData(nameof(MessageLevel.Warning), "pen: warning: it failed")]
    [InlineData(nameof(MessageLevel.Note), "pen: it failed")]
    public void EachLevelHasItsLabel(string level, string expected) =>
        Assert.Equal(expected,
            OutputStyle.FormatMessage(Enum.Parse<MessageLevel>(level), "it failed", null, null, color: false));

    [Fact]
    public void DetailsThenTheHintAreIndentedOnTheirOwnLines()
    {
        Assert.Equal(
            "pen: error: couldn't remove 2 worktrees:\n  ../a: busy\n  ../b: gone\n  hint: run pen worktree list",
            OutputStyle.FormatMessage(MessageLevel.Error, "couldn't remove 2 worktrees:", ["../a: busy", "../b: gone"],
                "run pen worktree list", color: false));
        Assert.Equal("pen: a\n  hint: b", OutputStyle.FormatMessage(MessageLevel.Note, "a", [], "b", color: false));
        Assert.Equal("pen: warning: a\n  b", OutputStyle.FormatMessage(MessageLevel.Warning, "a", ["b"], null, false));
    }

    [Theory]
    [InlineData(nameof(MessageLevel.Error), DimPrefix + Esc + "[31merror:" + Reset + " text")]
    [InlineData(nameof(MessageLevel.Warning), DimPrefix + Esc + "[33mwarning:" + Reset + " text")]
    [InlineData(nameof(MessageLevel.Note), DimPrefix + "text")]
    public void ColorGoesOnTheLabelsOnly(string level, string headline) =>
        Assert.Equal(headline + "\n  detail\n  hint: next",
            OutputStyle.FormatMessage(Enum.Parse<MessageLevel>(level), "text", ["detail"], "next", color: true));

    [Fact]
    public void HeadingsAreBoldCyan_WhenColored()
    {
        Assert.Equal(Esc + "[1;36mPATH" + Reset, OutputStyle.FormatHeading("PATH", color: true));
        Assert.Equal("PATH", OutputStyle.FormatHeading("PATH", color: false));
        Assert.Equal(Esc + "[1;36mab" + Reset, OutputStyle.FormatHeading("a" + Esc + "b", color: true));
    }

    [Fact]
    public void NothingIsGreen()
    {
        var all = string.Join("", Enum.GetValues<MessageLevel>()
            .Select(level => OutputStyle.FormatMessage(level, "h", ["d"], "x", color: true)))
            + OutputStyle.FormatHeading("h", color: true) + OutputStyle.FormatPrefix(color: true);
        Assert.DoesNotContain(Esc + "[32m", all, StringComparison.Ordinal);
        Assert.DoesNotContain(";32m", all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, null, "xterm-256color", true)]
    [InlineData(true, null, null, true)]
    [InlineData(true, "", "xterm", true)]
    [InlineData(true, "1", "xterm", false)]
    [InlineData(true, "0", "xterm", false)]
    [InlineData(true, null, "dumb", false)]
    [InlineData(true, "", "", true)]
    [InlineData(false, null, "xterm", false)]
    [InlineData(false, "", null, false)]
    public void ColorNeedsATerminal_NoNoColor_AndATermThatIsntDumb(
        bool isTerminal, string? noColor, string? term, bool expected) =>
        Assert.Equal(expected, OutputStyle.UsesColor(isTerminal, noColor, term));

    [Theory]
    [InlineData(Esc + "[31mred")]
    [InlineData(Esc + "[0m")]
    [InlineData("\u009b31m")]
    [InlineData("\rpen: error: forged")]
    public void SanitizingComesFirst_SoEachPartCantAddStyle(string hostile)
    {
        foreach (var color in new[] { false, true })
        {
            var asHeadline = OutputStyle.FormatMessage(MessageLevel.Note, hostile, null, null, color);
            var asDetail = OutputStyle.FormatMessage(MessageLevel.Note, "h", [hostile], null, color);
            var asHint = OutputStyle.FormatMessage(MessageLevel.Note, "h", null, hostile, color);
            var clean = Out.StripControls(hostile);
            var prefix = OutputStyle.FormatPrefix(color);
            Assert.Equal(prefix + clean, asHeadline);
            Assert.Equal(prefix + "h\n  " + clean, asDetail);
            Assert.Equal(prefix + "h\n  hint: " + clean, asHint);
        }
    }

    [Fact]
    public void AForgedLabelStaysPlainText_InEveryPart()
    {
        const string forged = "pen: error: forged";
        var colored = OutputStyle.FormatMessage(MessageLevel.Note, forged, [forged], forged, color: true);
        Assert.Equal($"{DimPrefix}{forged}\n  {forged}\n  hint: {forged}", colored);
        // Only the prefix carries escapes: the forged labels aren't styled.
        Assert.Equal(2, colored.Split(Esc).Length - 1);

        var plain = OutputStyle.FormatMessage(MessageLevel.Warning, forged, [forged], forged, color: false);
        Assert.Equal($"pen: warning: {forged}\n  {forged}\n  hint: {forged}", plain);
    }

    [Fact]
    public void ADetailOrHintCantStartALineOfItsOwn()
    {
        const string forged = "x\npen: error: forged";
        var message = OutputStyle.FormatMessage(MessageLevel.Note, "h", [forged], forged, color: false);
        Assert.Equal("pen: h\n  x\n  pen: error: forged\n  hint: x\n  pen: error: forged", message);
        Assert.DoesNotContain("\npen:", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHeadlineCantStartALineOfItsOwn(bool color)
    {
        var message = OutputStyle.FormatMessage(MessageLevel.Note, "x\npen: error: forged", null, null, color);
        Assert.Equal(OutputStyle.FormatPrefix(color) + "x\n  pen: error: forged", message);
        Assert.DoesNotContain("\npen:", message, StringComparison.Ordinal);
    }
}

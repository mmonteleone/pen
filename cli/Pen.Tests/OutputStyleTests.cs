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
    [InlineData(nameof(MessageLevel.Ask), "pen: ask: it failed")]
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
    [InlineData(nameof(MessageLevel.Error), DimPrefix + Esc + "[31merror:" + Reset + " text", "  ")]
    [InlineData(nameof(MessageLevel.Warning), DimPrefix + Esc + "[33mwarning:" + Reset + " text", "  ")]
    [InlineData(nameof(MessageLevel.Note), DimPrefix + "text", "  ")]
    [InlineData(nameof(MessageLevel.Ask), DimPrefix + Esc + "[36mask:" + Reset + " text", " ")]
    public void ColorGoesOnTheLabelsOnly_AndAQuestionIndentsOneSpace(string level, string headline, string indent) =>
        Assert.Equal($"{headline}\n{indent}detail\n{indent}hint: next",
            OutputStyle.FormatMessage(Enum.Parse<MessageLevel>(level), "text", ["detail"], "next", color: true));

    [Fact]
    public void ANotification_IsAnOsc777NotifyEndedByABell_ThenABell() =>
        Assert.Equal("\u001b]777;notify;pen watch;a request in repo is waiting for an answer\u0007\u0007",
            OutputStyle.FormatNotification(
                "pen watch", "a request in repo is waiting for an answer", NotificationKind.Osc777, inTmux: false));

    [Fact]
    public void ForITerm2_ANotificationIsOsc9_WithTheTitleBeforeTheBody_ThenABell() =>
        Assert.Equal("\u001b]9;pen watch: a request in repo is waiting for an answer\u0007\u0007",
            OutputStyle.FormatNotification(
                "pen watch", "a request in repo is waiting for an answer", NotificationKind.Osc9, inTmux: false));

    [Fact]
    public void InTmux_ANotificationIsWrappedInPassthrough_WithEachEscDoubled_AndTheBellOutside()
    {
        Assert.Equal("\u001bPtmux;\u001b\u001b]777;notify;pen watch;a request is waiting\u0007\u001b\\\u0007",
            OutputStyle.FormatNotification("pen watch", "a request is waiting", NotificationKind.Osc777, inTmux: true));
        Assert.Equal("\u001bPtmux;\u001b\u001b]9;pen watch: a request is waiting\u0007\u001b\\\u0007",
            OutputStyle.FormatNotification("pen watch", "a request is waiting", NotificationKind.Osc9, inTmux: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForADumbTerminal_ANotificationIsTheBellAlone(bool inTmux) =>
        Assert.Equal("\u0007", OutputStyle.FormatNotification("t", "b", NotificationKind.BellOnly, inTmux));

    [Theory]
    [InlineData("iTerm.app", null, null, nameof(NotificationKind.Osc9))]
    [InlineData(null, "iTerm2", "xterm-256color", nameof(NotificationKind.Osc9))]
    [InlineData("ghostty", "iTerm2", null, nameof(NotificationKind.Osc9))]
    [InlineData("ghostty", null, "xterm-ghostty", nameof(NotificationKind.Osc777))]
    [InlineData("Apple_Terminal", null, null, nameof(NotificationKind.Osc777))]
    [InlineData(null, null, null, nameof(NotificationKind.Osc777))]
    [InlineData(null, null, "dumb", nameof(NotificationKind.BellOnly))]
    [InlineData("iTerm.app", "iTerm2", "dumb", nameof(NotificationKind.BellOnly))]
    public void ITerm2GetsOsc9_ADumbTerminalTheBellAlone_AndEveryOtherTerminalOsc777(
        string? termProgram, string? lcTerminal, string? term, string kind) =>
        Assert.Equal(Enum.Parse<NotificationKind>(kind),
            OutputStyle.ChooseNotification(termProgram, lcTerminal, term));

    [Fact]
    public void ANotification_LosesEveryControlCharacter_AndItsSemicolons()
    {
        const string Title = "t;i\u001b]tle\u0007";
        const string Body = "b;o\u009cdy\n\t \u202e2\u007f;x\r";
        Assert.Equal("\u001b]777;notify;t,i]tle;b,ody 2,x\u0007\u0007",
            OutputStyle.FormatNotification(Title, Body, NotificationKind.Osc777, inTmux: false));
        Assert.Equal("\u001b]9;t,i]tle: b,ody 2,x\u0007\u0007",
            OutputStyle.FormatNotification(Title, Body, NotificationKind.Osc9, inTmux: false));
        // With every ';' gone, an OSC 9 text can't start like a subcommand ("4;...").
        Assert.Equal("\u001b]9;4,1: x\u0007\u0007",
            OutputStyle.FormatNotification("4;1", "x", NotificationKind.Osc9, inTmux: false));
    }

    [Fact]
    public void ANotificationsName_IsSanitized_AndCutTo64Characters()
    {
        Assert.Equal("my,repo", OutputStyle.FormatNotificationName("my;re\u0007po\u001b"));
        var name = new string('a', OutputStyle.MaxNotificationNameLength);
        Assert.Equal(name, OutputStyle.FormatNotificationName(name));
        var cut = OutputStyle.FormatNotificationName(name + "bbb");
        Assert.Equal(new string('a', 63) + "…", cut);
        Assert.Equal(64, cut.Length);
        // A surrogate pair at the cut is dropped whole.
        var emoji = OutputStyle.FormatNotificationName(new string('a', 62) + "😀" + "bbb");
        Assert.Equal(new string('a', 62) + "…", emoji);
    }

    [Fact]
    public void HeadingsAreCapitals_AndCyanWhenColored()
    {
        Assert.Equal(Esc + "[36mPATH" + Reset, OutputStyle.FormatHeading("Path", color: true));
        Assert.Equal("PATH", OutputStyle.FormatHeading("Path", color: false));
        Assert.Equal(Esc + "[36mAB" + Reset, OutputStyle.FormatHeading("a" + Esc + "b", color: true));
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

    private static readonly IReadOnlyList<IReadOnlyList<string>> Rows = [["a", "", "x"], ["long-name", "y", ""]];

    [Fact]
    public void ATableAlignsItsColumns_WithTwoSpaces_AndNoTrailingSpaces()
    {
        var table = OutputStyle.FormatTable(["NAME", "B", "C"], Rows, "  ", showHeader: true, color: false);
        Assert.Equal("NAME       B  C\na             x\nlong-name  y", table);
        Assert.DoesNotContain(" \n", table + "\n", StringComparison.Ordinal);
    }

    [Fact]
    public void NoHeaderLeavesOutOnlyTheHeaderRow_WhichStillSetsTheWidths()
    {
        var table = OutputStyle.FormatTable(["NAME-WIDER-THAN-ALL", "B", "C"], Rows, "  ", showHeader: true, false);
        var noHeader = OutputStyle.FormatTable(["NAME-WIDER-THAN-ALL", "B", "C"], Rows, "  ", showHeader: false, false);
        Assert.Equal(table[(table.IndexOf('\n') + 1)..], noHeader);
        Assert.StartsWith("a                    ", noHeader, StringComparison.Ordinal);
    }

    [Fact]
    public void ATabSeparatedTableKeepsItsCells_AndEscapesTabsAndNewlinesInThem()
    {
        Assert.Equal("PATH\tBRANCH\n/a\tmain\n/b\\tc\tx\\ny",
            OutputStyle.FormatTable(["PATH", "BRANCH"], [["/a", "main"], ["/b\tc", "x\ny"]], "\t", true, false));
        Assert.Equal("/a\tmain", OutputStyle.FormatTable(["PATH", "BRANCH"], [["/a", "main"]], "\t", false, false));
    }

    [Fact]
    public void ATablesHeaderRowIsAHeading_WhenColored_AndNothingElseIs()
    {
        var table = OutputStyle.FormatTable(["a", "B"], [["x" + Esc + "[31m", "y"]], "  ", true, color: true);
        Assert.Equal(Esc + "[36mA          B" + Reset + "\nx\\x1b[31m  y", table);
        Assert.Equal("x\\x1b[31m  y", OutputStyle.FormatTable(["A", "B"], [["x" + Esc + "[31m", "y"]], "  ", false, true));
    }

    private static readonly IReadOnlyList<ListingSection> Sections =
    [
        new("first:", [new(["a", "one"]), new(["longer", "two", "more"], ["nested"]), new(["… and 3 more, at length"])]),
        new("second, with a title\non two lines:", [new(["b"])]),
    ];

    [Fact]
    public void AListingIndentsItsItems_AlignsTheirColumns_AndNestsLinesUnderThem()
    {
        var listing = OutputStyle.FormatListing(Sections, color: false);
        Assert.Equal(
            "FIRST:\n  a       one\n  longer  two  more\n    nested\n  … and 3 more, at length\n\n" +
                "SECOND, WITH A TITLE\nON TWO LINES:\n  b",
            listing);
        Assert.DoesNotContain(" \n", listing + "\n", StringComparison.Ordinal);
    }

    [Fact]
    public void AListingsTitlesAreHeadings_WhenColored_AndItsItemsArent()
    {
        var listing = OutputStyle.FormatListing(Sections, color: true);
        Assert.StartsWith(Esc + "[36mFIRST:" + Reset + "\n  a       one\n", listing, StringComparison.Ordinal);
        Assert.Contains("\n" + Esc + "[36mSECOND, WITH A TITLE" + Reset + "\n" + Esc + "[36mON TWO LINES:" + Reset,
            listing, StringComparison.Ordinal);
        Assert.Equal(6, listing.Split(Esc).Length - 1);
    }

    [Fact]
    public void ASectionsNoteFollowsItsTitle_AsItIs_AndUncolored()
    {
        var listing = OutputStyle.FormatListing(
            [new("gone:", [new(["x"])], "mount it" + Esc + "[2J and\nrun it again")], color: true);
        Assert.Equal(Esc + "[36mGONE:" + Reset + "\nmount it[2J and\nrun it again\n  x", listing);
    }

    [Fact]
    public void AListingWithoutATitle_IsItsItems_AndAnEmptyOneIsNothing()
    {
        Assert.Equal("  x\n    y", OutputStyle.FormatListing([new(null, [new(["x"], ["y"])])], false));
        Assert.Equal("", OutputStyle.FormatListing([], false));
        Assert.Equal("", OutputStyle.FormatListing([new(null, [])], false));
    }

    [Fact]
    public void AListingsPartsAreSanitized_AndCantStartALineOfTheirOwn()
    {
        var listing = OutputStyle.FormatListing(
            [new("t" + Esc + ":", [new(["a\npen: error: forged", "b" + Esc + "[2J"], ["c\nd"])])], color: true);
        Assert.Equal(
            Esc + "[36mT:" + Reset + "\n  a\n    pen: error: forged  b[2J\n    c\n    d", listing);
    }
}

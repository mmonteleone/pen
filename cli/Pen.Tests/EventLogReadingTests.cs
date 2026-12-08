using System.Text;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>Reading a session's proxy event log: both files, previous first, never through a link.</summary>
public class EventLogReadingTests
{
    private static SessionDir NewSession(TempDir t) =>
        new("pen-test-12345678", t.Sub("runtime", "sessions", "12345678"));

    [Fact]
    public void BlockedListingsReadBothFiles_Deduplicated()
    {
        using var t = new TempDir();
        var s = NewSession(t);
        ProxyTestFiles.WriteEventFile(s, EventLogFiles.Previous,
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "old.example", EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-01T10:00:01Z", "both.example", EgressReason.NotAllowed));
        ProxyTestFiles.WriteEvents(s,
            ProxyTestFiles.Event("2026-11-02T10:00:00Z", "both.example", EgressReason.NotAllowed),
            ProxyTestFiles.Event("2026-11-02T10:00:01Z", "new.example", EgressReason.NotAllowed));
        Assert.Equal(["old.example", "both.example", "new.example"], ProxyEvents.FindBlockedHosts(s.ReadEventLines()));
        Assert.Equal(["new.example", "both.example", "old.example"],
            BlockedDomainQuery.FindLatest([.. ProxyEvents.FindBlocked(s.ReadEventLines())]).Select(b => b.Host));

        File.Delete(Path.Combine(s.EventsDir, EventLogFiles.Current));
        Assert.Equal(["old.example", "both.example"], ProxyEvents.FindBlockedHosts(s.ReadEventLines()));
    }

    [Fact]
    public void ASessionWithoutAnEventLogHasNoLines()
    {
        using var t = new TempDir();
        var s = NewSession(t);
        Assert.Empty(s.ReadEventLines());
        Directory.CreateDirectory(s.EventsDir);
        Assert.Empty(s.ReadEventLines());
    }

    [Fact]
    public void AnEventLogFileThatIsALinkOrNotAFile_IsntRead()
    {
        using var t = new TempDir();
        var s = NewSession(t);
        var elsewhere = Path.Combine(t.Path, "elsewhere.jsonl");
        File.WriteAllText(elsewhere,
            ProxyTestFiles.Event("2026-11-02T10:00:00Z", "linked.example", EgressReason.NotAllowed) + "\n");
        Directory.CreateDirectory(s.EventsDir);
        File.CreateSymbolicLink(Path.Combine(s.EventsDir, EventLogFiles.Current), elsewhere);
        Directory.CreateDirectory(Path.Combine(s.EventsDir, EventLogFiles.Previous));
        Assert.Empty(s.ReadEventLines());
    }

    [Fact]
    public void AnOverlongLineIsSkipped_AndTheLinesAfterItStillRead()
    {
        using var t = new TempDir();
        var s = NewSession(t);
        ProxyTestFiles.WriteEvents(s,
            ProxyTestFiles.Event("2026-11-02T10:00:00Z", "before.example", EgressReason.NotAllowed),
            new string('x', EventLogReader.MaxLineBytes + 1),
            ProxyTestFiles.Event("2026-11-02T10:00:01Z", "after.example", EgressReason.NotAllowed));
        Assert.Equal(["before.example", "after.example"], ProxyEvents.FindBlockedHosts(s.ReadEventLines()));
    }

    [Fact]
    public void ALineAsLongAsTheLimitIsKept_AcrossTheReadsBlocks()
    {
        var line = new string('a', 200_000);
        Assert.Equal([line, "b"], Read(line + "\nb\n", maxLineBytes: line.Length));
    }

    [Theory]
    [InlineData("one\ntoo long\ntwo\n", new[] { "one", "two" })]
    [InlineData("too long\none\n", new[] { "one" })]
    [InlineData("one\ntoo long", new[] { "one" })]
    [InlineData("one\n\ntwo", new[] { "one", "", "two" })]
    public void LinesOverTheLimitAreSkipped(string text, string[] expected) =>
        Assert.Equal(expected, Read(text, maxLineBytes: 5));

    [Fact]
    public void ReadingStopsAtTheByteLimit_DroppingALineItCutsShort()
    {
        Assert.Equal(["one", "two"], Read("one\ntwo\nthree\n", maxBytes: 8));
        Assert.Equal(["one"], Read("one\ntwo\nthree\n", maxBytes: 7));
        Assert.Equal(["one", "two"], Read("one\ntwo\nthree\n", maxBytes: 10));
    }

    [Fact]
    public void ReadingStopsAtTheByteLimit_WithoutReadingTheRest()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 300_000) + "\nlast\n"));
        Assert.Empty(EventLogReader.ReadLines(stream, maxBytes: 100_000));
        Assert.Equal(100_000, stream.Position);
    }

    [Fact]
    public void TheLimitsAreTwiceTheRotationSize_AndAControlLine()
    {
        Assert.Equal(2L * EventLogFiles.DefaultMaxFileBytes, EventLogReader.MaxFileBytes);
        Assert.Equal(ControlProtocol.MaxLineBytes, EventLogReader.MaxLineBytes);
    }

    private static string[] Read(string text, long maxBytes = EventLogReader.MaxFileBytes,
        int maxLineBytes = EventLogReader.MaxLineBytes)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return [.. EventLogReader.ReadLines(stream, maxBytes, maxLineBytes)];
    }
}

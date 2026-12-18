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

    /// <summary>
    /// The watcher's moves are read from both files in the log's order; one it couldn't make is listed once, where it
    /// was last reported, and only while no later event says it moved what was at that path; other lines are skipped.
    /// </summary>
    [Fact]
    public void FindMovedAside_ListsEachMove_AndOnlyTheFailuresNothingLaterMoved()
    {
        using var t = new TempDir();
        var s = NewSession(t);
        ProxyTestFiles.WriteEventFile(s, EventLogFiles.Previous,
            ProxyTestFiles.NotMoved("/p", "late/.git", "permission was denied"),
            ProxyTestFiles.Moved("/p", "a/.git", "a/.git.pen-quarantine"),
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "blocked.example", EgressReason.NotAllowed));
        ProxyTestFiles.WriteEvents(s,
            ProxyTestFiles.NotMoved("/p", "stuck/.git", "permission was denied"),
            "not an event",
            ProxyTestFiles.Moved("/p", "late/.git", "late/.git.pen-quarantine"),
            ProxyTestFiles.NotMoved("/p", "stuck/.git", "every name tried for it was taken"),
            ProxyTestFiles.Moved("/p", "bare/HEAD", "bare/HEAD.pen-quarantine"),
            ProxyTestFiles.Moved("/p", "a/.git", "a/.git.pen-quarantine-2"));

        Assert.Equal(
            [
                new MovedAside("/p", "a/.git", "a/.git.pen-quarantine", null),
                new MovedAside("/p", "late/.git", "late/.git.pen-quarantine", null),
                new MovedAside("/p", "stuck/.git", null, "every name tried for it was taken"),
                new MovedAside("/p", "bare/HEAD", "bare/HEAD.pen-quarantine", null),
                new MovedAside("/p", "a/.git", "a/.git.pen-quarantine-2", null),
            ],
            ProxyEvents.FindMovedAside(s.ReadEventLines()));
        Assert.Empty(ProxyEvents.FindMovedAside(
            [ProxyTestFiles.Event("2026-11-01T10:00:00Z", "blocked.example", EgressReason.NotAllowed)]));
    }

    /// <summary>
    /// The warning lists each move in full, escaping what the agent named, with the command that puts each back
    /// (quoted for a shell, never for one Git quoted), words a git dir layout's HEAD as such, and caps the listing.
    /// </summary>
    [Fact]
    public void WatcherWarning_ListsTheMoves_Escaped_WithTheWayBack_AndCapsTheListing()
    {
        List<MovedAside> moves =
        [
            new("/p", "evil\u001b[2J\n/.git", "evil\u001b[2J\n/.git.pen-quarantine", null),
            new("/p", "bare/HEAD", "bare/HEAD.pen-quarantine", null),
            new("/p", "\"bad\\303/.git\"", "\"bad\\303/.git.pen-quarantine\"", null),
            new("/p", "stuck/.git", null, "permission was denied"),
        ];

        var warning = GitCheckWording.WatcherWarning(moves, logRotated: false);
        var text = string.Join("\n", [warning.Headline, .. warning.Details]);

        Assert.Equal("while the session ran, the proxy found 4 repos the sandbox made in the project, and moved aside " +
            "those it could, so git on this machine doesn't use them.", warning.Headline);
        Assert.Contains("  /p/evil\\x1b[2J\\n/.git → /p/evil\\x1b[2J\\n/.git.pen-quarantine", warning.Details);
        Assert.Contains("  /p/bare/HEAD → /p/bare/HEAD.pen-quarantine (its directory was laid out as a git dir: with " +
            "its HEAD moved, git doesn't take it for one)", warning.Details);
        Assert.Contains("  /p/stuck/.git couldn't be moved: permission was denied", warning.Details);
        Assert.Contains("  mv -n \"$(printf '/p/evil\\033\\1332J\\012/.git.pen-quarantine')\" " +
            "\"$(printf '/p/evil\\033\\1332J\\012/.git')\"", warning.Details);
        Assert.Contains("  mv -n '/p/bare/HEAD.pen-quarantine' '/p/bare/HEAD'", warning.Details);
        Assert.Contains("  pen can't write a command for /p/\"bad\\303/.git\", since its path is shown quoted, as " +
            "git quotes one that isn't UTF-8: rename it back by hand", warning.Details);
        Assert.DoesNotContain("mv -n '/p/stuck", text);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain("rotated", text);
        Assert.Contains("HEAD.pen-quarantine: rename that back too.", text);
        Assert.EndsWith("If one is yours, inspect it, then put it back as above.", warning.Details[^1]);

        List<MovedAside> many = [.. Enumerable.Range(0, 25).Select(i => new MovedAside("/p", $"r{i}/.git", $"r{i}/.git.pen-quarantine", null))];
        var capped = GitCheckWording.WatcherWarning(many, logRotated: true);

        Assert.StartsWith("while the session ran, the proxy moved aside 25 repos", capped.Headline);
        Assert.Equal(GitCheckWording.MaxWatcherMovesListed, capped.Details.Count(line => line.Contains(" → ", StringComparison.Ordinal)));
        Assert.Contains("  … and 5 more", capped.Details);
        Assert.Equal(GitCheckWording.MaxWatcherMovesListed, capped.Details.Count(line => line.StartsWith("  mv ", StringComparison.Ordinal)));
        Assert.Contains(capped.Details, line => line.StartsWith("The proxy's event log rotated during the session", StringComparison.Ordinal));
        Assert.DoesNotContain(capped.Details, line => line.Contains("r20/", StringComparison.Ordinal));
    }

    /// <summary>
    /// A move whose directory couldn't be found at its path as the watcher made it is listed where it was found, saying so, with
    /// no command, which would name a path that may lead nowhere; the mark is written only when set, so an event
    /// without it reads as before, and older Pens, which refuse members they don't know, read every other event.
    /// </summary>
    [Fact]
    public void AMoveWhoseDirectoryWasMovedElsewhere_IsListedWhereItWasFound_WithNoCommand()
    {
        var plain = ProxyTestFiles.Moved("/p", "a/.git", "a/.git.pen-quarantine");
        var marked = ProxyTestFiles.Moved("/p", "big2/.git", "big2/.git.pen-quarantine", directoryMoved: true);
        Assert.DoesNotContain("directoryMoved", plain, StringComparison.Ordinal);
        Assert.Contains("\"directoryMoved\":true", marked, StringComparison.Ordinal);

        var moves = ProxyEvents.FindMovedAside([plain, marked]);
        Assert.Equal(
            [
                new MovedAside("/p", "a/.git", "a/.git.pen-quarantine", null),
                new MovedAside("/p", "big2/.git", "big2/.git.pen-quarantine", null, DirectoryMoved: true),
            ],
            moves);

        var warning = GitCheckWording.WatcherWarning(moves, logRotated: false);
        Assert.Contains("  /p/big2/.git → /p/big2/.git.pen-quarantine (where it was found: its directory couldn't " +
            "be found at that path as the proxy moved it, since it was moved, removed or shut)", warning.Details);
        Assert.Contains("  pen can't write a command for /p/big2/.git, since its directory couldn't be found at that " +
            "path as the proxy moved it (moved, removed or shut): find it by its ….pen-quarantine name and rename it " +
            "back by hand", warning.Details);
        Assert.Contains("  mv -n '/p/a/.git.pen-quarantine' '/p/a/.git'", warning.Details);
        Assert.DoesNotContain(warning.Details, line => line.StartsWith("  mv -n '/p/big2", StringComparison.Ordinal));
    }

    /// <summary>
    /// The protected paths the proxy found lost are read from both files, each path and reason once in first-found
    /// order, as the proxy wrote them; other lines are skipped.
    /// </summary>
    [Fact]
    public void FindProtectLost_ListsEachPathAndReasonOnce_InTheLogsOrder()
    {
        using var t = new TempDir();
        var s = NewSession(t);
        ProxyTestFiles.WriteEventFile(s, EventLogFiles.Previous,
            ProxyTestFiles.ProtectLost("/p", ".envrc", ProtectLoss.Replaced),
            ProxyTestFiles.Moved("/p", "a/.git", "a/.git.pen-quarantine"));
        ProxyTestFiles.WriteEvents(s,
            "not an event",
            ProxyTestFiles.ProtectLost("/p", ".vscode", ProtectLoss.Removed),
            ProxyTestFiles.ProtectLost("/p", ".envrc", ProtectLoss.Replaced),
            ProxyTestFiles.ProtectLost("/p", "evil\u001b[2J\n", ProtectLoss.Unprotectable),
            ProxyTestFiles.ProtectLost("/p", ".vscode", ProtectLoss.Unprotectable),
            ProxyTestFiles.Event("2026-11-01T10:00:00Z", "blocked.example", EgressReason.NotAllowed));

        Assert.Equal(
            [
                new LostProtection("/p", ".envrc", ProtectLoss.Replaced),
                new LostProtection("/p", ".vscode", ProtectLoss.Removed),
                new LostProtection("/p", "evil\u001b[2J\n", ProtectLoss.Unprotectable),
                new LostProtection("/p", ".vscode", ProtectLoss.Unprotectable),
            ],
            ProxyEvents.FindProtectLost(s.ReadEventLines()));
        Assert.Empty(ProxyEvents.FindProtectLost(
            [ProxyTestFiles.Event("2026-11-01T10:00:00Z", "blocked.example", EgressReason.NotAllowed)]));
    }

    /// <summary>The event's line is as the proxy writes it, its reason by name.</summary>
    [Fact]
    public void AProtectLostLine_NamesItsKindAndReason()
    {
        var line = ProxyTestFiles.ProtectLost("/p", ".claude/settings.json", ProtectLoss.Unprotectable);

        Assert.Equal(
            """{"type":"event","event":{"kind":"protect-lost","time":"1970-01-01T00:00:00+00:00","tree":"/p",""" +
            "\"path\":\".claude/settings.json\",\"reason\":\"unprotectable\"}}",
            line);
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

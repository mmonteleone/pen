using System.Globalization;
using System.Text;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>Reading the proxy's record of a session's protected paths from its events dir: the paths that lost their
/// protection, with how, and a record that's missing, can't be read or is damaged told apart from one that lists no
/// loss.</summary>
public class ProtectRecordReadingTests
{
    private static readonly ProtectMountIdentity Mount = new(1041, 41, "0:40", 7, "1.000000000");

    private static readonly ProtectRecord Record = new(
        "/p",
        new DateTimeOffset(2026, 12, 18, 1, 2, 3, TimeSpan.Zero),
        [
            new(".claude", false, ProtectMountState.Protected, Mount with { Inode = 8 }, null),
            new(".claude/settings.json", true, ProtectMountState.Protected, Mount, ProtectLoss.Unverified),
            new(".envrc", true, ProtectMountState.Unprotected, null, ProtectLoss.Removed),
            new(".vscode", true, ProtectMountState.Protected, Mount with { UniqueId = null }, null),
            new("evil\u001b[2J\n", true, ProtectMountState.Unknown, null, ProtectLoss.Replaced),
        ]);

    private static SessionDir NewSession(TempDir t)
    {
        var session = new SessionDir("pen-test-12345678", t.Sub("runtime", "sessions", "12345678"));
        Directory.CreateDirectory(session.EventsDir);
        return session;
    }

    private static string RecordPath(SessionDir session) => Path.Combine(session.EventsDir, ProtectRecord.FileName);

    [Fact]
    public void ListsEachLostPathWithHow_InTheRecordsOrder()
    {
        using var t = new TempDir();
        var s = NewSession(t);
        File.WriteAllBytes(RecordPath(s), Record.Format());

        var reading = s.ReadProtectRecord();

        Assert.Equal(ProtectRecordOutcome.Read, reading.Outcome);
        Assert.Equal(Record.RunStarted, reading.Record!.RunStarted);
        Assert.Equal(Record.Paths, reading.Record.Paths);
        Assert.Equal(
            [
                new LostProtection("/p", ".claude/settings.json", ProtectLoss.Unverified),
                new LostProtection("/p", ".envrc", ProtectLoss.Removed),
                new LostProtection("/p", "evil\u001b[2J\n", ProtectLoss.Replaced),
            ],
            reading.Lost);
    }

    [Fact]
    public void ARecordWithNoLoss_IsReadAsNoneLost()
    {
        using var t = new TempDir();
        var s = NewSession(t);
        File.WriteAllBytes(RecordPath(s), (Record with { Paths = [Record.Paths[0], Record.Paths[3]] }).Format());

        var reading = s.ReadProtectRecord();

        Assert.Equal(ProtectRecordOutcome.Read, reading.Outcome);
        Assert.Empty(reading.Lost);
    }

    [Fact]
    public void NoRecord_IsMissing_NotNoneLost()
    {
        using var t = new TempDir();

        var reading = NewSession(t).ReadProtectRecord();

        Assert.Equal(ProtectRecordOutcome.Missing, reading.Outcome);
        Assert.Null(reading.Record);
        Assert.Empty(reading.Lost);
        // Nor is a session without an events dir.
        Assert.Equal(
            ProtectRecordOutcome.Missing,
            new SessionDir("pen-test-87654321", t.Sub("runtime", "sessions", "87654321")).ReadProtectRecord().Outcome);
    }

    [Theory]
    [InlineData("symlink")]
    [InlineData("directory")]
    public void SomethingThatIsntARegularFile_IsUnreadable(string what)
    {
        using var t = new TempDir();
        var s = NewSession(t);
        var real = Path.Combine(t.Path, "real");
        File.WriteAllBytes(real, Record.Format());
        if (what == "symlink")
            File.CreateSymbolicLink(RecordPath(s), real);
        else
            Directory.CreateDirectory(RecordPath(s));

        var reading = s.ReadProtectRecord();

        Assert.Equal(ProtectRecordOutcome.Unreadable, reading.Outcome);
        Assert.Empty(reading.Lost);
    }

    [Theory]
    [InlineData("")]
    [InlineData("11\n")]
    [InlineData("""{"tree":"/p"}""")]
    [InlineData("""{"tree":"","runStarted":"2026-12-18T00:00:00+00:00","paths":[]}""")]
    [InlineData("""{"tree":"/p","runStarted":"2026-12-18T00:00:00+00:00","paths":[],"extra":1}""")]
    [InlineData("""{"tree":"/p","runStarted":"2026-12-18T00:00:00+00:00","paths":[{"path":"a","readOnly":true,"state":"gone","mount":null,"lost":null}]}""")]
    [InlineData("""{"tree":"/p","runStarted":"2026-12-18T00:00:00+00:00","paths":[{"path":"a","readOnly":false,"state":"unprotected","mount":null,"lost":"replaced"}]}""")]
    [InlineData("""{"tree":"/p","runStarted":"2026-12-18T00:00:00+00:00","paths":[{"path":"a","readOnly":true,"state":"unprotected","mount":{"uniqueId":null,"id":1,"device":"0:1","inode":2,"birth":null},"lost":null}]}""")]
    [InlineData("""{"tree":"/p","runStarted":"2026-12-18T00:00:00+00:00","paths":[{"path":"a","readOnly":true,"state":"unknown","mount":null,"lost":null},{"path":"a","readOnly":true,"state":"unknown","mount":null,"lost":null}]}""")]
    public void WhatIsntARecord_IsDamaged(string text)
    {
        using var t = new TempDir();
        var s = NewSession(t);
        File.WriteAllText(RecordPath(s), text);

        var reading = s.ReadProtectRecord();

        Assert.Equal(ProtectRecordOutcome.Damaged, reading.Outcome);
        Assert.Empty(reading.Lost);
    }

    [Fact]
    public void ARecordLargerThanOneCanBe_IsDamaged_WithoutBeingParsed()
    {
        var formatted = Record.Format();
        var padded = new byte[ProtectRecord.MaxBytes + 1];
        formatted.CopyTo(padded, 0);
        Array.Fill(padded, (byte)' ', formatted.Length, padded.Length - formatted.Length);

        Assert.NotNull(ProtectRecord.Parse(padded));
        Assert.Equal(ProtectRecordOutcome.Damaged, ProtectRecordReading.Parse(padded).Outcome);
    }

    [Fact]
    public void TheLargestRecordPenProxyWrites_IsNoLargerThanOneCanBe()
    {
        // '<' is escaped in six bytes, as any code unit is at most.
        var longest = new string('<', ProxyConfigFile.MaxProtectedPathLength);
        var mount = new ProtectMountIdentity(
            ulong.MaxValue, long.MinValue, "4294967295:4294967295", ulong.MaxValue, "-9223372036854775808.999999999");
        var record = new ProtectRecord(longest, DateTimeOffset.MaxValue,
            [.. Enumerable.Range(0, ProxyConfigFile.MaxProtectedPaths).Select(i =>
                new ProtectRecordEntry(longest[..^4] + i.ToString("D4", CultureInfo.InvariantCulture), true,
                    ProtectMountState.Protected, mount, ProtectLoss.Unverified))]);

        Assert.InRange(record.Format().Length, ProtectRecord.MaxBytes / 2, ProtectRecord.MaxBytes);
    }

    /// <summary>The record is as pen-proxy writes it: every member, nulls included, reasons and states by name.
    /// </summary>
    [Fact]
    public void ARecordIsOneJsonObject_WithAnEntryForEachPath()
    {
        var record = Record with { Paths = [Record.Paths[1]] };

        Assert.Equal(
            """{"tree":"/p","runStarted":"2026-12-18T01:02:03+00:00","paths":[{"path":".claude/settings.json","readOnly":true,"state":"protected","mount":{"uniqueId":1041,"id":41,"device":"0:40","inode":7,"birth":"1.000000000"},"lost":"unverified"}]}""",
            Encoding.UTF8.GetString(record.Format()));
        Assert.Equal(record.Paths, ProtectRecord.Parse(record.Format())!.Paths);
    }

    [Theory]
    [InlineData(1041UL, 1041UL, null, true)]
    [InlineData(1041UL, 1052UL, null, false)]
    [InlineData(null, null, null, null)]
    [InlineData(null, null, "another id", false)]
    [InlineData(1041UL, 1041UL, "another inode", false)]
    [InlineData(1041UL, 1041UL, "another birth", false)]
    [InlineData(null, null, "no birth", null)]
    public void AMountIsTheOneBefore_ByItsIdThatsNeverReused_OrCantBeToldWithoutOne(
        ulong? before, ulong? now, string? change, bool? same)
    {
        var was = Mount with { UniqueId = before };
        var found = change switch
        {
            "another id" => Mount with { UniqueId = now, Id = 52 },
            "another inode" => Mount with { UniqueId = now, Inode = 9 },
            "another birth" => Mount with { UniqueId = now, Birth = "2.000000000" },
            "no birth" => Mount with { UniqueId = now, Birth = null },
            _ => Mount with { UniqueId = now },
        };

        Assert.Equal(same, was.IsSameAs(found));
    }
}

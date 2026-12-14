using System.Text;
using Pen.Proxy.Watching;

namespace Pen.Proxy.Tests;

public sealed class FinishedScansTests
{
    [Theory]
    [InlineData("a/b", "a/b")]
    [InlineData("a", "a/b/c")]
    [InlineData("a/b", "a/b/c")]
    [InlineData("", "a/b")]
    public void AScanAtThePathOrAboveThatStartedAfterTheNoticeWasQueued_AnswersIt(string scanned, string path)
    {
        var scans = new FinishedScans();
        scans.Add(Bytes(scanned), started: 11);

        Assert.True(scans.Answers(Bytes(path), queued: 10));
    }

    [Theory]
    [InlineData("a/b", "a")]
    [InlineData("a/b", "a/bc")]
    [InlineData("a/bc", "a/b")]
    [InlineData("b", "a/b")]
    [InlineData("a/b/c", "a/b")]
    public void AScanElsewhere_AnswersNothing(string scanned, string path)
    {
        var scans = new FinishedScans();
        scans.Add(Bytes(scanned), started: 11);

        Assert.False(scans.Answers(Bytes(path), queued: 10));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(9)]
    public void AScanThatStartedNoLaterThanTheNoticeWasQueued_AnswersNothing(long started)
    {
        var scans = new FinishedScans();
        scans.Add("a"u8, started);

        Assert.False(scans.Answers("a/b"u8, queued: 10));
    }

    [Fact]
    public void KeepsTheLatestStartAtAPath()
    {
        var scans = new FinishedScans();
        scans.Add("a"u8, started: 20);
        scans.Add("a"u8, started: 5);

        Assert.True(scans.Answers("a"u8, queued: 10));
    }

    [Fact]
    public void LooksUpEachDirectoryOnALongPath_WhenThereAreFewerOfThemThanRecords()
    {
        var scans = new FinishedScans();
        for (var i = 0; i < 100; i++)
            scans.Add(Bytes($"other{i}"), started: 11);
        scans.Add("a/b"u8, started: 11);
        scans.Add("t/u"u8, started: 10);

        Assert.True(scans.Answers("a/b/c"u8, queued: 10));
        Assert.False(scans.Answers("a/bc/d"u8, queued: 10));
        Assert.False(scans.Answers("x/y"u8, queued: 10));
        // Stamps that tie never skip, in this lookup too.
        Assert.False(scans.Answers("t/u/v"u8, queued: 10));
        Assert.True(scans.Answers("t/u/v"u8, queued: 9));
    }

    [Fact]
    public void DropsWhatCanAnswerNothingMore_OnceThereAreMany()
    {
        var scans = new FinishedScans();
        for (var i = 0; i < 1000; i++)
            scans.Add(Bytes($"d{i}"), started: i);

        Assert.True(scans.Answers("d999/x"u8, queued: 900));
        Assert.Equal(99, scans.Count);
        Assert.Equal(99 * (FinishedScans.RecordBytes + 4), scans.Bytes);
        Assert.False(scans.Answers("d900/x"u8, queued: 900));
    }

    [Fact]
    public void DropsEveryRecordBeforeTheirPathsWouldTakeMoreThanItsBound()
    {
        // Records of deep paths that are all newer than any notice read, so none is dropped as answering nothing.
        var scans = new FinishedScans();
        var deep = new string('n', 8000);
        var cost = FinishedScans.RecordBytes + deep.Length + 5;
        var fit = FinishedScans.MaxBytes / cost;
        for (var i = 0; i < 2 * fit; i++)
        {
            scans.Add(Bytes($"{deep}/{i:D4}"), started: 100 + i);
            Assert.True(scans.Bytes <= FinishedScans.MaxBytes);
        }

        Assert.Equal(fit, scans.Count);
        Assert.False(scans.Answers(Bytes($"{deep}/0000/x"), queued: 10));
        Assert.True(scans.Answers(Bytes($"{deep}/{(2 * fit) - 1:D4}/x"), queued: 10));
    }

    [Fact]
    public void RecordsNoPathLongerThanItsBound()
    {
        var scans = new FinishedScans();
        scans.Add("a"u8, started: 11);
        scans.Add(new byte[FinishedScans.MaxBytes], started: 11);

        Assert.Equal(0, scans.Count);
        Assert.Equal(0, scans.Bytes);
    }

    [Fact]
    public void ADeepPathIsAnsweredAlikeByComparingFewRecordsOrLookingUpItsDirectoriesPastMany()
    {
        var deep = string.Join('/', Enumerable.Repeat("dir", 100));
        var few = new FinishedScans();
        few.Add(Bytes(deep[..39]), started: 11);
        var many = new FinishedScans();
        for (var i = 0; i < 1000; i++)
            many.Add(Bytes($"other{i}"), started: 11);
        many.Add(Bytes(deep[..39]), started: 11);

        Assert.True(few.Answers(Bytes(deep), queued: 10));
        Assert.True(many.Answers(Bytes(deep), queued: 10));
        Assert.False(few.Answers(Bytes("dir/dirx"), queued: 10));
        Assert.False(many.Answers(Bytes("dir/dirx"), queued: 10));
    }

    [Fact]
    public void ClearDropsEveryRecord()
    {
        var scans = new FinishedScans();
        scans.Add([], started: 11);
        scans.Clear();

        Assert.False(scans.Answers("a"u8, queued: 10));
    }

    private static byte[] Bytes(string path) => Encoding.UTF8.GetBytes(path);
}

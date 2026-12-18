using Pen.Masking;

namespace Pen.Tests;

/// <summary>
/// ProtectCandidate reads the embedded list pen init suggests protect entries from: each line a path protect accepts
/// and a one-line reason.
/// </summary>
public class ProtectCandidateTests
{
    [Fact]
    public void TheEmbeddedList_HasTheKnownTools_AsEntriesProtectAccepts()
    {
        var candidates = ProtectCandidate.Load();

        Assert.Equal(
            [".vscode/", ".idea/", ".mcp.json", ".claude/settings.json", ".envrc", ".codex/", "opencode.json",
                ".opencode/", ".lfsconfig"],
            candidates.Select(candidate => candidate.Entry));
        Assert.Equal(candidates.Count, candidates.Select(candidate => candidate.Entry).Distinct().Count());
        foreach (var candidate in candidates)
        {
            Assert.True(ProtectEntry.TryParse(candidate.Entry, out var entry, out _), candidate.Entry);
            Assert.Equal(entry.Path, candidate.Path);
            Assert.Equal(entry.IsDirectory, candidate.IsDirectory);
            Assert.DoesNotContain('\n', candidate.Reason);
            Assert.True(ProjectDetection.IsSafeName(candidate.Reason), candidate.Entry);
            // It's a comment in a config pen init writes, so keep it short.
            Assert.InRange(candidate.Reason.Length, 1, 80);
        }
    }

    [Fact]
    public void Parse_SkipsCommentsAndBlankLines_AndSplitsAtTheFirstSpace()
    {
        var candidates = ProtectCandidate.Parse("# why\n\n.a/   one  reason here\r\n\t.b\ttwo\n");

        Assert.Equal([new ProtectCandidate(".a/", "one  reason here"), new ProtectCandidate(".b", "two")], candidates);
        Assert.True(candidates[0].IsDirectory);
        Assert.Equal(".a", candidates[0].Path);
    }

    [Theory]
    [InlineData(".a")]
    [InlineData("*.a  why")]
    [InlineData(".git/hooks/  why")]
    [InlineData(".pen/  why")]
    [InlineData("../a  why")]
    public void Parse_RefusesAnEntryWithoutAReason_OrOneProtectRefuses(string line)
    {
        Assert.Throws<InvalidOperationException>(() => ProtectCandidate.Parse(line));
    }
}

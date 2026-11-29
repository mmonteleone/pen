using System.Security.Cryptography;

namespace Pen.Tests;

/// <summary>
/// The vouching records pen worktree add writes: matched by the entry's exact path and the content's hash, and
/// nothing else.
/// </summary>
public sealed class WorktreeRecordsTests : IDisposable
{
    private const string Config = "[core]\n\tsparseCheckout = false\n";

    private readonly TempDir _t = new();
    private readonly WorktreeRecords _records;
    private readonly string _common;

    public WorktreeRecordsTests()
    {
        _records = new WorktreeRecords(_t.Sub("runtime"));
        _common = _t.Sub("repo", ".git");
    }

    public void Dispose() => _t.Dispose();

    private string Entry(string name, string? config = Config)
    {
        var entry = _t.Sub("repo", ".git", "worktrees", name);
        if (config is not null)
            File.WriteAllText(Path.Combine(entry, "config.worktree"), config);
        return entry;
    }

    private static string ConfigOf(string entry) => Path.Combine(entry, "config.worktree");

    [Fact]
    public void ARecord_VouchesForItsEntrysConfig_WithTheSameContent_AndNoOther()
    {
        var a = Entry("a");
        var b = Entry("b");

        Assert.Null(_records.Write(a, Path.Combine(_t.Path, "wt-a"), DateTimeOffset.UnixEpoch));

        Assert.True(_records.Vouches(ConfigOf(a)));
        Assert.False(_records.Vouches(ConfigOf(b)), "the same content in another entry isn't vouched for");
        Assert.False(_records.Vouches(Path.Combine(_common, "config.worktree")));
        File.AppendAllText(ConfigOf(a), "\tfsmonitor = /evil\n");
        Assert.False(_records.Vouches(ConfigOf(a)), "a changed config.worktree isn't vouched for");
        Assert.True(_records.Vouches(ConfigOf(a), System.Text.Encoding.UTF8.GetBytes(Config)),
            "the bytes given are what's matched");
    }

    [Fact]
    public void TheRecord_HoldsTheEntry_TheWorktree_WhenAndTheHash()
    {
        var a = Entry("a");
        var created = new DateTimeOffset(2026, 11, 29, 3, 4, 5, TimeSpan.Zero);

        _records.Write(a, "/w/a", created);

        var record = _records.Read(a);
        Assert.NotNull(record);
        Assert.Equal(a, record.Entry);
        Assert.Equal("/w/a", record.Worktree);
        Assert.Equal(created, record.Created);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(ConfigOf(a)))), record.ConfigSha256);
        Assert.Equal(Path.Combine(_t.Path, "runtime", "worktrees", Project.HashPath(a)), _records.GetFile(a));
        Assert.Empty(Directory.EnumerateFiles(_records.Dir, "*.tmp"));
    }

    [Fact]
    public void AnEntryWithoutConfig_IsRecordedWithoutAHash_SoOneAddedLaterIsntVouchedFor()
    {
        var a = Entry("a", config: null);

        Assert.Null(_records.Write(a, "/w/a", DateTimeOffset.UnixEpoch));
        Assert.Null(_records.Read(a)!.ConfigSha256);

        File.WriteAllText(ConfigOf(a), Config);
        Assert.False(_records.Vouches(ConfigOf(a)));
    }

    [Theory]
    [InlineData("[include]\n\tpath = extra\n")]
    [InlineData("[includeIf \"onbranch:x\"]\n\tpath = extra\n")]
    [InlineData("[core\n")]
    public void AConfigThatIncludesAFile_OrCantBeParsed_IsntVouchedFor(string content)
    {
        var a = Entry("a", content);

        Assert.NotNull(_records.Write(a, "/w/a", DateTimeOffset.UnixEpoch));

        Assert.Null(_records.Read(a)!.ConfigSha256);
        Assert.False(_records.Vouches(ConfigOf(a)));
    }

    [Fact]
    public void ASymlinkInPlaceOfTheConfig_IsntVouchedFor()
    {
        var a = Entry("a");
        _records.Write(a, "/w/a", DateTimeOffset.UnixEpoch);
        var elsewhere = Path.Combine(_t.Path, "elsewhere");
        File.Move(ConfigOf(a), elsewhere);
        File.CreateSymbolicLink(ConfigOf(a), elsewhere);

        Assert.False(_records.Vouches(ConfigOf(a)));
    }

    [Fact]
    public void ADamagedRecord_OrOneForAnotherEntry_VouchesForNothing()
    {
        var a = Entry("a");
        var b = Entry("b");
        _records.Write(a, "/w/a", DateTimeOffset.UnixEpoch);
        _records.Write(b, "/w/b", DateTimeOffset.UnixEpoch);

        File.Copy(_records.GetFile(a), _records.GetFile(b), overwrite: true);
        Assert.False(_records.Vouches(ConfigOf(b)), "a's record under b's name");
        File.WriteAllText(_records.GetFile(a), "{ not json");
        Assert.False(_records.Vouches(ConfigOf(a)));
        File.WriteAllText(_records.GetFile(a), WorktreeRecords.Serialize(new(a, "/w/a", default, null))
            .Replace("\"version\": 1", "\"version\": 2", StringComparison.Ordinal));
        Assert.False(_records.Vouches(ConfigOf(a)));
        Assert.False(new WorktreeRecords(Path.Combine(_t.Path, "missing")).Vouches(ConfigOf(a)));
    }
}

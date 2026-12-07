using System.Buffers.Binary;
using System.Text;
using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class IndexFileTests
{
    /// <summary>Git's settings that make it write the end-of-entries extension and the offset table.</summary>
    private static readonly string[] OffsetTableConfig =
    [
        "-c", "index.threads=4", "-c", "index.recordOffsetTable=true", "-c", "index.recordEndOfIndexEntries=true",
    ];

    private static ObjectFormat Format(string name) => name == "sha256" ? ObjectFormat.Sha256 : ObjectFormat.Sha1;

    private static IReadOnlySet<string> Read(byte[] index, ObjectFormat format)
    {
        Assert.True(IndexFile.TryReadGitlinks(index, format, out var gitlinks, out var failure), failure);
        return gitlinks;
    }

    private static string Fails(byte[] index, ObjectFormat? format = null)
    {
        Assert.False(IndexFile.TryReadGitlinks(index, format ?? ObjectFormat.Sha1, out var gitlinks, out var failure));
        Assert.Null(gitlinks);
        return failure;
    }

    /// <summary>
    /// Has git write an index of <paramref name="files"/> and <paramref name="gitlinks"/> in a new repo, in
    /// <paramref name="version"/>, and reads it back.
    /// </summary>
    /// <param name="t">The temporary directory the repo goes in.</param>
    /// <param name="format">The object format, as git init's --object-format takes it.</param>
    /// <param name="version">The index version to write.</param>
    /// <param name="files">Files to add.</param>
    /// <param name="gitlinks">Submodule paths to add as gitlinks.</param>
    /// <param name="skipWorktree">Files to mark skip-worktree, an extended flag, which needs version 3 or 4.</param>
    /// <param name="config">Git's -c options for each write.</param>
    /// <param name="writeTree">Whether to add the cache tree extension after the entries.</param>
    private static byte[] WriteIndex(
        TempDir t,
        string format,
        int version,
        IEnumerable<string> files,
        IEnumerable<string> gitlinks,
        string[]? skipWorktree = null,
        string[]? config = null,
        bool writeTree = false)
    {
        var repo = t.Sub("repo-" + Guid.NewGuid().ToString("N"));
        Git.Run(repo, "init", "-q", $"--object-format={format}");
        var blob = Git.Run(repo, "hash-object", "-w", "/dev/null").Trim();
        string[] options = config ?? [];
        List<string> add = [.. options, "update-index", "--add"];
        foreach (var file in files)
            add.AddRange(["--cacheinfo", $"100644,{blob},{file}"]);
        foreach (var gitlink in gitlinks)
            add.AddRange(["--cacheinfo", $"160000,{blob},{gitlink}"]);
        Git.Run(repo, [.. add]);
        if (skipWorktree is not null)
            Git.Run(repo, [.. options, "update-index", "--skip-worktree", .. skipWorktree]);
        if (writeTree)
            Git.Run(repo, [.. options, "write-tree"]);
        Git.Run(repo, [.. options, "update-index", "--index-version", version.ToString()]);

        var index = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
        Assert.Equal((uint)version, BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(4)));
        return index;
    }

    [Theory]
    [InlineData("sha1", 2, false)]
    [InlineData("sha1", 2, true)]
    [InlineData("sha1", 3, false)]
    [InlineData("sha1", 3, true)]
    [InlineData("sha1", 4, false)]
    [InlineData("sha1", 4, true)]
    [InlineData("sha256", 2, false)]
    [InlineData("sha256", 2, true)]
    [InlineData("sha256", 3, false)]
    [InlineData("sha256", 3, true)]
    [InlineData("sha256", 4, false)]
    [InlineData("sha256", 4, true)]
    public void IndexesGitWritesAreRead(string format, int version, bool withGitlink)
    {
        using var t = new TempDir();
        string[] files = ["a", "dir/b", "dir/c", "dir/sub/d", "z"];
        string[] gitlinks = withGitlink ? ["dir/mod", "vendor/lib"] : [];
        string[]? skip = version >= 3 ? ["dir/b", "z"] : null;

        var index = WriteIndex(t, format, version, files, gitlinks, skip);

        Assert.Equal(gitlinks.Order(StringComparer.Ordinal), Read(index, Format(format)).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("sha1", 2)]
    [InlineData("sha1", 4)]
    [InlineData("sha256", 2)]
    [InlineData("sha256", 4)]
    public void ManyEntriesWithSharedPrefixesAndLongNamesAreRead(string format, int version)
    {
        using var t = new TempDir();
        var files = Enumerable.Range(0, 400).Select(i => $"src/part{i % 7}/group{i % 13}/file{i}.cs").ToList();
        // A name of 0xFFF bytes or more has the mask in its flags, and Git reads it up to the NUL.
        var longDir = "long/" + string.Concat(Enumerable.Repeat(new string('d', 200) + "/", 25));
        files.Add(longDir + "file");
        string[] gitlinks = ["src/part3/group5/mod", "src/part3/group5/mod2", "src/part30", longDir + "mod", "zz"];

        var index = WriteIndex(t, format, version, files, gitlinks);

        Assert.Equal(gitlinks.Order(StringComparer.Ordinal), Read(index, Format(format)).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("sha1", 2)]
    [InlineData("sha1", 3)]
    [InlineData("sha1", 4)]
    [InlineData("sha256", 2)]
    [InlineData("sha256", 4)]
    public void EveryTruncationFailsUnlessItFallsAfterTheEntriesAndChecksum(string format, int version)
    {
        using var t = new TempDir();
        string[]? skip = version >= 3 ? ["b/c"] : null;
        var index = WriteIndex(t, format, version, ["a", "b/c", "b/d"], ["b/m"], skip, writeTree: true);
        var objectFormat = Format(format);

        // The cache tree extension follows the entries directly.
        var entriesEnd = index.AsSpan().IndexOf("TREE"u8);
        Assert.True(entriesEnd > 0);
        Assert.Equal(entriesEnd, index.AsSpan().LastIndexOf("TREE"u8));

        // Git ignores fewer bytes than an extension's header, and the cache tree only fits in the whole file.
        for (var cut = 0; cut <= index.Length; cut++)
        {
            var parsed = IndexFile.TryReadGitlinks(index.AsSpan(0, cut), objectFormat, out var gitlinks, out _);
            var afterEntries = cut - objectFormat.HashSize - entriesEnd;
            Assert.True(parsed == (afterEntries >= 0 && (afterEntries < 8 || cut == index.Length)), $"cut at {cut}");
            if (parsed)
                Assert.Equal(["b/m"], gitlinks);
        }
    }

    [Theory]
    [InlineData("sha1", 2)]
    [InlineData("sha1", 4)]
    [InlineData("sha256", 2)]
    [InlineData("sha256", 4)]
    public void TheOffsetTableGitWritesIsRead(string format, int version)
    {
        using var t = new TempDir();
        var files = Enumerable.Range(0, 40).Select(i => $"dir{i % 3}/file{i}");
        var index = WriteIndex(t, format, version, files, ["dir1/mod"], config: OffsetTableConfig);
        Assert.True(index.AsSpan().IndexOf("IEOT"u8) > 0);
        Assert.True(index.AsSpan().IndexOf("EOIE"u8) > 0);

        Assert.Equal(["dir1/mod"], Read(index, Format(format)));
    }

    /// <summary>An index with an offset table, and where its blocks and the end-of-entries extension are.</summary>
    private static (byte[] Index, int Blocks, int EntriesEndAt) OffsetTableIndex(TempDir t, int version)
    {
        var files = Enumerable.Range(0, 40).Select(i => $"dir{i % 3}/file{i}");
        var index = WriteIndex(t, "sha1", version, files, ["dir1/mod"], config: OffsetTableConfig);
        var blocks = index.AsSpan().IndexOf("IEOT"u8) + 12;
        var entriesEndAt = index.Length - 20 - 32 + 8;
        Assert.Equal("EOIE"u8, index.AsSpan(entriesEndAt - 8, 4));
        return (index, blocks, entriesEndAt);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void AnEndOfEntriesExtensionThatDisagreesWithTheEntriesFails(int version)
    {
        using var t = new TempDir();
        var (index, _, entriesEndAt) = OffsetTableIndex(t, version);
        var span = index.AsSpan(entriesEndAt);
        BinaryPrimitives.WriteUInt32BigEndian(span, BinaryPrimitives.ReadUInt32BigEndian(span) - 8);

        Assert.Equal("its end-of-entries extension doesn't match its entries", Fails(index));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void AnOffsetTableBlockThatDoesntStartAtAnEntryFails(int version)
    {
        using var t = new TempDir();
        var (index, blocks, _) = OffsetTableIndex(t, version);
        var second = index.AsSpan(blocks + 8);
        BinaryPrimitives.WriteUInt32BigEndian(second, BinaryPrimitives.ReadUInt32BigEndian(second) + 8);

        Assert.StartsWith("its offset table doesn't match entry", Fails(index));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void AnOffsetTableWhoseCountsDisagreeWithTheEntriesFails(int version)
    {
        using var t = new TempDir();
        var (index, blocks, _) = OffsetTableIndex(t, version);
        var firstCount = index.AsSpan(blocks + 4);
        BinaryPrimitives.WriteUInt32BigEndian(firstCount, BinaryPrimitives.ReadUInt32BigEndian(firstCount) + 1);

        Assert.StartsWith("its offset table doesn't match", Fails(index));
    }

    [Theory]
    [InlineData("sha1", 2)]
    [InlineData("sha1", 3)]
    [InlineData("sha1", 4)]
    [InlineData("sha256", 2)]
    [InlineData("sha256", 4)]
    public void TheResolveUndoRecordsGitWritesAreRead(string format, int version)
    {
        using var t = new TempDir();
        var repo = t.Sub("repo");
        Git.Run(repo, "init", "-q", $"--object-format={format}");
        var (a, b, c) = (Blob(t, repo, "a"), Blob(t, repo, "b"), Blob(t, repo, "c"));

        // A three-way read leaves f and the gitlink m in conflict, and g added on both sides, with no base stage.
        Git.Run(repo, "update-index", "--add", "--cacheinfo", $"100644,{a},f", "--cacheinfo", $"160000,{a},m");
        var baseTree = Git.Run(repo, "write-tree").Trim();
        string[] add = ["update-index", "--add"];
        Git.Run(repo, [.. add, "--cacheinfo", $"100644,{b},f", "--cacheinfo", $"100644,{b},g", "--cacheinfo",
            $"160000,{b},m"]);
        var ours = Git.Run(repo, "write-tree").Trim();
        Git.Run(repo, [.. add, "--cacheinfo", $"100644,{c},f", "--cacheinfo", $"100644,{c},g", "--cacheinfo",
            $"160000,{c},m"]);
        var theirs = Git.Run(repo, "write-tree").Trim();
        Git.Run(repo, "read-tree", "--empty");
        Git.Run(repo, "read-tree", "-m", baseTree, ours, theirs);

        // Resolving records each path's stages; the gitlink's come back as entries if the merge is undone.
        Git.Run(repo, [.. add, "--cacheinfo", $"100644,{b},f", "--cacheinfo", $"100644,{b},g"]);
        Git.Run(repo, "update-index", "--force-remove", "m");
        Git.Run(repo, "update-index", "--index-version", version.ToString());
        var undo = Git.Run(repo, "ls-files", "--resolve-undo").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(8, undo.Length);
        Assert.Empty(Git.Run(repo, "ls-files", "--stage", "m"));

        var index = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
        Assert.True(index.AsSpan().IndexOf("REUC"u8) > 0);
        Assert.Equal(["m"], Read(index, Format(format)));
    }

    /// <summary>Has git store a blob holding <paramref name="text"/> in <paramref name="repo"/>.</summary>
    /// <returns>The blob's object ID.</returns>
    private static string Blob(TempDir t, string repo, string text)
    {
        var file = Path.Combine(t.Path, text);
        File.WriteAllText(file, text);
        return Git.Run(repo, "hash-object", "-w", file).Trim();
    }

    [Fact]
    public void ASparseIndexGitWritesFails()
    {
        using var t = new TempDir();
        var repo = t.Sub("repo");
        Git.Run(repo, "init", "-q");
        File.WriteAllText(Path.Combine(t.Sub("repo", "a"), "x"), "x");
        File.WriteAllText(Path.Combine(t.Sub("repo", "b"), "y"), "y");
        Git.Run(repo, "add", ".");
        Git.Run(repo, "commit", "-q", "-m", "init");
        Git.Run(repo, "sparse-checkout", "set", "--cone", "--sparse-index", "a");

        var index = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
        Assert.Equal("entry 2 is a sparse index's directory, whose entries git reads from a tree", Fails(index));
    }

    [Fact]
    public void RandomDamageNeverThrows()
    {
        using var t = new TempDir();
        var files = Enumerable.Range(0, 30).Select(i => $"dir{i % 4}/file{i}");
        var random = new Random(1234);
        foreach (var version in new[] { 2, 3, 4 })
        {
            string[]? skip = version >= 3 ? ["dir1/file1"] : null;
            var original = WriteIndex(t, "sha1", version, files, ["dir2/mod"], skip, OffsetTableConfig);
            for (var round = 0; round < 3000; round++)
            {
                var damaged = (byte[])original.Clone();
                for (var flips = random.Next(1, 4); flips > 0; flips--)
                    damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                var length = random.Next(4) == 0 ? random.Next(damaged.Length) : damaged.Length;
                IndexFile.TryReadGitlinks(damaged.AsSpan(0, length), ObjectFormat.Sha1, out _, out _);
            }
        }
    }

    // Indexes built by hand, for what git doesn't write.

    private const int Sha1Size = 20;

    private static byte[] Header(uint version, uint count)
    {
        var header = new byte[12];
        "DIRC"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), version);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), count);
        return header;
    }

    /// <summary>The stat data, mode, object ID and flags of an entry, up to its name.</summary>
    private static byte[] Fixed(uint mode, int flags, int? extended = null)
    {
        var bytes = new byte[40 + Sha1Size + 2 + (extended is null ? 0 : 2)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(24), mode);
        bytes.AsSpan(40, Sha1Size).Fill(0x11);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(40 + Sha1Size), (ushort)flags);
        if (extended is { } value)
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(40 + Sha1Size + 2), (ushort)value);
        return bytes;
    }

    /// <summary>A version 2 or 3 entry, padded with NULs to a multiple of 8 bytes.</summary>
    private static byte[] Entry(uint mode, byte[] name, int? lengthField = null, int? extended = null)
    {
        var flags = (lengthField ?? Math.Min(name.Length, 0xFFF)) | (extended is null ? 0 : 0x4000);
        byte[] entry = [.. Fixed(mode, flags, extended), .. name];
        return [.. entry, .. new byte[8 - (entry.Length % 8)]];
    }

    private static byte[] Entry(uint mode, string name, int? lengthField = null, int? extended = null) =>
        Entry(mode, Encoding.UTF8.GetBytes(name), lengthField, extended);

    /// <summary>A version 4 entry, keeping all but <paramref name="strip"/> bytes of the previous name.</summary>
    private static byte[] Entry4(uint mode, byte[] strip, string suffix, int lengthField) =>
        [.. Fixed(mode, lengthField), .. strip, .. Encoding.UTF8.GetBytes(suffix), 0];

    private static byte[] Index(uint version, params byte[][] entries) =>
        [.. Header(version, (uint)entries.Length), .. entries.SelectMany(e => e), .. new byte[Sha1Size]];

    private const uint File644 = 0x81A4; // 0100644
    private const uint Gitlink = 0xE000; // 0160000

    [Fact]
    public void HandBuiltIndexesRead()
    {
        Assert.Equal(["m"], Read(Index(2, Entry(File644, "a"), Entry(Gitlink, "m")), ObjectFormat.Sha1));
        Assert.Equal(["m"], Read(Index(3, Entry(Gitlink, "m", extended: 0x6000)), ObjectFormat.Sha1));
        Assert.Equal(
            ["dir/mod"],
            Read(Index(4, Entry4(File644, [0], "dir/file", 8), Entry4(Gitlink, [4], "mod", 7)), ObjectFormat.Sha1));
    }

    [Fact]
    public void AnIndexWithNoEntriesReadsAsNoGitlinks() =>
        Assert.Empty(Read(Index(2), ObjectFormat.Sha1));

    [Fact]
    public void ABadHeaderFails()
    {
        Assert.Equal("it's shorter than an index's header and checksum", Fails([]));
        Assert.Equal("it's shorter than an index's header and checksum", Fails(Header(2, 0)));
        var index = Index(2, Entry(Gitlink, "m"));
        index[0] = (byte)'X';
        Assert.Equal("it doesn't start with an index's signature", Fails(index));
        Assert.Equal("its version is 1, not 2, 3 or 4", Fails(Index(1, Entry(Gitlink, "m"))));
        Assert.Equal("its version is 5, not 2, 3 or 4", Fails(Index(5, Entry(Gitlink, "m"))));
    }

    [Fact]
    public void AnEntryCountTheFileCantHoldFails()
    {
        byte[] index = [.. Header(2, uint.MaxValue), .. Entry(Gitlink, "m"), .. new byte[Sha1Size]];
        Assert.Equal($"it says it has {uint.MaxValue} entries, more than it can hold", Fails(index));

        byte[] oneShort = [.. Header(2, 2), .. Entry(Gitlink, "m"), .. new byte[Sha1Size]];
        Assert.False(IndexFile.TryReadGitlinks(oneShort, ObjectFormat.Sha1, out _, out _));
    }

    [Fact]
    public void AnIndexReadWithTheWrongObjectFormatFails()
    {
        using var t = new TempDir();
        var index = WriteIndex(t, "sha256", 2, ["a", "b"], ["m"]);
        Assert.False(IndexFile.TryReadGitlinks(index, ObjectFormat.Sha1, out _, out _));
    }

    [Fact]
    public void ANameWhoseLengthDisagreesWithItsFlagsFails()
    {
        // Git would take the flags' length, so its next entry would start elsewhere.
        Assert.Equal("entry 1's name isn't the length its flags give",
            Fails(Index(2, Entry(File644, "abc", lengthField: 5), Entry(Gitlink, "m"))));
        Assert.Equal("entry 1's name isn't the length its flags give",
            Fails(Index(2, Entry(File644, "abcdefgh", lengthField: 3), Entry(Gitlink, "m"))));
        Assert.Equal("entry 1's name isn't the length its flags give",
            Fails(Index(4, Entry4(Gitlink, [0], "mod", 2))));
    }

    [Fact]
    public void ANameRunningPastTheEndFails()
    {
        // The NUL is only in the checksum's place.
        byte[] index = [.. Header(2, 1), .. Fixed(Gitlink, 3), .. "mod"u8, .. Enumerable.Repeat((byte)'x', 19), 0];
        Assert.Equal("entry 1's name runs past the end", Fails(index));
        byte[] index4 = [.. Header(4, 1), .. Fixed(Gitlink, 0xFFF), 0, .. Enumerable.Repeat((byte)'x', 22)];
        Assert.Equal("entry 1's name runs past the end", Fails(index4));
    }

    [Fact]
    public void ExtendedFlagsOutsideVersions3And4OrUnknownToGitFail()
    {
        Assert.Equal("entry 1 has extended flags, which version 2 doesn't",
            Fails(Index(2, Entry(Gitlink, "m", extended: 0x4000))));
        Assert.Equal("entry 1 has extended flags git doesn't know",
            Fails(Index(3, Entry(Gitlink, "m", extended: 0x0001))));
    }

    [Fact]
    public void AVersion4PrefixLongerThanThePreviousNameFails()
    {
        Assert.Equal("entry 2 drops more of the previous name than it has",
            Fails(Index(4, Entry4(File644, [0], "abc", 3), Entry4(Gitlink, [4], "m", 1))));
        Assert.Equal("entry 1 drops more of the previous name than it has",
            Fails(Index(4, Entry4(Gitlink, [1], "m", 1))));
    }

    [Fact]
    public void AVersion4PrefixLengthPast64BitsFails()
    {
        byte[] strip = [.. Enumerable.Repeat((byte)0xFF, 10), 0x7F];
        Assert.Equal("entry 1's name doesn't parse", Fails(Index(4, Entry4(Gitlink, strip, "m", 1))));
    }

    /// <summary>
    /// A version 4 index whose first gitlink has a long name, followed by <paramref name="repeats"/> gitlinks that each
    /// keep all of the previous name and add two bytes.
    /// </summary>
    private static byte[] RepeatedLongName(int nameLength, int repeats)
    {
        IEnumerable<byte[]> repeated = Enumerable.Repeat(Entry4(Gitlink, [0], "bb", 0xFFF), repeats);
        return Index(4, [Entry4(Gitlink, [0], new string('a', nameLength), 0xFFF), .. repeated]);
    }

    [Fact]
    public void Version4NamesThatExpandPastTheBudgetFailWithoutLargeAllocations()
    {
        var index = RepeatedLongName(100_000, 1_500);
        Assert.True(index.Length < 200_000);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var parsed = IndexFile.TryReadGitlinks(index, ObjectFormat.Sha1, out _, out var failure);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(parsed);
        Assert.Equal("its submodule entries' paths add up to more than 1048576 bytes", failure);
        Assert.True(allocated < 8_000_000, $"allocated {allocated} bytes");
    }

    [Fact]
    public void ResolveUndoPathsCountAgainstTheSameBudget()
    {
        // Ten gitlinks of about 100,000 bytes each leave less than 50,000 bytes of the 1 MiB budget.
        var index = RepeatedLongName(100_000, 9);
        Assert.Equal(10, Read(index, ObjectFormat.Sha1).Count);

        var record = Record(new string('r', 40_000), "160000", "0", "0");
        Assert.Equal(11, Read(WithExtensions(index, Extension("REUC", record)), ObjectFormat.Sha1).Count);

        record = Record(new string('r', 50_000), "160000", "0", "0");
        Assert.Equal("its submodule entries' paths add up to more than 1048576 bytes",
            Fails(WithExtensions(index, Extension("REUC", record))));
    }

    [Fact]
    public void AGitlinkPathThatIsntUtf8Fails()
    {
        Assert.Equal("entry 1 is a submodule entry whose path isn't UTF-8",
            Fails(Index(2, Entry(Gitlink, [(byte)'m', 0xFF]))));
        Assert.Empty(Read(Index(2, Entry(File644, [(byte)'f', 0xFF])), ObjectFormat.Sha1));
    }

    /// <summary>An extension: its signature, its size and <paramref name="data"/>.</summary>
    private static byte[] Extension(string signature, byte[] data)
    {
        var header = new byte[8];
        Encoding.ASCII.GetBytes(signature).CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)data.Length);
        return [.. header, .. data];
    }

    /// <summary>Puts <paramref name="extensions"/> between an index's entries and its checksum.</summary>
    private static byte[] WithExtensions(byte[] index, params byte[][] extensions) =>
        [.. index[..^Sha1Size], .. extensions.SelectMany(e => e), .. new byte[Sha1Size]];

    /// <summary>A resolve-undo record: its path, its stages' modes and an object ID for each mode but 0.</summary>
    private static byte[] Record(byte[] path, params string[] modes) =>
    [
        .. path, 0,
        .. modes.SelectMany(mode => Encoding.ASCII.GetBytes(mode).Append((byte)0)),
        .. new byte[Sha1Size * modes.Count(mode => mode != "0")],
    ];

    private static byte[] Record(string path, params string[] modes) => Record(Encoding.UTF8.GetBytes(path), modes);

    private static byte[] ResolveUndo(params byte[][] records) =>
        WithExtensions(Index(2, Entry(File644, "a")), Extension("REUC", [.. records.SelectMany(r => r)]));

    [Fact]
    public void AResolveUndoRecordWithAGitlinkStageReportsIt()
    {
        var index = ResolveUndo(Record("f", "100644", "100755", "120000"), Record("m", "0", "160000", "100644"));
        Assert.Equal(["m"], Read(index, ObjectFormat.Sha1));
    }

    [Theory]
    [InlineData("040000")]
    [InlineData("100664")]
    [InlineData("160644")]
    [InlineData("00")]
    [InlineData("0160000")]
    [InlineData(" 160000")]
    [InlineData("+160000")]
    [InlineData("040000160000")] // 0160000 once Git cuts it to 32 bits
    [InlineData("")]
    public void AResolveUndoModeGitDoesntWriteFails(string mode)
    {
        var index = ResolveUndo(Record("f", "100644", "0", "0"), Record("m", "0", mode, "160000"));
        Assert.Equal("its resolve-undo record 2 has a mode git doesn't write", Fails(index));
    }

    [Fact]
    public void MalformedResolveUndoRecordsFail()
    {
        var good = Record("m", "160000", "0", "0");
        byte[][] malformed =
        [
            [.. "m"u8], // no NUL after the path
            [.. "m"u8, 0], // nothing after the path
            [.. "m"u8, 0, .. "160000"u8], // no NUL after a mode
            [.. "m"u8, 0, .. "0"u8, 0, .. "0"u8, 0, .. "0"u8, 0], // nothing after the last mode, which Git refuses
            good[..^1], // an object ID cut short
            [.. good, .. "x"u8], // a second record cut short
        ];
        foreach (var record in malformed)
            Assert.StartsWith("its resolve-undo record", Fails(ResolveUndo(record)));

        Assert.Equal("its resolve-undo record 1 is a submodule entry whose path isn't UTF-8",
            Fails(ResolveUndo(Record([(byte)'m', 0xFF], "160000", "0", "0"))));
    }

    [Fact]
    public void EveryCutOfResolveUndoRecordsFailsUnlessItFallsBetweenThem()
    {
        var first = Record("f", "100644", "100644", "100644");
        byte[] records = [.. first, .. Record("m", "160000", "0", "160000")];
        for (var cut = 0; cut <= records.Length; cut++)
        {
            var index = WithExtensions(Index(2), Extension("REUC", records[..cut]));
            var parsed = IndexFile.TryReadGitlinks(index, ObjectFormat.Sha1, out _, out _);
            Assert.True(parsed == (cut == 0 || cut == first.Length || cut == records.Length), $"cut at {cut}");
        }
    }

    [Theory]
    [InlineData(0x0000u)] // 0
    [InlineData(0x8000u)] // 0100000
    [InlineData(0x81B4u)] // 0100664
    [InlineData(0xA1FFu)] // 0120777
    [InlineData(0xE1A4u)] // 0160644
    [InlineData(0xF000u)] // 0170000
    [InlineData(0x6000u)] // 060000
    public void EntryModesGitDoesntWriteFail(uint mode) =>
        Assert.Equal($"entry 2 has mode {Convert.ToString(mode, 8)}, which git doesn't write",
            Fails(Index(2, Entry(File644, "a"), Entry(mode, "m"))));

    [Fact]
    public void ASparseDirectoryEntryFails()
    {
        // Git adds an entry for each one in the tree the directory entry names, gitlinks included.
        const string Refused = "entry 1 is a sparse index's directory, whose entries git reads from a tree";
        Assert.Equal(Refused, Fails(WithExtensions(Index(3, Entry(0x4000, "d/", extended: 0x4000)),
            Extension("sdir", []))));
        Assert.Equal(Refused, Fails(Index(2, Entry(0x41ED, "d/"))));
    }

    [Fact]
    public void TheSparseIndexAndSplitIndexExtensionsFail()
    {
        var index = Index(2, Entry(Gitlink, "m"));
        Assert.Equal("it's a sparse index, whose entries git reads from trees",
            Fails(WithExtensions(index, Extension("sdir", []))));
        Assert.Equal("it's a split index, whose entries git reads from a shared index file",
            Fails(WithExtensions(index, Extension("link", new byte[Sha1Size]))));
    }

    [Fact]
    public void OnlyExtensionsGitIgnoresAreSkipped()
    {
        var index = Index(2, Entry(Gitlink, "m"));
        Assert.Equal(["m"], Read(WithExtensions(index, Extension("ZABC", [1, 2, 3]), Extension("TREE", [])),
            ObjectFormat.Sha1));
        foreach (var signature in new[] { "zabc", "1ABC", "@ABC", "[ABC" })
        {
            Assert.Equal("it has an extension git doesn't know and refuses",
                Fails(WithExtensions(index, Extension(signature, []))));
        }
    }

    [Fact]
    public void AnExtensionRunningPastTheEndFails()
    {
        foreach (var size in new[] { 4u, uint.MaxValue })
        {
            var index = WithExtensions(Index(2, Entry(Gitlink, "m")), Extension("ZABC", [1, 2, 3]));
            BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(index.Length - Sha1Size - 7), size);
            Assert.Equal("an extension runs past the end", Fails(index));
        }

        // Git ignores fewer bytes than an extension's header.
        byte[] trailing = [.. Index(2, Entry(Gitlink, "m"))[..^Sha1Size], 1, 2, 3, 4, 5, 6, 7, .. new byte[Sha1Size]];
        Assert.Equal(["m"], Read(trailing, ObjectFormat.Sha1));
    }

    [Fact]
    public void AVersion4OffsetTableBlockMustStartWithAWholeName()
    {
        // Git reads each block with no previous name, so a block that keeps part of one has a name Git reads apart.
        var first = Entry4(File644, [0], "dir/file", 8);
        byte[] Indexed(byte[] second)
        {
            var table = new byte[4 + 16];
            BinaryPrimitives.WriteUInt32BigEndian(table, 1);
            BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(4), 12);
            BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(12), (uint)(12 + first.Length));
            BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(16), 1);
            var endOfEntries = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(endOfEntries, (uint)(12 + first.Length + second.Length));
            return WithExtensions(Index(4, first, second), Extension("IEOT", table), Extension("EOIE", endOfEntries));
        }

        Assert.Equal(["dir/mod"], Read(Indexed(Entry4(Gitlink, [8], "dir/mod", 7)), ObjectFormat.Sha1));
        Assert.Equal("its offset table doesn't match entry 2", Fails(Indexed(Entry4(Gitlink, [4], "mod", 7))));
    }
}

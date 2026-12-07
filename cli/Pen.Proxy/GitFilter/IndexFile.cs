using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Pen.Shared.Text;

namespace Pen.Proxy.GitFilter;

/// <summary>Reads the submodule entries (gitlinks) from a Git index file: versions 2 to 4, SHA-1 or SHA-256.</summary>
/// <remarks>
/// <para>
/// The file is hostile input, and a gitlink this misses is one host Git still sees, so everything is read as Git reads
/// it, and whatever Git could read differently is refused. Each entry's name has the length its flags give and ends at
/// its first NUL, since Git trusts the flags and a NUL elsewhere would put the next entry somewhere else to Git.
/// </para>
/// <para>
/// Git builds entries from the entries themselves and, when a merge is undone (git checkout -m, git restore --merge,
/// git update-index --unresolve), from the resolve-undo records, so both are read and a gitlink in either counts. The
/// end-of-entries extension and the offset table it leads to let Git read blocks of entries apart from their own
/// offsets, so they're refused unless they agree with reading in order. What Git would build entries from that this
/// can't see is refused: a sparse index's directory entries and its sdir extension (entries from trees), a split
/// index's link extension (entries from a shared index file), and any entry mode but the four Git writes, since Git
/// takes other modes as directories or gitlinks.
/// </para>
/// <para>
/// The cache tree adds no entries on its own, the untracked cache and file system monitor extensions add none, and Git
/// ignores any other extension whose signature starts with an uppercase letter, so those are skipped; Git refuses the
/// rest, as this does. Every extension has to fit before the trailing checksum. The checksum isn't checked, and Git
/// doesn't verify it when it reads an index either.
/// </para>
/// <para>
/// A known limit: in a repo with cone-mode sparse checkout and index.sparse set, Git can collapse a directory whose
/// entries are all skip-worktree into a sparse directory entry whose tree it takes from the cache tree's object ID, not
/// from those entries. This doesn't check the cache tree against the entries, so a gitlink only in such a tree is
/// missed.
/// </para>
/// <para>
/// Nothing is allocated before the length it's for has been checked against the bytes there. Version 4 names repeat
/// part of the previous name, so they can expand to many times the file's size: they're rebuilt in one buffer no
/// larger than the file, and the gitlink paths decoded, resolve-undo ones included, add up to at most 1 MiB or the
/// file's length, whichever is more, or the index fails.
/// </para>
/// </remarks>
internal static class IndexFile
{
    private const int HeaderSize = 12; // "DIRC", version, entry count
    private const int StatDataSize = 40; // ctime, mtime, dev, ino, mode, uid, gid and size: 10 × 4 bytes
    private const int ModeOffset = 24;
    private const uint TypeMask = 0xF000; // S_IFMT
    private const uint DirectoryType = 0x4000; // S_IFDIR, a sparse index's directory entries
    private const uint RegularMode = 0x81A4; // 0100644
    private const uint ExecutableMode = 0x81ED; // 0100755
    private const uint SymlinkMode = 0xA000; // 0120000
    private const uint GitlinkMode = 0xE000; // 0160000
    private const int ExtendedFlag = 0x4000;
    private const int NameLengthMask = 0x0FFF; // the name's length, or this for 0xFFF or more
    private const int KnownExtendedFlags = 0x6000; // intent-to-add and skip-worktree; Git refuses any other
    private const int EndOfEntriesSize = 32; // "EOIE", its size, the entries' end and a 20-byte hash
    private const uint EndOfEntriesDataSize = 24;
    private const uint OffsetTableVersion = 1;
    private const int OffsetTableBlockSize = 8; // a block's offset and entry count
    private const int ExtensionHeaderSize = 8; // signature and size
    private const int ResolveUndoStages = 3;
    private const int MinPathBudget = 1 << 20; // bytes of gitlink paths any index may decode to

    /// <summary>Reads the paths of the gitlinks in an index file.</summary>
    /// <param name="index">The whole file.</param>
    /// <param name="format">The object format of the repo whose index it is.</param>
    /// <param name="gitlinks">The gitlinks' paths, as Git stores them, relative to the working tree.</param>
    /// <param name="failure">Why it doesn't parse, as a short phrase such as "entry 3 runs past the end".</param>
    /// <returns>Whether every entry parsed.</returns>
    public static bool TryReadGitlinks(
        ReadOnlySpan<byte> index,
        ObjectFormat format,
        [NotNullWhen(true)] out IReadOnlySet<string>? gitlinks,
        [NotNullWhen(false)] out string? failure)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var budget = new PathBudget(Math.Max(index.Length, MinPathBudget));
        failure = ReadEntries(index, format.HashSize, found, budget);
        gitlinks = failure is null ? found : null;
        return failure is null;
    }

    /// <summary>Reads every entry, adding each gitlink's path to <paramref name="gitlinks"/>.</summary>
    /// <returns>Why the entries don't parse, or null once they all have.</returns>
    private static string? ReadEntries(
        ReadOnlySpan<byte> index,
        int hashSize,
        HashSet<string> gitlinks,
        PathBudget budget)
    {
        if (index.Length < HeaderSize + hashSize)
            return "it's shorter than an index's header and checksum";
        if (!index[..4].SequenceEqual("DIRC"u8))
            return "it doesn't start with an index's signature";
        var version = BinaryPrimitives.ReadUInt32BigEndian(index[4..]);
        if (version is < 2 or > 4)
            return $"its version is {version}, not 2, 3 or 4";
        var count = BinaryPrimitives.ReadUInt32BigEndian(index[8..]);

        // Entries end before the trailing checksum at the latest.
        var end = index.Length - hashSize;
        var fixedSize = StatDataSize + hashSize + 2;
        var smallestEntry = version == 4 ? fixedSize + 2 : (fixedSize + 8) & ~7;
        if (count > (end - HeaderSize) / smallestEntry)
            return $"it says it has {count} entries, more than it can hold";
        if (FindOffsetTable(index, hashSize, out var entriesEnd, out var table, out var blocks) is { } badTable)
            return badTable;

        byte[] previous = []; // version 4 names are compressed against the previous entry's
        var previousLength = 0;
        var block = 0;
        long nextBlockStart = 0;
        var pos = HeaderSize;
        for (long entry = 1; entry <= count; entry++)
        {
            var start = pos;
            if (end - pos < fixedSize)
                return $"entry {entry} runs past the end";
            var mode = BinaryPrimitives.ReadUInt32BigEndian(index[(pos + ModeOffset)..]);
            int flags = BinaryPrimitives.ReadUInt16BigEndian(index[(pos + StatDataSize + hashSize)..]);
            pos += fixedSize;
            if ((flags & ExtendedFlag) != 0)
            {
                if (version < 3)
                    return $"entry {entry} has extended flags, which version 2 doesn't";
                if (end - pos < 2)
                    return $"entry {entry} runs past the end";
                if ((BinaryPrimitives.ReadUInt16BigEndian(index[pos..]) & ~KnownExtendedFlags) != 0)
                    return $"entry {entry} has extended flags git doesn't know";
                pos += 2;
            }

            // Git reads each block in the offset table from the block's own offset, with no previous name.
            var startsBlock = blocks > 0 && entry - 1 == nextBlockStart;
            if (startsBlock)
            {
                if (block == blocks)
                    return "its offset table lists fewer entries than it has";
                var listed = index.Slice(table + (block * OffsetTableBlockSize), OffsetTableBlockSize);
                var entries = BinaryPrimitives.ReadUInt32BigEndian(listed[4..]);
                if (BinaryPrimitives.ReadUInt32BigEndian(listed) != start || entries == 0)
                    return $"its offset table doesn't match entry {entry}";
                nextBlockStart += entries;
                block++;
            }

            var lengthField = flags & NameLengthMask;
            ReadOnlySpan<byte> path;
            if (version == 4)
            {
                if (!TryReadVarint(index[..end], ref pos, out var strip))
                    return $"entry {entry}'s name doesn't parse";
                if (strip > (ulong)previousLength)
                    return $"entry {entry} drops more of the previous name than it has";
                var kept = previousLength - (int)strip;
                if (startsBlock && kept != 0)
                    return $"its offset table doesn't match entry {entry}";
                if (MeasureName(index[pos..end], lengthField, kept, entry, out var suffixLength) is { } badName)
                    return badName;
                var length = kept + suffixLength;
                if (length > previous.Length)
                    Array.Resize(ref previous, (int)Math.Min(Math.Max(length, previous.Length * 2L), index.Length));
                index.Slice(pos, suffixLength).CopyTo(previous.AsSpan(kept));
                previousLength = length;
                pos += suffixLength + 1;
                path = previous.AsSpan(0, length);
            }
            else
            {
                if (MeasureName(index[pos..end], lengthField, 0, entry, out var length) is { } badName)
                    return badName;
                path = index.Slice(pos, length);

                // Each entry is padded with 1 to 8 NULs to a multiple of 8 bytes, which Git skips unread.
                var size = ((long)(pos - start) + length + 8) & ~7L;
                if (end - start < size)
                    return $"entry {entry} runs past the end";
                pos = start + (int)size;
            }

            if ((mode & TypeMask) == DirectoryType)
                return $"entry {entry} is a sparse index's directory, whose entries git reads from a tree";
            if (mode is not (RegularMode or ExecutableMode or SymlinkMode or GitlinkMode))
                return $"entry {entry} has mode {Convert.ToString(mode, 8)}, which git doesn't write";
            if (mode == GitlinkMode)
            {
                if (!budget.TryTake(path.Length))
                    return budget.Exceeded;

                // Strict decoding keeps paths that differ in their bytes apart.
                if (StrictUtf8.DecodeOrNull(path) is not { } text)
                    return $"entry {entry} is a submodule entry whose path isn't UTF-8";
                gitlinks.Add(text);
            }
        }

        if (blocks > 0 && (block != blocks || nextBlockStart != count))
            return "its offset table doesn't match its entries";
        if (entriesEnd >= 0 && entriesEnd != pos)
            return "its end-of-entries extension doesn't match its entries";
        return ReadExtensions(index[pos..end], hashSize, gitlinks, budget);
    }

    /// <summary>
    /// Reads the extensions between the entries and the checksum, adding each gitlink a resolve-undo record holds to
    /// <paramref name="gitlinks"/>.
    /// </summary>
    /// <returns>Why the extensions don't parse or can't be checked, or null.</returns>
    private static string? ReadExtensions(
        ReadOnlySpan<byte> extensions,
        int hashSize,
        HashSet<string> gitlinks,
        PathBudget budget)
    {
        // Git reads an extension wherever a header fits before the checksum, and ignores fewer bytes than that.
        while (extensions.Length >= ExtensionHeaderSize)
        {
            var signature = extensions[..4];
            var size = BinaryPrimitives.ReadUInt32BigEndian(extensions[4..]);
            if (size > (uint)(extensions.Length - ExtensionHeaderSize))
                return "an extension runs past the end";
            var data = extensions.Slice(ExtensionHeaderSize, (int)size);
            if (signature.SequenceEqual("link"u8))
                return "it's a split index, whose entries git reads from a shared index file";
            if (signature.SequenceEqual("sdir"u8))
                return "it's a sparse index, whose entries git reads from trees";
            if (signature[0] is < (byte)'A' or > (byte)'Z')
                return "it has an extension git doesn't know and refuses";
            if (signature.SequenceEqual("REUC"u8) && ReadResolveUndo(data, hashSize, gitlinks, budget) is { } badRecord)
                return badRecord;

            // TREE adds no entries on its own (a sparse index can take trees from it: see the remarks), and UNTR,
            // FSMN, EOIE, IEOT and the extensions git ignores add none.
            extensions = extensions[(ExtensionHeaderSize + (int)size)..];
        }
        return null;
    }

    /// <summary>
    /// Reads the resolve-undo records, adding the path of each with a gitlink among its stages to
    /// <paramref name="gitlinks"/>.
    /// </summary>
    /// <param name="data">The extension's data.</param>
    /// <param name="hashSize">The size of an object ID.</param>
    /// <param name="gitlinks">The gitlinks found so far.</param>
    /// <param name="budget">What's left of the bytes of gitlink paths to decode.</param>
    /// <returns>Why a record doesn't parse, or null.</returns>
    /// <remarks>
    /// Each record is a NUL-terminated path, three NUL-terminated octal modes (0 for a stage that's absent), then an
    /// object ID for each stage that's there. Git refuses a record that ends the data after its path or a mode. A mode
    /// written other than as Git writes one of the four entry modes is refused: Git's parse accepts more spellings.
    /// </remarks>
    private static string? ReadResolveUndo(
        ReadOnlySpan<byte> data,
        int hashSize,
        HashSet<string> gitlinks,
        PathBudget budget)
    {
        for (var record = 1; !data.IsEmpty; record++)
        {
            if (!TryTakeField(ref data, out var path))
                return $"its resolve-undo record {record} runs past the end";
            var stages = 0;
            var hasGitlink = false;
            for (var stage = 0; stage < ResolveUndoStages; stage++)
            {
                if (!TryTakeField(ref data, out var mode))
                    return $"its resolve-undo record {record} runs past the end";
                if (mode.SequenceEqual("0"u8))
                    continue;
                if (!IsEntryMode(mode))
                    return $"its resolve-undo record {record} has a mode git doesn't write";
                hasGitlink |= mode.SequenceEqual("160000"u8);
                stages++;
            }

            if (data.Length < stages * hashSize)
                return $"its resolve-undo record {record} runs past the end";
            data = data[(stages * hashSize)..];
            if (hasGitlink)
            {
                if (!budget.TryTake(path.Length))
                    return budget.Exceeded;
                if (StrictUtf8.DecodeOrNull(path) is not { } text)
                    return $"its resolve-undo record {record} is a submodule entry whose path isn't UTF-8";
                gitlinks.Add(text);
            }
        }
        return null;
    }

    /// <summary>Whether a resolve-undo record's mode is one of the four entry modes, as Git writes it.</summary>
    private static bool IsEntryMode(ReadOnlySpan<byte> mode) =>
        mode.SequenceEqual("100644"u8) || mode.SequenceEqual("100755"u8) || mode.SequenceEqual("120000"u8)
        || mode.SequenceEqual("160000"u8);

    /// <summary>Takes a NUL-terminated field off the front of <paramref name="data"/>.</summary>
    /// <param name="data">The bytes left, which lose the field and its NUL.</param>
    /// <param name="field">The field without its NUL.</param>
    /// <returns>False if no NUL ends the field or nothing follows the NUL.</returns>
    private static bool TryTakeField(ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> field)
    {
        var length = data.IndexOf((byte)0);
        if (length < 0 || length + 1 >= data.Length)
        {
            field = default;
            return false;
        }
        field = data[..length];
        data = data[(length + 1)..];
        return true;
    }

    /// <summary>Measures an entry's name, or its version 4 suffix, which a NUL ends.</summary>
    /// <param name="rest">The bytes from the name to the end of the entries.</param>
    /// <param name="lengthField">The name's length from the entry's flags.</param>
    /// <param name="kept">How much of the previous name the name starts with (only in version 4).</param>
    /// <param name="entry">The entry's number, from 1, for the failure.</param>
    /// <param name="length">The length of the bytes before the NUL.</param>
    /// <returns>Why the name doesn't parse, or null.</returns>
    private static string? MeasureName(ReadOnlySpan<byte> rest, int lengthField, int kept, long entry, out int length)
    {
        length = rest.IndexOf((byte)0);
        if (length < 0)
            return $"entry {entry}'s name runs past the end";

        // At the mask, Git reads up to the NUL; below it, it takes the flags' length as given.
        if (lengthField != NameLengthMask && kept + length != lengthField)
            return $"entry {entry}'s name isn't the length its flags give";
        return null;
    }

    /// <summary>
    /// Finds the extensions that let Git read blocks of entries apart: the end-of-entries extension, then the offset
    /// table it leads to.
    /// </summary>
    /// <param name="index">The whole file.</param>
    /// <param name="hashSize">The size of an object ID, and of the trailing checksum.</param>
    /// <param name="entriesEnd">Where the end-of-entries extension says the entries end, or -1 if there's none.</param>
    /// <param name="table">Where the offset table's list of blocks starts.</param>
    /// <param name="blocks">How many blocks it lists, or 0 if Git wouldn't use one.</param>
    /// <returns>Why they can't be read, or null.</returns>
    /// <remarks>
    /// Git looks for the end-of-entries extension only at its fixed place before the checksum, and ignores it if its
    /// hash of the extension headers doesn't match. That hash isn't checked: a file Git wouldn't use it in only has to
    /// agree with its entries too.
    /// </remarks>
    private static string? FindOffsetTable(
        ReadOnlySpan<byte> index,
        int hashSize,
        out long entriesEnd,
        out int table,
        out int blocks)
    {
        entriesEnd = -1;
        table = 0;
        blocks = 0;
        var at = index.Length - hashSize - EndOfEntriesSize;
        if (at < HeaderSize || !index.Slice(at, 4).SequenceEqual("EOIE"u8))
            return null;
        if (BinaryPrimitives.ReadUInt32BigEndian(index[(at + 4)..]) != EndOfEntriesDataSize)
            return "its end-of-entries extension isn't the size git writes";
        entriesEnd = BinaryPrimitives.ReadUInt32BigEndian(index[(at + 8)..]);

        // Git walks the extension headers from there to find the offset table.
        var extensionsEnd = index.Length - hashSize;
        for (var offset = entriesEnd; offset <= extensionsEnd - 8;)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(index[((int)offset + 4)..]);
            if (!index.Slice((int)offset, 4).SequenceEqual("IEOT"u8))
            {
                offset += 8 + size;
                continue;
            }

            if (size < 4 || offset + 8 + size > extensionsEnd)
                return "its offset table runs past the end";
            var count = (size - 4) / OffsetTableBlockSize;

            // Git ignores a table of another version, or with no blocks, and reads the entries in order.
            if (BinaryPrimitives.ReadUInt32BigEndian(index[((int)offset + 8)..]) == OffsetTableVersion && count > 0)
            {
                table = (int)offset + 12;
                blocks = (int)count;
            }
            return null;
        }
        return null;
    }

    /// <summary>Reads Git's offset varint, where each continuation byte adds one before shifting.</summary>
    /// <returns>False if it runs past the end, or past 64 bits, which Git reads as 0 without consuming it.</returns>
    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        if (pos >= data.Length)
            return false;
        var c = data[pos++];
        value = c & 127u;
        while ((c & 128) != 0)
        {
            value++;
            if (value == 0 || value >> 57 != 0 || pos >= data.Length)
                return false;
            c = data[pos++];
            value = (value << 7) + (c & 127u);
        }
        return true;
    }

    /// <summary>The bytes of gitlink paths left to decode, which every decoded path counts against.</summary>
    /// <param name="limit">The bytes that may be decoded in all.</param>
    private sealed class PathBudget(long limit)
    {
        private long _used;

        /// <summary>Gets why the index fails once a path doesn't fit.</summary>
        public string Exceeded => $"its submodule entries' paths add up to more than {limit} bytes";

        /// <summary>Takes <paramref name="bytes"/> from what's left.</summary>
        /// <returns>False, taking nothing, if fewer are left.</returns>
        public bool TryTake(int bytes)
        {
            if (bytes > limit - _used)
                return false;
            _used += bytes;
            return true;
        }
    }
}

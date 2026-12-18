using System.Text.Json;

namespace Pen.Shared.Control;

/// <summary>pen-proxy's record of the paths a session protects: for each, whether a mount protected it at the last
/// look and which, and how it lost its protection, if it did. It's the session's list of the protected paths that lost
/// their protection, which its end reports.</summary>
/// <remarks>
/// <para>
/// pen-proxy keeps it in the session's events dir, as <see cref="FileName"/>, which outlives the proxy's container
/// across Docker's restarts of it but not the session (each session gets a new one), and which only the proxy's
/// container mounts: the agent can't reach it, nor pen-proxy's files through <c>/proc</c>, as pen-proxy is
/// non-dumpable. Unlike the event log, it never rotates and nothing is dropped from it. pen-proxy writes it whole,
/// through a rename, before it publishes a loss and before it fails for one, so the next run, and the session's end,
/// read what the last run found. A run that finds one is a restart, and one that finds none is the session's first.
/// </para>
/// <para>
/// It holds one entry for each path in proxy.json's <c>Protect:Paths</c>, in that order, so it's never larger than
/// <see cref="ProxyConfigFile.MaxProtectedPaths"/> of them.
/// </para>
/// </remarks>
/// <param name="Tree">The project dir, as the proxy's container has it (at the path the host has it).</param>
/// <param name="RunStarted">When the run of pen-proxy that wrote it started watching, by its clock: a record older
/// than the proxy's last start wasn't written by its last run, which may have found what this doesn't say.</param>
/// <param name="Paths">An entry for each protected path, in proxy.json's order.</param>
internal sealed record ProtectRecord(string Tree, DateTimeOffset RunStarted, IReadOnlyList<ProtectRecordEntry> Paths)
{
    /// <summary>The record's name in the events dir.</summary>
    public const string FileName = "protect-record";

    /// <summary>The most bytes a record takes: an entry for each of the most paths, each its longest
    /// (<see cref="ProxyConfigFile.MaxProtectedPathLength"/>) with every code unit escaped in six bytes, and its mount.
    /// </summary>
    public const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>Reads a record.</summary>
    /// <param name="json">The record's bytes.</param>
    /// <returns>The record, or null where it isn't one: not JSON as pen-proxy writes it, too many entries, an empty
    /// path or tree, a path given twice, a mount without <see cref="ProtectMountState.Protected"/>, or a loss for a
    /// path that isn't read-only.</returns>
    public static ProtectRecord? Parse(ReadOnlySpan<byte> json)
    {
        ProtectRecord? record;
        try
        {
            record = JsonSerializer.Deserialize(json, ProtectRecordJson.Default.ProtectRecord);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return null;
        }
        if (record is null || record.Tree.Length == 0 || record.Paths.Count > ProxyConfigFile.MaxProtectedPaths)
            return null;
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var entry in record.Paths)
        {
            if (entry.Path.Length == 0 || !seen.Add(entry.Path)
                || (entry.Mount is not null && entry.State is not ProtectMountState.Protected)
                || (entry.Lost is not null && !entry.ReadOnly)
                || !Enum.IsDefined(entry.State) || (entry.Lost is { } lost && !Enum.IsDefined(lost)))
            {
                return null;
            }
        }
        return record;
    }

    /// <summary>Formats the record, as <see cref="Parse"/> reads it.</summary>
    public byte[] Format() => JsonSerializer.SerializeToUtf8Bytes(this, ProtectRecordJson.Default.ProtectRecord);

    /// <summary>Lists the paths that lost their protection.</summary>
    /// <returns>Each read-only path with a loss, and how, in the record's order.</returns>
    public IReadOnlyList<(string Path, ProtectLoss Reason)> FindLost() =>
        [.. Paths.Where(entry => entry.Lost is not null).Select(entry => (entry.Path, entry.Lost!.Value))];
}

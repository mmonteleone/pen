using Pen.Shared.Control;

namespace Pen.Egress;

/// <summary>What a session's record of its protected paths says, as its proxy last wrote it in the events dir
/// (<see cref="ProtectRecord"/>): the protected paths that lost their protection, and how.</summary>
/// <param name="Outcome">How reading it went: only <see cref="ProtectRecordOutcome.Read"/> says which paths were lost,
/// and so that none were where it lists none.</param>
/// <param name="Record">The record, with <see cref="ProtectRecordOutcome.Read"/>, and with
/// <see cref="ProtectRecordOutcome.Incomplete"/> where it could be read; otherwise null.</param>
/// <remarks>Its paths come from pen-proxy, which takes them from proxy.json, not from the agent; whoever prints them
/// escapes them all the same, as the end's other paths.</remarks>
internal sealed record ProtectRecordReading(ProtectRecordOutcome Outcome, ProtectRecord? Record)
{
    /// <summary>Gets the reading of no record.</summary>
    public static ProtectRecordReading Missing { get; } = new(ProtectRecordOutcome.Missing, null);

    /// <summary>Gets the reading of something that can't be read as a record.</summary>
    public static ProtectRecordReading Unreadable { get; } = new(ProtectRecordOutcome.Unreadable, null);

    /// <summary>Gets the protected paths the record says lost their protection, with how, in its order; none where
    /// it couldn't be read, which <see cref="Outcome"/> tells apart from none lost.</summary>
    public IReadOnlyList<LostProtection> Lost =>
        Record is { } record
            ? [.. record.FindLost().Select(lost => new LostProtection(record.Tree, lost.Path, lost.Reason))]
            : [];

    /// <summary>Reads a record's bytes.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The reading: <see cref="ProtectRecordOutcome.Read"/>, or <see cref="ProtectRecordOutcome.Damaged"/>
    /// where they aren't a record.</returns>
    public static ProtectRecordReading Parse(ReadOnlySpan<byte> bytes) =>
        bytes.Length <= ProtectRecord.MaxBytes && ProtectRecord.Parse(bytes) is { } record
            ? new(ProtectRecordOutcome.Read, record)
            : new(ProtectRecordOutcome.Damaged, null);
}

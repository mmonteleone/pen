namespace Pen.Shared.Control;

/// <summary>What pen-proxy last found of one path the session protects (<see cref="ProtectRecord"/>).</summary>
/// <param name="Path">The path, relative to the record's tree, with '/' between names, as proxy.json gives it.
/// </param>
/// <param name="ReadOnly">Whether it's made read-only; otherwise it's a directory bound over itself, read-write, for
/// a protected path below it, and never lost itself.</param>
/// <param name="State">Whether a mount protected it at the last look.</param>
/// <param name="Mount">With <see cref="ProtectMountState.Protected"/>, which mount, or null where pen-proxy couldn't
/// read it; otherwise null.</param>
/// <param name="Lost">How it lost its protection during the session, or null where it never did. Kept once set, but
/// for <see cref="ProtectLoss.Unverified"/>, which a later, plainer reason replaces.</param>
internal sealed record ProtectRecordEntry(
    string Path, bool ReadOnly, ProtectMountState State, ProtectMountIdentity? Mount, ProtectLoss? Lost);

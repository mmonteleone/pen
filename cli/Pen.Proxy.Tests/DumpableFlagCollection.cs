namespace Pen.Proxy.Tests;

/// <summary>Runs alone: the dumpable flag belongs to the whole process, so a test that clears it, or compares it with
/// what <c>status</c> reports, can't run beside another that changes it.</summary>
[CollectionDefinition(nameof(DumpableFlagCollection), DisableParallelization = true)]
public sealed class DumpableFlagCollection;

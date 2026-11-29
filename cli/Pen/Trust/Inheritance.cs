namespace Pen.Trust;

/// <summary>
/// What a request takes from one other directory of the repo, as found before asking, so it can be found again on
/// this directory's store as it is when the request is recorded.
/// </summary>
/// <param name="Request">The whole request.</param>
/// <param name="Found">The split by the store it takes from, or null when it takes nothing.</param>
/// <param name="Others">The repo's other directories' stores, as they were read to find it.</param>
/// <param name="ReviewedHash">The hash of the private copy the request's layer was taken from, or null.</param>
internal sealed record Inheritance(
    TrustRequest Request,
    InheritedApprovals? Found,
    IReadOnlyList<TrustStore> Others,
    string? ReviewedHash)
{
    /// <summary>What still needs approving.</summary>
    public TrustRequest Rest => Found?.Rest ?? Request;

    /// <summary>Whether <paramref name="own"/> still has the request take what it was found to.</summary>
    /// <remarks>
    /// The same stores split the request the same way, so it holds when the same store is found. One that takes
    /// nothing holds for any store: what's recorded then is only what the user approved here. So does a request
    /// that <paramref name="own"/> approves whole by now: recording it combines nothing.
    /// </remarks>
    public bool HoldsFor(TrustStore own) =>
        Found is null
        || TrustGate.FindInherited(Request, own, Others, ReviewedHash)?.Dir == Found.Dir
        || TrustGate.Split(Request, own, ReviewedHash).Rest.IsEmpty;
}

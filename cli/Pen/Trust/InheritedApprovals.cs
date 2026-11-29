namespace Pen.Trust;

/// <summary>A request split by what one other directory of the repo approved.</summary>
/// <param name="Dir">That directory, as its store names it.</param>
/// <param name="Inherited">The items its store approves, which are approved here too without asking.</param>
/// <param name="Rest">The items that still need approving.</param>
internal sealed record InheritedApprovals(string Dir, TrustRequest Inherited, TrustRequest Rest);

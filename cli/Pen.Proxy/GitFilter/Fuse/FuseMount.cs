namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>A FUSE connection start.sh mounted, and the export root it's mounted over.</summary>
/// <param name="Root">The export's root: one of proxy.json's <c>GitFilter:Exports</c>.</param>
/// <param name="Channel">The connection's device.</param>
internal sealed record FuseMount(string Root, IFuseChannel Channel);

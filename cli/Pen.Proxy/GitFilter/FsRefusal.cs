namespace Pen.Proxy.GitFilter;

/// <summary>A change an export's rules refused.</summary>
/// <param name="Path">The path refused, relative to the export root, with '/' between names; "" for the root.</param>
/// <param name="Reason">Why, worded to follow the path.</param>
internal sealed record FsRefusal(string Path, string Reason);

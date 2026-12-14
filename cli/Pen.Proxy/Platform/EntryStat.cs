namespace Pen.Proxy.Platform;

/// <summary>What <c>stat</c> reports of a name in a directory, without following a symlink there.</summary>
/// <param name="Stat">The fields the git filter also uses.</param>
/// <param name="Type">What kind of file it is.</param>
/// <param name="Links">How many hard links it has.</param>
internal readonly record struct EntryStat(FileStat Stat, FileHandleType Type, long Links);

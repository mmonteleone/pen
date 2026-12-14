namespace Pen.Proxy.GitFilter;

/// <summary>Who in the sandbox made a request, as its transport reports them.</summary>
/// <param name="Uid">The caller's user ID.</param>
/// <param name="Gid">The caller's primary group ID.</param>
internal readonly record struct FsCaller(uint Uid, uint Gid);

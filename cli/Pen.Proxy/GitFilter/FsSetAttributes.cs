namespace Pen.Proxy.GitFilter;

/// <summary>The attributes a setattr changes; each one left null stays as it is.</summary>
/// <param name="Mode">The new permission bits, setuid, setgid and sticky included (12 bits).</param>
/// <param name="Size">The new size: a shorter one truncates the file, a longer one extends it with zeros.</param>
/// <param name="ATime">The new access time, UTC.</param>
/// <param name="MTime">The new modification time, UTC.</param>
internal readonly record struct FsSetAttributes(
    uint? Mode = null, long? Size = null, DateTime? ATime = null, DateTime? MTime = null)
{
    /// <summary>Gets whether nothing is to change.</summary>
    public bool IsEmpty => Mode is null && Size is null && ATime is null && MTime is null;
}

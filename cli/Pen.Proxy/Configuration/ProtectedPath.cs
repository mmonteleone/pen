namespace Pen.Proxy.Configuration;

/// <summary>A path start.sh protects in the target's mount namespace, with pen-mount.</summary>
/// <remarks><c>ProxyOptionsLoader</c> checks <see cref="Path"/> and <see cref="Kind"/>.</remarks>
internal sealed class ProtectedPath
{
    /// <summary>Gets or sets the path: an absolute path in normal form with no control character, inside
    /// <c>Watcher:Tree</c>, which pen binds at the same path in the proxy's container as in the target's, so
    /// pen-mount can check that what it binds in the target is what the proxy's container finds there.</summary>
    public string? Path { get; set; }

    /// <summary>Gets or sets how it's protected.</summary>
    public ProtectedPathKind Kind { get; set; } = ProtectedPathKind.ReadOnly;
}

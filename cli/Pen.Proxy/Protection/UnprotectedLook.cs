namespace Pen.Proxy.Protection;

/// <summary>What a look at the paths no mount protects found (<see cref="ProtectMountCheck.LookAtUnprotected"/>).
/// </summary>
/// <param name="Protectable">The first path start.sh can protect now, or null.</param>
/// <param name="Changed">Whether what's at any changed since the last look.</param>
internal readonly record struct UnprotectedLook(string? Protectable, bool Changed);

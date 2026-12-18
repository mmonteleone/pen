using Pen.Platform;
using Pen.Shared.Control;

namespace Pen.Masking;

/// <summary>A protected path that lost its protection while the session ran, as pen-proxy's record says.</summary>
/// <param name="RelativePath">Its path in the project, /-separated, without a trailing '/'. Pass it through
/// <see cref="Out.Field"/> before printing it.</param>
/// <param name="IsDirectory">Whether it's a protected directory rather than a file.</param>
/// <param name="Reason">How it lost its protection.</param>
internal sealed record LostProtectedPath(string RelativePath, bool IsDirectory, ProtectLoss Reason);

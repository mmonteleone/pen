using Pen.Shared.Control;

namespace Pen.Egress;

/// <summary>A path the session protects whose protection the proxy found lost while the session ran, as its event log
/// records it (<see cref="ProtectLost"/>).</summary>
/// <param name="Tree">The project dir, at the path the host has it.</param>
/// <param name="Path">The protected path, relative to <paramref name="Tree"/>, with '/' between names; a directory's
/// without a trailing '/'. It comes from the log, which the agent can't write but whoever prints it escapes as the
/// end's other paths.</param>
/// <param name="Reason">What the proxy found at the path then.</param>
internal sealed record LostProtection(string Tree, string Path, ProtectLoss Reason);

namespace Pen.Shared.Control;

/// <summary>The files pen-proxy's event log keeps in its directory.</summary>
/// <remarks>
/// Each line of either file is one <see cref="ControlReply"/>, as the control channel streams it: an
/// <see cref="ControlReply.Event"/>, or a <see cref="ControlReply.Dropped"/> notice counting the events lost just
/// before the next line. Lines are written whole. When <see cref="Current"/> would grow past its limit it's renamed to
/// <see cref="Previous"/>, replacing the one there, and a new one is started, so reading <see cref="Previous"/> and
/// then <see cref="Current"/> gives the events in order.
/// </remarks>
internal static class EventLogFiles
{
    /// <summary>The file events are written to now.</summary>
    public const string Current = "events.jsonl";

    /// <summary>The file written before <see cref="Current"/>, if the log has rotated.</summary>
    public const string Previous = "events.jsonl.1";

    /// <summary>How large <see cref="Current"/> grows before it's rotated, in bytes, unless proxy.json sets another
    /// limit (pen never does).</summary>
    public const int DefaultMaxFileBytes = 16 * 1024 * 1024;
}

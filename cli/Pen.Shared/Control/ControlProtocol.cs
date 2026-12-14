namespace Pen.Shared.Control;

/// <summary>The control channel's protocol: newline-delimited JSON between pen and pen-proxy.</summary>
/// <remarks>
/// <para>Each message is one JSON object on one line, UTF-8, ended by a newline. A connection starts with the
/// client's <see cref="ControlRequest.Hello"/>, which the server answers with its own; versions that differ end the
/// connection after an error. Then the client sends requests (<see cref="ControlRequest"/>), each answered in order
/// (<see cref="ControlReply"/>). After <see cref="ControlRequest.Subscribe"/>, events arrive between replies until
/// the client closes its side, and the server closes the connection once it has answered everything sent.</para>
/// <para>A revision names one policy: pen never sends two different policies with the same revision, so a server
/// already holding a revision holds that policy.</para>
/// </remarks>
internal static class ControlProtocol
{
    /// <summary>The protocol version both sides must speak.</summary>
    public const int Version = 1;

    /// <summary>The longest message either side accepts, in bytes, without its newline.</summary>
    public const int MaxLineBytes = 1 << 20;
}

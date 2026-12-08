using System.Buffers;
using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Proxy.Events;

/// <summary>Writes the newline-delimited JSON that both the control channel's event stream and the event log carry:
/// each line one <see cref="ControlReply"/>.</summary>
internal static class EventLines
{
    /// <summary>Appends <paramref name="reply"/> and its newline to <paramref name="buffer"/>.</summary>
    /// <param name="json">A writer, reset here to <paramref name="buffer"/>.</param>
    /// <param name="buffer">Where the line goes.</param>
    /// <param name="reply">The reply.</param>
    public static void WriteReply(Utf8JsonWriter json, IBufferWriter<byte> buffer, ControlReply reply)
    {
        json.Reset(buffer);
        JsonSerializer.Serialize(json, reply, ControlJson.Default.ControlReply);
        json.Flush();
        buffer.Write("\n"u8);
    }

    /// <summary>Appends <paramref name="domainEvent"/> as a <see cref="ControlReply.Event"/> line, without
    /// allocating a reply for it.</summary>
    /// <param name="json">A writer, reset here to <paramref name="buffer"/>.</param>
    /// <param name="buffer">Where the line goes.</param>
    /// <param name="domainEvent">The event.</param>
    public static void WriteEvent(Utf8JsonWriter json, IBufferWriter<byte> buffer, ProxyEvent domainEvent)
    {
        json.Reset(buffer);
        json.WriteStartObject();
        json.WriteString(ControlJson.TypeProperty, "event");
        json.WritePropertyName("event");
        JsonSerializer.Serialize(json, domainEvent, ControlJson.Default.ProxyEvent);
        json.WriteEndObject();
        json.Flush();
        buffer.Write("\n"u8);
    }
}

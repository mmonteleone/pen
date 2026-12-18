using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>What an answer (<see cref="ControlRequest.Answer"/>) makes of the requests an ask holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AskVerdict>))]
internal enum AskVerdict
{
    /// <summary>Let them through, to any address, with no change to the policy
    /// (<see cref="EgressReason.AllowedOnce"/>).</summary>
    [JsonStringEnumMemberName("once")]
    Once,

    /// <summary>Refuse them now, as nothing allowing them would.</summary>
    [JsonStringEnumMemberName("refuse")]
    Refuse,
}

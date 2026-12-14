using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>What became of a request the egress proxy decided on (<see cref="EgressDecided"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EgressOutcome>))]
internal enum EgressOutcome
{
    /// <summary>Allowed and connected.</summary>
    [JsonStringEnumMemberName("allowed")]
    Allowed,

    /// <summary>Refused by the policy, with a 403.</summary>
    [JsonStringEnumMemberName("refused")]
    Refused,

    /// <summary>Allowed, but the destination couldn't be reached, with a 503.</summary>
    [JsonStringEnumMemberName("unreachable")]
    Unreachable,
}

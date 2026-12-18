using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>What ended an ask (<see cref="EgressAskEnded"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AskOutcome>))]
internal enum AskOutcome
{
    /// <summary>A policy put in force allows the host: the requests go on under it.</summary>
    [JsonStringEnumMemberName("allowed")]
    Allowed,

    /// <summary>A policy put in force denies the host: the requests are refused.</summary>
    [JsonStringEnumMemberName("denied")]
    Denied,

    /// <summary>An answer let the requests through once.</summary>
    [JsonStringEnumMemberName("once")]
    Once,

    /// <summary>An answer refused the requests.</summary>
    [JsonStringEnumMemberName("refused")]
    Refused,

    /// <summary>Nobody answered by the deadline: the requests are refused.</summary>
    [JsonStringEnumMemberName("timeout")]
    Timeout,

    /// <summary>The last connection that answers asks closed: the requests are refused.</summary>
    [JsonStringEnumMemberName("no-askers")]
    NoAskers,

    /// <summary>The proxy is stopping: the requests are refused.</summary>
    [JsonStringEnumMemberName("stopping")]
    Stopping,
}

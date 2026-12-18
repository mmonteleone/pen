using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>The control channel's JSON, source-generated for Native AOT.</summary>
/// <remarks>Strict on input, since either side may be talking to something broken: unknown members, a missing or
/// null member that isn't optional, and nesting deeper than a message needs are all errors.</remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    AllowOutOfOrderMetadataProperties = true,
    MaxDepth = 8)]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlReply))]
[JsonSerializable(typeof(ProxyEvent))]
[JsonSerializable(typeof(ControlRequest.Hello), TypeInfoPropertyName = "RequestHello")]
[JsonSerializable(typeof(ControlRequest.Status), TypeInfoPropertyName = "RequestStatus")]
[JsonSerializable(typeof(ControlReply.Hello), TypeInfoPropertyName = "ReplyHello")]
[JsonSerializable(typeof(ControlReply.Status), TypeInfoPropertyName = "ReplyStatus")]
[JsonSerializable(typeof(ControlRequest.Ask), TypeInfoPropertyName = "RequestAsk")]
[JsonSerializable(typeof(ControlRequest.Answer), TypeInfoPropertyName = "RequestAnswer")]
internal sealed partial class ControlJson : JsonSerializerContext
{
    /// <summary>The member naming each message's type, written first.</summary>
    public const string TypeProperty = "type";
}

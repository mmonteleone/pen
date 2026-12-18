using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>The JSON of <see cref="ProtectRecord"/>, source-generated for Native AOT.</summary>
/// <remarks>Strict on input: only pen-proxy writes the record, so anything else is a damaged one. Every member is
/// written, nulls included, and so must be there to be read.</remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    MaxDepth = 8)]
[JsonSerializable(typeof(ProtectRecord))]
internal sealed partial class ProtectRecordJson : JsonSerializerContext;

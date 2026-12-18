using System.Text.Json.Serialization;

namespace Pen.Egress;

/// <summary>egress-grants' JSON (<see cref="EgressGrants"/>), source-generated for Native AOT.</summary>
/// <remarks>Strict on input, as Pen reads back only what it wrote: anything else is a damaged file, which grants
/// nothing.</remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    MaxDepth = 4)]
[JsonSerializable(typeof(EgressGrants))]
internal sealed partial class EgressGrantsJson : JsonSerializerContext;

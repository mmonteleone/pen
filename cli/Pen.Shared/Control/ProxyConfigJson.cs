using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>proxy.json's JSON (<see cref="ProxyConfigFile"/>), source-generated for Native AOT.</summary>
/// <remarks>Member names as pen-proxy's options declare them. Strict on input: pen reads back only what it wrote, so
/// anything else is an error.</remarks>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    MaxDepth = 8)]
[JsonSerializable(typeof(ProxyConfigFile))]
internal sealed partial class ProxyConfigJson : JsonSerializerContext;

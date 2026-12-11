using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>proxy.json's JSON (<see cref="ProxyConfigFile"/>), source-generated for Native AOT.</summary>
/// <remarks>Member names as pen-proxy's options declare them, with a setting that's null left out, so pen-proxy keeps
/// its default. Strict on input: pen reads back only what it wrote, so anything else is an error.</remarks>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    MaxDepth = 8)]
[JsonSerializable(typeof(ProxyConfigFile))]
internal sealed partial class ProxyConfigJson : JsonSerializerContext;

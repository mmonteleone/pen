using System.Text.Json.Serialization;

namespace Pen.Proxy.Configuration;

/// <summary>Describes the shape of <see cref="ProxyOptions"/> (which settings are objects, lists or values), so
/// <see cref="ProxyOptionsLoader"/> can check proxy.json's structure without reflection.</summary>
/// <remarks>Metadata only: nothing is serialized through it.</remarks>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ProxyOptions))]
internal sealed partial class ProxyOptionsShape : JsonSerializerContext;

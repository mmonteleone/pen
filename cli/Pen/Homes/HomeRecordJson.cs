using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pen.Homes;

/// <summary>The JSON of a home's manifest and pending record, source-generated for Native AOT.</summary>
/// <remarks>Strict on input, as Pen reads back only what it wrote: every member must be there, nulls included, and
/// nothing else may be. A computed member is internal rather than <c>[JsonIgnore]</c>, whose name the serializer
/// would accept and drop.</remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    AllowDuplicateProperties = false,
    MaxDepth = 8)]
[JsonSerializable(typeof(HomeManifest))]
[JsonSerializable(typeof(HomePendingRecord))]
internal sealed partial class HomeRecordJson : JsonSerializerContext
{
    /// <summary>Reads the top-level <c>version</c> of a record, before its shape, which another version may change.
    /// </summary>
    /// <returns>The version, or null where the bytes aren't a JSON object with an integer version.</returns>
    internal static int? ReadVersion(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 8 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isVersion = reader.ValueTextEquals("version"u8);
                if (!reader.Read())
                    return null;
                if (isVersion)
                {
                    return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var version)
                        ? version
                        : null;
                }
                reader.Skip();
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads a record of type <typeparamref name="T"/>, checking its version first.</summary>
    /// <exception cref="FormatException">The bytes are too many, from another version of Pen, or not in the shape
    /// written.</exception>
    internal static T Read<T>(ReadOnlySpan<byte> json, int maxBytes, int version, Func<T, string?> findProblem)
        where T : class
    {
        if (json.Length > maxBytes)
            throw new FormatException("it's larger than Pen writes");
        var found = ReadVersion(json) ?? throw new FormatException("it isn't in the shape Pen writes");
        if (found != version)
            throw new FormatException("it was written by another version of Pen");
        T? record;
        try
        {
            record = (T?)JsonSerializer.Deserialize(json, typeof(T), Default);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            throw new FormatException("it isn't in the shape Pen writes", error);
        }
        if (record is null)
            throw new FormatException("it isn't in the shape Pen writes");
        if (findProblem(record) is { } problem)
            throw new FormatException(problem);
        return record;
    }
}

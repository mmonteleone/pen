using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pen.Homes;

/// <summary>Reads and writes an enum in a home's records by its JSON name alone, exactly as written: an integer, a
/// string that holds one, a list of names or a name with spaces around it is refused, so only a value Pen names is
/// read back.</summary>
/// <remarks>Each member must have a JSON name (<see cref="JsonStringEnumMemberNameAttribute"/>). The table of names
/// is built once, from the enum's fields, which the trimmer keeps for each enum this is used with.</remarks>
internal sealed class HomeEnumConverter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum>
    : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    private static readonly Dictionary<TEnum, string> NamesByValue = BuildNames();

    private static readonly Dictionary<string, TEnum> ValuesByName =
        NamesByValue.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

    /// <inheritdoc/>
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"a {typeof(TEnum).Name} must be named");
        var name = reader.GetString();
        if (name is null || !ValuesByName.TryGetValue(name, out var value))
            throw new JsonException($"not a {typeof(TEnum).Name}");
        return value;
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        if (!NamesByValue.TryGetValue(value, out var name))
            throw new JsonException($"not a {typeof(TEnum).Name}");
        writer.WriteStringValue(name);
    }

    private static Dictionary<TEnum, string> BuildNames()
    {
        Dictionary<TEnum, string> names = [];
        foreach (var field in typeof(TEnum).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var name = field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name
                ?? throw new InvalidOperationException($"{typeof(TEnum).Name}.{field.Name} has no JSON name");
            names.Add((TEnum)field.GetValue(null)!, name);
        }
        return names;
    }
}

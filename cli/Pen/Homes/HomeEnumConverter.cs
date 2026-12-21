using System.Text.Json.Serialization;

namespace Pen.Homes;

/// <summary>Reads and writes an enum in a home's records by its JSON name alone: an integer, or a string that holds
/// one, is refused, so only a value Pen names is read back.</summary>
internal sealed class HomeEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(null, allowIntegerValues: false)
    where TEnum : struct, Enum;

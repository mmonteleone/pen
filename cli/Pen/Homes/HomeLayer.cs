using System.Text.Json.Serialization;

namespace Pen.Homes;

/// <summary>A source of a repo's sandbox home, lowest precedence first. The writable home itself is above them all.
/// </summary>
[JsonConverter(typeof(HomeEnumConverter<HomeLayer>))]
internal enum HomeLayer
{
    /// <summary>Pen's embedded defaults and the rendered Git identity.</summary>
    [JsonStringEnumMemberName("defaults")]
    Defaults = 1,

    /// <summary>The personal files user config selects from the user's home.</summary>
    [JsonStringEnumMemberName("inherited")]
    Inherited = 2,

    /// <summary>The home seed, ~/.config/pen/home/.</summary>
    [JsonStringEnumMemberName("seed")]
    Seed = 3,
}

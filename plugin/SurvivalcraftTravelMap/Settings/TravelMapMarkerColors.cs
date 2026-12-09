using SurvivalcraftTravelMap.Map;

namespace SurvivalcraftTravelMap.Settings;

/// <summary>
/// The colours the player may give their arrow and saved points. Index 0 is "the marker's own"
/// (the arrow's cyan or white, a saved point's gold), so files that predate the choice keep their look.
/// </summary>
public static class TravelMapMarkerColors
{
    private static readonly Rgba32[] Colors =
    [
        default,
        new(235, 64, 52, 255),
        new(255, 150, 40, 255),
        new(250, 220, 60, 255),
        new(90, 200, 80, 255),
        new(60, 200, 230, 255),
        new(80, 120, 255, 255),
        new(200, 90, 230, 255),
        new(245, 245, 245, 255),
    ];

    private static readonly string[] Keys = ["Default", "Red", "Orange", "Yellow", "Green", "Cyan", "Blue", "Purple", "White"];

    public static int Count => Colors.Length;

    /// <summary>The colour at <paramref name="index"/>, or <paramref name="own"/> for 0 and anything out of range.</summary>
    public static Rgba32 Resolve(int index, Rgba32 own) =>
        index > 0 && index < Colors.Length ? Colors[index] : own;

    /// <summary>The language key suffix for the colour's name (markerColor + key).</summary>
    public static string KeyOf(int index) => index >= 0 && index < Keys.Length ? Keys[index] : Keys[0];
}

using SurvivalcraftTravelMap.Map;

namespace SurvivalcraftTravelMap.Tests;

/// <summary>What the map draws for a stored colour: lit and graded (<see cref="MapColorGrade"/>), then tinted for the time of day.</summary>
internal static class TestColors
{
    /// <summary>What the flat look draws for a stored colour: the grade, then the match to the game's colours.</summary>
    public static Rgba32 Graded(Rgba32 color, float brightness = 1f, byte shade = 0, float strength = 0f) =>
        MapColorMatch.Correct(MapColorGrade.Apply(color, shade, strength, NightTint.ForBrightness(brightness)), MapLook.Flat, MapColorMatch.Kind.Ground);
}

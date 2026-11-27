using SurvivalcraftTravelMap.Map;

namespace SurvivalcraftTravelMap.Tests;

/// <summary>What the map draws for a stored colour: lit and graded (<see cref="MapColorGrade"/>), then tinted for the time of day.</summary>
internal static class TestColors
{
    public static Rgba32 Graded(Rgba32 color, float brightness = 1f, byte shade = 0, float strength = 0f) =>
        MapColorGrade.Apply(color, shade, strength, NightTint.ForBrightness(brightness));
}

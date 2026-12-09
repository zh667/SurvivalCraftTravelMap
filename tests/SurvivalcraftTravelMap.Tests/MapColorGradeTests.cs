using SurvivalcraftTravelMap.Map;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

public sealed class MapColorGradeTests
{
    private static readonly Rgba32 Grass = new(96, 150, 60, 255);
    private static readonly Rgba32 Stone = new(128, 128, 128, 255);

    private static float Luminance(Rgba32 c) => (0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B);

    [Fact]
    public void Flat_ground_keeps_about_its_brightness()
    {
        foreach (var color in new[] { Grass, Stone, new Rgba32(211, 196, 149, 255) })
        {
            var graded = MapColorGrade.Apply(color, TerrainHeightShading.Neutral, 1f, NightTint.Day);
            Assert.InRange(Luminance(graded) / Luminance(color), 0.92f, 1.12f);
        }
    }

    [Fact]
    public void Flat_ground_is_lit_warm_and_slopes_away_from_the_light_turn_cool()
    {
        var flat = MapColorGrade.Apply(Stone, TerrainHeightShading.Neutral, 1f, NightTint.Day);
        var away = MapColorGrade.Apply(Stone, TerrainHeightShading.Encode(0.52f), 1f, NightTint.Day);

        Assert.True(flat.R > flat.B, $"flat grey stone should read warm, was {flat}");
        Assert.True(away.B > away.R, $"a shaded slope should read cool, was {away}");
        Assert.True(Luminance(away) < Luminance(flat) * 0.85f);
    }

    [Fact]
    public void Slopes_toward_the_light_are_brighter_than_flat_ground()
    {
        var flat = MapColorGrade.Apply(Grass, TerrainHeightShading.Neutral, 1f, NightTint.Day);
        var toward = MapColorGrade.Apply(Grass, TerrainHeightShading.Encode(1.3f), 1f, NightTint.Day);

        Assert.True(Luminance(toward) > Luminance(flat));
    }

    [Fact]
    public void Off_strength_ignores_the_saved_shade()
    {
        Assert.Equal(
            MapColorGrade.Apply(Grass, TerrainHeightShading.Neutral, 0f, NightTint.Day),
            MapColorGrade.Apply(Grass, TerrainHeightShading.Encode(0.3f), 0f, NightTint.Day));
    }

    [Fact]
    public void Unknown_legacy_shade_is_lit_like_flat_ground()
    {
        Assert.Equal(
            MapColorGrade.Apply(Grass, TerrainHeightShading.Neutral, 1f, NightTint.Day),
            MapColorGrade.Apply(Grass, TerrainHeightShading.Unknown, 1f, NightTint.Day));
    }

    [Fact]
    public void Transparent_pixels_stay_transparent()
    {
        Assert.Equal(default, MapColorGrade.Apply(default, TerrainHeightShading.Neutral, 1f, NightTint.Day));
    }

    [Fact]
    public void Sand_stays_warm_and_snow_cool_at_night()
    {
        var night = NightTint.ForBrightness(0.4f);
        var sand = MapColorGrade.Apply(new Rgba32(211, 196, 149, 255), TerrainHeightShading.Neutral, 1f, night);
        var snow = MapColorGrade.Apply(SeasonalTerrainColor.Snow, TerrainHeightShading.Neutral, 1f, night);

        Assert.True(sand.R > sand.B, $"sand should stay warm at night, was {sand}");
        Assert.True(snow.B > snow.R, $"snow should read cool at night, was {snow}");
    }

    [Fact]
    public void Night_tint_is_white_by_day_and_moonlight_blue_at_night()
    {
        Assert.Equal(new NightTint(1f, 1f, 1f), NightTint.ForBrightness(1f));

        var night = NightTint.ForBrightness(0.4f);
        Assert.True(night.B > night.G && night.G > night.R);
        Assert.InRange(night.G, 0.39f, 0.41f);

        var dusk = NightTint.ForBrightness(0.7f);
        Assert.True(dusk.B - dusk.R < night.B / night.R * dusk.R, "dusk is less blue than night");
        Assert.True(dusk.G > night.G);
    }
}

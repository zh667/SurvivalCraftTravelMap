using SurvivalcraftTravelMap.Map;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

public sealed class MapShadingTests
{
    private static readonly Rgba32 Stone = new(128, 128, 128, 255);
    private static readonly Rgba32 Water = new(0, 60, 64, 255);
    private static readonly MapPaint Day = new(MapLook.Shaded, 1f, NightTint.Day, 0f);

    private static MapTerrainPixel Pixel(byte sun = 255, byte sky = 255, int height = 64, byte water = 0, byte glow = 0, ushort content = 3) =>
        new(Stone, TerrainHeightShading.Neutral, default, new MapRelief(MapRelief.EncodeHeight(height), sun, sky, water, glow, content));

    private static float Luminance(Rgba32 c) => (0.2126f * c.R) + (0.7152f * c.G) + (0.0722f * c.B);

    [Fact]
    public void Shadow_is_darker_and_cooler_than_sunlit_ground()
    {
        var lit = MapShading.Paint(Pixel(), Stone, Day);
        var shadow = MapShading.Paint(Pixel(sun: 0), Stone, Day);

        Assert.True(Luminance(shadow) < Luminance(lit) * 0.75f, $"lit {lit}, shadow {shadow}");
        Assert.True(lit.R > lit.B, $"sunlit stone reads warm: {lit}");
        Assert.True(shadow.B > shadow.R, $"shadowed stone reads cool: {shadow}");
    }

    [Fact]
    public void Less_sky_is_darker_and_high_ground_brighter()
    {
        Assert.True(Luminance(MapShading.Paint(Pixel(sky: 40), Stone, Day)) < Luminance(MapShading.Paint(Pixel(), Stone, Day)));
        Assert.True(Luminance(MapShading.Paint(Pixel(height: 120), Stone, Day)) > Luminance(MapShading.Paint(Pixel(height: 40), Stone, Day)));
    }

    [Fact]
    public void Torches_glow_warm_at_night_and_not_by_day()
    {
        var night = new MapPaint(MapLook.Shaded, 1f, NightTint.ForNight(1f), 1f);
        var dark = MapShading.Paint(Pixel(), Stone, night);
        var lit = MapShading.Paint(Pixel(glow: 14), Stone, night);

        Assert.True(lit.R > dark.R + 40 && lit.R > lit.B, $"dark {dark}, by a torch {lit}");
        Assert.Equal(MapShading.Paint(Pixel(), Stone, Day), MapShading.Paint(Pixel(glow: 14), Stone, Day));
    }

    [Fact]
    public void Shallow_water_is_lighter_and_more_turquoise_than_deep_water()
    {
        var shallow = MapShading.Paint(Pixel(water: 2, content: 7) with { Color = Water }, Water, Day);
        var deep = MapShading.Paint(Pixel(water: 20, content: 7) with { Color = Water }, Water, Day);

        Assert.True(Luminance(shallow) > Luminance(deep) * 1.3f, $"shallow {shallow}, deep {deep}");
        Assert.True(shallow.G - shallow.B > deep.G - deep.B, $"shallows read more turquoise: {shallow} vs {deep}");
    }

    [Fact]
    public void Flat_look_and_pixels_without_relief_use_the_plain_grade()
    {
        var flat = new MapPaint(MapLook.Flat, 1f, NightTint.Day, 0f);
        var expected = MapColorMatch.Correct(MapColorGrade.Apply(Stone, TerrainHeightShading.Neutral, 1f, NightTint.Day), MapLook.Flat, MapColorMatch.Kind.Ground);

        Assert.Equal(expected, MapShading.Paint(Pixel(sun: 0), Stone, flat));
        Assert.Equal(expected, MapShading.Paint(new MapTerrainPixel(Stone, TerrainHeightShading.Neutral), Stone, Day));
    }

    [Fact]
    public void Colours_are_brought_to_the_games_saturation_and_water_greyer_still()
    {
        // The game's grass is far less saturated than the map's was (colorcheck, 2026-12-07).
        var grass = new Rgba32(78, 160, 30, 255);
        static float Saturation(Rgba32 c) => (Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B))) / (float)Math.Max(c.R, Math.Max(c.G, c.B));

        var flat = MapColorMatch.Correct(grass, MapLook.Flat, MapColorMatch.Kind.Ground);
        var shaded = MapColorMatch.Correct(grass, MapLook.Shaded, MapColorMatch.Kind.Ground);
        var water = MapColorMatch.Correct(grass, MapLook.Flat, MapColorMatch.Kind.Water);
        Assert.True(Saturation(flat) < Saturation(grass));
        Assert.True(Saturation(shaded) < Saturation(flat));
        Assert.True(Saturation(water) < Saturation(flat));
        // Leaves keep more of their colour than grass.
        Assert.True(Saturation(MapColorMatch.Correct(grass, MapLook.Shaded, MapColorMatch.Kind.Leaves)) > Saturation(shaded));

        // Greys only get the brightness; transparent stays transparent.
        Assert.Equal(new Rgba32(91, 91, 91, 255), MapColorMatch.Correct(new Rgba32(100, 100, 100, 255), MapLook.Flat, MapColorMatch.Kind.Ground));
        Assert.Equal(default, MapColorMatch.Correct(default, MapLook.Shaded, MapColorMatch.Kind.Ground));
    }

    [Fact]
    public void Cached_textures_are_painted_by_day_and_tinted_per_frame()
    {
        Assert.Equal(new MapPaint(MapLook.Shaded, 1f, NightTint.Day, 0f), MapPaint.For(MapLook.Shaded, 1f, 0.5f, tintPerFrame: true));
        var direct = MapPaint.For(MapLook.Shaded, 1f, 0.4f, tintPerFrame: false);
        Assert.Equal(1f, direct.Night);
        Assert.Equal(NightTint.ForBrightness(0.4f), direct.Tint);
    }

    [Fact]
    public void Glow_layer_is_warm_near_light_and_empty_elsewhere()
    {
        var paint = new MapPaint(MapLook.Shaded, 1f, NightTint.Day, 0f);
        Assert.Equal(default, MapShading.Glow(Pixel(), Stone, paint));
        Assert.Equal(default, MapShading.Glow(Pixel(glow: 14), Stone, paint with { Look = MapLook.Flat }));

        var glow = MapShading.Glow(Pixel(glow: 14), Stone, paint);
        Assert.True(glow.R > glow.G && glow.G > glow.B && glow.A == 255, $"{glow}");
        Assert.True(MapShading.Glow(Pixel(glow: 5), Stone, paint).R < glow.R);
    }
}

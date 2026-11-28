namespace SurvivalcraftTravelMap.Map;

/// <summary>How the map draws the terrain, chosen in the settings ("地图画面").</summary>
public enum MapLook
{
    /// <summary>One colour per block with slope shading: the look before 2.9.1, the cheapest.</summary>
    Flat,

    /// <summary>Flat plus shadows, sky occlusion, height shade, clear water and night glow.</summary>
    Shaded,

    /// <summary>Light and shade seen from an angle, so towers stand up and cliffs show their faces.</summary>
    Oblique,
}

public static class MapLooks
{
    /// <summary>The looks the settings offer, in order.</summary>
    public static IReadOnlyList<MapLook> Offered { get; } = [MapLook.Flat, MapLook.Shaded];

    /// <summary>True when the look lights the ground around torches at night.</summary>
    public static bool Glows(this MapLook look) => look != MapLook.Flat;
}

/// <summary>The colour to draw for a terrain pixel, given its season-resolved colour.</summary>
public delegate Rgba32 TerrainPainter(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint);

/// <summary>
/// Everything a terrain pixel's final colour depends on besides the pixel: the look, the relief
/// contrast setting and the time of day.
/// </summary>
/// <param name="Night">0 by day to 1 at the darkest night (see <see cref="NightTint.NightAmount"/>).</param>
public readonly record struct MapPaint(MapLook Look, float Strength, NightTint Tint, float Night)
{
    public static MapPaint FlatDay(float strength) => new(MapLook.Flat, strength, NightTint.Day, 0f);

    /// <summary>
    /// The paint for a map brightness from <see cref="DayNightBrightness"/>. The cached textures
    /// (<paramref name="tintPerFrame"/>) are painted by day and tinted for the night each frame, with
    /// the torch glow on a layer of its own added on top (<see cref="MapShading.Glow"/>), so the
    /// night never makes them repaint; drawing straight from the tiles paints both in.
    /// </summary>
    public static MapPaint For(MapLook look, float strength, float brightness, bool tintPerFrame) =>
        tintPerFrame
            ? new MapPaint(look, strength, NightTint.Day, 0f)
            : new MapPaint(look, strength, NightTint.ForBrightness(brightness), NightTint.NightAmount(brightness));
}

/// <summary>Plain colours of blocks by number, for drawing the floor under clear water.</summary>
public static class MapBlockColors
{
    private static IReadOnlyDictionary<int, Rgba32> s_colors = new Dictionary<int, Rgba32>();

    public static void Set(IReadOnlyDictionary<int, Rgba32> colors) =>
        s_colors = colors ?? throw new ArgumentNullException(nameof(colors));

    public static bool TryGet(int content, out Rgba32 color) => s_colors.TryGetValue(content, out color);
}

/// <summary>
/// Lights a terrain pixel from its recorded relief the way Diorama (MIT,
/// github.com/SunkenInTime/diorama, <c>bake/Lighting.java</c>, <c>bake/TileBaker.java</c> and
/// <c>shaders/core/tile_night.fsh</c>) lights its map: in linear light, a cool sky light dimmed where
/// the surface sees little sky, plus a warm sun where it is not in shadow, brighter high up and
/// darker low down; water absorbs the light of its floor colour by colour; at night a moonlight tint
/// with warm glow around light sources.
/// </summary>
public static class MapShading
{
    // Diorama's default style (MapStyle.DEFAULT).
    internal const float Ambient = 0.34f;
    internal const float SunStrength = 0.62f;
    internal const float SkyOcclusion = 0.85f;
    internal const float HeightShade = 0.22f;
    internal static readonly (float R, float G, float B) SunTint = (1.14f, 1.0f, 0.8f);
    internal static readonly (float R, float G, float B) SkyTint = (0.74f, 0.86f, 1.18f);
    internal const float Saturation = 1.15f;
    internal const float Exposure = 1.12f;

    // Night glow (tile_night.fsh): WARM * pow(light, 0.9) * 1.35 * night, added to the night tint.
    // The curve here is steeper (1.5) so a torch lights a patch rather than a whole clearing.
    private static readonly (float R, float G, float B) Warm = (1.15f, 0.82f, 0.50f);
    public const float GlowStrength = 1.35f;
    private const float GlowCurve = 1.5f;

    /// <summary>The colour to draw for a terrain pixel whose colour the season has already resolved.</summary>
    public static Rgba32 Paint(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint)
    {
        if (paint.Look == MapLook.Flat || !pixel.Relief.IsKnown || color.A == 0)
        {
            return MapColorGrade.Apply(color, pixel.HeightShade, paint.Strength, paint.Tint);
        }

        var relief = pixel.Relief;
        if (relief.WaterDepth > 0)
        {
            return PaintWater(pixel, color, paint);
        }

        var direct = SunStrength * (relief.Sun / 255f) * Lambert(pixel.HeightShade, paint.Strength);
        var sky = relief.Sky / 255f;
        var ambient = Ambient * (1f - (SkyOcclusion * (1f - (0.15f + (0.85f * sky)))));
        var height = 1f + (HeightShade * Math.Clamp((relief.Height - 64) / 64f, -1f, 1f));
        var lightR = ((ambient * SkyTint.R) + (direct * SunTint.R)) * height;
        var lightG = ((ambient * SkyTint.G) + (direct * SunTint.G)) * height;
        var lightB = ((ambient * SkyTint.B) + (direct * SunTint.B)) * height;

        var r = MapColorGrade.ToLinear(color.R) * lightR;
        var g = MapColorGrade.ToLinear(color.G) * lightG;
        var b = MapColorGrade.ToLinear(color.B) * lightB;

        var luminance = MapColorGrade.Luminance(r, g, b);
        r = (luminance + ((r - luminance) * Saturation)) * Exposure;
        g = (luminance + ((g - luminance) * Saturation)) * Exposure;
        b = (luminance + ((b - luminance) * Saturation)) * Exposure;

        // The night multiplies the picture in sRGB terms, as the per-frame tint does for the flat
        // look; glow adds to it, so a torch lights its patch however dark the night.
        var glow = paint.Night > 0f && relief.Glow > 0
            ? MathF.Pow(relief.Glow / 15f, GlowCurve) * GlowStrength * paint.Night
            : 0f;
        return new Rgba32(
            Night(r, paint.Tint.R + (Warm.R * glow)),
            Night(g, paint.Tint.G + (Warm.G * glow)),
            Night(b, paint.Tint.B + (Warm.B * glow)),
            color.A);
    }

    /// <summary>
    /// The torch-glow layer for the cached textures: warm light by how close a light source is,
    /// transparent where there is none. Drawn added over the terrain at the night's strength.
    /// </summary>
    public static Rgba32 Glow(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint)
    {
        if (paint.Look == MapLook.Flat || !pixel.Relief.IsKnown || pixel.Relief.Glow == 0 || color.A == 0)
        {
            return default;
        }

        var glow = MathF.Pow(pixel.Relief.Glow / 15f, GlowCurve);
        return new Rgba32(
            (byte)MathF.Round(255f * glow),
            (byte)MathF.Round(255f * glow * (Warm.G / Warm.R)),
            (byte)MathF.Round(255f * glow * (Warm.B / Warm.R)),
            byte.MaxValue);
    }

    /// <summary>
    /// The share of direct sun on a slope: the relief shade (1 on flat ground) made the brightness
    /// of an sRGB colour, so it is raised to 2.2 to act on linear light; at most 1.6 so a steep
    /// sunny slope doesn't burn out.
    /// </summary>
    private static float Lambert(byte encodedShade, float strength)
    {
        var shade = TerrainHeightShading.Decode(encodedShade);
        var clamped = Math.Clamp(float.IsFinite(strength) ? strength : 1f, 0f, 4f);
        var relief = MathF.Max(0f, 1f + ((shade - 1f) * clamped));
        return MathF.Min(1.6f, MathF.Pow(relief, 2.2f));
    }

    /// <summary>
    /// Water keeps the colour and grade of the flat look, lit by depth after Diorama's clear water
    /// (TileBaker.mixWater): shallows lighter and more turquoise, deep water darker, so shelves and
    /// trenches read. Diorama lights water like ground and lets the floor show through; in the game
    /// that turned lakes and sea grey-violet under the cool sky light, and Survivalcraft's lakes,
    /// mostly one to three blocks deep, read as dry sand and dirt (isolated runs, 2026-11-28). So
    /// only a trace of the floor shows in the shallowest water, and shadows only dim it a little.
    /// </summary>
    private static Rgba32 PaintWater(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint)
    {
        var relief = pixel.Relief;
        var surface = MapColorGrade.Apply(color, pixel.HeightShade, paint.Strength, NightTint.Day);
        var shallow = MathF.Exp(-relief.WaterDepth / 4f);
        var brightness = (0.85f + (0.4f * shallow)) * (1f - (0.15f * (1f - (relief.Sun / 255f))));
        var r = MapColorGrade.ToLinear(surface.R) * brightness;
        var g = MapColorGrade.ToLinear(surface.G) * brightness * (1f + (0.25f * shallow));
        var b = MapColorGrade.ToLinear(surface.B) * brightness;
        if (MapBlockColors.TryGet(relief.Content, out var floor))
        {
            var share = FloorShare * shallow;
            r += ((MapColorGrade.ToLinear(floor.R) * brightness) - r) * share;
            g += ((MapColorGrade.ToLinear(floor.G) * brightness) - g) * share;
            b += ((MapColorGrade.ToLinear(floor.B) * brightness) - b) * share;
        }

        return new Rgba32(
            Night(r, paint.Tint.R),
            Night(g, paint.Tint.G),
            Night(b, paint.Tint.B),
            color.A);
    }

    /// <summary>How much of the floor's colour shows through the shallowest water.</summary>
    private const float FloorShare = 0.15f;

    private static byte Night(float linear, float multiplier)
    {
        var srgb = MapColorGrade.ToSrgbFloat(linear) * multiplier;
        return (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
    }
}

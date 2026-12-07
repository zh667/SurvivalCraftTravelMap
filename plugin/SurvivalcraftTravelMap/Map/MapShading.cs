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
    public static IReadOnlyList<MapLook> Offered { get; } = [MapLook.Flat, MapLook.Shaded, MapLook.Oblique];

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

/// <summary>The colours of blocks' south faces by number, from their side textures (BlockTextureColors).</summary>
public static class MapSideColors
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
        // Pixels without relief (recorded before 2.9.1) take the flat grade in every look, so they
        // take the flat look's correction too.
        var lit = paint.Look != MapLook.Flat && pixel.Relief.IsKnown;
        return MapColorMatch.Correct(PaintLit(pixel, color, paint), lit ? paint.Look : MapLook.Flat, MapColorMatch.KindOf(pixel.Relief));
    }

    /// <summary>
    /// One texel of a block's top in the detailed fill, where a block is drawn several texels across:
    /// <paramref name="sun"/> (0..1) takes the place of the recorded share of sun, so a shadow's edge
    /// can cross the block; <paramref name="ao"/> is Diorama's corner occlusion (1 in the open, down
    /// to 0.6 in a corner between two higher blocks), which dims the sunlight one and a half times as
    /// much as it dims the sky light (MapStyle.cornerOcclusion 1.5); <paramref name="edge"/> darkens
    /// the texel (1 leaves it), Diorama's outline where a much higher block stands next to it.
    /// </summary>
    public static Rgba32 PaintDetail(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint, float sun, float ao, float edge)
    {
        var lit = paint.Look != MapLook.Flat && pixel.Relief.IsKnown;
        var painted = MapColorMatch.Correct(PaintLit(pixel, color, paint, sun, ao), lit ? paint.Look : MapLook.Flat, MapColorMatch.KindOf(pixel.Relief));
        return edge >= 1f ? painted : new Rgba32(
            (byte)MathF.Round(painted.R * edge),
            (byte)MathF.Round(painted.G * edge),
            (byte)MathF.Round(painted.B * edge),
            painted.A);
    }

    /// <summary>How much more corner occlusion dims the sun than the sky (Diorama's default style).</summary>
    internal const float CornerOcclusion = 1.5f;

    private static Rgba32 PaintLit(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint) =>
        PaintLit(pixel, color, paint, pixel.Relief.Sun / 255f, 1f);

    private static Rgba32 PaintLit(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint, float sun, float ao)
    {
        if (paint.Look == MapLook.Flat || !pixel.Relief.IsKnown || color.A == 0)
        {
            return MapColorGrade.Apply(color, pixel.HeightShade, paint.Strength, paint.Tint);
        }

        var relief = pixel.Relief;
        if (relief.WaterDepth > 0)
        {
            return PaintWater(pixel, color, paint, sun);
        }

        var aoSun = MathF.Max(0f, 1f - (CornerOcclusion * (1f - ao)));
        var aoSky = MathF.Min(ao, aoSun);
        var direct = SunStrength * sun * Lambert(pixel.HeightShade, paint.Strength) * aoSun;
        var sky = relief.Sky / 255f;
        var ambient = Ambient * aoSky * (1f - (SkyOcclusion * (1f - (0.15f + (0.85f * sky)))));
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
    /// A block's south face in the oblique view: its side texture's colour (grass shows its dirt
    /// side), lit by the sky and a little of the sun, which stands toward the north-west and only
    /// grazes south faces, and darker than tops the way the game shades block sides.
    /// </summary>
    public static Rgba32 PaintSide(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint) =>
        MapColorMatch.Correct(PaintSideLit(pixel, color, paint), paint.Look, MapColorMatch.Kind.Ground);

    private static Rgba32 PaintSideLit(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint)
    {
        if (color.A == 0)
        {
            return default;
        }

        var relief = pixel.Relief;
        // Snow lies on tops, not on sides: a side without a colour of its own takes the bare top
        // colour, not the season's (in game, snowy crowns otherwise stood as white pillars).
        var albedo = relief.WaterDepth == 0 && relief.IsKnown && MapSideColors.TryGet(relief.Content, out var side)
            ? side
            : pixel.Color;
        var sun = relief.IsKnown ? relief.Sun / 255f : 1f;
        var sky = relief.IsKnown ? relief.Sky / 255f : 1f;
        var direct = SunStrength * SideSun * sun;
        var ambient = Ambient * (1f - (SkyOcclusion * (1f - (0.15f + (0.85f * sky)))));
        var height = relief.IsKnown ? 1f + (HeightShade * Math.Clamp((relief.Height - 64) / 64f, -1f, 1f)) : 1f;
        var r = MapColorGrade.ToLinear(albedo.R) * ((ambient * SkyTint.R) + (direct * SunTint.R)) * height * Side;
        var g = MapColorGrade.ToLinear(albedo.G) * ((ambient * SkyTint.G) + (direct * SunTint.G)) * height * Side;
        var b = MapColorGrade.ToLinear(albedo.B) * ((ambient * SkyTint.B) + (direct * SunTint.B)) * height * Side;
        var luminance = MapColorGrade.Luminance(r, g, b);
        r = (luminance + ((r - luminance) * Saturation)) * Exposure;
        g = (luminance + ((g - luminance) * Saturation)) * Exposure;
        b = (luminance + ((b - luminance) * Saturation)) * Exposure;
        return new Rgba32(Night(r, paint.Tint.R), Night(g, paint.Tint.G), Night(b, paint.Tint.B), color.A);
    }

    /// <summary>
    /// The ground under a tree crown in the oblique view. The map keeps only the crown's colour, so
    /// it is drawn as the crown's colour deep in shade: undergrowth under the trees.
    /// </summary>
    public static Rgba32 PaintFloor(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint) =>
        MapColorMatch.Correct(PaintFloorLit(pixel, color, paint), paint.Look, MapColorMatch.Kind.Leaves);

    private static Rgba32 PaintFloorLit(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint)
    {
        if (color.A == 0)
        {
            return default;
        }

        var ambient = Ambient * (1f - SkyOcclusion * 0.7f);
        var r = MapColorGrade.ToLinear(color.R) * ambient * SkyTint.R * 0.8f;
        var g = MapColorGrade.ToLinear(color.G) * ambient * SkyTint.G * 0.8f;
        var b = MapColorGrade.ToLinear(color.B) * ambient * SkyTint.B * 0.8f;
        return new Rgba32(Night(r * Exposure, paint.Tint.R), Night(g * Exposure, paint.Tint.G), Night(b * Exposure, paint.Tint.B), color.A);
    }

    /// <summary>Faces that aren't up read darker (Diorama's SIDE, as Minecraft shades block sides).</summary>
    private const float Side = 0.82f;

    /// <summary>How much of the sun reaches a south face, the sun standing toward the north-west.</summary>
    private const float SideSun = 0.45f;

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
    /// mostly one to three blocks deep, read as dry sand and dirt (isolated runs, 2026-11-28); even a
    /// trace of a dirt floor turned blue lakes grey. So the floor never shows, and shadows only dim
    /// water a little.
    /// </summary>
    private static Rgba32 PaintWater(in MapTerrainPixel pixel, Rgba32 color, in MapPaint paint, float sun)
    {
        var relief = pixel.Relief;
        var surface = MapColorGrade.Apply(color, pixel.HeightShade, paint.Strength, NightTint.Day);
        var shallow = MathF.Exp(-relief.WaterDepth / 4f);
        var brightness = (0.75f + (0.8f * shallow)) * (1f - (0.15f * (1f - sun)));
        var r = MapColorGrade.ToLinear(surface.R) * brightness;
        var g = MapColorGrade.ToLinear(surface.G) * brightness * (1f + (0.5f * shallow));
        var b = MapColorGrade.ToLinear(surface.B) * brightness;

        return new Rgba32(
            Night(r, paint.Tint.R),
            Night(g, paint.Tint.G),
            Night(b, paint.Tint.B),
            color.A);
    }

    private static byte Night(float linear, float multiplier)
    {
        var srgb = MapColorGrade.ToSrgbFloat(linear) * multiplier;
        return (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
    }
}

/// <summary>
/// Brings the map's colours to what the game itself shows. Measured on 2026-12-07 with the isolated
/// lab's colorcheck mode (tools/isolated/colorcheck.py): the game photographed straight down over
/// grass, forest, sand and a lake, against the large map over the same blocks, compared block by
/// block. Sand matched (median CIE76 difference 7); grass, leaves and above all water came out far
/// more saturated than in game (grass saturation 0.82 against the game's 0.55, water 0.71 against
/// 0.26), which is what made the map look painted rather than like the world. These factors,
/// applied in sRGB after all lighting, are the ones that fitted best per kind of ground
/// (colorfit.py); leaves keep more of their colour than grass, and water loses most of it.
/// </summary>
public static class MapColorMatch
{
    public enum Kind : byte
    {
        Ground,
        Leaves,
        Water,
    }

    private readonly record struct Factors(float Saturation, float Brightness);

    // Flat look: the stored colour graded as before. Shaded look: lit by the relief.
    private static readonly Factors FlatGround = new(0.80f, 0.91f);
    private static readonly Factors FlatLeaves = new(0.85f, 0.86f);
    private static readonly Factors FlatWater = new(0.44f, 1.15f);
    private static readonly Factors ShadedGround = new(0.65f, 0.92f);
    private static readonly Factors ShadedLeaves = new(0.90f, 0.82f);
    private static readonly Factors ShadedWater = new(0.40f, 1.0f);

    /// <summary>What a pixel shows, from its relief; ground when the map recorded no relief there.</summary>
    public static Kind KindOf(in MapRelief relief)
    {
        if (!relief.IsKnown)
        {
            return Kind.Ground;
        }

        if (relief.WaterDepth > 0)
        {
            return Kind.Water;
        }

        return relief.Content is 12 or 13 or 14 or 225 or 256 ? Kind.Leaves : Kind.Ground;
    }

    public static Rgba32 Correct(Rgba32 color, MapLook look, Kind kind)
    {
        if (color.A == 0)
        {
            return color;
        }

        var factors = (look == MapLook.Flat, kind) switch
        {
            (true, Kind.Leaves) => FlatLeaves,
            (true, Kind.Water) => FlatWater,
            (true, _) => FlatGround,
            (false, Kind.Leaves) => ShadedLeaves,
            (false, Kind.Water) => ShadedWater,
            _ => ShadedGround,
        };
        var luminance = (0.2126f * color.R) + (0.7152f * color.G) + (0.0722f * color.B);
        return new Rgba32(
            Channel(color.R, luminance, factors),
            Channel(color.G, luminance, factors),
            Channel(color.B, luminance, factors),
            color.A);
    }

    private static byte Channel(byte value, float luminance, Factors factors) =>
        (byte)Math.Clamp((int)MathF.Round(factors.Brightness * (luminance + (factors.Saturation * (value - luminance)))), 0, 255);
}

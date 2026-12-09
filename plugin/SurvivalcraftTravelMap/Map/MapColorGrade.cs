namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// Colours a map pixel's light the way Diorama (MIT, github.com/SunkenInTime/diorama, <c>MapStyle</c>
/// and <c>bake/Lighting.java</c>) does: a cool sky light that every surface gets plus a warm sun
/// that only surfaces facing it get, so sunny slopes read warm and slopes away from the light cool.
/// <para>
/// Only the colour of the light comes from that model. How bright a pixel is stays what the stored
/// relief shade (<see cref="TerrainHeightShading"/>) always made it: in game, lighting the relief
/// itself that way (sun share scaled by the shade, ambient as a floor) flattened ridges that read
/// clearly before, and a saturation boost tuned for Minecraft's texture averages turned
/// Survivalcraft's grass neon (isolated run, look mode, 2026-11-27).
/// </para>
/// </summary>
public static class MapColorGrade
{
    // Diorama's default style: ambient 0.34, sun 0.62, sun tint (1.14, 1.0, 0.8), shadow tint
    // (0.74, 0.86, 1.18).
    internal const float Ambient = 0.34f;
    internal const float Sun = 0.62f;
    internal static readonly (float R, float G, float B) SunTint = (1.14f, 1.0f, 0.8f);
    internal static readonly (float R, float G, float B) SkyTint = (0.74f, 0.86f, 1.18f);

    /// <summary>How far the light's hue is pushed beyond the model's, which alone is barely visible on a map this small.</summary>
    internal const float Temperature = 1.6f;

    internal const float Saturation = 1.06f;

    /// <summary>
    /// The relief shade multiplies an sRGB colour; raised to this power it multiplies linear light
    /// by the same amount, so slopes are exactly as bright or dark as before.
    /// </summary>
    private const float ReliefToLinear = 2.2f;

    private static readonly float[] SrgbToLinear = CreateSrgbToLinear();
    private static readonly byte[] LinearToSrgb = CreateLinearToSrgb();
    private const int LinearSteps = 4095;

    private static LightTable s_table = LightTable.Create(1f);

    /// <summary>
    /// Lights <paramref name="color"/> by its relief shade at <paramref name="strength"/> (0 = flat,
    /// 1 = as baked, more = exaggerated) and grades it, then multiplies it by the day/night
    /// <paramref name="tint"/> per channel. Alpha is kept.
    /// </summary>
    public static Rgba32 Apply(Rgba32 color, byte encodedShade, float strength, NightTint tint)
    {
        if (color.A == 0)
        {
            return color;
        }

        var table = s_table;
        if (table.Strength != strength)
        {
            table = LightTable.Create(strength);
            s_table = table;
        }

        var light = table.Light[encodedShade];
        var r = SrgbToLinear[color.R] * light.R;
        var g = SrgbToLinear[color.G] * light.G;
        var b = SrgbToLinear[color.B] * light.B;
        var luminance = Luminance(r, g, b);
        r = (luminance + ((r - luminance) * Saturation)) * tint.R;
        g = (luminance + ((g - luminance) * Saturation)) * tint.G;
        b = (luminance + ((b - luminance) * Saturation)) * tint.B;
        return new Rgba32(ToSrgb(r), ToSrgb(g), ToSrgb(b), color.A);
    }

    /// <summary>
    /// The light on a surface of relief <paramref name="relief"/>: as bright as the relief shade made it
    /// before, tinted by the sky/sun mix the model gives that much sun.
    /// </summary>
    internal static (float R, float G, float B) LightFor(float relief)
    {
        var brightness = MathF.Pow(MathF.Max(0f, relief), ReliefToLinear);
        var direct = Sun * MathF.Min(brightness, 1.5f);
        var r = (Ambient * SkyTint.R) + (direct * SunTint.R);
        var g = (Ambient * SkyTint.G) + (direct * SunTint.G);
        var b = (Ambient * SkyTint.B) + (direct * SunTint.B);
        var luminance = Luminance(r, g, b);
        return (
            brightness * Hue(r / luminance),
            brightness * Hue(g / luminance),
            brightness * Hue(b / luminance));
    }

    private static float Hue(float relative) => MathF.Max(0f, 1f + ((relative - 1f) * Temperature));

    internal static float ToLinear(byte srgb) => SrgbToLinear[srgb];

    /// <summary>Linear light to sRGB in 0..1 (clamped).</summary>
    internal static float ToSrgbFloat(float linear)
    {
        if (!(linear > 0f))
        {
            return 0f;
        }

        return linear >= 1f ? 1f : LinearToSrgb[(int)(linear * LinearSteps)] / 255f;
    }

    internal static float Luminance(float r, float g, float b) => (0.2126f * r) + (0.7152f * g) + (0.0722f * b);

    private static byte ToSrgb(float linear)
    {
        if (!(linear > 0f))
        {
            return 0;
        }

        return linear >= 1f ? byte.MaxValue : LinearToSrgb[(int)(linear * LinearSteps)];
    }

    private static float[] CreateSrgbToLinear()
    {
        var table = new float[256];
        for (var i = 0; i < table.Length; i++)
        {
            var v = i / 255.0;
            table[i] = (float)(v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4));
        }

        return table;
    }

    private static byte[] CreateLinearToSrgb()
    {
        var table = new byte[LinearSteps + 1];
        for (var i = 0; i < table.Length; i++)
        {
            var v = i / (double)LinearSteps;
            var s = v <= 0.0031308 ? v * 12.92 : (1.055 * Math.Pow(v, 1 / 2.4)) - 0.055;
            table[i] = (byte)Math.Round(Math.Clamp(s, 0, 1) * 255);
        }

        return table;
    }

    /// <summary>The light for each relief shade byte at one strength; rebuilt when the strength changes.</summary>
    private sealed class LightTable
    {
        private LightTable(float strength, (float R, float G, float B)[] light)
        {
            Strength = strength;
            Light = light;
        }

        public float Strength { get; }

        public (float R, float G, float B)[] Light { get; }

        public static LightTable Create(float strength)
        {
            var clamped = Math.Clamp(float.IsFinite(strength) ? strength : 1f, 0f, 4f);
            var light = new (float R, float G, float B)[256];
            for (var encoded = 0; encoded < light.Length; encoded++)
            {
                var shade = TerrainHeightShading.Decode((byte)encoded);
                var relief = MathF.Max(0f, 1f + ((shade - 1f) * clamped));
                light[encoded] = LightFor(relief);
            }

            return new LightTable(strength, light);
        }
    }
}

/// <summary>
/// The day/night multiplier for the map, per channel. By day it is white; toward night it dims to
/// the night minimum and turns moonlight blue (Diorama's night shader tints its map toward
/// (0.27, 0.33, 0.49) in linear light; this is that hue in sRGB terms, scaled to the brightness).
/// </summary>
public readonly record struct NightTint(float R, float G, float B)
{
    public static NightTint Day => new(1f, 1f, 1f);

    // A light moonlight blue. Diorama's own night hue, (0.55, 0.60, 0.72) in sRGB over its luminance
    // (0.92, 1.0, 1.2), is too strong here: sand turned the grey-blue of snow at night (user
    // feedback on 2.9.1, 2026-11-27); this keeps sand warm and snow cool.
    private static readonly (float R, float G, float B) MoonHue = (0.95f, 1.0f, 1.08f);

    /// <summary>The brightness the darkest night can have (the settings' lowest night minimum).</summary>
    private const float DarkestNight = 0.4f;

    /// <summary>
    /// The tint for a map brightness from <see cref="DayNightBrightness"/>: 1 by day, the night
    /// minimum at night. The blue grows as the brightness falls, so dusk turns blue gradually.
    /// </summary>
    /// <summary>How far into the night a map brightness is: 0 by day, 1 at the darkest night setting.</summary>
    public static float NightAmount(float brightness)
    {
        var b = Math.Clamp(float.IsFinite(brightness) ? brightness : 1f, 0f, 1f);
        return Math.Clamp((1f - b) / (1f - DarkestNight), 0f, 1f);
    }

    /// <summary>The tint at a night amount (the inverse of <see cref="NightAmount"/>).</summary>
    public static NightTint ForNight(float night) =>
        ForBrightness(1f - (Math.Clamp(night, 0f, 1f) * (1f - DarkestNight)));

    public static NightTint ForBrightness(float brightness)
    {
        var b = Math.Clamp(float.IsFinite(brightness) ? brightness : 1f, 0f, 1f);
        var night = Math.Clamp((1f - b) / (1f - DarkestNight), 0f, 1f);
        return new NightTint(
            Math.Min(1f, b * (1f + (night * (MoonHue.R - 1f)))),
            Math.Min(1f, b * (1f + (night * (MoonHue.G - 1f)))),
            Math.Min(1f, b * (1f + (night * (MoonHue.B - 1f)))));
    }
}

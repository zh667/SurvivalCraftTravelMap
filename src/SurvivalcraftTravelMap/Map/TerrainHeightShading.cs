namespace SurvivalcraftTravelMap.Map;

public static class TerrainHeightShading
{
    public const byte Unknown = 0;
    public const byte Neutral = 128;

    public static byte Calculate(
        int westHeight,
        int northHeight,
        int eastHeight,
        int southHeight,
        int centerHeight)
    {
        var gradientX = (eastHeight - westHeight) * 0.5f;
        var gradientZ = (southHeight - northHeight) * 0.5f;
        var normalLength = MathF.Sqrt((gradientX * gradientX) + (gradientZ * gradientZ) + 4f);
        // Light comes from world +X / +Z. The map plane is drawn rotated 180 degrees from raw
        // world (X, Z) -- MapTransform.WorldToScreen is (Center - world), so +X is screen-left
        // and +Z is screen-up -- which puts this light at the screen's top-left in north-up
        // view, the direction people assume when reading relief. Until 2.8.0 this term was
        // (gradientX + gradientZ + 2): it was written before the plane was rotated, so on screen
        // the light came from the bottom-right and pits looked like mounds.
        var light = MathF.Max(
            0f,
            ((-gradientX - gradientZ + 2f) * 0.5773503f) / normalLength);
        var brightness = 0.52f + (light * 0.83f);
        return Encode(Math.Clamp(PitsAndPeaks(brightness, westHeight, northHeight, eastHeight, southHeight, centerHeight), 0.25f, 1.5f));
    }

    /// <summary>
    /// The slope shade for a light toward (<paramref name="lightX"/>, <paramref name="lightY"/>,
    /// <paramref name="lightZ"/>) (unit length, Y up): flat ground 1 whatever the light's height,
    /// as <see cref="Calculate(int,int,int,int,int)"/> gives for its fixed light; slopes facing the
    /// light brighter and slopes facing away darker, more so the lower the light stands.
    /// </summary>
    public static byte Calculate(
        int westHeight,
        int northHeight,
        int eastHeight,
        int southHeight,
        int centerHeight,
        float lightX,
        float lightY,
        float lightZ)
    {
        var brightness = SlopeBrightness((eastHeight - westHeight) * 0.5f, (southHeight - northHeight) * 0.5f, lightX, lightY, lightZ);
        return Encode(Math.Clamp(PitsAndPeaks(brightness, westHeight, northHeight, eastHeight, southHeight, centerHeight), 0.25f, 1.5f));
    }

    /// <summary>
    /// The slope shade of ground rising <paramref name="gradientX"/> blocks per block toward +X and
    /// <paramref name="gradientZ"/> toward +Z, for the light as in
    /// <see cref="Calculate(int,int,int,int,int,float,float,float)"/>; for averaged heights over
    /// areas bigger than a block, where a single block's pits and peaks no longer show.
    /// </summary>
    public static byte CalculateSlope(float gradientX, float gradientZ, float lightX, float lightY, float lightZ) =>
        Encode(Math.Clamp(SlopeBrightness(gradientX, gradientZ, lightX, lightY, lightZ), 0.25f, 1.5f));

    private static float SlopeBrightness(float gradientX, float gradientZ, float lightX, float lightY, float lightZ)
    {
        var normalLength = MathF.Sqrt((gradientX * gradientX) + (gradientZ * gradientZ) + 4f);
        var light = MathF.Max(0f, ((-gradientX * lightX) + (2f * lightY) - (gradientZ * lightZ)) / normalLength);
        return 0.52f + (0.48f * light / MathF.Max(lightY, 0.3f));
    }

    private static float PitsAndPeaks(
        float brightness,
        int westHeight,
        int northHeight,
        int eastHeight,
        int southHeight,
        int centerHeight)
    {
        if (westHeight > centerHeight
            && northHeight > centerHeight
            && eastHeight > centerHeight
            && southHeight > centerHeight)
        {
            var depth = Math.Max(
                Math.Max(westHeight, eastHeight),
                Math.Max(northHeight, southHeight)) - centerHeight;
            brightness -= MathF.Min(0.28f, depth * 0.035f);
        }

        if (centerHeight > westHeight
            && centerHeight > northHeight
            && centerHeight > eastHeight
            && centerHeight > southHeight)
        {
            var prominence = centerHeight - Math.Min(
                Math.Min(westHeight, eastHeight),
                Math.Min(northHeight, southHeight));
            brightness += MathF.Min(0.22f, prominence * 0.025f);
        }

        return brightness;
    }

    public static byte Encode(float brightness) => checked((byte)Math.Clamp(
        (int)MathF.Round(Math.Clamp(brightness, 0.25f, 1.5f) * Neutral),
        1,
        byte.MaxValue));

    public static float Decode(byte encoded) => encoded == Unknown ? 1f : encoded / (float)Neutral;

    public static Rgba32 Apply(Rgba32 color, byte encoded, float brightness = 1f) =>
        Apply(color, encoded, strength: 1f, brightness);

    /// <summary>
    /// Applies the baked shade to <paramref name="color"/>, scaling the relief around
    /// neutral by <paramref name="strength"/> (0 = flat, 1 = as baked, &gt;1 = exaggerated),
    /// then multiplying by the day/night <paramref name="brightness"/> tint. This lets the
    /// UI restyle already-explored terrain without re-baking, since the strength is applied
    /// at render time on top of the stored byte.
    /// </summary>
    public static Rgba32 Apply(Rgba32 color, byte encoded, float strength, float brightness)
    {
        var shade = Decode(encoded);
        var clampedStrength = Math.Clamp(float.IsFinite(strength) ? strength : 1f, 0f, 4f);
        var relief = MathF.Max(0f, 1f + ((shade - 1f) * clampedStrength));
        var factor = relief * Math.Clamp(float.IsFinite(brightness) ? brightness : 1f, 0f, 1f);
        return new Rgba32(
            Scale(color.R, factor),
            Scale(color.G, factor),
            Scale(color.B, factor),
            color.A);
    }

    private static byte Scale(byte component, float factor) =>
        (byte)Math.Clamp((int)MathF.Round(component * factor), 0, byte.MaxValue);
}

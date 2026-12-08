namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// Where the light-and-shade look's direct light comes from: a fixed sun toward +X / +Z, 38 degrees
/// up. (2.9.1 test builds could follow the game's sun instead; the user dropped that on 2026-12-09:
/// hardly anyone turned it on, and a map whose light never moves keeps one look, as Diorama's does.)
/// </summary>
/// <param name="Key">Changes whenever the light does (one step: a sixtieth of a day, 0.05 rad of season).</param>
/// <param name="Dx">Toward the light along world X (unit length together with <paramref name="Dz"/>).</param>
/// <param name="Dz">Toward the light along world Z.</param>
/// <param name="Elevation">The light's height over the horizon, in radians.</param>
/// <param name="Strength">
/// How clearly shadows and slopes show: 1 under the sun, 0.35 under the moon, fading to 0 as either
/// nears the horizon. Only the contrast: how bright the map is by night stays the night tint's job
/// (<see cref="DayNightBrightness"/>), so the night is not darkened twice.
/// </param>
/// <param name="Live">False for the fixed sun.</param>
public sealed record MapLight(int Key, float Dx, float Dz, float Elevation, float Strength, bool Live)
{
    /// <summary>The map's sun: toward +X / +Z, 38 degrees up.</summary>
    public static MapLight Fixed { get; } = new(
        -1,
        MathF.Cos(MathF.PI / 4f),
        MathF.Sin(MathF.PI / 4f),
        38f * MathF.PI / 180f,
        1f,
        Live: false);

    /// <summary>Rise per block across the ground toward the light.</summary>
    public float Rise => MathF.Tan(MathF.Max(Elevation, 1f * MathF.PI / 180f));

    /// <summary>The share of sun a fully shadowed block is drawn with (0 for the fixed sun).</summary>
    public float ShadowFloor => 1f - Strength;

    /// <summary>Unit vector toward the light, Y up.</summary>
    public (float X, float Y, float Z) Vector =>
        (Dx * MathF.Cos(Elevation), MathF.Sin(Elevation), Dz * MathF.Cos(Elevation));
}

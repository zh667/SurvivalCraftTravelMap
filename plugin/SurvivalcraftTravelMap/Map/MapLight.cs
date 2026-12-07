namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// Where the light-and-shade look's direct light comes from: the game's sun (or moon) at the time of
/// day and year, or the fixed sun the map used before (north-west, 38 degrees up), when "shadows
/// follow the sun" is off (docs/plans/2026-12-07-live-sun-plan.md).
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
    /// <summary>Steps of the time of day: a sixtieth of a day is 6 degrees of sun, 20 s of a default day.</summary>
    public const int StepsPerDay = 60;

    /// <summary>Steps of the season's tilt, in radians.</summary>
    public const float SeasonStep = 0.05f;

    /// <summary>How clearly the moon's shadows show against the sun's.</summary>
    public const float MoonStrength = 0.35f;

    /// <summary>Below this height over the horizon (radians, 8 degrees) shadows fade out.</summary>
    public const float HorizonFade = 8f * MathF.PI / 180f;

    /// <summary>The sun the map used before 2.9.1's live sun: toward +X / +Z, 38 degrees up.</summary>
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

    /// <summary>
    /// The game's sun or moon (SubsystemSky.DrawSunAndMoon, QueueCelestialBody): the sun stands at
    /// RotX(season) RotZ(-θ) (0, 1, 0), θ = 2π (time of day − midday), so it rises toward −X (east),
    /// stands toward −Z (south) at midday and sets toward +X; the season tilts it, 23 degrees from
    /// overhead in midsummer, 63 in midwinter. The moon stands opposite.
    /// </summary>
    public static MapLight ForTime(float timeOfDay, float midday, float timeOfYear, float midSummer)
    {
        var step = (int)MathF.Round((timeOfDay - MathF.Floor(timeOfDay)) * StepsPerDay) % StepsPerDay;
        var season = SeasonAngle(timeOfYear, midSummer);
        var seasonStep = (int)MathF.Round(season / SeasonStep);
        var theta = 2f * MathF.PI * ((step / (float)StepsPerDay) - midday);
        var phi = seasonStep * SeasonStep;
        var x = MathF.Sin(theta);
        var y = MathF.Cos(theta) * MathF.Cos(phi);
        var z = MathF.Cos(theta) * MathF.Sin(phi);
        var strength = 1f;
        if (y < 0f)
        {
            (x, y, z) = (-x, -y, -z);
            strength = MoonStrength;
        }

        var elevation = MathF.Asin(Math.Clamp(y, -1f, 1f));
        var fade = Math.Clamp(elevation / HorizonFade, 0f, 1f);
        fade = fade * fade * (3f - (2f * fade));
        var horizontal = MathF.Sqrt((x * x) + (z * z));
        var (dx, dz) = horizontal > 1e-4f ? (x / horizontal, z / horizontal) : (0f, -1f);
        return new MapLight((step << 12) | (seasonStep & 0xFFF), dx, dz, elevation, strength * fade, Live: true);
    }

    /// <summary>SubsystemSky.CalculateSeasonAngle's own formula (a replaceable delegate on 1.9.5.1).</summary>
    public static float SeasonAngle(float timeOfYear, float midSummer) =>
        -0.4f - (0.7f * (0.5f - (0.5f * MathF.Cos((timeOfYear - midSummer) * 2f * MathF.PI))));
}

/// <summary>
/// The light the maps are lit by this moment. Static, like <see cref="MapTopPatterns"/>: every map
/// of the world shares one sky. Set each frame by the travel map component.
/// </summary>
public static class LiveSun
{
    private static MapLight s_current = MapLight.Fixed;

    public static MapLight Current
    {
        get => Volatile.Read(ref s_current);
        set => Volatile.Write(ref s_current, value ?? MapLight.Fixed);
    }
}

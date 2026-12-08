namespace SurvivalcraftTravelMap.Settings;

public enum MiniMapOrientation
{
    NorthUp,
    HeadingUp,
}

public enum MapShape
{
    Circle,
    Square,
    RoundedSquare,
}

public enum HeightShadingStyle
{
    Off,
    Soft,
    Standard,
    HighContrast,
}

/// <summary>
/// How much terrain detail the large map keeps. Trades texture memory (and how long the map takes
/// to sharpen after opening) for how many blocks a single map texel averages — it does not trade
/// against frame rate, because the large map draws its cached terrain as a single quad either way.
/// </summary>
public enum LargeMapDetail
{
    /// <summary>1 MB of terrain texture. For low-memory devices.</summary>
    PowerSaver,

    /// <summary>4 MB. Roughly one map texel per screen pixel at the default zoom.</summary>
    Standard,

    /// <summary>16 MB. Keeps full detail while zooming, at a longer fill time.</summary>
    High,
}

public static class HeightShadingStyleExtensions
{
    /// <summary>
    /// Render-time contrast multiplier applied to each pixel's baked shade factor
    /// around neutral (1.0). 0 flattens the relief, 1 keeps the baked look, and
    /// larger values exaggerate it. Applied on top of the stored byte, so switching
    /// styles restyles already-explored terrain immediately.
    /// </summary>
    public static float ToStrength(this HeightShadingStyle style) => style switch
    {
        HeightShadingStyle.Off => 0f,
        HeightShadingStyle.Soft => 0.6f,
        HeightShadingStyle.Standard => 1f,
        HeightShadingStyle.HighContrast => 1.7f,
        _ => 1f,
    };
}

public sealed class TravelMapSettings
{
    private static readonly int[] MiniMapSizes = [64, 96, 128, 160, 192, 256, 320, 384];

    public static IReadOnlyList<int> SupportedMiniMapSizes { get; } = Array.AsReadOnly(MiniMapSizes);

    public bool IsMiniMapVisible { get; set; } = true;

    public bool ShowCoordinates { get; set; } = true;

    public bool UseDayNightTint { get; set; } = true;

    public HeightShadingStyle HeightShadingStyle { get; set; } = HeightShadingStyle.Standard;

    /// <summary>Flat, light and shade (shadows, sky, water depth, night glow) or oblique 3D.</summary>
    public global::SurvivalcraftTravelMap.Map.MapLook MapLook { get; set; } = global::SurvivalcraftTravelMap.Map.MapLook.Shaded;

    /// <summary>Close up, draw each block's top with its texture's light and dark grain (off: one colour per top).</summary>
    public bool UseTextureGrain { get; set; }

    /// <summary>Shadows and slopes lit by the game's sun of the moment (off: the fixed north-west sun).</summary>
    public bool ShadowsFollowSun { get; set; }

    public bool AcceptTeleportInvitations { get; set; } = true;

    public bool ShowCreatureMarkers { get; set; } = true;

    public bool ShowBirdMarkers { get; set; } = true;

    public bool ShowFishMarkers { get; set; } = true;

    public bool ShowLastDeathMarker { get; set; } = true;

    public float CreatureMarkerSize { get; set; } = 5f;

    public MiniMapOrientation MiniMapOrientation { get; set; } = MiniMapOrientation.NorthUp;

    public bool ShowCompassNorth { get; set; } = true;

    public bool ShowCompassOtherDirections { get; set; } = true;

    public float CompassFontScale { get; set; } = 1f;

    public float? MiniMapAnchorX { get; set; }

    public float? MiniMapAnchorY { get; set; }

    public MapShape MiniMapShape { get; set; } = MapShape.RoundedSquare;

    public bool ShowGameTime { get; set; } = true;

    public int MiniMapSize { get; set; } = 160;

    public float MiniMapBlocksPerPixel { get; set; } = 1f;

    public float LargeMapBlocksPerPixel { get; set; } = 2f;

    public LargeMapDetail LargeMapDetail { get; set; } = LargeMapDetail.Standard;

    public string LargeMapHotkey { get; set; } = "M";

    public float NightMinimumBrightness { get; set; } = 0.4f;

    /// <summary>How opaque the mini map's ground is (markers, arrow and text stay solid).</summary>
    public float MiniMapOpacity { get; set; } = 1f;

    /// <summary>Creatures further than this many blocks across are not marked.</summary>
    public int CreatureMarkerRange { get; set; } = 64;

    /// <summary>Red markers: creatures chasing the player.</summary>
    public bool ShowHostileCreatures { get; set; } = true;

    /// <summary>Yellow markers: creatures that may chase the player.</summary>
    public bool ShowNeutralCreatures { get; set; } = true;

    /// <summary>Green and blue markers: creatures that leave the player alone, and companions.</summary>
    public bool ShowPassiveCreatures { get; set; } = true;

    /// <summary>Creature markers on the mini map (with ShowCreatureMarkers).</summary>
    public bool ShowCreaturesOnMiniMap { get; set; } = true;

    /// <summary>Creature markers on the large map (with ShowCreatureMarkers).</summary>
    public bool ShowCreaturesOnLargeMap { get; set; } = true;

    /// <summary>A small arrow beside a creature well above or below the player.</summary>
    public bool ShowCreatureHeightArrows { get; set; } = true;

    /// <summary>The player's arrow colour, an index into TravelMapMarkerColors (0: the arrow's own).</summary>
    public int PlayerArrowColor { get; set; }

    /// <summary>The player's arrow size relative to its own.</summary>
    public float PlayerArrowScale { get; set; } = 1f;

    /// <summary>Lines along chunk borders (every 16 blocks).</summary>
    public bool ShowChunkGrid { get; set; }

    /// <summary>Size of the coordinates and game time on the maps.</summary>
    public float MapTextScale { get; set; } = 1f;

    /// <summary>Saved points drawn in the world: a marker, the name and the distance.</summary>
    public bool ShowWaypointsInWorld { get; set; } = true;

    /// <summary>A beam of light standing on each saved point in the world.</summary>
    public bool ShowWaypointBeams { get; set; }

    /// <summary>Saved points further than this many blocks leave the world view; 0 shows them at any distance.</summary>
    public int WaypointWorldDistance { get; set; }

    /// <summary>Names of saved points on the maps: 0 where they fit, 1 always, 2 never.</summary>
    public int WaypointLabelMode { get; set; }

    /// <summary>The player's spawn point (moved by sleeping in a bed) on the maps.</summary>
    public bool ShowSpawnMarker { get; set; } = true;

    /// <summary>Switch the maps to the cave view underground and back to the surface outside.</summary>
    public bool AutoCaveView { get; set; }

    /// <summary>The mini map's size while enlarged (hold N, or long-press it on a phone).</summary>
    public float MiniMapEnlargeScale { get; set; } = 2f;

    /// <summary>N switches the enlarged mini map on and off instead of being held.</summary>
    public bool MiniMapEnlargeToggle { get; set; }

    public static TravelMapSettings CreateDefaults()
    {
        var settings = new TravelMapSettings();
        settings.Normalize();
        return settings;
    }

    public void ResetPresentationToDefaults()
    {
        var defaults = CreateDefaults();
        IsMiniMapVisible = defaults.IsMiniMapVisible;
        ShowCoordinates = defaults.ShowCoordinates;
        UseDayNightTint = defaults.UseDayNightTint;
        HeightShadingStyle = defaults.HeightShadingStyle;
        MapLook = defaults.MapLook;
        UseTextureGrain = defaults.UseTextureGrain;
        ShadowsFollowSun = defaults.ShadowsFollowSun;
        ShowCreatureMarkers = defaults.ShowCreatureMarkers;
        ShowBirdMarkers = defaults.ShowBirdMarkers;
        ShowFishMarkers = defaults.ShowFishMarkers;
        ShowLastDeathMarker = defaults.ShowLastDeathMarker;
        CreatureMarkerSize = defaults.CreatureMarkerSize;
        MiniMapOrientation = defaults.MiniMapOrientation;
        ShowCompassNorth = defaults.ShowCompassNorth;
        ShowCompassOtherDirections = defaults.ShowCompassOtherDirections;
        CompassFontScale = defaults.CompassFontScale;
        MiniMapAnchorX = defaults.MiniMapAnchorX;
        MiniMapAnchorY = defaults.MiniMapAnchorY;
        MiniMapShape = defaults.MiniMapShape;
        ShowGameTime = defaults.ShowGameTime;
        MiniMapSize = defaults.MiniMapSize;
        MiniMapBlocksPerPixel = defaults.MiniMapBlocksPerPixel;
        LargeMapBlocksPerPixel = defaults.LargeMapBlocksPerPixel;
        LargeMapDetail = defaults.LargeMapDetail;
        LargeMapHotkey = defaults.LargeMapHotkey;
        NightMinimumBrightness = defaults.NightMinimumBrightness;
        MiniMapOpacity = defaults.MiniMapOpacity;
        CreatureMarkerRange = defaults.CreatureMarkerRange;
        ShowHostileCreatures = defaults.ShowHostileCreatures;
        ShowNeutralCreatures = defaults.ShowNeutralCreatures;
        ShowPassiveCreatures = defaults.ShowPassiveCreatures;
        ShowCreaturesOnMiniMap = defaults.ShowCreaturesOnMiniMap;
        ShowCreaturesOnLargeMap = defaults.ShowCreaturesOnLargeMap;
        ShowCreatureHeightArrows = defaults.ShowCreatureHeightArrows;
        PlayerArrowColor = defaults.PlayerArrowColor;
        PlayerArrowScale = defaults.PlayerArrowScale;
        ShowChunkGrid = defaults.ShowChunkGrid;
        MapTextScale = defaults.MapTextScale;
        ShowWaypointsInWorld = defaults.ShowWaypointsInWorld;
        ShowWaypointBeams = defaults.ShowWaypointBeams;
        WaypointWorldDistance = defaults.WaypointWorldDistance;
        WaypointLabelMode = defaults.WaypointLabelMode;
        ShowSpawnMarker = defaults.ShowSpawnMarker;
        AutoCaveView = defaults.AutoCaveView;
        MiniMapEnlargeScale = defaults.MiniMapEnlargeScale;
        MiniMapEnlargeToggle = defaults.MiniMapEnlargeToggle;
    }

    /// <summary>
    /// The large map's closest zoom: 16 pixels a block, as close as Diorama goes (it was 4). Past
    /// four pixels a block the detailed texels (four a block) are only magnified, crisply.
    /// </summary>
    public const float LargeMapMinBlocksPerPixel = 1f / 16f;

    /// <summary>The large map's farthest zoom.</summary>
    public const float LargeMapMaxBlocksPerPixel = 32f;

    public void Normalize()
    {
        MiniMapSize = NearestSupportedSize(MiniMapSize);
        MiniMapBlocksPerPixel = ClampOrDefault(MiniMapBlocksPerPixel, 0.5f, 8f, 1f);
        LargeMapBlocksPerPixel = ClampOrDefault(LargeMapBlocksPerPixel, LargeMapMinBlocksPerPixel, LargeMapMaxBlocksPerPixel, 2f);
        NightMinimumBrightness = ClampOrDefault(NightMinimumBrightness, 0.4f, 1f, 0.4f);
        CreatureMarkerSize = ClampOrDefault(CreatureMarkerSize, 3f, 16f, 5f);
        CompassFontScale = ClampOrDefault(CompassFontScale, 0.5f, 2f, 1f);
        MiniMapOpacity = ClampOrDefault(MiniMapOpacity, 0.2f, 1f, 1f);
        CreatureMarkerRange = Math.Clamp(CreatureMarkerRange, 16, 256);
        PlayerArrowColor = PlayerArrowColor >= 0 && PlayerArrowColor < TravelMapMarkerColors.Count ? PlayerArrowColor : 0;
        PlayerArrowScale = ClampOrDefault(PlayerArrowScale, 0.6f, 1.6f, 1f);
        MapTextScale = ClampOrDefault(MapTextScale, 0.6f, 2f, 1f);
        WaypointWorldDistance = WaypointWorldDistance <= 0 ? 0 : Math.Clamp(WaypointWorldDistance, 50, 10_000);
        WaypointLabelMode = Math.Clamp(WaypointLabelMode, 0, 2);
        MiniMapEnlargeScale = ClampOrDefault(MiniMapEnlargeScale, 1.5f, 3f, 2f);
        NormalizeMiniMapAnchor();
        if (!Enum.IsDefined(MiniMapOrientation))
        {
            MiniMapOrientation = MiniMapOrientation.NorthUp;
        }

        if (!Enum.IsDefined(MiniMapShape))
        {
            MiniMapShape = MapShape.RoundedSquare;
        }

        if (!Enum.IsDefined(HeightShadingStyle))
        {
            HeightShadingStyle = HeightShadingStyle.Standard;
        }

        // The oblique view never shipped: development settings that chose it get the light on.
        if (!Enum.IsDefined(MapLook) || MapLook == global::SurvivalcraftTravelMap.Map.MapLook.Oblique)
        {
            MapLook = global::SurvivalcraftTravelMap.Map.MapLook.Shaded;
        }

        if (!Enum.IsDefined(LargeMapDetail))
        {
            LargeMapDetail = LargeMapDetail.Standard;
        }

        LargeMapHotkey = "M";
    }

    public static bool IsSupportedMiniMapSize(int size) => Array.IndexOf(MiniMapSizes, size) >= 0;

    private static int NearestSupportedSize(int requested)
    {
        var nearest = MiniMapSizes[0];
        var nearestDistance = Math.Abs((long)requested - nearest);

        foreach (var candidate in MiniMapSizes.AsSpan(1))
        {
            var distance = Math.Abs((long)requested - candidate);
            if (distance < nearestDistance)
            {
                nearest = candidate;
                nearestDistance = distance;
            }
        }

        return nearest;
    }

    private static float ClampOrDefault(float value, float minimum, float maximum, float fallback) =>
        float.IsNaN(value) ? fallback : Math.Clamp(value, minimum, maximum);

    private void NormalizeMiniMapAnchor()
    {
        if (!MiniMapAnchorX.HasValue
            || !MiniMapAnchorY.HasValue
            || !float.IsFinite(MiniMapAnchorX.Value)
            || !float.IsFinite(MiniMapAnchorY.Value))
        {
            MiniMapAnchorX = null;
            MiniMapAnchorY = null;
            return;
        }

        MiniMapAnchorX = Math.Clamp(MiniMapAnchorX.Value, 0f, 1f);
        MiniMapAnchorY = Math.Clamp(MiniMapAnchorY.Value, 0f, 1f);
    }
}

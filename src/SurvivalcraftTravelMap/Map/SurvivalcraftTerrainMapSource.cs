using Game;

namespace SurvivalcraftTravelMap.Map;

public sealed class SurvivalcraftTerrainMapSource(SubsystemTerrain terrain) : ITerrainMapSource
{
    private readonly SubsystemTerrain _terrain = terrain ?? throw new ArgumentNullException(nameof(terrain));

    /// <summary>Texture colours of blocks the palette does not list; see <see cref="BlockTextureColors"/>.</summary>
    internal IReadOnlyDictionary<int, Rgba32> TextureColors { get; set; } = new Dictionary<int, Rgba32>();

    public bool TryGetBlockTextureColor(int content, out Rgba32 color) =>
        TextureColors.TryGetValue(content, out color);

    public bool IsColumnReady(int x, int z) =>
        _terrain.Terrain.GetChunkAtCell(x, z) is { State: TerrainChunkState.Valid };

    public bool IsChunkSurfaceReady(TerrainChunkCoordinate chunk) =>
        _terrain.Terrain.GetChunkAtCell(chunk.OriginX, chunk.OriginZ) is { } terrainChunk
        && IsSurfaceReadable(terrainChunk.State);

    /// <summary>
    /// Readable: this edition's terrain updater raises no ChunkInitialized, so nothing freezes,
    /// thaws or snows a chunk as it loads.
    /// </summary>
    public bool IsChunkSettled(TerrainChunkCoordinate chunk) => IsChunkSurfaceReady(chunk);

    internal static bool IsSurfaceReadable(TerrainChunkState state) =>
        state >= TerrainChunkState.InvalidPropagatedLight;

    /// <summary>
    /// The chunk's blocks are there, its light perhaps not (yet, or again: the game sends every
    /// chunk back to <see cref="TerrainChunkState.InvalidLight"/> when the sky's light changes).
    /// </summary>
    internal static bool HoldsContents(TerrainChunkState state) =>
        state >= TerrainChunkState.InvalidLight;

    public int GetTopHeight(int x, int z) => TopHeight(x, z);

    /// <summary>
    /// The column's top as the map sees it: the game's, below any ivy hanging there. Ivy hangs from a
    /// crown's edge down a trunk, often over open air; taken as the top, the column stood solid from
    /// the vine to the ground, the grey bars of the oblique view (isolated run, 2026-12-07: 500 of
    /// them in one forest). It is a thin vine, so the map draws the ground under it.
    /// </summary>
    private int TopHeight(int x, int z)
    {
        var top = _terrain.Terrain.GetTopHeight(x, z);
        var y = top;
        while (y > 0 && top - y < MaximumIvyDrop && IsIvyOrAir(_terrain.Terrain.GetCellContents(x, y, z)))
        {
            y--;
        }

        return y == top || IsIvyOrAir(_terrain.Terrain.GetCellContents(x, y, z)) ? top : y;
    }

    private const int MaximumIvyDrop = 48;

    private static bool IsIvyOrAir(int content) =>
        content == 0
        || ((uint)content < (uint)BlocksManager.Blocks.Length && BlocksManager.Blocks[content] is IvyBlock);

    public int GetContent(int x, int y, int z) => _terrain.Terrain.GetCellContents(x, y, z);

    public bool IsPassableCell(int x, int y, int z)
    {
        if (!_terrain.Terrain.IsCellValid(x, y, z))
        {
            return false;
        }

        var value = _terrain.Terrain.GetCellValue(x, y, z);
        var content = Terrain.ExtractContents(value);
        return content == 0
            || (uint)content < (uint)BlocksManager.Blocks.Length
            && !BlocksManager.Blocks[content].IsCollidable_(value);
    }

    public bool IsCollidableCell(int x, int y, int z)
    {
        if (!_terrain.Terrain.IsCellValid(x, y, z))
        {
            return false;
        }

        var value = _terrain.Terrain.GetCellValue(x, y, z);
        var content = Terrain.ExtractContents(value);
        return content != 0
            && (uint)content < (uint)BlocksManager.Blocks.Length
            && BlocksManager.Blocks[content].IsCollidable_(value);
    }

    public bool IsFluidCell(int x, int y, int z)
    {
        if (!_terrain.Terrain.IsCellValid(x, y, z))
        {
            return false;
        }

        var content = _terrain.Terrain.GetCellContents(x, y, z);
        return (uint)content < (uint)BlocksManager.Blocks.Length
            && BlocksManager.Blocks[content] is FluidBlock;
    }

    public int GetSeasonalTemperature(int x, int z) => _terrain.Terrain.GetSeasonalTemperature(x, z);

    public int GetSeasonalHumidity(int x, int z) => _terrain.Terrain.GetSeasonalHumidity(x, z);

    // Same as Terrain.GetSeasonalTemperature in this edition: base + season, unclamped.
    public bool IsPlaceFrozenAtSeason(int x, int z, int y, int seasonTemperature) =>
        SubsystemWeather.IsPlaceFrozen(_terrain.Terrain.GetTemperature(x, z) + seasonTemperature, y);

    public float GetOceanShoreDistance(int x, int z) =>
        _terrain.TerrainContentsGenerator?.CalculateOceanShoreDistance(x, z) ?? 0f;

    public bool CanHoldSnow(int x, int y, int z)
    {
        if (!_terrain.Terrain.IsCellValid(x, y, z))
        {
            return false;
        }

        var value = _terrain.Terrain.GetCellValue(x, y, z);
        return SubsystemSnowBlockBehavior.CanSupportSnow(value)
            || SubsystemSnowBlockBehavior.CanBeReplacedBySnow(value);
    }

    public bool IsCrossPlant(int content) =>
        (uint)content < (uint)BlocksManager.Blocks.Length
        && BlocksManager.Blocks[content] is CrossBlock;

    public bool TryGetSolidHeight(int x, int z, out int height)
    {
        var chunk = _terrain.Terrain.GetChunkAtCell(x, z);
        if (chunk is null || !IsSurfaceReadable(chunk.State))
        {
            height = 0;
            return false;
        }

        var topHeight = TopHeight(x, z);
        var content = _terrain.Terrain.GetCellContents(x, topHeight, z);
        height = IsCrossPlant(content) ? Math.Max(0, topHeight - 1) : topHeight;
        return true;
    }

    public bool IsFoliage(int content) =>
        (uint)content < (uint)BlocksManager.Blocks.Length
        // The network edition's leaves are LeavesBlock24s, not LeavesBlocks: checking only the
        // latter left every crown solid down to the ground in its oblique view.
        && BlocksManager.Blocks[content] is LeavesBlock or LeavesBlock24;

    public bool IsTreeTrunk(int content) =>
        (uint)content < (uint)BlocksManager.Blocks.Length
        && BlocksManager.Blocks[content] is WoodBlock;

    public bool TryGetSurfaceColumn(int x, int z, out int height, out int emittedLight)
    {
        var chunk = _terrain.Terrain.GetChunkAtCell(x, z);
        if (chunk is null || !IsSurfaceReadable(chunk.State))
        {
            height = 0;
            emittedLight = 0;
            return false;
        }

        var topHeight = TopHeight(x, z);
        var value = _terrain.Terrain.GetCellValue(x, topHeight, z);
        var content = Terrain.ExtractContents(value);
        height = IsCrossPlant(content) ? Math.Max(0, topHeight - 1) : topHeight;
        emittedLight = (uint)content < (uint)BlocksManager.Blocks.Length
            ? BlocksManager.Blocks[content].GetEmittedLightAmount(value)
            : 0;
        return true;
    }

    public bool TryGetEnvironmentColor(
        int content,
        int temperature,
        int humidity,
        out Rgba32 color)
    {
        Engine.Color gameColor;
        switch (content)
        {
            case 8:
            case 19:
                gameColor = BlockColorsMap.GrassColorsMap.Lookup(temperature, humidity);
                break;
            case 12:
                gameColor = BlockColorsMap.OakLeavesColorsMap.Lookup(temperature, humidity);
                break;
            case 13:
                gameColor = BlockColorsMap.BirchLeavesColorsMap.Lookup(temperature, humidity);
                break;
            case 14:
                gameColor = BlockColorsMap.SpruceLeavesColorsMap.Lookup(temperature, humidity);
                break;
            case 18:
                gameColor = BlockColorsMap.WaterColorsMap.Lookup(temperature, humidity);
                break;
            case 225:
                gameColor = BlockColorsMap.TallSpruceLeavesColorsMap.Lookup(temperature, humidity);
                break;
            case 256:
                gameColor = BlockColorsMap.MimosaLeavesColorsMap.Lookup(temperature, humidity);
                break;
            case 263:
                // Poplar leaves (1.9.3+): not in the bundled palette; their texture is grey, tinted in game.
                gameColor = BlockColorsMap.PoplarLeavesColorsMap.Lookup(temperature, humidity);
                break;
            default:
                color = default;
                return false;
        }

        color = new Rgba32(gameColor.R, gameColor.G, gameColor.B, gameColor.A);
        return true;
    }
}

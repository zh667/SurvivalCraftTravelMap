namespace SurvivalcraftTravelMap.Map;

public interface ITerrainMapSource
{
    bool IsColumnReady(int x, int z);

    bool IsChunkSurfaceReady(TerrainChunkCoordinate chunk) =>
        IsColumnReady(chunk.OriginX, chunk.OriginZ);

    /// <summary>
    /// Whether the game holds the chunk loaded and has done what it does to a chunk as it loads
    /// (freezing, thawing and snowing it for the season): from then on it changes only as snow
    /// falls or blocks change, so the map shows it as recorded. False when not known.
    /// </summary>
    bool IsChunkSettled(TerrainChunkCoordinate chunk) => false;

    int GetTopHeight(int x, int z);

    int GetContent(int x, int y, int z);

    bool IsPassableCell(int x, int y, int z) => GetContent(x, y, z) == 0;

    bool IsCollidableCell(int x, int y, int z) => !IsPassableCell(x, y, z);

    bool IsFluidCell(int x, int y, int z) => false;

    int GetSeasonalTemperature(int x, int z);

    int GetSeasonalHumidity(int x, int z);

    bool IsCrossPlant(int content) => false;

    bool TryGetSolidHeight(int x, int z, out int height)
    {
        height = 0;
        return false;
    }

    bool TryGetEnvironmentColor(
        int content,
        int temperature,
        int humidity,
        out Rgba32 color)
    {
        color = default;
        return false;
    }

    /// <summary>
    /// Whether the game would treat this place as frozen at the given season temperature offset:
    /// <c>SubsystemWeather.IsPlaceFrozen(seasonal temperature, y)</c>, with the seasonal
    /// temperature computed the way the edition does it (the plugin edition clamps it at 0).
    /// </summary>
    bool IsPlaceFrozenAtSeason(int x, int z, int y, int seasonTemperature) =>
        GetSeasonalTemperature(x, z) + seasonTemperature
            + TerrainMapSampler.GetTemperatureAdjustmentAtHeight(y) <= 0;

    /// <summary>
    /// Whether snow settles on (or replaces) the top cell when the place freezes — the game's
    /// <c>SubsystemSnowBlockBehavior.CanSupportSnow</c> / <c>CanBeReplacedBySnow</c>.
    /// </summary>
    bool CanHoldSnow(int x, int y, int z) => false;

    /// <summary>
    /// The terrain generator's distance to the ocean shore (negative out at sea); the game only
    /// ices water where it is above -35. A source that cannot tell treats all water as open sea.
    /// </summary>
    float GetOceanShoreDistance(int x, int z) => float.NegativeInfinity;

    /// <summary>
    /// A colour for a block the bundled palette does not list (a mod block), from its own texture.
    /// </summary>
    bool TryGetBlockTextureColor(int content, out Rgba32 color)
    {
        color = default;
        return false;
    }

    /// <summary>Whether a block is a tree crown (leaves), which the oblique view draws floating over the ground.</summary>
    bool IsFoliage(int content) => false;

    /// <summary>Whether <see cref="TryGetEnvironmentColor"/> knows a colour map for the block.</summary>
    bool HasEnvironmentColor(int content) => TryGetEnvironmentColor(content, 0, 0, out _);

    /// <summary>
    /// Whether a block is a tree's wood (a trunk or a branch log). Under a crown it is part of the tree,
    /// not the ground: a crown over its trunk was drawn as a solid pillar down to the ground.
    /// </summary>
    bool IsTreeTrunk(int content) => false;

    /// <summary>Whether a cell is open space a crown can hang over (air, plants, snow layers).</summary>
    bool IsOpenUnderFoliage(int x, int y, int z) => IsPassableCell(x, y, z);

    /// <summary>
    /// A column's surface height (as <see cref="TryGetSolidHeight"/>) and the light its top block
    /// gives off (a torch, lava), for the relief; false when the column's chunk isn't loaded.
    /// </summary>
    bool TryGetSurfaceColumn(int x, int z, out int height, out int emittedLight)
    {
        emittedLight = 0;
        return TryGetSolidHeight(x, z, out height);
    }
}

public sealed class TerrainMapSampler
{
    private readonly ITerrainMapSource _terrain;
    private readonly IReadOnlyDictionary<int, BlockPixelData> _blockPixels;

    /// <summary>See <see cref="ITerrainMapSource.IsChunkSettled"/>.</summary>
    public bool IsChunkSettled(TerrainChunkCoordinate chunk) => _terrain.IsChunkSettled(chunk);

    public TerrainMapSampler(ITerrainMapSource terrain, Stream blockPixelJson)
        : this(terrain, BlockPixelData.LoadDictionary(blockPixelJson))
    {
    }

    public TerrainMapSampler(
        ITerrainMapSource terrain,
        IReadOnlyDictionary<int, BlockPixelData> blockPixels)
    {
        ArgumentNullException.ThrowIfNull(terrain);
        _terrain = terrain;
        _blockPixels = BlockPixelData.ValidateAndCopy(blockPixels);
    }

    /// <summary>The bundled palette, by block number.</summary>
    internal IReadOnlyDictionary<int, BlockPixelData> BlockPixels => _blockPixels;

    public Rgba32 Sample(int x, int z)
    {
        return SampleCore(x, z).Color;
    }

    public Rgba32 SampleContent(int content, int x, int y, int z)
    {
        if (content is 28 or 99 or 174 or 25)
        {
            content = y > 0 ? _terrain.GetContent(x, y - 1, z) : content;
        }

        if (content is 226 or 229 or 232 or 233)
        {
            content = 18;
        }

        if (!_blockPixels.TryGetValue(content, out var pixel))
        {
            if (content < 0)
            {
                throw new InvalidDataException($"Terrain content {content} is invalid.");
            }

            return UnlistedBlockColor(content, x, y, z);
        }

        if (!pixel.NeedChangeWithEnvironment)
        {
            return pixel.Color;
        }

        var temperature = _terrain.GetSeasonalTemperature(x, z)
            + GetTemperatureAdjustmentAtHeight(y);
        var humidity = _terrain.GetSeasonalHumidity(x, z);
        var environmentColor = _terrain.TryGetEnvironmentColor(
            content,
            temperature,
            humidity,
            out var gameColor)
            ? gameColor
            : EnvironmentPalettes.Lookup(content, temperature, humidity);
        return Multiply(environmentColor, pixel.Color);
    }

    /// <summary>How much of a block a flower or other small plant colours (the rest is the ground under it).</summary>
    internal const float PlantCover = 0.3f;

    private static Rgba32 Mix(Rgba32 plant, Rgba32 ground, float cover) => new(
        (byte)MathF.Round((plant.R * cover) + (ground.R * (1f - cover))),
        (byte)MathF.Round((plant.G * cover) + (ground.G * (1f - cover))),
        (byte)MathF.Round((plant.B * cover) + (ground.B * (1f - cover))),
        byte.MaxValue);

    internal const int SnowContent = 61;
    internal const int IceContent = 62;
    internal const int WaterContent = 18;

    private TerrainSample SampleCore(int x, int z)
    {
        var topHeight = _terrain.GetTopHeight(x, z);
        var content = _terrain.GetContent(x, topHeight, z);

        // The game tests IsPlaceFrozen at the column's top as it stands: the snow layer when there
        // is snow (deciding whether it melts), the bare surface when there is none (deciding whether
        // snow falls) — one block apart, which matters on mountains (seen in the isolated run). The
        // column stays as recorded while unloaded, so that is the height to judge it by.
        var freezeTestHeight = topHeight;

        // Record the bare surface and how the seasons change it, not the snow or ice lying on it:
        // the map then shows each season the way the game will have it when the player arrives.
        var seasonKind = MapSeasonKind.Fixed;
        var observedFrozen = false;
        if (content == SnowContent && topHeight > 0)
        {
            topHeight--;
            content = _terrain.GetContent(x, topHeight, z);
            seasonKind = MapSeasonKind.Land;
            observedFrozen = true;

            // The game lays snow on ice too (ShaftHasSnowOnIce). Under both lies water: the thaw
            // removes the snow and then the ice. Recording the ice as the bare colour left white
            // specks along lake shores all summer (seen in the isolated run's screenshots).
            if (content == IceContent)
            {
                content = WaterContent;
                seasonKind = MapSeasonKind.Water;
            }
        }
        else if (content == IceContent)
        {
            content = WaterContent;
            seasonKind = MapSeasonKind.Water;
            observedFrozen = true;
        }
        else if (content is WaterContent or 226 or 229 or 232 or 233)
        {
            if (CanIceOver(x, z))
            {
                seasonKind = MapSeasonKind.Water;
            }
        }
        else if (_terrain.CanHoldSnow(x, topHeight, z))
        {
            seasonKind = MapSeasonKind.Land;
        }

        var season = seasonKind == MapSeasonKind.Fixed
            ? MapSeasonCode.Create(MapSeasonKind.Fixed, false, 0)
            : MapSeasonCode.Create(
                seasonKind,
                observedFrozen,
                FindFreezeLimit(x, z, freezeTestHeight));
        var sample = SampleSurface(x, z, topHeight, content);
        sample = sample with { Season = season };
        if (seasonKind == MapSeasonKind.Water || IsWater(content))
        {
            // Under water the relief keeps the floor: its block and how deep it lies, for the
            // clear-water look (shallows over sand turquoise, deep water blue).
            var depth = 0;
            var y = topHeight;
            while (y > 0 && depth < MaximumWaterDepth && IsWaterOrIce(_terrain.GetContent(x, y, z)))
            {
                depth++;
                y--;
            }

            sample = sample with { WaterDepth = (byte)depth, Content = _terrain.GetContent(x, y, z) };
        }

        else if (_terrain.IsFoliage(content) || (_terrain.IsTreeTrunk(content) && HasFoliageBeside(x, topHeight, z)))
        {
            sample = sample with { Ground = FindGroundUnderFoliage(x, z, topHeight) };
        }

        return sample;
    }

    /// <summary>
    /// The ground under a tree crown: down through the leaves and the tree's wood, then through open
    /// space, to the first solid block. -1 when the leaves rest on the ground (a bush: no open space and
    /// no trunk) or it lies too far down.
    /// <para>
    /// The wood matters: a crown over its trunk or a branch, about one crown column in five in an
    /// isolated run's forests (2026-12-07), stopped at the wood and was drawn as a solid pillar 9 to 17
    /// blocks tall, the grey bars of the 2.9.1 oblique view. Under a trunk, the ground is where it stands.
    /// </para>
    /// </summary>
    private int FindGroundUnderFoliage(int x, int z, int top)
    {
        var y = top;
        var wood = false;
        while (y > 0 && top - y < MaximumTreeDepth)
        {
            var content = _terrain.GetContent(x, y, z);
            if (_terrain.IsTreeTrunk(content))
            {
                wood = true;
            }
            else if (!_terrain.IsFoliage(content))
            {
                break;
            }

            y--;
        }

        if (top - y >= MaximumTreeDepth)
        {
            return -1;
        }

        var open = 0;
        while (y > 0 && open < MaximumOpenUnderCrown && _terrain.IsOpenUnderFoliage(x, y, z))
        {
            y--;
            open++;
        }

        return (open == 0 && !wood) || open >= MaximumOpenUnderCrown ? -1 : y;
    }

    /// <summary>A log at the top is a tree's (its trunk above the crown) when leaves grow beside it.</summary>
    private bool HasFoliageBeside(int x, int y, int z) =>
        _terrain.IsFoliage(_terrain.GetContent(x - 1, y, z))
        || _terrain.IsFoliage(_terrain.GetContent(x + 1, y, z))
        || _terrain.IsFoliage(_terrain.GetContent(x, y, z - 1))
        || _terrain.IsFoliage(_terrain.GetContent(x, y, z + 1))
        || _terrain.IsFoliage(_terrain.GetContent(x - 1, y - 1, z))
        || _terrain.IsFoliage(_terrain.GetContent(x + 1, y - 1, z))
        || _terrain.IsFoliage(_terrain.GetContent(x, y - 1, z - 1))
        || _terrain.IsFoliage(_terrain.GetContent(x, y - 1, z + 1));

    /// <summary>How far down through leaves and trunk the ground is looked for (tall spruces stand about 20).</summary>
    private const int MaximumTreeDepth = 32;
    private const int MaximumOpenUnderCrown = 32;

    private const int MaximumWaterDepth = 63;

    private static bool IsWater(int content) => content is WaterContent or 226 or 229 or 232 or 233;

    private static bool IsWaterOrIce(int content) => content == IceContent || IsWater(content);

    /// <summary>
    /// Water ices over when its place freezes unless it lies far out at sea. The game freezes a
    /// water cell next to anything solid, but it visits a chunk's columns in random order and new
    /// ice counts as solid, so in one load the ice runs from the shore across whole lakes and bays
    /// (measured in the isolated game run: a shore-only rule missed 759 of 6561 cells in winter).
    /// </summary>
    private bool CanIceOver(int x, int z) => _terrain.GetOceanShoreDistance(x, z) > -35f;

    /// <summary>
    /// The highest season temperature at which this place counts as frozen, found with the game's
    /// own rule (mods may replace it), assuming only that colder never thaws what warmer froze.
    /// </summary>
    private int FindFreezeLimit(int x, int z, int y)
    {
        var low = MapSeasonCode.MinimumLimit;
        var high = MapSeasonCode.MaximumLimit;
        if (!_terrain.IsPlaceFrozenAtSeason(x, z, y, low))
        {
            return low;
        }

        if (_terrain.IsPlaceFrozenAtSeason(x, z, y, high))
        {
            return high;
        }

        // Invariant: frozen at low, thawed at high.
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (_terrain.IsPlaceFrozenAtSeason(x, z, y, middle))
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private TerrainSample SampleSurface(int x, int z, int topHeight, int content)
    {
        var isCrossPlant = _terrain.IsCrossPlant(content);
        if (content is 28 or 99 or 174 or 25)
        {
            content = _terrain.GetContent(x, topHeight - 1, z);
        }

        if (content is 226 or 229 or 232 or 233)
        {
            content = 18;
        }

        if (!_blockPixels.TryGetValue(content, out var pixel))
        {
            if (content < 0)
            {
                throw new InvalidDataException($"Terrain content {content} is invalid.");
            }

            // Network/modded builds can register block IDs above the vanilla palette.
            // A missing optional palette entry must not make the whole 16x16 terrain
            // chunk disappear, so give every future positive ID a stable opaque color.
            return new TerrainSample(
                UnlistedBlockColor(content, x, topHeight, z),
                isCrossPlant ? Math.Max(0, topHeight - 1) : topHeight,
                isCrossPlant,
                0,
                content);
        }

        if (!pixel.NeedChangeWithEnvironment)
        {
            // A flower covers a corner of its block: in game the grass under it is most of what
            // shows, so it tints the ground rather than painting the block its own pure colour
            // (red, purple and white squares scattered like confetti over every meadow).
            var plantColor = pixel.Color;
            if (isCrossPlant && topHeight > 0)
            {
                var groundContent = _terrain.GetContent(x, topHeight - 1, z);
                if (groundContent > 0 && !_terrain.IsCrossPlant(groundContent))
                {
                    plantColor = Mix(pixel.Color, SampleSurface(x, z, topHeight - 1, groundContent).Color, PlantCover);
                }
            }

            return new TerrainSample(
                plantColor,
                isCrossPlant ? Math.Max(0, topHeight - 1) : topHeight,
                isCrossPlant,
                0,
                content);
        }

        var temperature = _terrain.GetSeasonalTemperature(x, z)
            + GetTemperatureAdjustmentAtHeight(topHeight);
        var humidity = _terrain.GetSeasonalHumidity(x, z);
        var environmentColor = _terrain.TryGetEnvironmentColor(
            content,
            temperature,
            humidity,
            out var gameColor)
            ? gameColor
            : EnvironmentPalettes.Lookup(content, temperature, humidity);
        return new TerrainSample(
            Multiply(environmentColor, pixel.Color),
            isCrossPlant ? Math.Max(0, topHeight - 1) : topHeight,
            isCrossPlant,
            0,
            content);
    }

    public bool TrySample(int x, int z, out Rgba32 color)
    {
        if (!_terrain.IsColumnReady(x, z))
        {
            color = default;
            return false;
        }

        color = Sample(x, z);
        if (color.A != 0)
        {
            return true;
        }

        color = default;
        return false;
    }

    public bool TrySampleChunk(
        TerrainChunkCoordinate chunk,
        Span<Rgba32> destination)
    {
        Span<byte> heightShades = stackalloc byte[TerrainChunkCoordinate.PixelCount];
        return TrySampleChunk(chunk, destination, heightShades);
    }

    public bool TrySampleChunk(
        TerrainChunkCoordinate chunk,
        Span<Rgba32> destination,
        Span<byte> heightShades)
    {
        Span<byte> seasons = stackalloc byte[TerrainChunkCoordinate.PixelCount];
        return TrySampleChunk(chunk, destination, heightShades, seasons);
    }

    /// <param name="seasons">Receives one <see cref="MapSeasonCode"/> per pixel.</param>
    public bool TrySampleChunk(
        TerrainChunkCoordinate chunk,
        Span<Rgba32> destination,
        Span<byte> heightShades,
        Span<byte> seasons)
    {
        return TrySampleChunk(chunk, destination, heightShades, seasons, Span<MapRelief>.Empty);
    }

    /// <param name="relief">Receives one <see cref="MapRelief"/> per pixel, or empty to skip it.</param>
    public bool TrySampleChunk(
        TerrainChunkCoordinate chunk,
        Span<Rgba32> destination,
        Span<byte> heightShades,
        Span<byte> seasons,
        Span<MapRelief> relief)
    {
        if (!relief.IsEmpty && relief.Length != TerrainChunkCoordinate.PixelCount)
        {
            throw new ArgumentException(
                $"Relief destination must be exactly {TerrainChunkCoordinate.PixelCount} values.",
                nameof(relief));
        }

        if (seasons.Length != TerrainChunkCoordinate.PixelCount)
        {
            throw new ArgumentException(
                $"Season destination must be exactly {TerrainChunkCoordinate.PixelCount} values.",
                nameof(seasons));
        }

        if (destination.Length != TerrainChunkCoordinate.PixelCount)
        {
            throw new ArgumentException(
                $"Destination length must be exactly {TerrainChunkCoordinate.PixelCount} pixels.",
                nameof(destination));
        }

        if (heightShades.Length != TerrainChunkCoordinate.PixelCount)
        {
            throw new ArgumentException(
                $"Height-shade destination must be exactly {TerrainChunkCoordinate.PixelCount} values.",
                nameof(heightShades));
        }

        if (!_terrain.IsChunkSurfaceReady(chunk))
        {
            return false;
        }

        const int heightGridSize = TerrainChunkCoordinate.Size + 2;
        Span<int> heights = stackalloc int[heightGridSize * heightGridSize];
        Span<byte> crossPlants = stackalloc byte[TerrainChunkCoordinate.PixelCount];
        Span<int> contents = stackalloc int[TerrainChunkCoordinate.PixelCount];
        Span<byte> waterDepths = stackalloc byte[TerrainChunkCoordinate.PixelCount];
        Span<int> grounds = stackalloc int[TerrainChunkCoordinate.PixelCount];
        for (var localZ = 0; localZ < TerrainChunkCoordinate.Size; localZ++)
        {
            for (var localX = 0; localX < TerrainChunkCoordinate.Size; localX++)
            {
                var sample = SampleCore(chunk.OriginX + localX, chunk.OriginZ + localZ);
                var index = (localZ * TerrainChunkCoordinate.Size) + localX;
                destination[index] = sample.Color;
                seasons[index] = sample.Season;
                heights[((localZ + 1) * heightGridSize) + localX + 1] = sample.SolidHeight;
                crossPlants[index] = sample.IsCrossPlant ? (byte)1 : (byte)0;
                contents[index] = sample.Content;
                waterDepths[index] = sample.WaterDepth;
                grounds[index] = sample.Ground;
                if (sample.Color.A == 0)
                {
                    return false;
                }
            }
        }

        for (var localZ = 0; localZ < TerrainChunkCoordinate.Size; localZ++)
        {
            var row = (localZ + 1) * heightGridSize;
            heights[row] = TryGetSolidHeight(chunk.OriginX - 1, chunk.OriginZ + localZ)
                ?? heights[row + 1];
            heights[row + heightGridSize - 1] = TryGetSolidHeight(
                chunk.OriginX + TerrainChunkCoordinate.Size,
                chunk.OriginZ + localZ)
                ?? heights[row + heightGridSize - 2];
        }

        for (var localX = 0; localX < TerrainChunkCoordinate.Size; localX++)
        {
            heights[localX + 1] = TryGetSolidHeight(chunk.OriginX + localX, chunk.OriginZ - 1)
                ?? heights[heightGridSize + localX + 1];
            var bottom = (heightGridSize - 1) * heightGridSize;
            heights[bottom + localX + 1] = TryGetSolidHeight(
                chunk.OriginX + localX,
                chunk.OriginZ + TerrainChunkCoordinate.Size)
                ?? heights[bottom - heightGridSize + localX + 1];
        }

        for (var localZ = 0; localZ < TerrainChunkCoordinate.Size; localZ++)
        {
            for (var localX = 0; localX < TerrainChunkCoordinate.Size; localX++)
            {
                var pixelIndex = (localZ * TerrainChunkCoordinate.Size) + localX;
                var centerIndex = ((localZ + 1) * heightGridSize) + localX + 1;
                heightShades[pixelIndex] = crossPlants[pixelIndex] != 0
                    ? TerrainHeightShading.Neutral
                    : TerrainHeightShading.Calculate(
                        heights[centerIndex - 1],
                        heights[centerIndex - heightGridSize],
                        heights[centerIndex + 1],
                        heights[centerIndex + heightGridSize],
                        heights[centerIndex]);
            }
        }

        if (!relief.IsEmpty)
        {
            SampleRelief(chunk, heights, heightGridSize, contents, waterDepths, grounds, relief);
        }

        return true;
    }

    /// <summary>
    /// The relief as recorded: height, water and block. Sun and sky start open and glow dark;
    /// <see cref="ReliefBaker"/> works them out from the stored map around the chunk.
    /// </summary>
    private static void SampleRelief(
        TerrainChunkCoordinate chunk,
        ReadOnlySpan<int> heights,
        int heightGridSize,
        ReadOnlySpan<int> contents,
        ReadOnlySpan<byte> waterDepths,
        ReadOnlySpan<int> grounds,
        Span<MapRelief> relief)
    {
        for (var localZ = 0; localZ < TerrainChunkCoordinate.Size; localZ++)
        {
            for (var localX = 0; localX < TerrainChunkCoordinate.Size; localX++)
            {
                var index = (localZ * TerrainChunkCoordinate.Size) + localX;
                var height = heights[((localZ + 1) * heightGridSize) + localX + 1];
                relief[index] = new MapRelief(
                    MapRelief.EncodeHeight(height),
                    byte.MaxValue,
                    byte.MaxValue,
                    waterDepths[index],
                    0,
                    (ushort)Math.Clamp(contents[index], 0, ushort.MaxValue),
                    grounds[index] >= 0 ? MapRelief.EncodeHeight(grounds[index]) : (byte)0);
            }
        }
    }

    /// <summary>
    /// A neighbouring column's height for the slope shading across a chunk edge, measured the way
    /// <see cref="SampleCore"/> records its own columns: on the ground under a snow layer. Taking the
    /// snow's top instead put a one-block step along every chunk edge of a snowfield, a 16-block grid
    /// on the map (user report, 2026-12-09).
    /// </summary>
    private int? TryGetSolidHeight(int x, int z)
    {
        if (!_terrain.TryGetSolidHeight(x, z, out var height))
        {
            return null;
        }

        return height > 0 && _terrain.GetContent(x, height, z) == SnowContent ? height - 1 : height;
    }

    internal static int GetTemperatureAdjustmentAtHeight(int y) =>
        (int)Math.Round(y > 64
            ? -0.0008f * (y - 64) * (y - 64)
            : 0.1f * (64 - y));

    private static Rgba32 Multiply(Rgba32 left, Rgba32 right) => new(
        (byte)(left.R * right.R / 255),
        (byte)(left.G * right.G / 255),
        (byte)(left.B * right.B / 255),
        (byte)(left.A * right.A / 255));

    /// <summary>
    /// A block outside the bundled palette: its texture's colour, tinted as the game tints it where it
    /// has a colour map. Leaf textures are grey and only green in game (poplar crowns stood as grey
    /// pillars in the 2.9.1 oblique view); leaves without a map of their own take the oak's.
    /// </summary>
    private Rgba32 UnlistedBlockColor(int content, int x, int y, int z)
    {
        if (!_terrain.TryGetBlockTextureColor(content, out var color))
        {
            return CreateGeneratedColor(content);
        }

        var foliage = _terrain.IsFoliage(content);
        var temperature = 0;
        var humidity = 0;
        if (foliage || _terrain.HasEnvironmentColor(content))
        {
            temperature = _terrain.GetSeasonalTemperature(x, z) + GetTemperatureAdjustmentAtHeight(y);
            humidity = _terrain.GetSeasonalHumidity(x, z);
        }

        if (_terrain.TryGetEnvironmentColor(content, temperature, humidity, out var tint)
            || (foliage && _terrain.TryGetEnvironmentColor(OakLeavesContent, temperature, humidity, out tint)))
        {
            return Multiply(tint, color);
        }

        return color;
    }

    private const int OakLeavesContent = 12;

    private static Rgba32 CreateGeneratedColor(int content)
    {
        var hue = (content * 47L) % 360L;
        var saturation = 0.24 + (((content * 13L) % 5L) * 0.035);
        var value = 0.44 + (((content * 7L) % 6L) * 0.035);
        var chroma = value * saturation;
        var sector = hue / 60.0;
        var x = chroma * (1.0 - Math.Abs((sector % 2.0) - 1.0));
        var red = 0.0;
        var green = 0.0;
        var blue = 0.0;

        if (sector < 1.0)
        {
            red = chroma;
            green = x;
        }
        else if (sector < 2.0)
        {
            red = x;
            green = chroma;
        }
        else if (sector < 3.0)
        {
            green = chroma;
            blue = x;
        }
        else if (sector < 4.0)
        {
            green = x;
            blue = chroma;
        }
        else if (sector < 5.0)
        {
            red = x;
            blue = chroma;
        }
        else
        {
            red = chroma;
            blue = x;
        }

        var match = value - chroma;
        return new Rgba32(
            (byte)Math.Round((red + match) * byte.MaxValue),
            (byte)Math.Round((green + match) * byte.MaxValue),
            (byte)Math.Round((blue + match) * byte.MaxValue),
            byte.MaxValue);
    }

    private readonly record struct TerrainSample(
        Rgba32 Color,
        int SolidHeight,
        bool IsCrossPlant,
        byte Season,
        int Content = 0,
        byte WaterDepth = 0,
        int Ground = -1);

    private static class EnvironmentPalettes
    {
        private static readonly IReadOnlyDictionary<int, Palette> ByContent = new Dictionary<int, Palette>
        {
            [8] = new((151, 184, 195), (210, 201, 93), (151, 184, 195), (79, 225, 56)),
            [12] = new((96, 161, 123), (174, 164, 42), (96, 161, 123), (30, 191, 1)),
            [13] = new((76, 181, 96), (174, 109, 42), (66, 215, 116), (77, 235, 96)),
            [14] = new((96, 161, 155), (129, 174, 42), (96, 161, 155), (1, 191, 53)),
            [18] = new((0, 0, 120), (0, 80, 100), (0, 40, 85), (0, 113, 97)),
            [19] = new((151, 184, 195), (210, 201, 93), (151, 184, 195), (79, 225, 56)),
            [225] = new((90, 141, 165), (119, 152, 51), (86, 141, 165), (1, 158, 65)),
            [256] = new((146, 191, 176), (160, 191, 176), (146, 191, 166), (150, 201, 141)),
        };

        internal static Rgba32 Lookup(int content, int temperature, int humidity)
        {
            if (!ByContent.TryGetValue(content, out var palette))
            {
                throw new InvalidDataException(
                    $"Block pixel color entry {content} requests environmental tinting but has no palette.");
            }

            return palette.Lookup(temperature, humidity);
        }

        private readonly record struct Palette(
            (byte R, byte G, byte B) ColdDry,
            (byte R, byte G, byte B) WarmDry,
            (byte R, byte G, byte B) ColdWet,
            (byte R, byte G, byte B) WarmWet)
        {
            internal Rgba32 Lookup(int temperature, int humidity)
            {
                var temperatureFactor = Math.Clamp(temperature, 0, 15) / 8f;
                temperatureFactor = Math.Min(temperatureFactor, 1f);
                var humidityFactor = Math.Clamp((humidity - 4) / 10f, 0f, 1f);
                var dry = Lerp(ColdDry, WarmDry, temperatureFactor);
                var wet = Lerp(ColdWet, WarmWet, temperatureFactor);
                var result = Lerp(dry, wet, humidityFactor);
                return new Rgba32(result.R, result.G, result.B, 255);
            }

            private static (byte R, byte G, byte B) Lerp(
                (byte R, byte G, byte B) from,
                (byte R, byte G, byte B) to,
                float amount) =>
                (
                    (byte)(from.R + ((to.R - from.R) * amount)),
                    (byte)(from.G + ((to.G - from.G) * amount)),
                    (byte)(from.B + ((to.B - from.B) * amount))
                );
        }
    }
}

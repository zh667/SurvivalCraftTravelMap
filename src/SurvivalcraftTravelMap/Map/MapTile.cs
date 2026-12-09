namespace SurvivalcraftTravelMap.Map;

public readonly record struct Rgba32(byte R, byte G, byte B, byte A);

public readonly record struct MapTerrainPixel(
    Rgba32 Color,
    byte HeightShade,
    MapSeasonSample Season = default,
    MapRelief Relief = default);

public sealed class MapTile
{
    public const int Size = 64;
    internal const int PixelCount = Size * Size;
    internal const int ExploredByteCount = PixelCount / 8;
    internal const int ColorByteCount = PixelCount * 4;
    internal const int HeightShadeByteCount = PixelCount;
    internal const int SeasonByteCount = PixelCount;
    internal const int ReliefByteCount = PixelCount * MapRelief.ByteCount;

    /// <summary>Side of one terrain chunk in pixels; a tile holds 4 x 4 chunks.</summary>
    internal const int ChunkSize = 16;
    internal const int ChunksPerSide = Size / ChunkSize;

    private readonly byte[] _explored;
    private readonly byte[] _colors;
    private readonly byte[] _heightShades;
    private readonly byte[] _seasons;
    private readonly byte[] _relief;
    private readonly object _sync = new();
    private long _version;

    // One bit per 16x16 chunk (bit = chunkZ * 4 + chunkX): set while the chunk's height shades
    // are only the approximate mirror of a tile recorded before 2.9.0 lit relief from the
    // screen's top-left. Re-recording the whole chunk clears its bit.
    private ushort _staleShadeChunks;

    // One bit per chunk whose sun, sky and glow have not been worked out from all the land around
    // it (ReliefBaker): set when the chunk is recorded, cleared once worked out with everything its
    // rays reach explored.
    private ushort _provisionalReliefChunks;

    // One bit per chunk the game holds loaded, recorded after its load-time freeze and snow
    // (2026-12-09). The game freezes, thaws and snows a chunk as it loads, and while it stays loaded
    // only as snow falls or the blocks scanner passes; so a loaded chunk is shown as recorded, its
    // snow and ice as seen, and only one the game has let go is shown as the season will have it
    // when the player gets there (MapSeason). Kept by the store across reloads of the tile; never
    // saved, since every chunk loads afresh with the world.
    private ushort _loadedChunks;

    public MapTile(int tileX, int tileZ)
        : this(
            tileX,
            tileZ,
            new byte[ExploredByteCount],
            new byte[ColorByteCount],
            new byte[HeightShadeByteCount],
            new byte[SeasonByteCount])
    {
    }

    internal MapTile(int tileX, int tileZ, byte[] explored, byte[] colors)
        : this(tileX, tileZ, explored, colors, new byte[HeightShadeByteCount])
    {
    }

    internal MapTile(int tileX, int tileZ, byte[] explored, byte[] colors, byte[] heightShades)
        : this(tileX, tileZ, explored, colors, heightShades, new byte[SeasonByteCount])
    {
    }

    internal MapTile(
        int tileX,
        int tileZ,
        byte[] explored,
        byte[] colors,
        byte[] heightShades,
        byte[] seasons)
        : this(tileX, tileZ, explored, colors, heightShades, seasons, staleShadeChunks: 0)
    {
    }

    internal MapTile(
        int tileX,
        int tileZ,
        byte[] explored,
        byte[] colors,
        byte[] heightShades,
        byte[] seasons,
        ushort staleShadeChunks)
        : this(tileX, tileZ, explored, colors, heightShades, seasons, staleShadeChunks, new byte[ReliefByteCount])
    {
    }

    internal MapTile(
        int tileX,
        int tileZ,
        byte[] explored,
        byte[] colors,
        byte[] heightShades,
        byte[] seasons,
        ushort staleShadeChunks,
        byte[] relief,
        ushort provisionalReliefChunks = 0)
    {
        ArgumentNullException.ThrowIfNull(explored);
        ArgumentNullException.ThrowIfNull(relief);
        if (relief.Length != ReliefByteCount)
        {
            throw new ArgumentException($"Relief data must be exactly {ReliefByteCount} bytes.", nameof(relief));
        }

        ArgumentNullException.ThrowIfNull(seasons);
        if (seasons.Length != SeasonByteCount)
        {
            throw new ArgumentException(
                $"Season data must be exactly {SeasonByteCount} bytes.",
                nameof(seasons));
        }

        ArgumentNullException.ThrowIfNull(colors);
        ArgumentNullException.ThrowIfNull(heightShades);
        if (explored.Length != ExploredByteCount)
        {
            throw new ArgumentException($"Exploration data must be exactly {ExploredByteCount} bytes.", nameof(explored));
        }

        if (colors.Length != ColorByteCount)
        {
            throw new ArgumentException($"Color data must be exactly {ColorByteCount} bytes.", nameof(colors));
        }

        if (heightShades.Length != HeightShadeByteCount)
        {
            throw new ArgumentException(
                $"Height-shade data must be exactly {HeightShadeByteCount} bytes.",
                nameof(heightShades));
        }

        TileX = tileX;
        TileZ = tileZ;
        _explored = explored;
        _colors = colors;
        _heightShades = heightShades;
        _seasons = seasons;
        _staleShadeChunks = staleShadeChunks;
        _relief = relief;
        _provisionalReliefChunks = provisionalReliefChunks;
    }

    public int TileX { get; }

    public int TileZ { get; }

    public long Version => Interlocked.Read(ref _version);

    public void SetPixel(int x, int z, Rgba32 color)
    {
        SetPixel(x, z, color, heightShade: 0);
    }

    public void SetPixel(int x, int z, Rgba32 color, byte heightShade)
    {
        var pixelIndex = GetPixelIndex(x, z);
        lock (_sync)
        {
            SetPixelCore(pixelIndex, color);
            _heightShades[pixelIndex] = color.A == 0 ? (byte)0 : heightShade;
            _seasons[pixelIndex] = 0;
            _relief.AsSpan(pixelIndex * MapRelief.ByteCount, MapRelief.ByteCount).Clear();
            _version++;
        }
    }

    public void SetRegion(
        int x,
        int z,
        int width,
        int height,
        ReadOnlySpan<Rgba32> colors)
    {
        SetRegion(x, z, width, height, colors, ReadOnlySpan<byte>.Empty);
    }

    public void SetRegion(
        int x,
        int z,
        int width,
        int height,
        ReadOnlySpan<Rgba32> colors,
        ReadOnlySpan<byte> heightShades)
    {
        SetRegion(x, z, width, height, colors, heightShades, ReadOnlySpan<byte>.Empty);
    }

    /// <param name="seasons">
    /// One <see cref="MapSeasonCode"/> per pixel, or empty for pixels the seasons do not affect.
    /// </param>
    public void SetRegion(
        int x,
        int z,
        int width,
        int height,
        ReadOnlySpan<Rgba32> colors,
        ReadOnlySpan<byte> heightShades,
        ReadOnlySpan<byte> seasons)
    {
        SetRegion(x, z, width, height, colors, heightShades, seasons, ReadOnlySpan<MapRelief>.Empty);
    }

    /// <param name="relief">One <see cref="MapRelief"/> per pixel, or empty for none (cave layers).</param>
    /// <param name="reliefComplete">
    /// False when the relief's sun, sky and glow are only placeholders, to be worked out by
    /// <see cref="ReliefBaker"/>. Then a pixel recorded before keeps the sun, sky and glow it was
    /// worked out with until the baker replaces them, rather than showing open sky with no shadow
    /// or torch light for a moment; and a region recorded again exactly as it was changes nothing
    /// at all (2026-12-09: chunks recorded again while the player slept, their grass and water
    /// ticking over, flashed light and back).
    /// </param>
    /// <param name="loaded">
    /// For the chunks the region covers whole: true when the game holds them loaded and has done
    /// their load-time freeze and snow (shown as recorded, see <see cref="SetChunkLoaded"/>), false
    /// when not yet, null to leave as it was.
    /// </param>
    /// <returns>Whether anything changed (the tile's version moved).</returns>
    public bool SetRegion(
        int x,
        int z,
        int width,
        int height,
        ReadOnlySpan<Rgba32> colors,
        ReadOnlySpan<byte> heightShades,
        ReadOnlySpan<byte> seasons,
        ReadOnlySpan<MapRelief> relief,
        bool reliefComplete = true,
        bool? loaded = null)
    {
        if ((uint)x >= Size)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        if ((uint)z >= Size)
        {
            throw new ArgumentOutOfRangeException(nameof(z));
        }

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        var pixelCount = checked(width * height);
        var endX = checked(x + width);
        var endZ = checked(z + height);
        if (endX > Size)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (endZ > Size)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        if (colors.Length != pixelCount)
        {
            throw new ArgumentException(
                $"Region colors must contain exactly {pixelCount} pixels.",
                nameof(colors));
        }

        if (!heightShades.IsEmpty && heightShades.Length != pixelCount)
        {
            throw new ArgumentException(
                $"Region height shades must contain exactly {pixelCount} values.",
                nameof(heightShades));
        }

        if (!seasons.IsEmpty && seasons.Length != pixelCount)
        {
            throw new ArgumentException(
                $"Region seasons must contain exactly {pixelCount} values.",
                nameof(seasons));
        }

        if (!relief.IsEmpty && relief.Length != pixelCount)
        {
            throw new ArgumentException(
                $"Region relief must contain exactly {pixelCount} values.",
                nameof(relief));
        }

        var keepLight = !relief.IsEmpty && !reliefComplete;
        Span<byte> written = stackalloc byte[MapRelief.ByteCount];
        lock (_sync)
        {
            var changed = false;
            for (var localZ = 0; localZ < height; localZ++)
            {
                var tileRowStart = ((z + localZ) * Size) + x;
                var sourceRowStart = localZ * width;
                for (var localX = 0; localX < width; localX++)
                {
                    var pixelIndex = tileRowStart + localX;
                    var color = colors[sourceRowStart + localX];
                    var colorIndex = pixelIndex * 4;
                    var wasExplored = (_explored[pixelIndex >> 3] & (1 << (pixelIndex & 7))) != 0;
                    changed |= wasExplored != (color.A != 0)
                        || _colors[colorIndex] != color.R
                        || _colors[colorIndex + 1] != color.G
                        || _colors[colorIndex + 2] != color.B
                        || _colors[colorIndex + 3] != color.A;
                    SetPixelCore(pixelIndex, color);
                    var shade = color.A == 0 || heightShades.IsEmpty
                        ? (byte)0
                        : heightShades[sourceRowStart + localX];
                    changed |= _heightShades[pixelIndex] != shade;
                    _heightShades[pixelIndex] = shade;
                    var season = color.A == 0 || seasons.IsEmpty
                        ? (byte)0
                        : seasons[sourceRowStart + localX];
                    changed |= _seasons[pixelIndex] != season;
                    _seasons[pixelIndex] = season;
                    var reliefBytes = _relief.AsSpan(pixelIndex * MapRelief.ByteCount, MapRelief.ByteCount);
                    if (color.A == 0 || relief.IsEmpty)
                    {
                        written.Clear();
                    }
                    else
                    {
                        relief[sourceRowStart + localX].Write(written);
                        if (keepLight && wasExplored && reliefBytes[0] != 0)
                        {
                            // Sun (1), sky (2) and glow (4) as last worked out, until baked again.
                            written[1] = reliefBytes[1];
                            written[2] = reliefBytes[2];
                            written[4] = reliefBytes[4];
                        }
                    }

                    if (!changed && !written.SequenceEqual(reliefBytes))
                    {
                        changed = true;
                    }

                    written.CopyTo(reliefBytes);
                }
            }

            var covered = (ushort)GetFullyCoveredChunkMask(x, z, endX, endZ);
            var stale = (ushort)(_staleShadeChunks & ~covered);
            var loadedChunks = loaded switch
            {
                true => (ushort)(_loadedChunks | covered),
                false => (ushort)(_loadedChunks & ~covered),
                _ => _loadedChunks,
            };
            changed |= ShowsSeasonsDifferently((ushort)(loadedChunks ^ _loadedChunks));
            _loadedChunks = loadedChunks;
            if (keepLight && !changed && stale == _staleShadeChunks)
            {
                // Recorded again exactly as it was: its light stands as worked out.
                return false;
            }

            _staleShadeChunks = stale;
            _provisionalReliefChunks = keepLight
                ? (ushort)(_provisionalReliefChunks | covered)
                : (ushort)(_provisionalReliefChunks & ~covered);
            _version++;
            return true;
        }
    }

    public bool TryGetPixel(int x, int z, out Rgba32 color)
    {
        var pixelIndex = GetPixelIndex(x, z);
        lock (_sync)
        {
            return TryGetPixelCore(_explored, _colors, pixelIndex, out color);
        }
    }

    public bool TryGetTerrainPixel(int x, int z, out MapTerrainPixel pixel)
    {
        var pixelIndex = GetPixelIndex(x, z);
        lock (_sync)
        {
            if (!TryGetTerrainPixelCore(
                _explored,
                _colors,
                _heightShades,
                _seasons,
                _relief,
                pixelIndex,
                out pixel))
            {
                return false;
            }

            if ((_loadedChunks & (1 << GetChunkBit(x, z))) != 0)
            {
                pixel = pixel with { Season = MapSeasonCode.ToSample(MapSeasonCode.AsSeen(_seasons[pixelIndex])) };
            }

            return true;
        }
    }

    /// <summary>
    /// Marks the 16 x 16 chunk at local (<paramref name="x"/>, <paramref name="z"/>) as held loaded
    /// by the game, settled after its load-time freeze and snow (shown with its snow and ice as
    /// recorded), or as let go (shown as the season will have it when it loads again).
    /// </summary>
    /// <returns>Whether the map shows anything differently (the tile's version moved).</returns>
    public bool SetChunkLoaded(int x, int z, bool loaded)
    {
        var bit = (ushort)(1 << GetChunkBit(x, z));
        return loaded ? SetChunksLoaded(bit, 0) : SetChunksLoaded(0, bit);
    }

    /// <summary>
    /// Marks the chunks of <paramref name="loaded"/> held loaded and those of
    /// <paramref name="letGo"/> let go (bit = chunkZ * 4 + chunkX), all at once.
    /// </summary>
    /// <returns>Whether the map shows anything differently (the tile's version moved).</returns>
    internal bool SetChunksLoaded(ushort loaded, ushort letGo)
    {
        lock (_sync)
        {
            var loadedChunks = (ushort)((_loadedChunks | loaded) & ~letGo);
            var moved = (ushort)(loadedChunks ^ _loadedChunks);
            _loadedChunks = loadedChunks;
            if (moved == 0 || !ShowsSeasonsDifferently(moved))
            {
                return false;
            }

            _version++;
            return true;
        }
    }

    public bool IsChunkLoaded(int x, int z)
    {
        var bit = 1 << GetChunkBit(x, z);
        lock (_sync)
        {
            return (_loadedChunks & bit) != 0;
        }
    }

    internal ushort LoadedChunks
    {
        get
        {
            lock (_sync)
            {
                return _loadedChunks;
            }
        }
    }

    /// <summary>The loaded chunks of a tile read afresh from disk, as the store last knew them.</summary>
    internal void RestoreLoadedChunks(ushort loadedChunks)
    {
        lock (_sync)
        {
            _loadedChunks = loadedChunks;
        }
    }

    /// <summary>Whether any explored pixel of these chunks looks different seen than predicted.</summary>
    private bool ShowsSeasonsDifferently(ushort chunks)
    {
        for (var bit = 0; chunks != 0; bit++, chunks >>= 1)
        {
            if ((chunks & 1) == 0)
            {
                continue;
            }

            var originX = (bit % ChunksPerSide) * ChunkSize;
            var originZ = (bit / ChunksPerSide) * ChunkSize;
            for (var localZ = 0; localZ < ChunkSize; localZ++)
            {
                var rowStart = ((originZ + localZ) * Size) + originX;
                for (var localX = 0; localX < ChunkSize; localX++)
                {
                    var code = _seasons[rowStart + localX];
                    if (MapSeasonCode.AsSeen(code) != code
                        && (_explored[(rowStart + localX) >> 3] & (1 << ((rowStart + localX) & 7))) != 0)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>The tile's season codes as the map shows them: loaded chunks as recorded.</summary>
    private byte[] SeasonsAsShown()
    {
        var seasons = (byte[])_seasons.Clone();
        if (_loadedChunks == 0)
        {
            return seasons;
        }

        for (var index = 0; index < seasons.Length; index++)
        {
            if ((_loadedChunks & (1 << GetChunkBit(index % Size, index / Size))) != 0)
            {
                seasons[index] = MapSeasonCode.AsSeen(seasons[index]);
            }
        }

        return seasons;
    }

    /// <summary>
    /// False while the chunk containing local pixel (<paramref name="x"/>, <paramref name="z"/>)
    /// still shows the mirrored height shades of a pre-2.9.0 tile and should be recorded again.
    /// </summary>
    public bool IsChunkShadeCurrent(int x, int z)
    {
        var bit = 1 << GetChunkBit(x, z);
        lock (_sync)
        {
            return (_staleShadeChunks & bit) == 0;
        }
    }

    /// <summary>
    /// Writes the sun, sky and glow <see cref="ReliefBaker"/> worked out for the 16 x 16 chunk at
    /// local (<paramref name="x"/>, <paramref name="z"/>), to the pixels that have relief.
    /// </summary>
    /// <returns>Whether anything changed (the tile's version moved).</returns>
    public bool SetReliefLight(
        int x,
        int z,
        ReadOnlySpan<byte> sun,
        ReadOnlySpan<byte> sky,
        ReadOnlySpan<byte> glow,
        bool complete)
    {
        ValidateRegion(x, z, ChunkSize, ChunkSize);
        if (sun.Length != ChunkSize * ChunkSize || sky.Length != sun.Length || glow.Length != sun.Length)
        {
            throw new ArgumentException("Each value must be given for every pixel of the chunk.");
        }

        lock (_sync)
        {
            var changed = false;
            for (var localZ = 0; localZ < ChunkSize; localZ++)
            {
                for (var localX = 0; localX < ChunkSize; localX++)
                {
                    var offset = ((((z + localZ) * Size) + x + localX) * MapRelief.ByteCount);
                    if (_relief[offset] == 0)
                    {
                        continue;
                    }

                    var source = (localZ * ChunkSize) + localX;
                    changed |= _relief[offset + 1] != sun[source]
                        || _relief[offset + 2] != sky[source]
                        || _relief[offset + 4] != glow[source];
                    _relief[offset + 1] = sun[source];
                    _relief[offset + 2] = sky[source];
                    _relief[offset + 4] = glow[source];
                }
            }

            var bit = (ushort)(1 << GetChunkBit(x, z));
            var provisional = complete
                ? (ushort)(_provisionalReliefChunks & ~bit)
                : (ushort)(_provisionalReliefChunks | bit);
            changed |= provisional != _provisionalReliefChunks;
            _provisionalReliefChunks = provisional;
            if (changed)
            {
                _version++;
            }

            return changed;
        }
    }

    // ---- Snow seams (2026-12-09). Until 3.0.0 the slope shade of a chunk's edge pixels took the
    // neighbouring chunk's height with its snow layer on, its own columns without: every chunk edge
    // of a snowfield had a one-block step, a 16-block grid on the map. Recorded tiles keep the bad
    // shades; these work the edge shades out again from the heights the tiles hold (2.9.1+), where
    // snow lay. A stored Neutral shade is left alone: cross plants are recorded Neutral on purpose.

    /// <summary>Repairs the snow seams on chunk edges inside the tile (not along its own border).</summary>
    /// <returns>Whether anything changed (the tile's version moved).</returns>
    internal bool RepairSnowSeams()
    {
        lock (_sync)
        {
            var changed = false;
            for (var z = 1; z < Size - 1; z++)
            {
                var edgeRow = (z & (ChunkSize - 1)) is 0 or ChunkSize - 1;
                for (var x = 1; x < Size - 1; x++)
                {
                    if (edgeRow || (x & (ChunkSize - 1)) is 0 or ChunkSize - 1)
                    {
                        changed |= RepairSeamPixel(this, x, z, this, x - 1, z, this, x, z - 1, this, x + 1, z, this, x, z + 1);
                    }
                }
            }

            if (changed)
            {
                _version++;
            }

            return changed;
        }
    }

    /// <summary>
    /// Repairs the snow seams along the border two neighbouring tiles share: <paramref name="first"/>
    /// west of <paramref name="second"/> (<paramref name="alongX"/> false) or north of it (true).
    /// The border's two end pixels need a third tile and stay as they are.
    /// </summary>
    internal static bool RepairSnowSeams(MapTile first, MapTile second, bool alongX)
    {
        var (a, b) = (first.TileX, first.TileZ).CompareTo((second.TileX, second.TileZ)) < 0 ? (first, second) : (second, first);
        lock (a._sync)
        lock (b._sync)
        {
            var firstChanged = false;
            var secondChanged = false;
            for (var i = 1; i < Size - 1; i++)
            {
                if (alongX)
                {
                    // first's bottom row (z = 63) meets second's top row (z = 0).
                    firstChanged |= RepairSeamPixel(first, i, Size - 1, first, i - 1, Size - 1, first, i, Size - 2, first, i + 1, Size - 1, second, i, 0);
                    secondChanged |= RepairSeamPixel(second, i, 0, second, i - 1, 0, first, i, Size - 1, second, i + 1, 0, second, i, 1);
                }
                else
                {
                    // first's right column (x = 63) meets second's left column (x = 0).
                    firstChanged |= RepairSeamPixel(first, Size - 1, i, first, Size - 2, i, first, Size - 1, i - 1, second, 0, i, first, Size - 1, i + 1);
                    secondChanged |= RepairSeamPixel(second, 0, i, first, Size - 1, i, second, 0, i - 1, second, 1, i, second, 0, i + 1);
                }
            }

            if (firstChanged)
            {
                first._version++;
            }

            if (secondChanged)
            {
                second._version++;
            }

            return firstChanged || secondChanged;
        }
    }

    private static bool RepairSeamPixel(
        MapTile tile, int x, int z,
        MapTile westTile, int westX, int westZ,
        MapTile northTile, int northX, int northZ,
        MapTile eastTile, int eastX, int eastZ,
        MapTile southTile, int southX, int southZ)
    {
        var index = (z * Size) + x;
        var stored = tile._heightShades[index];
        if (stored is TerrainHeightShading.Unknown or TerrainHeightShading.Neutral
            || !tile.TryGetSeamHeight(index, out var center))
        {
            return false;
        }

        var snow = tile.HasSnowAt(index)
            || westTile.HasSnowAt((westZ * Size) + westX)
            || northTile.HasSnowAt((northZ * Size) + northX)
            || eastTile.HasSnowAt((eastZ * Size) + eastX)
            || southTile.HasSnowAt((southZ * Size) + southX);
        if (!snow)
        {
            return false;
        }

        // Every neighbour's height must be on the map: one not explored may have been loaded in the
        // game when the pixel was recorded, its height then read right, and can't be read again.
        if (!westTile.TryGetSeamHeight((westZ * Size) + westX, out var west)
            || !northTile.TryGetSeamHeight((northZ * Size) + northX, out var north)
            || !eastTile.TryGetSeamHeight((eastZ * Size) + eastX, out var east)
            || !southTile.TryGetSeamHeight((southZ * Size) + southX, out var south))
        {
            return false;
        }

        var shade = TerrainHeightShading.Calculate(west, north, east, south, center);
        if (shade == stored)
        {
            return false;
        }

        tile._heightShades[index] = shade;
        return true;
    }

    private bool TryGetSeamHeight(int index, out int height)
    {
        var encoded = _relief[index * MapRelief.ByteCount];
        height = encoded - 1;
        return encoded != 0 && (_explored[index >> 3] & (1 << (index & 7))) != 0;
    }

    private bool HasSnowAt(int index)
    {
        var code = _seasons[index];
        return MapSeasonCode.GetKind(code) == MapSeasonKind.Land
            && MapSeasonCode.WasObservedFrozen(code)
            && (_explored[index >> 3] & (1 << (index & 7))) != 0;
    }

    /// <summary>True while the chunk at local pixel (x, z) has relief not yet worked out from all the land around it.</summary>
    public bool IsChunkReliefProvisional(int x, int z)
    {
        var bit = 1 << GetChunkBit(x, z);
        lock (_sync)
        {
            return (_provisionalReliefChunks & bit) != 0;
        }
    }

    internal ushort ProvisionalReliefChunks
    {
        get
        {
            lock (_sync)
            {
                return _provisionalReliefChunks;
            }
        }
    }

    internal ushort StaleShadeChunks
    {
        get
        {
            lock (_sync)
            {
                return _staleShadeChunks;
            }
        }
    }

    internal static int GetChunkBit(int x, int z)
    {
        if ((uint)x >= Size)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        if ((uint)z >= Size)
        {
            throw new ArgumentOutOfRangeException(nameof(z));
        }

        return ((z / ChunkSize) * ChunksPerSide) + (x / ChunkSize);
    }

    private static int GetFullyCoveredChunkMask(int x, int z, int endX, int endZ)
    {
        var mask = 0;
        for (var chunkZ = 0; chunkZ < ChunksPerSide; chunkZ++)
        {
            for (var chunkX = 0; chunkX < ChunksPerSide; chunkX++)
            {
                var originX = chunkX * ChunkSize;
                var originZ = chunkZ * ChunkSize;
                if (originX >= x && originX + ChunkSize <= endX
                    && originZ >= z && originZ + ChunkSize <= endZ)
                {
                    mask |= 1 << ((chunkZ * ChunksPerSide) + chunkX);
                }
            }
        }

        return mask;
    }

    public bool IsRegionFullyExplored(int x, int z, int width, int height)
    {
        ValidateRegion(x, z, width, height);

        lock (_sync)
        {
            for (var localZ = 0; localZ < height; localZ++)
            {
                var rowStart = ((z + localZ) * Size) + x;
                for (var localX = 0; localX < width; localX++)
                {
                    if (!TryGetPixelCore(_explored, _colors, rowStart + localX, out _))
                        return false;
                }
            }

            return true;
        }
    }

    public bool IsRegionFullyHeightShaded(int x, int z, int width, int height)
    {
        ValidateRegion(x, z, width, height);

        lock (_sync)
        {
            for (var localZ = 0; localZ < height; localZ++)
            {
                var rowStart = ((z + localZ) * Size) + x;
                for (var localX = 0; localX < width; localX++)
                {
                    var pixelIndex = rowStart + localX;
                    if (!TryGetPixelCore(_explored, _colors, pixelIndex, out _)
                        || _heightShades[pixelIndex] == TerrainHeightShading.Unknown)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    /// <summary>True when every explored pixel of the region was recorded with relief (2.9.1+).</summary>
    public bool IsRegionFullyReliefTracked(int x, int z, int width, int height)
    {
        ValidateRegion(x, z, width, height);

        lock (_sync)
        {
            for (var localZ = 0; localZ < height; localZ++)
            {
                var rowStart = ((z + localZ) * Size) + x;
                for (var localX = 0; localX < width; localX++)
                {
                    var pixelIndex = rowStart + localX;
                    if (_relief[pixelIndex * MapRelief.ByteCount] == 0
                        && TryGetPixelCore(_explored, _colors, pixelIndex, out _))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    /// <summary>True when every explored pixel of the region was recorded with season data.</summary>
    public bool IsRegionFullySeasonTracked(int x, int z, int width, int height)
    {
        ValidateRegion(x, z, width, height);

        lock (_sync)
        {
            for (var localZ = 0; localZ < height; localZ++)
            {
                var rowStart = ((z + localZ) * Size) + x;
                for (var localX = 0; localX < width; localX++)
                {
                    if (_seasons[rowStart + localX] == 0
                        && TryGetPixelCore(_explored, _colors, rowStart + localX, out _))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    internal static void ValidateRegion(int x, int z, int width, int height)
    {
        if ((uint)x >= Size)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        if ((uint)z >= Size)
        {
            throw new ArgumentOutOfRangeException(nameof(z));
        }

        if (width <= 0 || width > Size - x)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0 || height > Size - z)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }
    }

    public VersionedMapTileSnapshot CreateVersionedSnapshot()
    {
        lock (_sync)
        {
            return new VersionedMapTileSnapshot(
                _version,
                new MapTileSnapshot(
                    TileX,
                    TileZ,
                    (byte[])_explored.Clone(),
                    (byte[])_colors.Clone(),
                    (byte[])_heightShades.Clone(),
                    SeasonsAsShown(),
                    (byte[])_relief.Clone()));
        }
    }

    internal void CopyExploredTo(Span<byte> destination)
    {
        lock (_sync)
        {
            _explored.CopyTo(destination);
        }
    }

    internal void CopyColorsTo(Span<byte> destination)
    {
        lock (_sync)
        {
            _colors.CopyTo(destination);
        }
    }

    internal void CopyHeightShadesTo(Span<byte> destination)
    {
        lock (_sync)
        {
            _heightShades.CopyTo(destination);
        }
    }

    internal void CopySeasonsTo(Span<byte> destination)
    {
        lock (_sync)
        {
            _seasons.CopyTo(destination);
        }
    }

    internal void CopyReliefTo(Span<byte> destination)
    {
        lock (_sync)
        {
            _relief.CopyTo(destination);
        }
    }

    internal MapTile CreateSnapshot()
    {
        lock (_sync)
        {
            return new MapTile(
                TileX,
                TileZ,
                (byte[])_explored.Clone(),
                (byte[])_colors.Clone(),
                (byte[])_heightShades.Clone(),
                (byte[])_seasons.Clone(),
                _staleShadeChunks,
                (byte[])_relief.Clone(),
                _provisionalReliefChunks);
        }
    }

    internal static bool TryGetPixelCore(
        byte[] explored,
        byte[] colors,
        int pixelIndex,
        out Rgba32 color)
    {
        if ((explored[pixelIndex >> 3] & (1 << (pixelIndex & 7))) == 0)
        {
            color = default;
            return false;
        }

        var colorIndex = pixelIndex * 4;
        if (colors[colorIndex + 3] == 0)
        {
            color = default;
            return false;
        }

        color = new Rgba32(
            colors[colorIndex],
            colors[colorIndex + 1],
            colors[colorIndex + 2],
            colors[colorIndex + 3]);
        return true;
    }

    internal static bool TryGetTerrainPixelCore(
        byte[] explored,
        byte[] colors,
        byte[] heightShades,
        byte[] seasons,
        byte[] relief,
        int pixelIndex,
        out MapTerrainPixel pixel)
    {
        if (!TryGetPixelCore(explored, colors, pixelIndex, out var color))
        {
            pixel = default;
            return false;
        }

        pixel = new MapTerrainPixel(
            color,
            heightShades[pixelIndex],
            MapSeasonCode.ToSample(seasons[pixelIndex]),
            MapRelief.Read(relief.AsSpan(pixelIndex * MapRelief.ByteCount, MapRelief.ByteCount)));
        return true;
    }

    private void SetPixelCore(int pixelIndex, Rgba32 color)
    {
        var exploredMask = (byte)(1 << (pixelIndex & 7));
        if (color.A == 0)
        {
            _explored[pixelIndex >> 3] &= (byte)~exploredMask;
        }
        else
        {
            _explored[pixelIndex >> 3] |= exploredMask;
        }

        var colorIndex = pixelIndex * 4;
        _colors[colorIndex] = color.R;
        _colors[colorIndex + 1] = color.G;
        _colors[colorIndex + 2] = color.B;
        _colors[colorIndex + 3] = color.A;
    }

    private static int GetPixelIndex(int x, int z)
    {
        if ((uint)x >= Size)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        if ((uint)z >= Size)
        {
            throw new ArgumentOutOfRangeException(nameof(z));
        }

        return (z * Size) + x;
    }
}

public sealed class MapTileSnapshot
{
    private readonly byte[] _explored;
    private readonly byte[] _colors;
    private readonly byte[] _heightShades;
    private readonly byte[] _seasons;
    private readonly byte[] _relief;
    private readonly Lazy<RegionSums> _regionSums;

    // The live sun's light over the stored relief (docs/plans/2026-12-07-live-sun-plan.md): per
    // pixel share of sun and slope shade worked out for the sun of the moment (a shade of 0 keeps
    // the recorded values), or, where none is worked out yet, how much of the recorded light and
    // shade shows (1 shows it all).
    private readonly byte[]? _lightSun;
    private readonly byte[]? _lightShade;
    private readonly float _contrast = 1f;

    // The stored snapshot a lit one was made from: its region sums are shared but for the two
    // that the light changes, so a new sun step costs two integrals a tile rather than fourteen.
    private readonly MapTileSnapshot? _base;

    internal MapTileSnapshot(
        int tileX,
        int tileZ,
        byte[] explored,
        byte[] colors,
        byte[] heightShades)
        : this(tileX, tileZ, explored, colors, heightShades, new byte[MapTile.SeasonByteCount])
    {
    }

    internal MapTileSnapshot(
        int tileX,
        int tileZ,
        byte[] explored,
        byte[] colors,
        byte[] heightShades,
        byte[] seasons)
        : this(tileX, tileZ, explored, colors, heightShades, seasons, new byte[MapTile.ReliefByteCount])
    {
    }

    internal MapTileSnapshot(
        int tileX,
        int tileZ,
        byte[] explored,
        byte[] colors,
        byte[] heightShades,
        byte[] seasons,
        byte[] relief)
    {
        TileX = tileX;
        TileZ = tileZ;
        _explored = explored;
        _colors = colors;
        _heightShades = heightShades;
        _seasons = seasons;
        _relief = relief;
        _regionSums = new Lazy<RegionSums>(CreateRegionSums, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private MapTileSnapshot(MapTileSnapshot source, byte[]? lightSun, byte[]? lightShade, float contrast)
        : this(source.TileX, source.TileZ, source._explored, source._colors, source._heightShades, source._seasons, source._relief)
    {
        _lightSun = lightSun;
        _lightShade = lightShade;
        _contrast = contrast;
        _base = source._base ?? source;
    }

    /// <summary>This snapshot lit by a worked-out sun: <paramref name="shade"/> 0 keeps a pixel's recorded light.</summary>
    internal MapTileSnapshot WithLight(byte[] sun, byte[] shade)
    {
        if (sun.Length != MapTile.Size * MapTile.Size || shade.Length != sun.Length)
        {
            throw new ArgumentException("A light layer covers the whole tile.", nameof(sun));
        }

        return new MapTileSnapshot(this, sun, shade, 1f);
    }

    /// <summary>This snapshot with its recorded light and shade shown at <paramref name="contrast"/> (0 flat, 1 as recorded).</summary>
    internal MapTileSnapshot WithContrast(float contrast) =>
        new(this, null, null, Math.Clamp(contrast, 0f, 1f));

    /// <summary>The recorded surface height of an explored pixel with relief.</summary>
    internal bool TryGetSurfaceHeight(int x, int z, out int height)
    {
        var index = (z * MapTile.Size) + x;
        var encoded = _relief[index * MapRelief.ByteCount];
        if (encoded == 0 || (_explored[index >> 3] & (1 << (index & 7))) == 0)
        {
            height = 0;
            return false;
        }

        height = encoded - 1;
        return true;
    }

    /// <summary>The slope shade a pixel is drawn with: the live sun's where worked out.</summary>
    private byte ShadeAt(int index)
    {
        var stored = _heightShades[index];
        if (_lightShade is not null)
        {
            var live = _lightShade[index];
            return live != 0 && stored != 0 ? live : stored;
        }

        return _contrast < 1f && stored != 0 ? ContrastShade(stored, _contrast) : stored;
    }

    /// <summary>The share of sun a pixel is drawn with.</summary>
    private byte SunAt(int index)
    {
        var stored = _relief[(index * MapRelief.ByteCount) + 1];
        if (_lightShade is not null)
        {
            return _lightShade[index] != 0 ? _lightSun![index] : stored;
        }

        return _contrast < 1f ? ContrastSun(stored, _contrast) : stored;
    }

    internal static byte ContrastShade(byte encoded, float contrast) =>
        TerrainHeightShading.Encode(1f + ((TerrainHeightShading.Decode(encoded) - 1f) * contrast));

    internal static byte ContrastSun(byte sun, float contrast) =>
        (byte)Math.Clamp((int)MathF.Round(255f - ((255 - sun) * contrast)), 0, 255);

    internal bool IsLit => _lightShade is not null || _contrast < 1f;

    public int TileX { get; }

    public int TileZ { get; }

    public bool TryGetPixel(int x, int z, out Rgba32 color)
    {
        if ((uint)x >= MapTile.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        if ((uint)z >= MapTile.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(z));
        }

        return MapTile.TryGetPixelCore(_explored, _colors, (z * MapTile.Size) + x, out color);
    }

    public bool TryGetTerrainPixel(int x, int z, out MapTerrainPixel pixel)
    {
        if ((uint)x >= MapTile.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        if ((uint)z >= MapTile.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(z));
        }

        var index = (z * MapTile.Size) + x;
        if (!MapTile.TryGetTerrainPixelCore(
            _explored,
            _colors,
            _heightShades,
            _seasons,
            _relief,
            index,
            out pixel))
        {
            return false;
        }

        if (IsLit)
        {
            pixel = pixel with { HeightShade = ShadeAt(index), Relief = pixel.Relief with { Sun = SunAt(index) } };
        }

        return true;
    }

    public bool TryGetExploredRegion(int x, int z, int width, int height, out Rgba32 color)
    {
        var found = TryGetExploredTerrainRegion(x, z, width, height, out var pixel);
        color = pixel.Color;
        return found;
    }

    public bool TryGetExploredTerrainRegion(
        int x,
        int z,
        int width,
        int height,
        out MapTerrainPixel pixel)
    {
        if ((uint)x >= MapTile.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        if ((uint)z >= MapTile.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(z));
        }

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        var endX = checked(x + width);
        var endZ = checked(z + height);
        if (endX > MapTile.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (endZ > MapTile.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        if (width == 1 && height == 1)
        {
            return TryGetTerrainPixel(x, z, out pixel);
        }

        var sums = _regionSums.Value;
        var exploredCount = RegionSum(sums.Explored, x, z, endX, endZ);
        if (exploredCount == 0)
        {
            pixel = default;
            return false;
        }

        var shadeCount = RegionSum(sums.HeightShadeCount, x, z, endX, endZ);
        pixel = new MapTerrainPixel(
            new Rgba32(
                Average(RegionSum(sums.Red, x, z, endX, endZ), exploredCount),
                Average(RegionSum(sums.Green, x, z, endX, endZ), exploredCount),
                Average(RegionSum(sums.Blue, x, z, endX, endZ), exploredCount),
                Average(RegionSum(sums.Alpha, x, z, endX, endZ), exploredCount)),
            shadeCount == 0
                ? (byte)0
                : Average(RegionSum(sums.HeightShade, x, z, endX, endZ), shadeCount),
            sums.HasSeasons ? AverageSeason(sums, x, z, endX, endZ, exploredCount) : default,
            sums.HasRelief ? AverageRelief(sums, x, z, endX, endZ) : default);
        return true;
    }

    /// <summary>
    /// Region average of the relief (heights, light, water), over the pixels that have it. The
    /// block is the one at the region's middle, for the side colour of the oblique view.
    /// </summary>
    private MapRelief AverageRelief(RegionSums sums, int x, int z, int endX, int endZ)
    {
        var count = RegionSum(sums.ReliefCount!, x, z, endX, endZ);
        if (count == 0)
        {
            return default;
        }

        var middle = ((((z + endZ) / 2) * MapTile.Size) + ((x + endX) / 2)) * MapRelief.ByteCount;
        var content = (ushort)(_relief[middle + 5] | (_relief[middle + 6] << 8));
        return new MapRelief(
            Average(RegionSum(sums.ReliefHeight!, x, z, endX, endZ), count),
            Average(RegionSum(sums.ReliefSun!, x, z, endX, endZ), count),
            Average(RegionSum(sums.ReliefSky!, x, z, endX, endZ), count),
            Average(RegionSum(sums.ReliefWater!, x, z, endX, endZ), count),
            Average(RegionSum(sums.ReliefGlow!, x, z, endX, endZ), count),
            content);
    }

    private RegionSums CreateRegionSums()
    {
        if (_base is not null)
        {
            var stored = _base._regionSums.Value;
            var shade = new int[stored.HeightShade.Length];
            var sun = stored.HasRelief ? new int[stored.HeightShade.Length] : null;
            for (var z = 0; z < MapTile.Size; z++)
            {
                for (var x = 0; x < MapTile.Size; x++)
                {
                    var index = (z * MapTile.Size) + x;
                    var explored = MapTile.TryGetPixelCore(_explored, _colors, index, out _);
                    SetIntegralValue(shade, x, z, explored ? ShadeAt(index) : 0);
                    if (sun is not null)
                    {
                        var known = explored && _relief[index * MapRelief.ByteCount] != 0;
                        SetIntegralValue(sun, x, z, known ? SunAt(index) : 0);
                    }
                }
            }

            return stored.WithLight(shade, sun);
        }

        var sums = new RegionSums();
        for (var z = 0; z < MapTile.Size; z++)
        {
            for (var x = 0; x < MapTile.Size; x++)
            {
                var explored = MapTile.TryGetPixelCore(
                    _explored,
                    _colors,
                    (z * MapTile.Size) + x,
                    out var color);
                SetIntegralValue(sums.Explored, x, z, explored ? 1 : 0);
                SetIntegralValue(sums.Red, x, z, explored ? color.R : 0);
                SetIntegralValue(sums.Green, x, z, explored ? color.G : 0);
                SetIntegralValue(sums.Blue, x, z, explored ? color.B : 0);
                SetIntegralValue(sums.Alpha, x, z, explored ? color.A : 0);
                var heightShade = explored ? ShadeAt((z * MapTile.Size) + x) : (byte)0;
                SetIntegralValue(sums.HeightShade, x, z, heightShade);
                SetIntegralValue(sums.HeightShadeCount, x, z, heightShade == 0 ? 0 : 1);
            }
        }

        if (HasAnyRelief())
        {
            sums.AllocateRelief();
            for (var z = 0; z < MapTile.Size; z++)
            {
                for (var x = 0; x < MapTile.Size; x++)
                {
                    var index = (z * MapTile.Size) + x;
                    var offset = index * MapRelief.ByteCount;
                    var known = _relief[offset] != 0 && MapTile.TryGetPixelCore(_explored, _colors, index, out _);
                    SetIntegralValue(sums.ReliefCount!, x, z, known ? 1 : 0);
                    SetIntegralValue(sums.ReliefHeight!, x, z, known ? _relief[offset] : 0);
                    SetIntegralValue(sums.ReliefSun!, x, z, known ? SunAt(index) : 0);
                    SetIntegralValue(sums.ReliefSky!, x, z, known ? _relief[offset + 2] : 0);
                    SetIntegralValue(sums.ReliefWater!, x, z, known ? _relief[offset + 3] : 0);
                    SetIntegralValue(sums.ReliefGlow!, x, z, known ? _relief[offset + 4] : 0);
                }
            }
        }

        if (HasAnySeason())
        {
            sums.AllocateSeasons();
            for (var z = 0; z < MapTile.Size; z++)
            {
                for (var x = 0; x < MapTile.Size; x++)
                {
                    var index = (z * MapTile.Size) + x;
                    var code = MapTile.TryGetPixelCore(_explored, _colors, index, out _)
                        ? _seasons[index]
                        : (byte)0;
                    var kind = MapSeasonCode.GetKind(code);
                    var frozen = MapSeasonCode.WasObservedFrozen(code) ? 1 : 0;
                    var limit = kind == MapSeasonKind.None
                        ? 0
                        : MapSeasonCode.GetLimit(code) - MapSeasonCode.MinimumLimit;
                    var isLand = kind == MapSeasonKind.Land;
                    var isWater = kind == MapSeasonKind.Water;

                    // Counts never exceed 4096 per tile, so a count and its frozen sub-count share
                    // one integral (low and high 16 bits) without carrying into each other.
                    SetIntegralValue(sums.Land!, x, z, isLand ? 1 | (frozen << 16) : 0);
                    SetIntegralValue(sums.Water!, x, z, isWater ? 1 | (frozen << 16) : 0);
                    SetIntegralValue(sums.LandLimit!, x, z, isLand ? limit : 0);
                    SetIntegralValue(sums.WaterLimit!, x, z, isWater ? limit : 0);
                }
            }
        }

        return sums;
    }

    private bool HasAnyRelief()
    {
        for (var offset = 0; offset < _relief.Length; offset += MapRelief.ByteCount)
        {
            if (_relief[offset] != 0)
            {
                return true;
            }
        }

        return false;
    }

    private bool HasAnySeason()
    {
        foreach (var code in _seasons)
        {
            if (code != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Region average of the season data. Each kind freezes as a whole at its mean limit, so when
    /// zoomed out a texel's snow line moves in steps of whole texels rather than blending.
    /// </summary>
    private static MapSeasonSample AverageSeason(
        RegionSums sums,
        int x,
        int z,
        int endX,
        int endZ,
        int exploredCount)
    {
        var landPacked = RegionSum(sums.Land!, x, z, endX, endZ);
        var waterPacked = RegionSum(sums.Water!, x, z, endX, endZ);
        var land = landPacked & 0xFFFF;
        var water = waterPacked & 0xFFFF;
        if (land == 0 && water == 0)
        {
            return default;
        }

        return new MapSeasonSample(
            Share(land, exploredCount),
            Share(landPacked >> 16, exploredCount),
            Share(water, exploredCount),
            Share(waterPacked >> 16, exploredCount),
            land == 0 ? (sbyte)0 : MeanLimit(RegionSum(sums.LandLimit!, x, z, endX, endZ), land),
            water == 0 ? (sbyte)0 : MeanLimit(RegionSum(sums.WaterLimit!, x, z, endX, endZ), water));
    }

    private static byte Share(int count, int total) =>
        (byte)(((count * byte.MaxValue) + (total / 2)) / total);

    private static sbyte MeanLimit(int offsetSum, int count) =>
        (sbyte)(Math.Round(offsetSum / (double)count, MidpointRounding.AwayFromZero)
            + MapSeasonCode.MinimumLimit);

    private static void SetIntegralValue(int[] integral, int x, int z, int value)
    {
        var stride = MapTile.Size + 1;
        var index = ((z + 1) * stride) + x + 1;
        integral[index] = value
            + integral[index - 1]
            + integral[index - stride]
            - integral[index - stride - 1];
    }

    private static int RegionSum(int[] integral, int startX, int startZ, int endX, int endZ)
    {
        var stride = MapTile.Size + 1;
        return integral[(endZ * stride) + endX]
            - integral[(startZ * stride) + endX]
            - integral[(endZ * stride) + startX]
            + integral[(startZ * stride) + startX];
    }

    private static byte Average(int sum, int count) => checked((byte)((sum + (count / 2)) / count));

    private sealed class RegionSums
    {
        private const int ElementCount = (MapTile.Size + 1) * (MapTile.Size + 1);

        public int[] Explored { get; } = new int[ElementCount];
        public int[] Red { get; } = new int[ElementCount];
        public int[] Green { get; } = new int[ElementCount];
        public int[] Blue { get; } = new int[ElementCount];
        public int[] Alpha { get; } = new int[ElementCount];
        public int[] HeightShade { get; private set; } = new int[ElementCount];
        public int[] HeightShadeCount { get; } = new int[ElementCount];
        // Season integrals exist only for tiles that carry season data (recorded since seasons
        // were tracked); Land/Water hold count | frozenCount << 16, limits are offset to >= 0.
        public int[]? Land { get; private set; }
        public int[]? Water { get; private set; }
        public int[]? LandLimit { get; private set; }
        public int[]? WaterLimit { get; private set; }

        public bool HasSeasons => Land is not null;

        // Relief integrals exist only for tiles recorded since 2.9.1.
        public int[]? ReliefCount { get; private set; }
        public int[]? ReliefHeight { get; private set; }
        public int[]? ReliefSun { get; private set; }

        /// <summary>These sums with the slope shade and share of sun of a lit snapshot; the rest shared.</summary>
        public RegionSums WithLight(int[] heightShade, int[]? reliefSun)
        {
            var lit = (RegionSums)MemberwiseClone();
            lit.HeightShade = heightShade;
            if (lit.HasRelief)
            {
                lit.ReliefSun = reliefSun;
            }

            return lit;
        }
        public int[]? ReliefSky { get; private set; }
        public int[]? ReliefWater { get; private set; }
        public int[]? ReliefGlow { get; private set; }

        public bool HasRelief => ReliefCount is not null;

        public void AllocateRelief()
        {
            ReliefCount = new int[ElementCount];
            ReliefHeight = new int[ElementCount];
            ReliefSun = new int[ElementCount];
            ReliefSky = new int[ElementCount];
            ReliefWater = new int[ElementCount];
            ReliefGlow = new int[ElementCount];
        }

        public void AllocateSeasons()
        {
            Land = new int[ElementCount];
            Water = new int[ElementCount];
            LandLimit = new int[ElementCount];
            WaterLimit = new int[ElementCount];
        }
    }
}

public readonly record struct VersionedMapTileSnapshot(long Version, MapTileSnapshot Snapshot);

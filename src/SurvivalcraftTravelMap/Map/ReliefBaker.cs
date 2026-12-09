using SurvivalcraftTravelMap.Persistence;

namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// Works out each recorded chunk's sun, sky and glow from the heights the map has stored around it
/// (<see cref="ReliefCalculator"/>), on a worker thread.
/// <para>
/// Working them out from the live terrain when a chunk is recorded made the result depend on which
/// neighbouring chunks happened to be loaded at that moment: forests came out as a patchwork of
/// chunk-sized squares, and the chunks at the edge of the loaded area never saw the terrain their
/// shadows fall from (the sun's rays reach three chunks). From the stored map the answer depends
/// only on what has been explored, and a chunk is simply worked out again when more of the land
/// around it is (see <see cref="MarkRecorded"/>).
/// </para>
/// </summary>
public sealed class ReliefBaker(ExplorationTileStore store, Func<int, int> emittedLight)
{
    private readonly ExplorationTileStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly Func<int, int> _emittedLight = emittedLight ?? throw new ArgumentNullException(nameof(emittedLight));
    private readonly ReliefCalculator _calculator = new();
    private readonly object _sync = new();
    private readonly LinkedList<TerrainChunkCoordinate> _queue = new();
    private readonly HashSet<TerrainChunkCoordinate> _queued = [];
    private readonly HashSet<TerrainChunkCoordinate> _resumed = [];

    public int PendingCount
    {
        get
        {
            lock (_sync)
            {
                return _queue.Count;
            }
        }
    }

    /// <summary>
    /// A chunk was recorded: it and every chunk whose rays reach into it are worked out (again).
    /// The sun stands toward +X / +Z, so shadows reach into a chunk from up to three chunks on that
    /// side; sky and glow reach one chunk every way.
    /// </summary>
    public void MarkRecorded(TerrainChunkCoordinate chunk)
    {
        lock (_sync)
        {
            Enqueue(chunk, front: true);
            for (var dz = -ReliefCalculator.ChunksAfter; dz <= ReliefCalculator.ChunksBefore; dz++)
            {
                for (var dx = -ReliefCalculator.ChunksAfter; dx <= ReliefCalculator.ChunksBefore; dx++)
                {
                    if (dx != 0 || dz != 0)
                    {
                        Enqueue(new TerrainChunkCoordinate(chunk.X + dx, chunk.Z + dz), front: false);
                    }
                }
            }
        }
    }

    /// <summary>
    /// A chunk in view whose relief a previous session left unfinished: worked out once more this
    /// session (then only when something around it is recorded).
    /// </summary>
    public void Resume(TerrainChunkCoordinate chunk)
    {
        lock (_sync)
        {
            if (_resumed.Add(chunk))
            {
                Enqueue(chunk, front: false);
            }
        }
    }

    /// <summary>Works out up to <paramref name="maximumChunks"/> queued chunks. Not reentrant: one caller at a time.</summary>
    public int BakePending(int maximumChunks)
    {
        var baked = 0;
        while (baked < maximumChunks && TryDequeue(out var chunk))
        {
            if (!Bake(chunk))
            {
                // The store refused the write (it is saving); try again on a later round.
                lock (_sync)
                {
                    Enqueue(chunk, front: false);
                }

                break;
            }

            baked++;
        }

        return baked;
    }

    /// <summary>Works out one chunk now; false when the store could not take the result.</summary>
    public bool Bake(TerrainChunkCoordinate chunk)
    {
        var coordinate = TileCoordinate.FromWorld(chunk.OriginX, chunk.OriginZ);
        if (!_store.ContainsKnownTile(coordinate.TileX, coordinate.TileZ))
        {
            return true;
        }

        var tiles = new Dictionary<(int X, int Z), MapTile?>();
        var originX = chunk.OriginX - ReliefCalculator.Before;
        var originZ = chunk.OriginZ - ReliefCalculator.Before;
        for (var gz = 0; gz < ReliefCalculator.GridSize; gz++)
        {
            for (var gx = 0; gx < ReliefCalculator.GridSize; gx++)
            {
                if (TryReadColumn(tiles, originX + gx, originZ + gz, out var height, out var light))
                {
                    _calculator.SetColumn(gx, gz, height, light);
                }
                else
                {
                    _calculator.SetColumn(gx, gz, ReliefCalculator.Unknown, 0);
                }
            }
        }

        Span<byte> sun = stackalloc byte[TerrainChunkCoordinate.PixelCount];
        Span<byte> sky = stackalloc byte[TerrainChunkCoordinate.PixelCount];
        Span<byte> glow = stackalloc byte[TerrainChunkCoordinate.PixelCount];
        _calculator.Compute(sun, sky, glow);

        if (_store.TryAcquireMutation(coordinate.TileX, coordinate.TileZ, out var lease)
            != TileMutationAdmission.Acquired)
        {
            return false;
        }

        using (lease!)
        {
            // Worked out the same as before (most neighbours of a chunk recorded again): the map
            // need not be drawn again, nor the tile saved.
            lease!.Unchanged = !lease.Tile.SetReliefLight(coordinate.LocalX, coordinate.LocalZ, sun, sky, glow, _calculator.Complete);
        }

        return true;
    }

    private bool TryReadColumn(
        Dictionary<(int X, int Z), MapTile?> tiles,
        int x,
        int z,
        out int height,
        out int light)
    {
        height = 0;
        light = 0;
        var coordinate = TileCoordinate.FromWorld(x, z);
        var key = (coordinate.TileX, coordinate.TileZ);
        if (!tiles.TryGetValue(key, out var tile))
        {
            tile = _store.ContainsKnownTile(coordinate.TileX, coordinate.TileZ)
                ? _store.GetOrLoad(coordinate.TileX, coordinate.TileZ)
                : null;
            tiles[key] = tile;
        }

        if (tile is null
            || !tile.TryGetTerrainPixel(coordinate.LocalX, coordinate.LocalZ, out var pixel)
            || !pixel.Relief.IsKnown)
        {
            return false;
        }

        height = pixel.Relief.Height;
        light = pixel.Relief.WaterDepth > 0 ? 0 : _emittedLight(pixel.Relief.Content);
        return true;
    }

    private void Enqueue(TerrainChunkCoordinate chunk, bool front)
    {
        if (!_queued.Add(chunk))
        {
            return;
        }

        if (front)
        {
            _queue.AddFirst(chunk);
        }
        else
        {
            _queue.AddLast(chunk);
        }
    }

    private bool TryDequeue(out TerrainChunkCoordinate chunk)
    {
        lock (_sync)
        {
            if (_queue.First is not { } first)
            {
                chunk = default;
                return false;
            }

            _queue.RemoveFirst();
            _queued.Remove(first.Value);
            chunk = first.Value;
            return true;
        }
    }
}

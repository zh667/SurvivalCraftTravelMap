using SurvivalcraftTravelMap.Map;

namespace SurvivalcraftTravelMap.Persistence;

public sealed class ExplorationTileStore
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly string _directory;
    private readonly Dictionary<TileKey, CacheEntry> _cache = [];
    private readonly LinkedList<TileKey> _lru = [];
    private readonly HashSet<TileKey> _knownTiles = [];

    // Known tiles are also bucketed into coarse super-cells (SuperCellSize x SuperCellSize tiles)
    // so a viewport query only visits tiles near the view. The always-on minimap draws every frame
    // and used to scan the entire _knownTiles set each time; that set only grows (one entry per
    // 64x64 explored area, reloaded on open), so the scan degraded over long/cave sessions.
    private const int KnownTileSuperCellSize = 16;
    private readonly Dictionary<SuperCellKey, HashSet<TileKey>> _knownTileGrid = [];
    private readonly Dictionary<TileKey, long> _tileMutationVersions = [];

    // MapTile.LoadedChunks of every tile with any, so a tile dropped from the cache and read again
    // still shows its loaded chunks as recorded. Never saved.
    private readonly Dictionary<TileKey, ushort> _loadedChunks = [];
    private readonly Func<string, MapTile, CancellationToken, Task> _writeTile;
    private readonly bool _mirrorLegacyHeightShades;
    private long _tileMaterializations;
    private long _fileProbeCount;
    private long _diskReadAttempts;
    private long _mutationVersion;
    private bool _isUnderPressure;
    private int _lastFlushTileCount;
    private long _lastFlushMilliseconds;

    /// <param name="mirrorLegacyHeightShades">
    /// True for the surface map, whose pre-2.9.0 tiles were lit from the other side (see
    /// <see cref="TileCodec.Read"/>); cave layers pass false.
    /// </param>
    public ExplorationTileStore(
        string directory,
        int capacity = 128,
        TimeSpan? flushInterval = null,
        bool mirrorLegacyHeightShades = true)
        : this(directory, capacity, flushInterval, WriteTileAsync, mirrorLegacyHeightShades)
    {
    }

    internal ExplorationTileStore(
        string directory,
        int capacity,
        TimeSpan? flushInterval,
        Func<string, MapTile, CancellationToken, Task> writeTile,
        bool mirrorLegacyHeightShades = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        var actualFlushInterval = flushInterval ?? TimeSpan.FromSeconds(5);
        if (actualFlushInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(flushInterval));
        }

        _directory = Path.GetFullPath(directory);
        _writeTile = writeTile ?? throw new ArgumentNullException(nameof(writeTile));
        _mirrorLegacyHeightShades = mirrorLegacyHeightShades;
        Directory.CreateDirectory(_directory);
        LoadKnownTileCatalog();
        Capacity = capacity;
        FlushInterval = actualFlushInterval;
    }

    public int Capacity { get; }

    public TimeSpan FlushInterval { get; }

    public bool IsUnderPressure
    {
        get
        {
            lock (_sync)
            {
                return _isUnderPressure;
            }
        }
    }

    public ExplorationTileStoreDiagnostics Diagnostics
    {
        get
        {
            lock (_sync)
            {
                return new ExplorationTileStoreDiagnostics(
                    _knownTiles.Count,
                    _cache.Count,
                    _tileMaterializations,
                    _fileProbeCount,
                    _diskReadAttempts,
                    _cache.Values.Count(entry => entry.IsDirty),
                    _lastFlushTileCount,
                    _lastFlushMilliseconds);
            }
        }
    }

    internal long MutationVersion
    {
        get
        {
            lock (_sync)
            {
                return _mutationVersion;
            }
        }
    }

    internal long GetTileMutationVersion(int tileX, int tileZ)
    {
        lock (_sync)
        {
            return _tileMutationVersions.GetValueOrDefault(new TileKey(tileX, tileZ));
        }
    }

    public IReadOnlyList<MapTileCoordinate> GetKnownTiles(MapTileRegion region)
    {
        lock (_sync)
        {
            return EnumerateKnownTilesInRegion(region)
                .OrderBy(key => key.Z)
                .ThenBy(key => key.X)
                .Select(key => new MapTileCoordinate(key.X, key.Z))
                .ToArray();
        }
    }

    public MapTileCatalog GetKnownTileCatalog(MapTileRegion region, int maximumCount)
    {
        if (maximumCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumCount));
        }

        lock (_sync)
        {
            var candidates = new List<TileKey>();
            foreach (var key in EnumerateKnownTilesInRegion(region))
            {
                if (candidates.Count == maximumCount)
                {
                    return new MapTileCatalog(SortRegionTiles(candidates), IsTruncated: true);
                }

                candidates.Add(key);
            }

            return new MapTileCatalog(SortRegionTiles(candidates), IsTruncated: false);
        }
    }

    private static MapTileCoordinate[] SortRegionTiles(List<TileKey> tiles) =>
        tiles
            .OrderBy(candidate => candidate.Z)
            .ThenBy(candidate => candidate.X)
            .Select(candidate => new MapTileCoordinate(candidate.X, candidate.Z))
            .ToArray();

    // Visits only the tiles in super-cells overlapping the region, so the cost scales with the
    // viewport size rather than with the total number of tiles ever explored. Falls back to
    // walking existing buckets when the region spans more super-cells than exist (e.g. the large
    // map zoomed far out over a sparse world), which is never worse than the old full scan.
    // Callers fully enumerate this within the _sync lock.
    private IEnumerable<TileKey> EnumerateKnownTilesInRegion(MapTileRegion region)
    {
        if (_knownTileGrid.Count == 0)
        {
            yield break;
        }

        var superMinX = FloorDivide(region.MinimumX, KnownTileSuperCellSize);
        var superMaxX = FloorDivide(region.MaximumX, KnownTileSuperCellSize);
        var superMinZ = FloorDivide(region.MinimumZ, KnownTileSuperCellSize);
        var superMaxZ = FloorDivide(region.MaximumZ, KnownTileSuperCellSize);
        var superSpanX = (long)superMaxX - superMinX + 1L;
        var superSpanZ = (long)superMaxZ - superMinZ + 1L;
        if (superSpanX * superSpanZ > _knownTileGrid.Count)
        {
            foreach (var bucket in _knownTileGrid.Values)
            {
                foreach (var key in bucket)
                {
                    if (region.Contains(key.X, key.Z))
                    {
                        yield return key;
                    }
                }
            }

            yield break;
        }

        for (var superZ = superMinZ; superZ <= superMaxZ; superZ++)
        {
            for (var superX = superMinX; superX <= superMaxX; superX++)
            {
                if (!_knownTileGrid.TryGetValue(new SuperCellKey(superX, superZ), out var bucket))
                {
                    continue;
                }

                foreach (var key in bucket)
                {
                    if (region.Contains(key.X, key.Z))
                    {
                        yield return key;
                    }
                }
            }
        }
    }

    private void AddKnownTile(TileKey key)
    {
        if (!_knownTiles.Add(key))
        {
            return;
        }

        var cell = ToSuperCell(key);
        if (!_knownTileGrid.TryGetValue(cell, out var bucket))
        {
            bucket = [];
            _knownTileGrid.Add(cell, bucket);
        }

        bucket.Add(key);
    }

    private void RemoveKnownTile(TileKey key)
    {
        if (!_knownTiles.Remove(key))
        {
            return;
        }

        var cell = ToSuperCell(key);
        if (_knownTileGrid.TryGetValue(cell, out var bucket)
            && bucket.Remove(key)
            && bucket.Count == 0)
        {
            _knownTileGrid.Remove(cell);
        }
    }

    private static SuperCellKey ToSuperCell(TileKey key) => new(
        FloorDivide(key.X, KnownTileSuperCellSize),
        FloorDivide(key.Z, KnownTileSuperCellSize));

    private static int FloorDivide(int value, int divisor)
    {
        var quotient = value / divisor;
        return value < 0 && value % divisor != 0 ? quotient - 1 : quotient;
    }

    public bool ContainsKnownTile(int tileX, int tileZ)
    {
        lock (_sync)
        {
            return _knownTiles.Contains(new TileKey(tileX, tileZ));
        }
    }

    public bool IsRegionFullyExplored(
        int tileX,
        int tileZ,
        int x,
        int z,
        int width,
        int height)
    {
        MapTile.ValidateRegion(x, z, width, height);
        var key = new TileKey(tileX, tileZ);
        MapTile tile;
        lock (_sync)
        {
            if (!_knownTiles.Contains(key))
            {
                return false;
            }

            if (_cache.TryGetValue(key, out var cached))
            {
                Touch(cached);
                tile = cached.Tile;
            }
            else
            {
                if (!MakeRoomForNewEntry())
                {
                    return false;
                }

                tile = Load(key);
                var node = _lru.AddFirst(key);
                _cache.Add(key, new CacheEntry(tile, node));
                TrimCleanEntries();
            }
        }

        return tile.IsRegionFullyExplored(x, z, width, height);
    }

    public bool IsRegionFullyHeightShaded(
        int tileX,
        int tileZ,
        int x,
        int z,
        int width,
        int height)
    {
        MapTile.ValidateRegion(x, z, width, height);
        var key = new TileKey(tileX, tileZ);
        MapTile tile;
        lock (_sync)
        {
            if (!_knownTiles.Contains(key))
            {
                return false;
            }

            if (_cache.TryGetValue(key, out var cached))
            {
                Touch(cached);
                tile = cached.Tile;
            }
            else
            {
                if (!MakeRoomForNewEntry())
                {
                    return false;
                }

                tile = Load(key);
                var node = _lru.AddFirst(key);
                _cache.Add(key, new CacheEntry(tile, node));
                TrimCleanEntries();
            }
        }

        return tile.IsRegionFullyHeightShaded(x, z, width, height);
    }

    public bool IsRegionFullySeasonTracked(
        int tileX,
        int tileZ,
        int x,
        int z,
        int width,
        int height)
    {
        MapTile.ValidateRegion(x, z, width, height);
        var key = new TileKey(tileX, tileZ);
        MapTile tile;
        lock (_sync)
        {
            if (!_knownTiles.Contains(key))
            {
                return false;
            }

            if (_cache.TryGetValue(key, out var cached))
            {
                Touch(cached);
                tile = cached.Tile;
            }
            else
            {
                if (!MakeRoomForNewEntry())
                {
                    return false;
                }

                tile = Load(key);
                var node = _lru.AddFirst(key);
                _cache.Add(key, new CacheEntry(tile, node));
                TrimCleanEntries();
            }
        }

        return tile.IsRegionFullySeasonTracked(x, z, width, height);
    }

    public bool IsRegionFullyReliefTracked(
        int tileX,
        int tileZ,
        int x,
        int z,
        int width,
        int height)
    {
        MapTile.ValidateRegion(x, z, width, height);
        var key = new TileKey(tileX, tileZ);
        MapTile tile;
        lock (_sync)
        {
            if (!_knownTiles.Contains(key))
            {
                return false;
            }

            if (_cache.TryGetValue(key, out var cached))
            {
                Touch(cached);
                tile = cached.Tile;
            }
            else
            {
                if (!MakeRoomForNewEntry())
                {
                    return false;
                }

                tile = Load(key);
                var node = _lru.AddFirst(key);
                _cache.Add(key, new CacheEntry(tile, node));
                TrimCleanEntries();
            }
        }

        return tile.IsRegionFullyReliefTracked(x, z, width, height);
    }

    /// <summary>
    /// False while the chunk at local pixel (<paramref name="x"/>, <paramref name="z"/>) of a known
    /// tile still shows mirrored pre-2.9.0 height shades. Unknown tiles count as current (there is
    /// nothing to redo there); the exploration checks already treat them as unexplored.
    /// </summary>
    public bool IsChunkShadeCurrent(int tileX, int tileZ, int x, int z)
    {
        MapTile.ValidateRegion(x, z, 1, 1);
        var key = new TileKey(tileX, tileZ);
        MapTile tile;
        lock (_sync)
        {
            if (!_knownTiles.Contains(key))
            {
                return true;
            }

            if (_cache.TryGetValue(key, out var cached))
            {
                Touch(cached);
                tile = cached.Tile;
            }
            else
            {
                if (!MakeRoomForNewEntry())
                {
                    // Cannot look now; the caller asks again later. Reporting "not current" would
                    // only queue a re-record the store cannot admit either.
                    return true;
                }

                tile = Load(key);
                var node = _lru.AddFirst(key);
                _cache.Add(key, new CacheEntry(tile, node));
                TrimCleanEntries();
            }
        }

        return tile.IsChunkShadeCurrent(x, z);
    }

    /// <summary>True while the chunk at local pixel (x, z) of a known tile has relief worked out without all its neighbours.</summary>
    public bool IsChunkReliefProvisional(int tileX, int tileZ, int x, int z)
    {
        MapTile.ValidateRegion(x, z, 1, 1);
        var key = new TileKey(tileX, tileZ);
        MapTile tile;
        lock (_sync)
        {
            if (!_knownTiles.Contains(key))
            {
                return false;
            }

            if (_cache.TryGetValue(key, out var cached))
            {
                Touch(cached);
                tile = cached.Tile;
            }
            else
            {
                if (!MakeRoomForNewEntry())
                {
                    // Cannot look now; the caller asks again later.
                    return false;
                }

                tile = Load(key);
                var node = _lru.AddFirst(key);
                _cache.Add(key, new CacheEntry(tile, node));
                TrimCleanEntries();
            }
        }

        return tile.IsChunkReliefProvisional(x, z);
    }

    public MapTile GetOrLoad(int tileX, int tileZ)
    {
        var key = new TileKey(tileX, tileZ);
        lock (_sync)
        {
            if (_cache.TryGetValue(key, out var cached))
            {
                Touch(cached);
                return cached.Tile;
            }

            var tile = Load(key);
            if (!MakeRoomForNewEntry())
            {
                return tile;
            }

            var node = _lru.AddFirst(key);
            _cache.Add(key, new CacheEntry(tile, node));
            TrimCleanEntries();
            return tile;
        }
    }

    public MutationLease AcquireMutation(int tileX, int tileZ)
    {
        var result = TryAcquireMutation(tileX, tileZ, out var lease);
        return result == TileMutationAdmission.Acquired
            ? lease!
            : throw new InvalidOperationException("Tile cache is under write pressure.");
    }

    /// <summary>
    /// Reports whether a mutation for this tile would be admitted right now, without touching the
    /// cache. Recording a chunk samples 256 terrain columns before it ever reaches the store, and
    /// under write pressure that whole sample is thrown away and retried on the very next frame,
    /// so callers ask first and skip the sampling instead of burning it. The answer is a hint:
    /// <see cref="TryAcquireMutation"/> stays the authority.
    /// </summary>
    public bool CanAdmitMutation(int tileX, int tileZ)
    {
        var key = new TileKey(tileX, tileZ);
        lock (_sync)
        {
            if (_cache.ContainsKey(key) || HasEvictableEntry())
            {
                return true;
            }

            // A refusal here is the same refusal TryAcquireMutation would have returned, so it
            // raises the same flag; only a flush that frees a slot clears it again.
            _isUnderPressure = true;
            return false;
        }
    }

    /// <summary>Whether the chunk at local pixel (x, z) is marked held loaded (<see cref="MapTile.SetChunkLoaded"/>).</summary>
    public bool IsChunkLoaded(int tileX, int tileZ, int x, int z)
    {
        var bit = 1 << MapTile.GetChunkBit(x, z);
        lock (_sync)
        {
            return _loadedChunks.TryGetValue(new TileKey(tileX, tileZ), out var loaded) && (loaded & bit) != 0;
        }
    }

    /// <summary>
    /// Marks the chunk at local pixel (x, z) held loaded by the game or let go
    /// (<see cref="MapTile.SetChunkLoaded"/>); the map is drawn again only where that shows.
    /// </summary>
    public TileMutationAdmission SetChunkLoaded(int tileX, int tileZ, int x, int z, bool loaded)
    {
        var bit = (ushort)(1 << MapTile.GetChunkBit(x, z));
        return loaded ? SetChunksLoaded(tileX, tileZ, bit, 0) : SetChunksLoaded(tileX, tileZ, 0, bit);
    }

    /// <summary>
    /// Marks chunks of one tile held loaded (<paramref name="loaded"/>) and let go
    /// (<paramref name="letGo"/>) in one change, so the tile is drawn again at most once.
    /// </summary>
    public TileMutationAdmission SetChunksLoaded(int tileX, int tileZ, ushort loaded, ushort letGo)
    {
        var key = new TileKey(tileX, tileZ);
        lock (_sync)
        {
            if (!_cache.ContainsKey(key) && !_knownTiles.Contains(key))
            {
                // Nothing recorded there: no tile to load. Remember the marks for when one is made.
                var next = (ushort)((_loadedChunks.GetValueOrDefault(key) | loaded) & ~letGo);
                if (next != 0)
                {
                    _loadedChunks[key] = next;
                }
                else
                {
                    _loadedChunks.Remove(key);
                }

                return TileMutationAdmission.Acquired;
            }
        }

        if (TryAcquireMutation(tileX, tileZ, out var lease) != TileMutationAdmission.Acquired)
        {
            return TileMutationAdmission.Pressure;
        }

        using (lease!)
        {
            lease.Unchanged = !lease.Tile.SetChunksLoaded(loaded, letGo);
        }

        return TileMutationAdmission.Acquired;
    }

    public TileMutationAdmission TryAcquireMutation(
        int tileX,
        int tileZ,
        out MutationLease? lease)
    {
        var key = new TileKey(tileX, tileZ);
        lock (_sync)
        {
            CacheEntry entry;
            if (_cache.TryGetValue(key, out var cached))
            {
                entry = cached;
            }
            else
            {
                if (!MakeRoomForNewEntry())
                {
                    _isUnderPressure = true;
                    lease = null;
                    return TileMutationAdmission.Pressure;
                }

                var tile = Load(key);
                var node = _lru.AddFirst(key);
                entry = new CacheEntry(tile, node);
                _cache.Add(key, entry);
            }

            entry.PinCount++;
            var wasDirty = entry.IsDirty;
            SetDirty(entry);
            var generation = entry.Generation;
            TrimCleanEntries();
            MutationLease? created = null;
            created = new MutationLease(
                entry.Tile,
                () => CompleteMutation(key, entry, created!.Unchanged, wasDirty, generation));
            lease = created;
            return TileMutationAdmission.Acquired;
        }
    }

    public void MarkDirty(MapTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        var key = new TileKey(tile.TileX, tile.TileZ);

        lock (_sync)
        {
            if (!_cache.TryGetValue(key, out var entry) || !ReferenceEquals(entry.Tile, tile))
            {
                throw new InvalidOperationException("Only a tile returned by this store can be marked dirty.");
            }

            SetDirty(entry);
            AddKnownTile(key);
            _mutationVersion++;
            _tileMutationVersions[key] = _mutationVersion;
        }
    }

    // Runs entirely on the thread pool: flushing is called from the per-frame game update, and
    // cloning every dirty tile (three arrays each) inside one store-wide lock used to run on the
    // game thread, costing a 30-400ms hitch every flush interval while exploring. The snapshot
    // phase now also clones each tile outside the store lock (MapTile.CreateSnapshot takes the
    // tile's own lock, so every clone is still internally consistent); a tile mutated between the
    // dirty-list scan and its write simply fails the generation check below and stays dirty for
    // the next cycle.
    public Task FlushAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => FlushCoreAsync(cancellationToken), cancellationToken);

    private async Task FlushCoreAsync(CancellationToken cancellationToken)
    {
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var writtenTiles = 0;
        try
        {
            List<(TileKey Key, MapTile Tile, long Generation)> dirtyTiles;
            lock (_sync)
            {
                dirtyTiles = _cache
                    .Where(pair => pair.Value.IsDirty)
                    .Select(pair => (pair.Key, pair.Value.Tile, pair.Value.Generation))
                    .ToList();
            }

            // One unwritable tile used to abort the whole cycle, leaving every tile behind it dirty
            // for good: the cache then filled up and stayed under permanent write pressure. Each
            // tile is now attempted on its own and the first failure is rethrown at the end, so the
            // caller still sees the error without the rest of the backlog being held hostage.
            Exception? firstFailure = null;
            foreach (var (key, tile, generation) in dirtyTiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snapshot = tile.CreateSnapshot();
                try
                {
                    await _writeTile(GetPath(key), snapshot, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    firstFailure ??= exception;
                    continue;
                }

                writtenTiles++;

                lock (_sync)
                {
                    if (_cache.TryGetValue(key, out var entry)
                        && ReferenceEquals(entry.Tile, tile)
                        && entry.Generation == generation)
                    {
                        entry.IsDirty = false;
                    }

                    TrimCleanEntries();
                    RefreshPressureState();
                }
            }

            if (firstFailure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
            }
        }
        finally
        {
            // Recorded even when the cycle is cancelled or a write throws, so the backpressure
            // diagnostics still show how far the last attempt got. A cycle that found nothing to
            // write says nothing about throughput, so it leaves the previous numbers standing.
            stopwatch.Stop();
            if (writtenTiles > 0)
            {
                lock (_sync)
                {
                    _lastFlushTileCount = writtenTiles;
                    _lastFlushMilliseconds = stopwatch.ElapsedMilliseconds;
                }
            }

            _flushGate.Release();
        }
    }

    private MapTile Load(TileKey key)
    {
        var tile = LoadFromDisk(key);
        lock (_sync)
        {
            if (_loadedChunks.TryGetValue(key, out var loaded))
            {
                tile.RestoreLoadedChunks(loaded);
            }

            RepairSnowSeams(key, tile);
        }

        return tile;
    }

    /// <summary>
    /// Works out again the slope shades a snowfield's chunk edges were recorded with before 3.0.0
    /// (see <see cref="MapTile.RepairSnowSeams()"/>): inside a tile as it loads, and along its
    /// border with each neighbouring tile already in memory. Nothing is written to disk; a tile
    /// loaded again is repaired again. Changed tiles get a new mutation version so pictures painted
    /// from them before are painted again.
    /// </summary>
    private static readonly (int X, int Z)[] NeighbourSteps = [(-1, 0), (1, 0), (0, -1), (0, 1)];

    private void RepairSnowSeams(TileKey key, MapTile tile)
    {
        var changed = tile.RepairSnowSeams();
        foreach (var (dx, dz) in NeighbourSteps)
        {
            var neighbourKey = new TileKey(key.X + dx, key.Z + dz);
            if (!_cache.TryGetValue(neighbourKey, out var neighbour))
            {
                continue;
            }

            var first = dx < 0 || dz < 0 ? neighbour.Tile : tile;
            var second = ReferenceEquals(first, tile) ? neighbour.Tile : tile;
            var neighbourVersion = neighbour.Tile.Version;
            var tileVersion = tile.Version;
            if (MapTile.RepairSnowSeams(first, second, alongX: dz != 0))
            {
                changed |= tile.Version != tileVersion;
                if (neighbour.Tile.Version != neighbourVersion)
                {
                    _mutationVersion++;
                    _tileMutationVersions[neighbourKey] = _mutationVersion;
                }
            }
        }

        if (changed)
        {
            _mutationVersion++;
            _tileMutationVersions[key] = _mutationVersion;
        }
    }

    private MapTile LoadFromDisk(TileKey key)
    {
        _tileMaterializations++;
        _fileProbeCount++;
        var path = GetPath(key);
        if (!File.Exists(path))
        {
            // Not rewritten since 2.9.1: fall back to the 2.9.0 file, then the 2.8.x one, then the
            // pre-2.8 one. All stay on disk untouched so a downgrade still finds the map it had.
            path = GetStaleShadeFormatPath(key);
            if (!File.Exists(path))
            {
                path = GetSeasonFormatPath(key);
            }

            if (!File.Exists(path))
            {
                path = GetLegacyPath(key);
                if (!File.Exists(path))
                {
                    return new MapTile(key.X, key.Z);
                }
            }
        }

        try
        {
            _diskReadAttempts++;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var tile = TileCodec.Read(stream, _mirrorLegacyHeightShades);
            if (tile.TileX != key.X || tile.TileZ != key.Z)
            {
                throw new InvalidDataException("Tile coordinates do not match its file name.");
            }

            return tile;
        }
        catch (InvalidDataException)
        {
            File.Move(path, path + ".corrupt", overwrite: true);
            RemoveKnownTile(key);
            return new MapTile(key.X, key.Z);
        }
    }

    private void LoadKnownTileCatalog()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "*.sctm", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.EndsWith(CurrentFormatSuffix, StringComparison.Ordinal))
            {
                name = name[..^CurrentFormatSuffix.Length];
            }
            else if (name.EndsWith(StaleShadeFormatSuffix, StringComparison.Ordinal))
            {
                name = name[..^StaleShadeFormatSuffix.Length];
            }
            else if (name.EndsWith(SeasonFormatSuffix, StringComparison.Ordinal))
            {
                name = name[..^SeasonFormatSuffix.Length];
            }

            var separator = name.IndexOf('_');
            if (separator <= 0 || separator == name.Length - 1 || name.IndexOf('_', separator + 1) >= 0)
            {
                continue;
            }

            if (int.TryParse(name.AsSpan(0, separator), out var tileX)
                && int.TryParse(name.AsSpan(separator + 1), out var tileZ))
            {
                AddKnownTile(new TileKey(tileX, tileZ));
            }
        }
    }

    /// <summary>
    /// Tiles are written as <c>x_z.v6.sctm</c> (codec version 6, 2.9.1: per-pixel relief). 2.9.0
    /// wrote <c>x_z.v5.sctm</c> (relief shades lit from the screen's top-left plus the re-record
    /// mask), 2.8.x <c>x_z.v4.sctm</c> and versions up
    /// to 2.7.x <c>x_z.sctm</c>; each reads only its own name and would quarantine a codec
    /// version it does not know as corrupt, so a newer format never replaces an older file: an
    /// older build simply does not see the newer files (their name does not parse as tile
    /// coordinates there) and keeps the map it had.
    /// </summary>
    private const string CurrentFormatSuffix = ".v6";
    private const string StaleShadeFormatSuffix = ".v5";
    private const string SeasonFormatSuffix = ".v4";

    private string GetPath(TileKey key) =>
        Path.Combine(_directory, $"{key.X}_{key.Z}{CurrentFormatSuffix}.sctm");

    private string GetStaleShadeFormatPath(TileKey key) =>
        Path.Combine(_directory, $"{key.X}_{key.Z}{StaleShadeFormatSuffix}.sctm");

    private string GetSeasonFormatPath(TileKey key) =>
        Path.Combine(_directory, $"{key.X}_{key.Z}{SeasonFormatSuffix}.sctm");

    private string GetLegacyPath(TileKey key) => Path.Combine(_directory, $"{key.X}_{key.Z}.sctm");

    private void Touch(CacheEntry entry)
    {
        _lru.Remove(entry.Node);
        _lru.AddFirst(entry.Node);
    }

    private void SetDirty(CacheEntry entry)
    {
        entry.IsDirty = true;
        entry.Generation++;
        Touch(entry);
    }

    private void CompleteMutation(TileKey key, CacheEntry entry, bool unchanged, bool wasDirty, long generation)
    {
        lock (_sync)
        {
            var loaded = entry.Tile.LoadedChunks;
            if (loaded != 0)
            {
                _loadedChunks[key] = loaded;
            }
            else
            {
                _loadedChunks.Remove(key);
            }

            if (unchanged)
            {
                // Nothing was written: the map need not be drawn again, nor the tile saved again,
                // unless something else changed it meanwhile.
                if (!wasDirty && entry.Generation == generation)
                {
                    entry.IsDirty = false;
                }

                entry.PinCount--;
                TrimCleanEntries();
                return;
            }

            SetDirty(entry);
            AddKnownTile(key);
            _mutationVersion++;
            _tileMutationVersions[key] = _mutationVersion;
            entry.PinCount--;
            TrimCleanEntries();
        }
    }

    private void TrimCleanEntries()
    {
        while (_cache.Count > Capacity)
        {
            var candidate = _lru.Last;
            while (candidate is not null
                && (_cache[candidate.Value].IsDirty || _cache[candidate.Value].PinCount > 0))
            {
                candidate = candidate.Previous;
            }

            if (candidate is null)
            {
                return;
            }

            _lru.Remove(candidate);
            _cache.Remove(candidate.Value);
        }
    }

    private bool HasEvictableEntry() =>
        _cache.Count < Capacity
        || _cache.Values.Any(entry => !entry.IsDirty && entry.PinCount == 0);

    private bool MakeRoomForNewEntry()
    {
        while (_cache.Count >= Capacity)
        {
            var candidate = _lru.Last;
            while (candidate is not null
                && (_cache[candidate.Value].IsDirty || _cache[candidate.Value].PinCount > 0))
            {
                candidate = candidate.Previous;
            }

            if (candidate is null)
            {
                return false;
            }

            _lru.Remove(candidate);
            _cache.Remove(candidate.Value);
        }

        return true;
    }

    private void RefreshPressureState()
    {
        if (_cache.Count < Capacity
            || _cache.Values.Any(entry => !entry.IsDirty && entry.PinCount == 0))
        {
            _isUnderPressure = false;
        }
    }

    private static Task WriteTileAsync(string path, MapTile tile, CancellationToken cancellationToken) =>
        AtomicFile.ReplaceAsync(
            path,
            (stream, _) =>
            {
                TileCodec.Write(stream, tile);
                return Task.CompletedTask;
            },
            cancellationToken);

    private readonly record struct TileKey(int X, int Z);

    private readonly record struct SuperCellKey(int X, int Z);

    public sealed class MutationLease : IDisposable
    {
        private Action? _complete;

        internal MutationLease(MapTile tile, Action complete)
        {
            Tile = tile;
            _complete = complete;
        }

        public MapTile Tile { get; }

        /// <summary>Set when the holder found nothing to change (<see cref="MapTile.SetRegion"/> returned false).</summary>
        public bool Unchanged { get; set; }

        public void Dispose()
        {
            Interlocked.Exchange(ref _complete, null)?.Invoke();
        }
    }

    private sealed class CacheEntry(MapTile tile, LinkedListNode<TileKey> node)
    {
        public MapTile Tile { get; } = tile;

        public LinkedListNode<TileKey> Node { get; } = node;

        public bool IsDirty { get; set; }

        public long Generation { get; set; }

        public int PinCount { get; set; }
    }

    private sealed record PendingWrite(TileKey Key, MapTile Original, MapTile Snapshot, long Generation);
}

public readonly record struct MapTileCoordinate(int X, int Z);

public readonly record struct MapTileCatalog(
    IReadOnlyList<MapTileCoordinate> Tiles,
    bool IsTruncated);

public readonly record struct MapTileRegion(int MinimumX, int MaximumX, int MinimumZ, int MaximumZ)
{
    public bool Contains(int tileX, int tileZ) =>
        tileX >= MinimumX && tileX <= MaximumX && tileZ >= MinimumZ && tileZ <= MaximumZ;
}

public readonly record struct ExplorationTileStoreDiagnostics(
    int KnownTileCount,
    int CachedTileCount,
    long TileMaterializations,
    long FileProbeCount,
    long DiskReadAttempts,
    int DirtyTileCount,
    int LastFlushTileCount,
    long LastFlushMilliseconds);

public enum TileMutationAdmission
{
    Acquired,
    Pressure,
}

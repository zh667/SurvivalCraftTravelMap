using SurvivalcraftTravelMap.Map;

namespace SurvivalcraftTravelMap.UI;

/// <summary>
/// The surface map's light for the sun of the moment (docs/plans/2026-12-07-live-sun-plan.md): per
/// tile, the share of sun and slope shade worked out on a worker thread
/// (<see cref="LiveLightCalculator"/>) and laid over the stored tile when it is read; the stored map
/// never changes.
/// <para>
/// Only tiles that are drawn closely are worked out: when a tile is read or its version asked for
/// and its light is missing or stale (the sun moved a step, or the land around it was explored), it
/// is queued. Until the new light is ready the tile keeps the light it had, and its version stays,
/// so the textures keep their pixels; once ready the version changes and the textures repaint that
/// tile alone. Tiles without light of their own (far out of view, or not worked out yet) show their
/// recorded light at the sun's strength, so the night still softens them.
/// </para>
/// </summary>
internal sealed class LiveLightLayer
{
    private readonly Func<int, int, MapTileSnapshot?> _snapshot;
    private readonly Func<int, int, long> _tileVersion;
    private readonly int _capacity;
    private readonly object _sync = new();
    private readonly Dictionary<(int X, int Z), Entry> _entries = [];
    private readonly LinkedList<(int X, int Z)> _lru = [];
    private readonly LinkedList<(int X, int Z)> _queue = [];
    private readonly HashSet<(int X, int Z)> _queued = [];
    private readonly LiveLightCalculator _calculator = new();
    private readonly bool _background;
    private bool _running;
    private long _reportCounter;
    private long _changeCounter;
    private long _layerCounter;
    private int _lastKey = int.MinValue;
    private int _contrastBucket = ContrastBuckets;
    private const int ContrastBuckets = 20;

    /// <summary>
    /// How long a tile counts as drawn closely after it was last read so: while it does, the
    /// textures' version polls queue it again when the sun moves on. Tiles only ever polled or read
    /// from far out are never worked out (a far zoom polls thousands, more than the layer keeps,
    /// which once worked them out over and over without end).
    /// </summary>
    internal const double CloseReadSeconds = 60;

    /// <summary>How far from the least recently used end eviction looks for a tile without light.</summary>
    private const int EvictionScan = 256;

    /// <param name="snapshot">The stored tile, or null where the map has none.</param>
    /// <param name="tileVersion">The stored tile's mutation stamp.</param>
    /// <param name="background">False leaves queued tiles for <see cref="BakeQueued"/> (tests).</param>
    public LiveLightLayer(
        Func<int, int, MapTileSnapshot?> snapshot,
        Func<int, int, long> tileVersion,
        int capacity = 2048,
        bool background = true)
    {
        _background = background;
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _tileVersion = tileVersion ?? throw new ArgumentNullException(nameof(tileVersion));
        _capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    }

    /// <summary>Set when working out a tile threw; the map then keeps its recorded light.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>Tiles worked out so far.</summary>
    public long BakedCount => Interlocked.Read(ref _layerCounter);

    /// <summary>Total time spent working tiles out, in seconds.</summary>
    public double BakeSeconds { get; private set; }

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

    /// <summary>False while the map is lit by the fixed sun (the setting off, or the flat look).</summary>
    public static bool IsActive => LiveSun.Current.Live;

    /// <summary>Grows whenever any tile's light changes, for the textures' cheap "anything new?" check.</summary>
    public long ChangeVersion
    {
        get
        {
            lock (_sync)
            {
                Sync();
                return _changeCounter;
            }
        }
    }

    /// <summary>
    /// The tile as drawn: lit by its worked-out light, or its recorded light at the sun's strength.
    /// <paramref name="queue"/> queues the tile when its light is missing or stale.
    /// </summary>
    public MapTileSnapshot Resolve(int tileX, int tileZ, MapTileSnapshot stored, bool queue)
    {
        lock (_sync)
        {
            Sync();
            var entry = GetOrCreate(tileX, tileZ);
            if (queue)
            {
                entry.ClosedReadAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (Failure is null && IsStale(entry, tileX, tileZ))
                {
                    Enqueue((tileX, tileZ));
                }
            }

            if (entry.Sun is not null)
            {
                if (entry.Lit is null || !ReferenceEquals(entry.Base, stored))
                {
                    entry.Lit = stored.WithLight(entry.Sun, entry.Shade!);
                    entry.Base = stored;
                }

                return entry.Lit;
            }

            if (_contrastBucket >= ContrastBuckets)
            {
                return stored;
            }

            if (entry.Lit is null || !ReferenceEquals(entry.Base, stored) || entry.LitBucket != _contrastBucket)
            {
                entry.Lit = stored.WithContrast(_contrastBucket / (float)ContrastBuckets);
                entry.Base = stored;
                entry.LitBucket = _contrastBucket;
            }

            return entry.Lit;
        }
    }

    /// <summary>
    /// The tile's version as the textures see it: a fresh stamp whenever its stored pixels, its
    /// worked-out light or (without light of its own) the sun's strength changed. Queues the tile
    /// when its light is missing or stale and it was drawn closely of late (<see cref="CloseReadSeconds"/>).
    /// </summary>
    public long GetTileVersion(int tileX, int tileZ)
    {
        var stored = _tileVersion(tileX, tileZ);
        lock (_sync)
        {
            Sync();

            // A poll covers every tile of a texture's domain — thousands, zoomed out — and must not
            // take the layer's room from tiles that are drawn: one that was never read has no entry,
            // and its version is the stored one with the sun's strength folded in (negative, so it
            // never meets an entry's own stamps).
            if (!_entries.TryGetValue((tileX, tileZ), out var entry))
            {
                return StoredVersion(stored);
            }

            if (Failure is null
                && entry.ClosedReadAt != 0
                && System.Diagnostics.Stopwatch.GetElapsedTime(entry.ClosedReadAt).TotalSeconds < CloseReadSeconds
                && IsStale(entry, tileX, tileZ))
            {
                Enqueue((tileX, tileZ));
            }

            // Drawn as recorded (at the sun's strength) until its own light is worked out: the same
            // version whether or not it has an entry yet, so a first read repaints nothing.
            if (entry.Sun is null)
            {
                return StoredVersion(stored);
            }

            if (entry.Reported == 0
                || entry.ObservedStored != stored
                || entry.ObservedLayer != entry.Stamp)
            {
                entry.ObservedStored = stored;
                entry.ObservedLayer = entry.Stamp;
                entry.Reported = ++_reportCounter;
            }

            return entry.Reported;
        }
    }

    /// <summary>
    /// The version of a tile drawn with its recorded light: the stored version with the sun's
    /// strength folded in, negative so it never meets the stamps of tiles with light of their own.
    /// </summary>
    private long StoredVersion(long stored) =>
        -((Math.Max(stored, 0) * (ContrastBuckets + 2)) + _contrastBucket) - 2;

    /// <summary>The stored tile left the snapshot cache: let go of what was built on it.</summary>
    public void Forget(int tileX, int tileZ)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue((tileX, tileZ), out var entry))
            {
                entry.Lit = null;
                entry.Base = null;
            }
        }
    }

    /// <summary>Works out queued tiles now, on the caller's thread (tests). Returns how many.</summary>
    internal int BakeQueued()
    {
        var baked = 0;
        while (TryDequeue(out var tile, stopWhenEmpty: false))
        {
            Bake(tile);
            baked++;
        }

        return baked;
    }

    /// <summary>Whether the sun or the strength moved since the last look; must hold _sync.</summary>
    private void Sync()
    {
        var light = LiveSun.Current;
        if (light.Key == _lastKey)
        {
            return;
        }

        _lastKey = light.Key;
        _changeCounter++;
        _contrastBucket = light.Live
            ? Math.Clamp((int)MathF.Round(light.Strength * ContrastBuckets), 0, ContrastBuckets)
            : ContrastBuckets;
        if (!light.Live)
        {
            // Back to the fixed sun: the worked-out light no longer applies.
            foreach (var entry in _entries.Values)
            {
                ClearLight(entry);
            }

            _queue.Clear();
            _queued.Clear();
        }
    }

    private static void ClearLight(Entry entry)
    {
        entry.Sun = null;
        entry.Shade = null;
        entry.Lit = null;
        entry.Base = null;
        entry.Key = int.MinValue;
        entry.Stamp = 0;
    }

    private bool IsStale(Entry entry, int tileX, int tileZ)
    {
        var light = LiveSun.Current;
        if (!light.Live)
        {
            return false;
        }

        return entry.Sun is null || entry.Key != light.Key || entry.Dependency != Dependency(tileX, tileZ);
    }

    /// <summary>The newest stamp of the tile and the eight around it, whose heights its light reads.</summary>
    private long Dependency(int tileX, int tileZ)
    {
        var newest = long.MinValue;
        for (var dz = -1; dz <= 1; dz++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                newest = Math.Max(newest, _tileVersion(tileX + dx, tileZ + dz));
            }
        }

        return newest;
    }

    private Entry GetOrCreate(int tileX, int tileZ)
    {
        var key = (tileX, tileZ);
        if (_entries.TryGetValue(key, out var entry))
        {
            _lru.Remove(entry.Node);
            _lru.AddFirst(entry.Node);
            return entry;
        }

        entry = new Entry(_lru.AddFirst(key));
        _entries.Add(key, entry);
        while (_entries.Count > _capacity && _lru.Last is { } last)
        {
            // Make room from the least recently used tiles without worked-out light first: a far
            // zoom reads more tiles than the layer keeps, and those must not push out the light of
            // the tiles drawn closely, or it would be worked out again and again.
            var victim = last;
            for (var step = 0; step < EvictionScan && victim.Previous is { } previous && _entries[victim.Value].Sun is not null; step++)
            {
                victim = previous;
            }

            if (_entries[victim.Value].Sun is not null || victim == _lru.First)
            {
                victim = last;
            }

            _entries.Remove(victim.Value);
            _lru.Remove(victim);
        }

        return entry;
    }

    private void Enqueue((int X, int Z) tile)
    {
        if (!_queued.Add(tile))
        {
            return;
        }

        _queue.AddLast(tile);
        if (_background && !_running)
        {
            _running = true;
            Task.Run(Drain);
        }
    }

    private bool TryDequeue(out (int X, int Z) tile, bool stopWhenEmpty)
    {
        lock (_sync)
        {
            if (_queue.First is not { } first || Failure is not null)
            {
                if (stopWhenEmpty)
                {
                    _running = false;
                }

                tile = default;
                return false;
            }

            _queue.RemoveFirst();
            _queued.Remove(first.Value);
            tile = first.Value;
            return true;
        }
    }

    private void Drain()
    {
        try
        {
            while (TryDequeue(out var tile, stopWhenEmpty: true))
            {
                Bake(tile);
            }
        }
        catch (Exception exception)
        {
            lock (_sync)
            {
                Failure = exception;
                _running = false;
                _queue.Clear();
                _queued.Clear();
            }
        }
    }

    private readonly Dictionary<(int X, int Z), MapTileSnapshot?> _bakeTiles = [];

    private void Bake((int X, int Z) tile)
    {
        var light = LiveSun.Current;
        if (!light.Live)
        {
            return;
        }

        long dependency;
        lock (_sync)
        {
            dependency = Dependency(tile.X, tile.Z);
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        _bakeTiles.Clear();
        var sun = new byte[MapTile.Size * MapTile.Size];
        var shade = new byte[MapTile.Size * MapTile.Size];
        _calculator.Compute(light, tile.X, tile.Z, ReadHeight, sun, shade);
        _bakeTiles.Clear();
        var seconds = (System.Diagnostics.Stopwatch.GetTimestamp() - started) / (double)System.Diagnostics.Stopwatch.Frequency;

        lock (_sync)
        {
            BakeSeconds += seconds;
            if (!LiveSun.Current.Live)
            {
                return;
            }

            var entry = GetOrCreate(tile.X, tile.Z);
            entry.Sun = sun;
            entry.Shade = shade;
            entry.Key = light.Key;
            entry.Dependency = dependency;
            entry.Lit = null;
            entry.Base = null;
            entry.Stamp = Interlocked.Increment(ref _layerCounter);
            _changeCounter++;
        }
    }

    private bool ReadHeight(int worldX, int worldZ, out int height)
    {
        var coordinate = TileCoordinate.FromWorld(worldX, worldZ);
        var key = (coordinate.TileX, coordinate.TileZ);
        if (!_bakeTiles.TryGetValue(key, out var snapshot))
        {
            snapshot = _snapshot(coordinate.TileX, coordinate.TileZ);
            _bakeTiles[key] = snapshot;
        }

        if (snapshot is null)
        {
            height = 0;
            return false;
        }

        return snapshot.TryGetSurfaceHeight(coordinate.LocalX, coordinate.LocalZ, out height);
    }

    private sealed class Entry(LinkedListNode<(int X, int Z)> node)
    {
        public LinkedListNode<(int X, int Z)> Node { get; } = node;
        public byte[]? Sun;
        public byte[]? Shade;
        public int Key = int.MinValue;
        public long Dependency;
        public long Stamp;
        public MapTileSnapshot? Base;
        public MapTileSnapshot? Lit;
        public int LitBucket;
        public long Reported;
        public long ClosedReadAt;
        public long ObservedStored;
        public long ObservedLayer;
    }
}

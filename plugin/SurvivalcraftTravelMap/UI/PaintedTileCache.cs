using SurvivalcraftTravelMap.Map;

namespace SurvivalcraftTravelMap.UI;

/// <summary>
/// Map tiles painted once and made smaller in halves, the way Diorama keeps a baked tile and its
/// mipmaps (2026-12-08). Level 0 is a tile's 64 x 64 blocks a texel each, as
/// <see cref="MapDetailPainter.PaintMeans"/> paints them (the detailed picture, averaged per
/// block); each level after it averages 2 x 2 texels of the one before, down to a single texel at
/// <see cref="TopLevel"/>. A texel of 2^s blocks anywhere on the map is then level s of its tile,
/// so zooming out shows the same picture made smaller rather than one painted again from averaged
/// heights and colours, whose shading came out flatter and lighter at some zooms than at others.
/// <para>
/// Unexplored texels are transparent and count for nothing in an average, so a tile half explored
/// fades out at its edge as it shrinks rather than darkening. A tile is painted again when its
/// mutation version or the paint changes. Kept within a byte budget, least recently used first.
/// Not thread-safe: each terrain texture has its own, used by one fill at a time.
/// </para>
/// </summary>
internal sealed class PaintedTileCache
{
    public const int TileBlocks = MapTile.Size;
    public const int TopLevel = 6;

    private readonly long _budgetBytes;
    private readonly Dictionary<(int X, int Z), LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _recent = new();
    private readonly MapDetailPainter _painter = new();
    private readonly Rgba32[] _base = new Rgba32[TileBlocks * TileBlocks];
    private long _bytes;

    public PaintedTileCache(long budgetBytes) =>
        _budgetBytes = Math.Max(budgetBytes, LevelBytes(0) * 4);

    /// <summary>Tiles painted since the cache was made (tests and the lab watch this).</summary>
    public int PaintCount { get; private set; }

    public int Count => _entries.Count;

    public long Bytes => _bytes;

    private sealed class Entry
    {
        public (int X, int Z) Key;
        public long Version;
        public PaintKey Paint;
        public int FromLevel;

        /// <summary>Levels <see cref="FromLevel"/>..<see cref="TopLevel"/>; null when the tile has nothing explored.</summary>
        public Rgba32[]?[]? Levels;
        public long Bytes;
    }

    /// <summary>Everything besides the tile's own data that its picture depends on.</summary>
    public readonly record struct PaintKey(MapPaint Paint, MapSeason Season, int Patterns, float Grain);

    public static int LevelSide(int level) => TileBlocks >> level;

    private static long LevelBytes(int level) => (long)LevelSide(level) * LevelSide(level) * 4;

    /// <summary>
    /// Level <paramref name="level"/> of a tile (side <see cref="LevelSide"/>, rows along world X),
    /// painting it first when needed; null when nothing of the tile is explored.
    /// </summary>
    public Rgba32[]? Get(
        IExploredMapReadSession session,
        int tileX,
        int tileZ,
        long version,
        in PaintKey paint,
        int level)
    {
        level = Math.Clamp(level, 0, TopLevel);
        var key = (tileX, tileZ);
        if (_entries.TryGetValue(key, out var node))
        {
            var found = node.Value;
            if (found.Version == version && found.Paint == paint && found.FromLevel <= level)
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
                return found.Levels?[level - found.FromLevel];
            }

            Remove(node);
        }

        var entry = Paint(session, tileX, tileZ, version, paint, level);
        _entries[key] = _recent.AddFirst(entry);
        _bytes += entry.Bytes;
        while (_bytes > _budgetBytes && _recent.Last is { } last && last.Value != entry)
        {
            Remove(last);
        }

        return entry.Levels?[level - entry.FromLevel];
    }

    public void Clear()
    {
        _entries.Clear();
        _recent.Clear();
        _bytes = 0;
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _recent.Remove(node);
        _entries.Remove(node.Value.Key);
        _bytes -= node.Value.Bytes;
    }

    private Entry Paint(IExploredMapReadSession session, int tileX, int tileZ, long version, in PaintKey paint, int fromLevel)
    {
        PaintCount++;
        var entry = new Entry { Key = (tileX, tileZ), Version = version, Paint = paint, FromLevel = fromLevel, Bytes = 64 };
        _painter.PaintMeans(session, tileX * TileBlocks, tileZ * TileBlocks, TileBlocks, paint.Paint, paint.Season, _base, 0, TileBlocks);
        var any = false;
        foreach (var texel in _base)
        {
            if (texel.A != 0)
            {
                any = true;
                break;
            }
        }

        if (!any)
        {
            return entry;
        }

        var levels = new Rgba32[]?[TopLevel - fromLevel + 1];
        var previous = _base;
        for (var level = 0; level <= TopLevel; level++)
        {
            var current = level == 0 ? _base : Halve(previous, LevelSide(level - 1));
            if (level >= fromLevel)
            {
                // Level 0 is the shared scratch buffer: keep a copy.
                levels[level - fromLevel] = level == 0 ? (Rgba32[])current.Clone() : current;
                entry.Bytes += LevelBytes(level);
            }

            previous = current;
        }

        entry.Levels = levels;
        return entry;
    }

    /// <summary>Averages 2 x 2 texels into one, weighted by how opaque each is (Diorama's Mipmaps).</summary>
    internal static Rgba32[] Halve(Rgba32[] source, int side)
    {
        var half = side / 2;
        var target = new Rgba32[half * half];
        for (var z = 0; z < half; z++)
        {
            for (var x = 0; x < half; x++)
            {
                var i = (z * 2 * side) + (x * 2);
                target[(z * half) + x] = Average(source[i], source[i + 1], source[i + side], source[i + side + 1]);
            }
        }

        return target;
    }

    /// <summary>Alpha-weighted average of four texels; transparent when all four are.</summary>
    internal static Rgba32 Average(Rgba32 a, Rgba32 b, Rgba32 c, Rgba32 d)
    {
        var alpha = a.A + b.A + c.A + d.A;
        if (alpha == 0)
        {
            return default;
        }

        var half = alpha / 2;
        return new Rgba32(
            (byte)(((a.R * a.A) + (b.R * b.A) + (c.R * c.A) + (d.R * d.A) + half) / alpha),
            (byte)(((a.G * a.A) + (b.G * b.A) + (c.G * c.A) + (d.G * d.A) + half) / alpha),
            (byte)(((a.B * a.A) + (b.B * b.A) + (c.B * c.A) + (d.B * d.A) + half) / alpha),
            (byte)((alpha + 2) / 4));
    }
}

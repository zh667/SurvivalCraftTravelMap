using SurvivalcraftTravelMap.Map;

namespace SurvivalcraftTravelMap.UI;

/// <summary>
/// Paints a cell of the map where one block is several texels across (2 or 4), the way Diorama
/// (MIT, github.com/SunkenInTime/diorama, <c>bake/TileBaker.java</c>) paints each block of its map:
/// <list type="bullet">
/// <item>corner occlusion: a block's top darkens towards each side and corner a higher block
/// stands at, blended across the top (TileBaker.ambientOcclusionTop, levels 0.6 / 0.74 / 0.87 / 1);</item>
/// <item>outlines: the texels along a side where a block at least two higher stands are darkened
/// by 38% (TileBaker's outline, drawn where a neighbour is more than 1.5 blocks nearer);</item>
/// <item>texture grain, when <see cref="MapTopPatterns.Strength"/> is above 0: each texel's colour is
/// scaled by its patch of the block's top texture;</item>
/// <item>shadows with block-shaped edges: where the recorded sun changes from one block to the
/// next, each texel traces its own ray to the sun over the recorded heights, so the shadow's edge
/// runs through the block instead of along its border.</item>
/// </list>
/// Everything is worked out from what the map has recorded (heights, sun share, colours), so a
/// detailed cell needs no data beyond the 2.9.1 relief.
/// </summary>
internal sealed class MapDetailPainter
{
    /// <summary>Blocks read on every side of a cell for corners and outlines.</summary>
    internal const int Ring = 1;

    /// <summary>
    /// How far a texel's ray looks for what shades it. Shorter than the recorded sun's reach
    /// (<see cref="ReliefCalculator.SunReach"/>): a ray that gets this far unblocked, still below the
    /// highest ground around, takes the block's recorded sun instead.
    /// </summary>
    internal const int Reach = 24;

    /// <summary>Diorama's AO_LEVELS: a corner's light by how many of its three neighbours stand higher.</summary>
    private static readonly float[] AoLevels = [0.6f, 0.74f, 0.87f, 1f];

    /// <summary>How much an outline darkens (MapStyle.FLAT outline).</summary>
    internal const float Outline = 0.38f;

    /// <summary>A neighbour at least this much higher draws an outline (TileBaker.OUTLINE_DEPTH 1.5).</summary>
    internal const int OutlineRise = 2;

    private const int Unknown = int.MinValue;
    private const float RayStep = 0.25f;

    // The light of the fill in progress (LiveSun.Current: the game's sun, or the fixed north-west one).
    private float _sunDx;
    private float _sunDz;
    private float _sunRise;
    private float _shadowFloor;
    private byte _shadowByte;

    // Where the blocks being filled start in the grid: after the reach on a side the light stands on.
    private int _coreX;
    private int _coreZ;

    private MapTerrainPixel[] _pixels = [];
    private bool[] _found = [];

    /// <summary>
    /// How much of the detail is drawn, 0..1: corner shading, outlines, sharp shadow edges and grain
    /// all scale with it, so zooming in brings them in gradually (the user asked, 2026-12-07,
    /// after they had appeared all at once at 0.5). 0 paints each block as the plain look does.
    /// </summary>
    public float Amount { get; set; } = 1f;
    private int[] _heights = [];
    private int _sideX;
    private int _sideZ;
    private int _maximumHeight;

    /// <summary>
    /// Paints the blocks <paramref name="worldX"/>.. and <paramref name="worldZ"/>.. (<paramref name="blocks"/>
    /// square), each <paramref name="texelsPerBlock"/> texels across, into <paramref name="target"/>
    /// from index <paramref name="targetStart"/> with rows <paramref name="stride"/> apart.
    /// </summary>
    public void Paint(
        IExploredMapReadSession session,
        int worldX,
        int worldZ,
        int blocks,
        int texelsPerBlock,
        in MapPaint paint,
        MapSeason season,
        Rgba32[] target,
        int targetStart,
        int stride) =>
        Paint(session, worldX, worldZ, blocks, blocks, texelsPerBlock, paint, season, target, targetStart, stride);

    /// <summary>As above for <paramref name="blocksX"/> x <paramref name="blocksZ"/> blocks (the oblique view's tops).</summary>
    public void Paint(
        IExploredMapReadSession session,
        int worldX,
        int worldZ,
        int blocksX,
        int blocksZ,
        int texelsPerBlock,
        in MapPaint paint,
        MapSeason season,
        Rgba32[] target,
        int targetStart,
        int stride)
    {
        // The core and its ring are read whole; the reach toward the light only when some block in
        // the core has a shadow edge to draw.
        var light = LiveSun.Current;
        _sunDx = light.Dx;
        _sunDz = light.Dz;
        _sunRise = light.Rise;
        _shadowFloor = light.ShadowFloor;
        _shadowByte = (byte)Math.Clamp((int)MathF.Round(255f * _shadowFloor), 0, 255);
        _coreX = _sunDx < 0f ? Reach : Ring;
        _coreZ = _sunDz < 0f ? Reach : Ring;
        var sideX = Ring + blocksX + Reach;
        var sideZ = Ring + blocksZ + Reach;
        if (_sideX * _sideZ < sideX * sideZ)
        {
            _pixels = new MapTerrainPixel[sideX * sideZ];
            _found = new bool[sideX * sideZ];
            _heights = new int[sideX * sideZ];
        }

        _sideX = sideX;
        _sideZ = sideZ;
        _heights.AsSpan(0, sideX * sideZ).Fill(Unknown);
        _found.AsSpan(0, sideX * sideZ).Clear();
        var originX = worldX - _coreX;
        var originZ = worldZ - _coreZ;
        var innerX = blocksX + (2 * Ring);
        var innerZ = blocksZ + (2 * Ring);
        _maximumHeight = Unknown;
        for (var gz = _coreZ - Ring; gz < _coreZ - Ring + innerZ; gz++)
        {
            for (var gx = _coreX - Ring; gx < _coreX - Ring + innerX; gx++)
            {
                Read(session, originX, originZ, gx, gz);
            }
        }

        var reachRead = false;
        var n = texelsPerBlock;
        var amount = Math.Clamp(Amount, 0f, 1f);
        var grain = MapTopPatterns.Strength * amount;
        var outlineStrength = Outline * amount;
        for (var bz = 0; bz < blocksZ; bz++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                var gx = bx + _coreX;
                var gz = bz + _coreZ;
                var index = (gz * sideX) + gx;
                var blockStart = targetStart + (bz * n * stride) + (bx * n);
                if (!_found[index])
                {
                    FillBlock(target, blockStart, stride, n, default);
                    continue;
                }

                var pixel = _pixels[index];
                var color = SeasonalTerrainColor.Resolve(pixel.Color, pixel.Season, season);
                var relief = pixel.Relief;
                if (!relief.IsKnown || color.A == 0 || paint.Look == MapLook.Flat)
                {
                    FillBlock(target, blockStart, stride, n, MapShading.Paint(pixel, color, paint));
                    continue;
                }

                var height = relief.Height;
                var north = Higher(gx, gz - 1, height);
                var south = Higher(gx, gz + 1, height);
                var west = Higher(gx - 1, gz, height);
                var east = Higher(gx + 1, gz, height);
                var nw = Corner(west, north, Higher(gx - 1, gz - 1, height));
                var ne = Corner(east, north, Higher(gx + 1, gz - 1, height));
                var sw = Corner(west, south, Higher(gx - 1, gz + 1, height));
                var se = Corner(east, south, Higher(gx + 1, gz + 1, height));
                var outlineN = Rise(gx, gz - 1, height) >= OutlineRise;
                var outlineS = Rise(gx, gz + 1, height) >= OutlineRise;
                var outlineW = Rise(gx - 1, gz, height) >= OutlineRise;
                var outlineE = Rise(gx + 1, gz, height) >= OutlineRise;
                var bakedSun = relief.Sun / 255f;
                var shadowEdge = amount > 0f && IsShadowEdge(gx, gz, relief.Sun);
                var occluded = amount > 0f && (nw < 1f || ne < 1f || sw < 1f || se < 1f);
                if (amount <= 0f)
                {
                    outlineN = outlineS = outlineW = outlineE = false;
                }

                // The texture's grain, on dry tops only: under water the recorded block is the floor.
                var pattern = relief.WaterDepth == 0 && MapTopPatterns.TryGet(relief.Content, out var found) ? found : null;
                var turn = pattern is null ? 0 : MapTopPatterns.OrientationAt(worldX + bx, worldZ + bz);
                if (!occluded && !shadowEdge && !outlineN && !outlineS && !outlineW && !outlineE)
                {
                    var plain = MapShading.Paint(pixel, color, paint);
                    if (pattern is null)
                    {
                        FillBlock(target, blockStart, stride, n, plain);
                        continue;
                    }

                    for (var tz = 0; tz < n; tz++)
                    {
                        for (var tx = 0; tx < n; tx++)
                        {
                            target[blockStart + (tz * stride) + tx] = MapTopPatterns.Apply(plain, MapTopPatterns.Factor(pattern, tx, tz, n, grain, turn));
                        }
                    }

                    continue;
                }

                if (shadowEdge && !reachRead)
                {
                    ReadReach(session, originX, originZ);
                    reachRead = true;
                }

                for (var tz = 0; tz < n; tz++)
                {
                    var fz = (tz + 0.5f) / n;
                    var row = blockStart + (tz * stride);
                    for (var tx = 0; tx < n; tx++)
                    {
                        var fx = (tx + 0.5f) / n;
                        var ao = 1f + ((Bilinear(nw, ne, sw, se, fx, fz) - 1f) * amount);
                        var sun = shadowEdge ? bakedSun + ((SunAt(gx + fx, gz + fz, height, bakedSun) - bakedSun) * amount) : bakedSun;
                        var sides = ((tz == 0 && outlineN) ? 1 : 0) + ((tz == n - 1 && outlineS) ? 1 : 0)
                            + ((tx == 0 && outlineW) ? 1 : 0) + ((tx == n - 1 && outlineE) ? 1 : 0);
                        var edge = sides == 0 ? 1f : 1f - (outlineStrength * EdgeShare(n, sides));

                        var painted = MapShading.PaintDetail(pixel, color, paint, sun, ao, edge);
                        target[row + tx] = pattern is null ? painted : MapTopPatterns.Apply(painted, MapTopPatterns.Factor(pattern, tx, tz, n, grain, turn));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Paints each block as one texel: what <see cref="Paint"/> draws across the block at four texels
    /// a block (with all of its detail), averaged. Zoomed out, the map shows these averaged again
    /// (<see cref="PaintedTileCache"/>), so every zoom shows the same picture made smaller, as
    /// Diorama's mipmaps do, instead of a picture painted anew from averaged heights and colours.
    /// <para>
    /// Worked out per block rather than texel by texel, which would cost sixteen times as much:
    /// the light is linear in the corner occlusion (<see cref="MapShading.PaintDetail"/>), and the
    /// bilinear blend of the four corners averages to their mean; an outline darkens one row of four
    /// texels by <see cref="Outline"/> (or of two by half as much), a side's share of the block either
    /// way; grain averages to its pattern's mean; and the sun shares already recorded for each block
    /// are what the texels' own rays average to. What stays approximate is the colour curve on top,
    /// which bends the mean of a corner's texels by about a level.
    /// </para>
    /// </summary>
    public void PaintMeans(
        IExploredMapReadSession session,
        int worldX,
        int worldZ,
        int blocks,
        in MapPaint paint,
        MapSeason season,
        Rgba32[] target,
        int targetStart,
        int stride)
    {
        var light = LiveSun.Current;
        _sunDx = light.Dx;
        _sunDz = light.Dz;
        _coreX = _sunDx < 0f ? Reach : Ring;
        _coreZ = _sunDz < 0f ? Reach : Ring;
        var sideX = Ring + blocks + Reach;
        var sideZ = Ring + blocks + Reach;
        if (_sideX * _sideZ < sideX * sideZ)
        {
            _pixels = new MapTerrainPixel[sideX * sideZ];
            _found = new bool[sideX * sideZ];
            _heights = new int[sideX * sideZ];
        }

        _sideX = sideX;
        _sideZ = sideZ;
        _heights.AsSpan(0, sideX * sideZ).Fill(Unknown);
        _found.AsSpan(0, sideX * sideZ).Clear();
        var originX = worldX - _coreX;
        var originZ = worldZ - _coreZ;
        _maximumHeight = Unknown;
        for (var gz = _coreZ - Ring; gz < _coreZ + blocks + Ring; gz++)
        {
            for (var gx = _coreX - Ring; gx < _coreX + blocks + Ring; gx++)
            {
                Read(session, originX, originZ, gx, gz);
            }
        }

        var grain = MapTopPatterns.Strength;
        for (var bz = 0; bz < blocks; bz++)
        {
            var row = targetStart + (bz * stride);
            for (var bx = 0; bx < blocks; bx++)
            {
                var gx = bx + _coreX;
                var gz = bz + _coreZ;
                var index = (gz * sideX) + gx;
                if (!_found[index])
                {
                    target[row + bx] = default;
                    continue;
                }

                var pixel = _pixels[index];
                var color = SeasonalTerrainColor.Resolve(pixel.Color, pixel.Season, season);
                var relief = pixel.Relief;
                if (!relief.IsKnown || color.A == 0 || paint.Look == MapLook.Flat)
                {
                    target[row + bx] = MapShading.Paint(pixel, color, paint);
                    continue;
                }

                var height = relief.Height;
                var north = Higher(gx, gz - 1, height);
                var south = Higher(gx, gz + 1, height);
                var west = Higher(gx - 1, gz, height);
                var east = Higher(gx + 1, gz, height);
                var ao = (Corner(west, north, Higher(gx - 1, gz - 1, height))
                    + Corner(east, north, Higher(gx + 1, gz - 1, height))
                    + Corner(west, south, Higher(gx - 1, gz + 1, height))
                    + Corner(east, south, Higher(gx + 1, gz + 1, height))) / 4f;
                var edge = 1f - (Outline * OutlinedShare(
                    Rise(gx, gz - 1, height) >= OutlineRise,
                    Rise(gx, gz + 1, height) >= OutlineRise,
                    Rise(gx - 1, gz, height) >= OutlineRise,
                    Rise(gx + 1, gz, height) >= OutlineRise));
                var painted = ao >= 1f && edge >= 1f
                    ? MapShading.Paint(pixel, color, paint)
                    : MapShading.PaintDetail(pixel, color, paint, relief.Sun / 255f, ao, edge);
                if (grain > 0f && relief.WaterDepth == 0 && MapTopPatterns.TryGet(relief.Content, out var pattern))
                {
                    painted = MapTopPatterns.Apply(painted, MapTopPatterns.MeanFactor(pattern, grain));
                }

                target[row + bx] = painted;
            }
        }
    }

    /// <summary>
    /// How much of a full outline a texel along <paramref name="sides"/> outlined sides takes. Four
    /// texels a side: the whole outline, a row of texels being the outline. Two a side: a texel
    /// stands for a quarter of the four-a-side block, of which a side's outline darkens half, and two
    /// sides' outlines three texels in four; so the block averages as it does at four a side.
    /// </summary>
    private static float EdgeShare(int texelsPerBlock, int sides) =>
        texelsPerBlock >= 4 ? 1f : sides == 1 ? 0.5f : 0.75f;

    /// <summary>
    /// The share of a block's texels, four a side, that lie along an outlined side: a row of four
    /// for each side, a corner texel shared by two sides counted once.
    /// </summary>
    internal static float OutlinedShare(bool north, bool south, bool west, bool east)
    {
        var sides = (north ? 1 : 0) + (south ? 1 : 0) + (west ? 1 : 0) + (east ? 1 : 0);
        var shared = ((north && west) ? 1 : 0) + ((north && east) ? 1 : 0) + ((south && west) ? 1 : 0) + ((south && east) ? 1 : 0);
        return ((4 * sides) - shared) / 16f;
    }

    private void Read(IExploredMapReadSession session, int originX, int originZ, int gx, int gz)
    {
        var index = (gz * _sideX) + gx;
        if (session.TryGetExploredTerrainPixel(originX + gx, originZ + gz, out var pixel))
        {
            _pixels[index] = pixel;
            _found[index] = true;
            if (pixel.Relief.IsKnown)
            {
                _heights[index] = pixel.Relief.Height;
                _maximumHeight = Math.Max(_maximumHeight, pixel.Relief.Height);
            }
        }
    }

    /// <summary>Reads the heights toward the sun, past the core and its ring.</summary>
    private void ReadReach(IExploredMapReadSession session, int originX, int originZ)
    {
        // Everything but the core and its ring, which were read first.
        for (var gz = 0; gz < _sideZ; gz++)
        {
            for (var gx = 0; gx < _sideX; gx++)
            {
                if (!IsInner(gx, gz))
                {
                    Read(session, originX, originZ, gx, gz);
                }
            }
        }
    }

    private bool IsInner(int gx, int gz) =>
        gx >= _coreX - Ring && gx < _sideX - (_coreX == Ring ? Reach - Ring : 0)
        && gz >= _coreZ - Ring && gz < _sideZ - (_coreZ == Ring ? Reach - Ring : 0);

    private int HeightAt(int gx, int gz) =>
        (uint)gx < (uint)_sideX && (uint)gz < (uint)_sideZ ? _heights[(gz * _sideX) + gx] : Unknown;

    private bool Higher(int gx, int gz, int height)
    {
        var other = HeightAt(gx, gz);
        return other != Unknown && other > height;
    }

    private int Rise(int gx, int gz, int height)
    {
        var other = HeightAt(gx, gz);
        return other == Unknown ? 0 : other - height;
    }

    /// <summary>
    /// True when a shadow's edge may cross this block: its recorded sun is partial, or a known
    /// neighbour's differs from it.
    /// </summary>
    private bool IsShadowEdge(int gx, int gz, byte sun)
    {
        if (sun != _shadowByte && sun != byte.MaxValue)
        {
            return true;
        }

        for (var dz = -1; dz <= 1; dz++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var x = gx + dx;
                var z = gz + dz;
                if ((dx != 0 || dz != 0) && (uint)x < (uint)_sideX && (uint)z < (uint)_sideZ)
                {
                    var index = (z * _sideX) + x;
                    if (_found[index] && _pixels[index].Relief.IsKnown && _pixels[index].Relief.Sun != sun)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Traces one ray from a point on a block's top toward the sun (ReliefCalculator's: +X / +Z,
    /// 38 degrees up). Blocked: 0. Above everything around: 1. Out of reach first: the recorded share.
    /// </summary>
    private float SunAt(float x, float z, int height, float recorded)
    {
        var startY = height + 1f;
        for (var travelled = RayStep; travelled <= Reach; travelled += RayStep)
        {
            var rayY = startY + (travelled * _sunRise);
            if (rayY > _maximumHeight + 1)
            {
                return 1f;
            }

            var cx = (int)MathF.Floor(x + (_sunDx * travelled));
            var cz = (int)MathF.Floor(z + (_sunDz * travelled));
            if ((uint)cx >= (uint)_sideX || (uint)cz >= (uint)_sideZ)
            {
                return recorded;
            }

            var other = _heights[(cz * _sideX) + cx];
            if (other != Unknown && other + 1 > rayY)
            {
                return _shadowFloor;
            }
        }

        return recorded;
    }

    internal static float Corner(bool side1, bool side2, bool diagonal)
    {
        if (side1 && side2)
        {
            return AoLevels[0];
        }

        return AoLevels[3 - (side1 ? 1 : 0) - (side2 ? 1 : 0) - (diagonal ? 1 : 0)];
    }

    private static float Bilinear(float a, float b, float c, float d, float fx, float fz)
    {
        var top = a + ((b - a) * fx);
        var bottom = c + ((d - c) * fx);
        return top + ((bottom - top) * fz);
    }

    private static void FillBlock(Rgba32[] target, int start, int stride, int n, Rgba32 color)
    {
        for (var tz = 0; tz < n; tz++)
        {
            target.AsSpan(start + (tz * stride), n).Fill(color);
        }
    }
}

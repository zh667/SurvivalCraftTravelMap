using System.Numerics;
using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Settings;
using SurvivalcraftTravelMap.UI;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

/// <summary>
/// Zooming out shows the detailed picture made smaller (2026-12-08): a block's texel is what the
/// detailed fill draws across it, averaged, and coarser texels average those again.
/// </summary>
[Collection("Map top patterns")]
public sealed class PaintedTileCacheTests
{
    private const int Ground = 64;
    private static readonly MapPaint Shaded = MapPaint.For(MapLook.Shaded, 1f, 1f, tintPerFrame: true);
    private static readonly PaintedTileCache.PaintKey Key = new(Shaded, default, 0, 0f);

    /// <summary>Steps, pits and ridges: corners, outlines and their mix, all in the sun.</summary>
    private static MapTerrainPixel? Hilly(int x, int z)
    {
        var height = Ground + ((x * 7) + (z * 3)) % 5 + (x % 9 == 0 ? 3 : 0) - (z % 11 == 0 ? 2 : 0);
        var color = new Rgba32((byte)(70 + (x * 5 % 60)), (byte)(110 + (z * 3 % 50)), 60, 255);
        return new MapTerrainPixel(color, TerrainHeightShading.Neutral, default, new MapRelief(MapRelief.EncodeHeight(height), 255, 255, 0, 0, 8));
    }

    private static Rgba32[] PaintDetailed(Func<int, int, MapTerrainPixel?> terrain, int blocks, int n)
    {
        var target = new Rgba32[blocks * n * blocks * n];
        using var session = new Session(terrain);
        new MapDetailPainter().Paint(session, 0, 0, blocks, n, Shaded, default, target, 0, blocks * n);
        return target;
    }

    private static Rgba32 MeanOfBlock(Rgba32[] detailed, int blocks, int n, int bx, int bz)
    {
        int r = 0, g = 0, b = 0;
        for (var tz = 0; tz < n; tz++)
        {
            for (var tx = 0; tx < n; tx++)
            {
                var c = detailed[(((bz * n) + tz) * blocks * n) + (bx * n) + tx];
                r += c.R;
                g += c.G;
                b += c.B;
            }
        }

        var count = n * n;
        return new Rgba32((byte)(r / count), (byte)(g / count), (byte)(b / count), 255);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    public void A_block_mean_is_the_detailed_blocks_average(int n)
    {
        LiveSun.Current = MapLight.Fixed;
        const int blocks = 24;
        var detailed = PaintDetailed(Hilly, blocks, n);
        var means = new Rgba32[blocks * blocks];
        using (var session = new Session(Hilly))
        {
            new MapDetailPainter().PaintMeans(session, 0, 0, blocks, Shaded, default, means, 0, blocks);
        }

        var worst = 0;
        var total = 0L;
        for (var bz = 1; bz < blocks - 1; bz++)
        {
            for (var bx = 1; bx < blocks - 1; bx++)
            {
                var expected = MeanOfBlock(detailed, blocks, n, bx, bz);
                var actual = means[(bz * blocks) + bx];
                var difference = Math.Max(Math.Abs(expected.R - actual.R), Math.Max(Math.Abs(expected.G - actual.G), Math.Abs(expected.B - actual.B)));
                worst = Math.Max(worst, difference);
                total += (expected.R + expected.G + expected.B) - (actual.R + actual.G + actual.B);
            }
        }

        // The colour curve bends a corner's mean a little; the picture as a whole keeps its brightness.
        Assert.True(worst <= 4, $"worst channel difference {worst}");
        Assert.True(Math.Abs(total / (double)((blocks - 2) * (blocks - 2) * 3)) < 0.75, $"mean difference {total / (double)((blocks - 2) * (blocks - 2) * 3):0.00}");
    }

    [Fact]
    public void Outlined_share_counts_a_shared_corner_once()
    {
        Assert.Equal(0f, MapDetailPainter.OutlinedShare(false, false, false, false));
        Assert.Equal(4 / 16f, MapDetailPainter.OutlinedShare(true, false, false, false));
        Assert.Equal(7 / 16f, MapDetailPainter.OutlinedShare(true, false, true, false));
        Assert.Equal(8 / 16f, MapDetailPainter.OutlinedShare(true, true, false, false));
        Assert.Equal(12 / 16f, MapDetailPainter.OutlinedShare(true, true, true, true));
    }

    [Fact]
    public void Halving_averages_premultiplied_texels()
    {
        var half = PaintedTileCache.Average(new Rgba32(200, 100, 0, 255), default, default, new Rgba32(100, 100, 100, 255));
        Assert.Equal(new Rgba32(75, 50, 25, 128), half);
        Assert.Equal(default, PaintedTileCache.Average(default, default, default, default));
    }

    [Fact]
    public void Each_level_halves_the_one_before()
    {
        LiveSun.Current = MapLight.Fixed;
        var cache = new PaintedTileCache(1L << 20);
        using var session = new Session(Hilly);
        var level0 = cache.Get(session, 0, 0, 1, Key, 0)!;
        var level0Copy = (Rgba32[])level0.Clone();
        var expected = level0Copy;
        for (var level = 1; level <= PaintedTileCache.TopLevel; level++)
        {
            expected = PaintedTileCache.Halve(expected, PaintedTileCache.LevelSide(level - 1));
            Assert.Equal(expected, cache.Get(session, 0, 0, 1, Key, level));
        }

        Assert.Equal(1, cache.PaintCount);
        Assert.Single(cache.Get(session, 0, 0, 1, Key, PaintedTileCache.TopLevel)!);
    }

    [Fact]
    public void A_tile_is_painted_again_only_when_it_or_the_paint_changes()
    {
        LiveSun.Current = MapLight.Fixed;
        var cache = new PaintedTileCache(1L << 20);
        using var session = new Session(Hilly);
        cache.Get(session, 2, 3, 7, Key, 1);
        cache.Get(session, 2, 3, 7, Key, 4);
        Assert.Equal(1, cache.PaintCount);

        cache.Get(session, 2, 3, 8, Key, 1);
        Assert.Equal(2, cache.PaintCount);

        cache.Get(session, 2, 3, 8, Key with { Grain = 0.5f }, 1);
        Assert.Equal(3, cache.PaintCount);

        // A finer level than the tile was kept from paints it again; a coarser one does not.
        cache.Get(session, 2, 3, 8, Key with { Grain = 0.5f }, 0);
        Assert.Equal(4, cache.PaintCount);
        cache.Get(session, 2, 3, 8, Key with { Grain = 0.5f }, 5);
        Assert.Equal(4, cache.PaintCount);
    }

    [Fact]
    public void Unexplored_tiles_are_empty_and_the_budget_drops_the_least_recent()
    {
        LiveSun.Current = MapLight.Fixed;
        using (var nothing = new Session((_, _) => null))
        {
            Assert.Null(new PaintedTileCache(1L << 20).Get(nothing, 0, 0, 1, Key, 0));
        }

        var cache = new PaintedTileCache(100_000);
        using var session = new Session(Hilly);
        for (var x = 0; x < 12; x++)
        {
            cache.Get(session, x, 0, 1, Key, 0);
        }

        Assert.True(cache.Bytes <= 100_000, $"{cache.Bytes} bytes");
        var painted = cache.PaintCount;
        cache.Get(session, 11, 0, 1, Key, 0);
        Assert.Equal(painted, cache.PaintCount);
        cache.Get(session, 0, 0, 1, Key, 0);
        Assert.Equal(painted + 1, cache.PaintCount);
    }

    [Fact]
    public void Zooming_out_shows_the_same_picture_made_smaller()
    {
        LiveSun.Current = MapLight.Fixed;
        var source = new TerrainSource(Hilly);
        var model = new MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions.ForLargeMap(LargeMapDetail.Standard, phone: false))
        {
            RefillTimestampProvider = static () => 0L,
            FillScheduler = static work =>
            {
                work();
                return Task.CompletedTask;
            },
            LookSource = static () => MapLook.Shaded,
        };

        Rgba32[,] Fill(float blocksPerPixel)
        {
            var transform = new MapTransform(new Vector2(256f, 256f), blocksPerPixel, new Vector2(400f, 300f));
            var time = 0.0;
            for (var frame = 0; frame < 4096 && (frame == 0 || model.DirtyCellCount > 0); frame++)
            {
                model.Update(source, transform, 1f, time += 1.0);
            }

            Assert.Equal(0, model.DirtyCellCount);
            var span = 128;
            var size = span / model.TexelBlocks;
            var picture = new Rgba32[size, size];
            for (var z = 0; z < size; z++)
            {
                for (var x = 0; x < size; x++)
                {
                    var texelX = (int)((192 + (x * model.TexelBlocks) - model.OriginX) / model.TexelBlocks);
                    var texelZ = (int)((192 + (z * model.TexelBlocks) - model.OriginZ) / model.TexelBlocks);
                    picture[x, z] = model.Pixels[(texelZ * model.TextureSize) + texelX];
                }
            }

            return picture;
        }

        var close = Fill(1f);
        Assert.Equal(1, model.TexelBlocks);
        var far = Fill(4f);
        var step = model.TexelBlocks;
        Assert.True(step >= 2, $"{step} blocks a texel");
        for (var z = 0; z < far.GetLength(1); z++)
        {
            for (var x = 0; x < far.GetLength(0); x++)
            {
                int r = 0, g = 0, b = 0;
                for (var dz = 0; dz < step; dz++)
                {
                    for (var dx = 0; dx < step; dx++)
                    {
                        var c = close[(x * step) + dx, (z * step) + dz];
                        r += c.R;
                        g += c.G;
                        b += c.B;
                    }
                }

                var count = step * step;
                var expected = new Rgba32((byte)((r + (count / 2)) / count), (byte)((g + (count / 2)) / count), (byte)((b + (count / 2)) / count), 255);
                var actual = far[x, z];
                Assert.True(
                    Math.Abs(expected.R - actual.R) <= 1 && Math.Abs(expected.G - actual.G) <= 1 && Math.Abs(expected.B - actual.B) <= 1,
                    $"texel {x},{z}: {actual} for the close picture's average {expected}");
            }
        }
    }

    private sealed class TerrainSource(Func<int, int, MapTerrainPixel?> terrain) : IExploredMapPixelSource, IExploredMapTileVersionSource
    {
        public long MutationVersion => 1;

        public long GetTileMutationVersion(int tileX, int tileZ) => 1;

        public IExploredMapReadSession BeginReadSession() => new Session(terrain);
    }

    private sealed class Session(Func<int, int, MapTerrainPixel?> terrain) : IExploredMapReadSession, IExploredMapAggregateReadSession
    {
        public bool TryGetExploredPixel(int worldX, int worldZ, out Rgba32 color)
        {
            var found = TryGetExploredTerrainPixel(worldX, worldZ, out var pixel);
            color = pixel.Color;
            return found;
        }

        public bool TryGetExploredTerrainPixel(int worldX, int worldZ, out MapTerrainPixel pixel)
        {
            var value = terrain(worldX, worldZ);
            pixel = value ?? default;
            return value.HasValue;
        }

        public bool TryGetExploredRegion(int worldX, int worldZ, int width, int height, out Rgba32 color) =>
            TryGetExploredPixel(worldX, worldZ, out color);

        public void Dispose()
        {
        }
    }
}

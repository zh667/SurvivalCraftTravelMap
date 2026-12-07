using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Settings;
using SurvivalcraftTravelMap.UI;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

/// <summary>Runs alone: the grain tests set MapTopPatterns' statics, which every map picture reads.</summary>
[CollectionDefinition("Map top patterns", DisableParallelization = true)]
public sealed class MapTopPatternsCollection;

[Collection("Map top patterns")]
public sealed class MapDetailPainterTests
{
    private const int Ground = 64;
    private const int Blocks = 16;
    private const int N = 4;
    private static readonly Rgba32 Grass = new(90, 140, 60, 255);
    private static readonly MapPaint Shaded = MapPaint.For(MapLook.Shaded, 1f, 1f, tintPerFrame: true);

    private static MapTerrainPixel Pixel(int height, byte sun = 255) =>
        new(Grass, TerrainHeightShading.Neutral, default, new MapRelief(MapRelief.EncodeHeight(height), sun, 255, 0, 0, 8));

    private static Rgba32[] Paint(Func<int, int, MapTerrainPixel?> terrain, MapPaint? paint = null)
    {
        var target = new Rgba32[Blocks * N * Blocks * N];
        using var session = new Session(terrain);
        new MapDetailPainter().Paint(session, 0, 0, Blocks, N, paint ?? Shaded, default, target, 0, Blocks * N);
        return target;
    }

    private static Rgba32 Texel(Rgba32[] texels, int blockX, int blockZ, int tx, int tz) =>
        texels[(((blockZ * N) + tz) * Blocks * N) + (blockX * N) + tx];

    private static int Brightness(Rgba32 c) => c.R + c.G + c.B;

    [Fact]
    public void Open_flat_ground_is_one_colour_per_block_as_before()
    {
        var texels = Paint((_, _) => Pixel(Ground));
        var expected = MapShading.Paint(Pixel(Ground), Grass, Shaded);

        Assert.All(texels, texel => Assert.Equal(expected, texel));
    }

    [Fact]
    public void Unexplored_blocks_stay_transparent()
    {
        var texels = Paint((x, _) => x < 8 ? Pixel(Ground) : null);

        Assert.Equal(default, Texel(texels, 9, 3, 2, 2));
        Assert.NotEqual(default, Texel(texels, 3, 3, 2, 2));
    }

    [Fact]
    public void A_shadow_edge_runs_through_a_block_instead_of_along_its_border()
    {
        // A ten-high pillar at (7, 7); the sun stands toward +X / +Z, so its shadow falls toward
        // -X / -Z. Block (4, 5) is on the shadow's edge (its recorded sun is partial): its texel
        // nearest the pillar's diagonal is shaded, its far corner is not.
        var texels = Paint((x, z) => (x, z) switch
        {
            (7, 7) => Pixel(Ground + 10),
            (4, 5) => Pixel(Ground, sun: 128),
            _ => Pixel(Ground),
        });

        var shaded = Texel(texels, 4, 5, tx: 3, tz: 0);
        var lit = Texel(texels, 4, 5, tx: 0, tz: 3);
        Assert.True(Brightness(shaded) < Brightness(lit) * 0.8, $"{shaded} vs {lit}");
        Assert.Equal(MapShading.Paint(Pixel(Ground), Grass, Shaded), lit);
    }

    [Fact]
    public void A_step_of_two_draws_an_outline_on_the_low_side_and_shades_the_corner()
    {
        // Ground two blocks higher from x = 8 on: block (7, 3) has the step on its east side.
        var texels = Paint((x, _) => Pixel(x >= 8 ? Ground + 2 : Ground));

        var atStep = Texel(texels, 7, 3, tx: 3, tz: 1);
        var middle = Texel(texels, 7, 3, tx: 1, tz: 1);
        var away = Texel(texels, 7, 3, tx: 0, tz: 1);
        var open = Texel(texels, 5, 3, tx: 1, tz: 1);
        Assert.True(Brightness(atStep) < Brightness(middle) * 0.7, $"{atStep} vs {middle}");
        Assert.True(Brightness(middle) < Brightness(away), $"{middle} vs {away}");
        Assert.True(Brightness(away) < Brightness(open), $"{away} vs {open}");

        // The top of the step is open: nothing stands higher round it.
        Assert.Equal(MapShading.Paint(Pixel(Ground + 2), Grass, Shaded), Texel(texels, 9, 3, 0, 1));
    }

    [Fact]
    public void Detail_comes_in_gradually_from_none_to_whole()
    {
        Func<int, int, MapTerrainPixel?> step = (x, _) => Pixel(x >= 8 ? Ground + 2 : Ground);
        Rgba32[] At(float amount)
        {
            var target = new Rgba32[Blocks * N * Blocks * N];
            using var session = new Session(step);
            new MapDetailPainter { Amount = amount }.Paint(session, 0, 0, Blocks, N, Shaded, default, target, 0, Blocks * N);
            return target;
        }

        var none = At(0f);
        var half = At(0.5f);
        var whole = At(1f);

        // None: the block beside the step is one plain colour, as one texel a block draws it.
        var plain = MapShading.Paint(Pixel(Ground), Grass, Shaded);
        Assert.Equal(plain, Texel(none, 7, 3, 3, 1));
        Assert.Equal(plain, Texel(none, 7, 3, 0, 1));

        // Half way the outline is between none and whole.
        var outline = (Brightness(Texel(none, 7, 3, 3, 1)), Brightness(Texel(half, 7, 3, 3, 1)), Brightness(Texel(whole, 7, 3, 3, 1)));
        Assert.True(outline.Item1 > outline.Item2 && outline.Item2 > outline.Item3, outline.ToString());
    }

    [Fact]
    public void The_large_map_fades_detail_in_from_2_5_to_5_screen_pixels_a_block_in_quarter_steps()
    {
        // Read in blocks per screen pixel, so the detail comes in at the same size on any interface scale.
        var large = new MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions.ForLargeMap(LargeMapDetail.Standard));
        Assert.Equal(0f, large.DetailAmount(0.4f));
        Assert.Equal(0.5f, large.DetailAmount(0.3f));
        Assert.Equal(0.25f, large.DetailAmount(0.36f));
        Assert.Equal(1f, large.DetailAmount(0.2f));
        Assert.Equal(1f, large.DetailAmount(0.15f));

        // The mini map's closest zoom is 0.5: its detail stays whole there.
        Assert.Equal(1f, new MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions.MiniMap).DetailAmount(0.5f));
    }

    [Fact]
    public void A_one_block_step_shades_the_corner_without_an_outline()
    {
        var texels = Paint((x, _) => Pixel(x >= 8 ? Ground + 1 : Ground));

        var atStep = Texel(texels, 7, 3, tx: 3, tz: 1);
        var away = Texel(texels, 7, 3, tx: 0, tz: 1);
        Assert.True(Brightness(atStep) < Brightness(away));
        Assert.True(Brightness(atStep) > Brightness(away) * 0.7, $"{atStep} vs {away}");
    }

    [Fact]
    public void The_flat_look_paints_whole_blocks()
    {
        var flat = MapPaint.For(MapLook.Flat, 1f, 1f, tintPerFrame: true);
        var texels = Paint((x, _) => Pixel(x >= 8 ? Ground + 2 : Ground), flat);

        Assert.Equal(Texel(texels, 7, 3, 0, 1), Texel(texels, 7, 3, 3, 1));
    }

    [Fact]
    public void The_large_map_draws_a_block_four_texels_across_when_zoomed_in_with_light_and_shade()
    {
        var model = CreateModel(MapLook.Shaded);
        var source = new Source((_, _) => Pixel(Ground));

        model.Update(source, new MapTransform(default, 0.25f, new Vector2(400f, 300f), 0f), 1f, 0.0);
        Assert.Equal(4, model.TexelsPerBlock);
        Assert.Equal(1, model.TexelBlocks);
        Assert.Equal(model.TextureSize / 4, model.SpanBlocks);

        // Half as far in, half the texels: no finer than the screen shows them.
        model.Update(source, new MapTransform(default, 0.5f, new Vector2(400f, 300f), 0f), 1f, 0.5);
        model.Update(source, new MapTransform(default, 0.5f, new Vector2(400f, 300f), 0f), 1f, 0.75);
        Assert.Equal(2, model.TexelsPerBlock);

        // Zoomed out, a texel is a block or more again (once the zoom has settled).
        model.Update(source, new MapTransform(default, 2f, new Vector2(400f, 300f), 0f), 1f, 1.0);
        model.Update(source, new MapTransform(default, 2f, new Vector2(400f, 300f), 0f), 1f, 2.0);
        Assert.Equal(1, model.TexelsPerBlock);
    }

    [Fact]
    public void The_mini_map_draws_a_block_two_texels_across_at_its_closest_zoom()
    {
        var model = new MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions.MiniMap)
        {
            RefillTimestampProvider = static () => 0L,
            LookSource = static () => MapLook.Shaded,
            SeasonSource = static () => default,
        };
        var source = new Source((_, _) => Pixel(Ground));

        model.Update(source, new MapTransform(default, 0.5f, new Vector2(160f, 160f), 0f), 1f, 0.0);
        Assert.Equal(2, model.TexelsPerBlock);
        Assert.True(model.TextureSize <= MiniMapTerrainTextureModel.MaxTextureSize);

        model.Update(source, new MapTransform(default, 1f, new Vector2(160f, 160f), 0f), 1f, 1.0);
        model.Update(source, new MapTransform(default, 1f, new Vector2(160f, 160f), 0f), 1f, 2.0);
        Assert.Equal(1, model.TexelsPerBlock);
    }

    [Fact]
    public void The_night_glow_layer_never_takes_the_detailed_fill()
    {
        // The detailed fill paints the terrain; on the glow layer, added over the map at night, it
        // washed the close zoom out (isolated sun run, 2026-12-07). Without torches the layer stays empty.
        var model = CreateModel(MapLook.Shaded);
        model.Painter = MapShading.Glow;
        var source = new Source((_, _) => Pixel(Ground));
        var transform = new MapTransform(default, 0.25f, new Vector2(200f, 150f), 0f);
        for (var time = 0.0; time < 300.0 && (time == 0.0 || model.DirtyCellCount > 0); time += 1.0)
        {
            model.Update(source, transform, 1f, time);
        }

        Assert.Equal(1, model.TexelsPerBlock);
        Assert.All(model.Pixels, texel => Assert.Equal(default, texel));
    }

    [Fact]
    public void The_flat_look_keeps_a_texel_per_block()
    {
        var model = CreateModel(MapLook.Flat);
        model.Update(new Source((_, _) => Pixel(Ground)), new MapTransform(default, 0.25f, new Vector2(400f, 300f), 0f), 1f, 0.0);

        Assert.Equal(1, model.TexelsPerBlock);
    }

    [Fact]
    public void A_detailed_buffer_fills_with_the_detail_painters_texels()
    {
        var model = CreateModel(MapLook.Shaded);
        var source = new Source((x, _) => Pixel(x >= 8 ? Ground + 2 : Ground));
        var transform = new MapTransform(new Vector2(8f, 3f), 0.25f, new Vector2(200f, 150f), 0f);
        for (var time = 0.0; time < 300.0 && (time == 0.0 || model.DirtyCellCount > 0); time += 1.0)
        {
            model.Update(source, transform, 1f, time);
        }

        Assert.Equal(0, model.DirtyCellCount);
        Assert.Equal(4, model.TexelsPerBlock);
        var size = model.TextureSize;
        Rgba32 At(float worldX, float worldZ) =>
            model.Pixels[((int)((worldZ - model.OriginZ) * 4) * size) + (int)((worldX - model.OriginX) * 4)];

        // Block 7 has the step on its east side: its east texels carry the outline.
        Assert.True(Brightness(At(7.9f, 3.4f)) < Brightness(At(7.1f, 3.4f)) * 0.8);
        Assert.Equal(At(5.1f, 3.4f), At(5.9f, 3.4f));
    }

    [Fact]
    public void The_oblique_view_draws_tops_like_the_view_from_above_and_south_faces_a_block_at_a_time()
    {
        // Flat ground, a 2-block step east of x = 8 (an outline on block 7's east side), and a 3-block
        // terrace north of z = 10 whose south face shows.
        static int Height(int x, int z) => z >= 10 ? Ground + 3 : x >= 8 ? Ground + 2 : Ground;
        var source = new Source((x, z) => Pixel(Height(x, z)));
        var transform = new MapTransform(new Vector2(8f, 8f), 0.25f, new Vector2(200f, 150f), 0f);
        var above = CreateModel(MapLook.Shaded);
        var oblique = CreateModel(MapLook.Oblique);
        oblique.ObliqueSource = static () => true;
        foreach (var model in new[] { above, oblique })
        {
            for (var time = 0.0; time < 300.0 && (time == 0.0 || model.DirtyCellCount > 0); time += 1.0)
            {
                model.Update(source, transform, 1f, time);
            }

            Assert.Equal(0, model.DirtyCellCount);
            Assert.Equal(4, model.TexelsPerBlock);
        }

        static Rgba32 At(MiniMapTerrainTextureModel model, float x, float planeZ) =>
            model.Pixels[((int)MathF.Floor((planeZ - model.OriginZ) * 4) * model.TextureSize) + (int)MathF.Floor((x - model.OriginX) * 4)];
        float Lift(int height) => ObliqueProjection.Slope * (height + 1 - ObliqueProjection.ReferenceHeight);

        // A top is the same texels, moved up the picture by its height.
        foreach (var (x, z) in new[] { (5.1f, 3.4f), (7.1f, 3.4f), (7.9f, 3.4f), (9.6f, 3.9f), (4.4f, 12.6f) })
        {
            Assert.Equal(At(above, x, z), At(oblique, x, z + Lift(Height((int)x, (int)z))));
        }

        // The terrace's south face: under its top edge, three blocks of side, each darker at its foot.
        var edge = 10 + Lift(Ground + 3);
        // (A texel shows what its centre does: these points sit well inside their texels' faces.)
        var top = At(oblique, 4.4f, edge + 0.3f);
        var high = At(oblique, 4.4f, edge - 0.2f);
        var low = At(oblique, 4.4f, edge - (ObliqueProjection.Slope * 0.8f));
        var next = At(oblique, 4.4f, edge - ObliqueProjection.Slope - 0.2f);
        Assert.True(Brightness(high) < Brightness(top), $"{high} {top}");
        Assert.True(Brightness(low) < Brightness(high), $"{low} {high}");
        Assert.True(Brightness(low) < Brightness(next), $"{low} {next}");
    }

    [Fact]
    public void Switching_zoom_look_and_place_keeps_the_buffer_filling()
    {
        // The lab's sequence at a screen of 1536 x 760: shaded at 1/4, at 1/2, then flat 90 blocks away.
        var look = MapLook.Shaded;
        var model = CreateModel(() => look);
        var source = new Source((x, _) => Pixel(Ground + ((x >> 3) & 3)));
        var time = 0.0;
        void Fill(Vector2 center, float zoom)
        {
            var transform = new MapTransform(center, zoom, new Vector2(1536f, 760f), 0f);
            var start = time;
            do
            {
                time += 0.1;
                model.Update(source, transform, 1f, time);
            }
            while ((model.DirtyCellCount > 0 || time - start < 1.0) && time - start < 200.0);
            Assert.True(model.DirtyCellCount == 0, $"{model.DirtyCellCount} cells left at {center} x{zoom} {look}: {model.TextureSize} / {model.TexelsPerBlock}");
        }

        Fill(new Vector2(2730f, 2714f), 0.25f);
        Assert.Equal(4, model.TexelsPerBlock);
        Fill(new Vector2(2730f, 2714f), 0.5f);
        look = MapLook.Flat;
        Fill(new Vector2(2818f, 2706f), 0.25f);
        Assert.Equal(1, model.TexelsPerBlock);
        look = MapLook.Shaded;
        Fill(new Vector2(2818f, 2706f), 0.25f);
        Fill(new Vector2(2754f, 2682f), 0.5f);
    }

    [Fact]
    public void A_top_texture_is_measured_as_patches_relative_to_its_mean()
    {
        // A 32 x 32 sheet of 2 x 2 slots of 16 pixels; slot 3 (bottom right) is dark on its left
        // half (60) and light on its right (180).
        var pixels = new Rgba32[32 * 32];
        for (var y = 16; y < 32; y++)
        {
            for (var x = 16; x < 32; x++)
            {
                var v = (byte)(x < 24 ? 60 : 180);
                pixels[(y * 32) + x] = new Rgba32(v, v, v, 255);
            }
        }

        Assert.True(MapTopPatterns.TryMeasure(pixels, 32, 32, 2, 3, out var pattern));
        Assert.Equal(0.5f, pattern[0], 3);
        Assert.Equal(0.5f, pattern[1], 3);
        Assert.Equal(1.5f, pattern[2], 3);
        Assert.Equal(1.5f, pattern[15], 3);

        // Halved: 1 + 0.5 * (f - 1). Two texels a block average two patches each.
        Assert.Equal(0.75f, MapTopPatterns.Factor(pattern, 0, 0, 4, 0.5f), 3);
        Assert.Equal(0.5f, MapTopPatterns.Factor(pattern, 0, 1, 2, 1f), 3);
        Assert.Equal(1.5f, MapTopPatterns.Factor(pattern, 1, 0, 2, 1f), 3);
        Assert.Equal(1f, MapTopPatterns.Factor(pattern, 0, 0, 1, 1f), 3);

        // Turned: flipped across (1), down (2), transposed (4).
        Assert.Equal(1.5f, MapTopPatterns.Factor(pattern, 0, 0, 4, 1f, 1), 3);
        Assert.Equal(0.5f, MapTopPatterns.Factor(pattern, 0, 0, 4, 1f, 2), 3);
        Assert.Equal(1.5f, MapTopPatterns.Factor(pattern, 0, 3, 4, 1f, 4), 3);
        var turns = new HashSet<int>();
        for (var x = 0; x < 64; x++) turns.Add(MapTopPatterns.OrientationAt(x, 7));
        Assert.Equal(8, turns.Count);

        // A slot that is mostly holes (slot 0, all transparent) is a plant: no pattern.
        Assert.False(MapTopPatterns.TryMeasure(pixels, 32, 32, 2, 0, out _));
    }

    [Fact]
    public void Texture_grain_varies_a_block_around_its_own_colour_only_when_switched_on()
    {
        var pattern = new float[16];
        for (var i = 0; i < 16; i++)
        {
            pattern[i] = i % 2 == 0 ? 0.8f : 1.2f;
        }

        MapTopPatterns.Set(new Dictionary<int, float[]> { [8] = pattern });
        try
        {
            MapTopPatterns.Strength = 0f;
            var plain = Paint((_, _) => Pixel(Ground));
            Assert.Equal(Texel(plain, 3, 3, 0, 0), Texel(plain, 3, 3, 1, 0));

            MapTopPatterns.Strength = 1f;
            var grainy = Paint((_, _) => Pixel(Ground));
            var flat = MapShading.Paint(Pixel(Ground), Grass, Shaded);
            var dark = int.MaxValue;
            var light = int.MinValue;
            for (var tz = 0; tz < N; tz++)
            {
                for (var tx = 0; tx < N; tx++)
                {
                    dark = Math.Min(dark, Brightness(Texel(grainy, 3, 3, tx, tz)));
                    light = Math.Max(light, Brightness(Texel(grainy, 3, 3, tx, tz)));
                }
            }

            Assert.True(dark < Brightness(flat) && Brightness(flat) < light, $"{dark} {flat} {light}");
            var mean = 0.0;
            for (var tz = 0; tz < N; tz++)
            {
                for (var tx = 0; tx < N; tx++)
                {
                    mean += Brightness(Texel(grainy, 3, 3, tx, tz));
                }
            }

            Assert.InRange(mean / (N * N), Brightness(flat) - 2, Brightness(flat) + 2);
        }
        finally
        {
            MapTopPatterns.Strength = 0f;
            MapTopPatterns.Set(new Dictionary<int, float[]>());
        }
    }

    private static MiniMapTerrainTextureModel CreateModel(MapLook look) => CreateModel(() => look);

    private static MiniMapTerrainTextureModel CreateModel(Func<MapLook> look) =>
        new(MiniMapTerrainTextureOptions.ForLargeMap(LargeMapDetail.Standard))
        {
            RefillTimestampProvider = static () => 0L,
            FillScheduler = static work =>
            {
                work();
                return Task.CompletedTask;
            },
            LookSource = look,
            SeasonSource = static () => default,
        };

    private sealed class Source(Func<int, int, MapTerrainPixel?> terrain) : IExploredMapPixelSource
    {
        public IExploredMapReadSession BeginReadSession() => new Session(terrain);
    }

    private sealed class Session(Func<int, int, MapTerrainPixel?> terrain) : IExploredMapReadSession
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

        public void Dispose()
        {
        }
    }
}

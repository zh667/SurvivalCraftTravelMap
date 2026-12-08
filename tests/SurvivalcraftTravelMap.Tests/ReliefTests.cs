using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Persistence;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

public sealed class ReliefTests
{
    private const int Size = TerrainChunkCoordinate.Size;
    private static readonly Rgba32 Grass = new(60, 120, 40, 255);

    private static ReliefCalculator Flat(int height = 64)
    {
        var calculator = new ReliefCalculator();
        for (var gz = 0; gz < ReliefCalculator.GridSize; gz++)
        {
            for (var gx = 0; gx < ReliefCalculator.GridSize; gx++)
            {
                calculator.SetColumn(gx, gz, height, 0);
            }
        }

        return calculator;
    }

    private static (byte[] Sun, byte[] Sky, byte[] Glow) Compute(ReliefCalculator calculator)
    {
        var sun = new byte[Size * Size];
        var sky = new byte[Size * Size];
        var glow = new byte[Size * Size];
        calculator.Compute(sun, sky, glow);
        return (sun, sky, glow);
    }

    private static int G(int local) => ReliefCalculator.Before + local;

    [Fact]
    public void Flat_open_ground_is_fully_sunlit_and_sees_the_whole_sky()
    {
        var (sun, sky, glow) = Compute(Flat());

        Assert.All(sun, value => Assert.Equal(byte.MaxValue, value));
        Assert.All(sky, value => Assert.Equal(byte.MaxValue, value));
        Assert.All(glow, value => Assert.Equal(0, value));
    }

    [Fact]
    public void A_tower_toward_the_sun_shades_the_ground_behind_it_and_not_in_front()
    {
        // The sun stands toward +X / +Z: a 20-block tower at local (10, 10) shades (6, 6), not (13, 13).
        var calculator = Flat();
        calculator.SetColumn(G(10), G(10), 84, 0);

        var (sun, _, _) = Compute(calculator);

        Assert.True(sun[(6 * Size) + 6] < 128, $"behind the tower: {sun[(6 * Size) + 6]}");
        Assert.Equal(byte.MaxValue, sun[(13 * Size) + 13]);
    }

    [Fact]
    public void A_pit_sees_less_sky_than_open_ground()
    {
        var calculator = Flat();
        for (var dz = -3; dz <= 3; dz++)
        {
            for (var dx = -3; dx <= 3; dx++)
            {
                if (dx != 0 || dz != 0)
                {
                    calculator.SetColumn(G(8 + dx), G(8 + dz), 74, 0);
                }
            }
        }

        var (_, sky, _) = Compute(calculator);

        Assert.True(sky[(8 * Size) + 8] < 128, $"pit sky {sky[(8 * Size) + 8]}");
        Assert.True(sky[(0 * Size) + 15] > 230, $"open corner sky {sky[(0 * Size) + 15]}");
    }

    [Fact]
    public void A_torch_lights_the_ground_around_it_fading_with_distance()
    {
        var calculator = Flat();
        calculator.SetColumn(G(12), G(12), 64, 14);

        var (_, _, glow) = Compute(calculator);

        Assert.Equal(14, glow[(12 * Size) + 12]);
        Assert.True(glow[(12 * Size) + 9] is > 0 and < 14);
        Assert.Equal(0, glow[(0 * Size) + 0]);
    }

    [Fact]
    public void Columns_of_unloaded_chunks_block_nothing()
    {
        var calculator = Flat();
        for (var gz = 0; gz < ReliefCalculator.GridSize; gz++)
        {
            for (var gx = G(Size); gx < ReliefCalculator.GridSize; gx++)
            {
                calculator.SetColumn(gx, gz, ReliefCalculator.Unknown, 0);
            }
        }

        var (sun, _, _) = Compute(calculator);

        Assert.All(sun, value => Assert.Equal(byte.MaxValue, value));
    }

    [Fact]
    public void Codec_round_trips_relief_and_older_versions_have_none()
    {
        var tile = new MapTile(2, -3);
        var relief = new MapRelief(MapRelief.EncodeHeight(71), 200, 150, 4, 9, 300);
        tile.SetRegion(5, 6, 1, 1, [Grass], [TerrainHeightShading.Neutral], [0], [relief]);
        using var stream = new MemoryStream();
        TileCodec.Write(stream, tile);

        stream.Position = 0;
        Assert.True(TileCodec.Read(stream).TryGetTerrainPixel(5, 6, out var pixel));
        Assert.Equal(relief, pixel.Relief);
        Assert.Equal(71, pixel.Relief.Height);

        var v5 = TileCodec.Read(LegacyTileFormat.Convert(stream.ToArray(), 5));
        Assert.True(v5.TryGetTerrainPixel(5, 6, out var old));
        Assert.False(old.Relief.IsKnown);
        Assert.False(v5.IsRegionFullyReliefTracked(0, 0, Size, Size));
    }

    [Fact]
    public void Zoomed_out_regions_average_the_relief_of_pixels_that_have_it()
    {
        var tile = new MapTile(0, 0);
        tile.SetRegion(
            0,
            0,
            2,
            1,
            [Grass, Grass],
            [TerrainHeightShading.Neutral, TerrainHeightShading.Neutral],
            [0, 0],
            [new MapRelief(MapRelief.EncodeHeight(60), 0, 100, 0, 0, 2), new MapRelief(MapRelief.EncodeHeight(70), 254, 200, 0, 10, 2)]);

        var snapshot = tile.CreateVersionedSnapshot().Snapshot;
        Assert.True(snapshot.TryGetExploredTerrainRegion(0, 0, 2, 2, out var pixel));

        Assert.Equal(65, pixel.Relief.Height);
        Assert.Equal(127, pixel.Relief.Sun);
        Assert.Equal(150, pixel.Relief.Sky);
        Assert.Equal(5, pixel.Relief.Glow);
    }

    [Fact]
    public void Crowns_record_the_ground_under_them_through_their_trunk_but_bushes_and_log_walls_do_not()
    {
        const int Leaves = 12;
        const int Log = 9;
        const int Dirt = 2;
        var source = new FakeTerrainMapSource(topHeight: 64, defaultContent: Dirt);
        source.FoliageContents.Add(Leaves);
        source.TrunkContents.Add(Log);
        for (var z = 0; z < Size; z++)
        {
            for (var x = 0; x < Size; x++)
            {
                for (var y = 65; y < 80; y++)
                {
                    source.SetContent(x, y, z, 0);
                }
            }
        }

        void Column(int x, int z, params int[] fromGroundUp)
        {
            for (var i = 0; i < fromGroundUp.Length; i++)
            {
                source.SetContent(x, 65 + i, z, fromGroundUp[i]);
            }

            source.SetTopHeight(x, z, 64 + fromGroundUp.Length);
        }

        Column(1, 1, Log, Log, Log, Leaves, Leaves, Leaves);      // a crown over its trunk
        Column(3, 3, 0, 0, 0, 0, Leaves, Leaves);                 // a crown over open ground
        Column(5, 5, Leaves, Leaves);                             // a bush on the ground
        Column(7, 7, Log, Log, Log, Log, Log, Log);               // a trunk above its crown...
        source.SetContent(8, 70, 7, Leaves);                      // ...with leaves beside it
        Column(9, 9, Log, Log, Log, Log, Log, Log);               // a log wall: no leaves
        Column(11, 11, Leaves, 0, Log, Leaves);                   // a branch over a low leaf

        var sampler = new TerrainMapSampler(source, TerrainMapSamplerTests.CreatePixelData());
        var relief = new MapRelief[Size * Size];
        Assert.True(sampler.TrySampleChunk(
            new TerrainChunkCoordinate(0, 0),
            new Rgba32[Size * Size],
            new byte[Size * Size],
            new byte[Size * Size],
            relief));

        MapRelief At(int x, int z) => relief[(z * Size) + x];
        Assert.Equal(64, At(1, 1).GroundHeight);
        Assert.Equal(70, At(1, 1).Height);
        Assert.Equal(64, At(3, 3).GroundHeight);
        Assert.False(At(5, 5).HasGroundBelow);
        Assert.Equal(64, At(7, 7).GroundHeight);
        Assert.False(At(9, 9).HasGroundBelow);
        Assert.Equal(65, At(11, 11).GroundHeight);
        Assert.False(At(14, 14).HasGroundBelow);
    }

    [Fact]
    public void Water_records_its_depth_and_the_floor_beneath()
    {
        var source = new FakeTerrainMapSource(topHeight: 64, defaultContent: 18);
        for (var z = 0; z < Size; z++)
        {
            for (var x = 0; x < Size; x++)
            {
                source.SetContent(x, 60, z, 7);
                for (var y = 59; y > 0; y--)
                {
                    source.SetContent(x, y, z, 3);
                }
            }
        }

        var sampler = new TerrainMapSampler(source, TerrainMapSamplerTests.CreatePixelData());
        var relief = new MapRelief[Size * Size];
        Assert.True(sampler.TrySampleChunk(
            new TerrainChunkCoordinate(0, 0),
            new Rgba32[Size * Size],
            new byte[Size * Size],
            new byte[Size * Size],
            relief));

        Assert.All(relief, r =>
        {
            Assert.Equal(4, r.WaterDepth);
            Assert.Equal(7, r.Content);
            Assert.Equal(64, r.Height);
        });
    }

    [Fact]
    public void Recorder_records_relief_and_re_records_areas_saved_without_it()
    {
        using var directory = new TemporaryDirectory();
        var store = new ExplorationTileStore(directory.Path);
        var recorder = new ExplorationRecorder(
            new TerrainMapSampler(new FakeTerrainMapSource(defaultContent: 1), TerrainMapSamplerTests.CreatePixelData()),
            store);
        var chunk = new TerrainChunkCoordinate(0, 0);

        using (var lease = store.AcquireMutation(0, 0))
        {
            lease.Tile.SetRegion(0, 0, Size, Size, Enumerable.Repeat(Grass, Size * Size).ToArray(),
                Enumerable.Repeat(TerrainHeightShading.Neutral, Size * Size).ToArray(),
                Enumerable.Repeat(MapSeasonCode.Create(MapSeasonKind.Fixed, false, 0), Size * Size).ToArray());
        }

        Assert.False(recorder.IsChunkFullyExplored(chunk));
        Assert.Equal(ExplorationRecordResult.Recorded, recorder.RecordChunk(chunk));
        Assert.True(recorder.IsChunkFullyExplored(chunk));
        Assert.True(store.GetOrLoad(0, 0).TryGetTerrainPixel(3, 3, out var pixel));
        Assert.True(pixel.Relief.IsKnown);
        Assert.Equal(1, pixel.Relief.Content);
    }
}

public sealed class ProvisionalReliefTests
{
    private const int Size = TerrainChunkCoordinate.Size;

    private sealed class UnusedTerrain(Func<TerrainChunkCoordinate, bool> loaded) : ITerrainMapSource
    {
        public Func<TerrainChunkCoordinate, bool> Loaded { get; set; } = loaded;

        public int SurfaceReads { get; private set; }

        public bool IsColumnReady(int x, int z) => Loaded(TerrainChunkCoordinate.FromWorld(x, z));

        public bool IsChunkSurfaceReady(TerrainChunkCoordinate chunk) => Loaded(chunk);

        public int GetTopHeight(int x, int z) => 64;

        public int GetContent(int x, int y, int z) => y <= 64 ? 1 : 0;

        public int GetSeasonalTemperature(int x, int z) => 8;

        public int GetSeasonalHumidity(int x, int z) => 8;

        public bool TryGetSurfaceColumn(int x, int z, out int height, out int emittedLight)
        {
            SurfaceReads++;
            emittedLight = 0;
            height = 64;
            return Loaded(TerrainChunkCoordinate.FromWorld(x, z));
        }
    }

    private static (ExplorationTileStore Store, ExplorationRecorder Recorder, ReliefBaker Baker) Map(TemporaryDirectory directory)
    {
        var terrain = new FakeTerrainMapSource(topHeight: 64, defaultContent: 1);
        // A 56-block, 9-wide tower in chunk (2, 2); the sun stands toward +X / +Z, so its shadow falls
        // toward -X / -Z, across into chunks (1, 1) and (0, 0).
        for (var z = 37; z < 46; z++)
        {
            for (var x = 37; x < 46; x++)
            {
                terrain.SetTopHeight(x, z, 120);
            }
        }

        var store = new ExplorationTileStore(directory.Path);
        var recorder = new ExplorationRecorder(new TerrainMapSampler(terrain, TerrainMapSamplerTests.CreatePixelData()), store);
        return (store, recorder, new ReliefBaker(store, _ => 0));
    }

    private static byte SunAt(ExplorationTileStore store, int x, int z)
    {
        Assert.True(store.GetOrLoad(0, 0).TryGetTerrainPixel(x, z, out var pixel));
        return pixel.Relief.Sun;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shadows_cross_chunks_and_do_not_depend_on_the_order_chunks_were_recorded(bool reversed)
    {
        using var directory = new TemporaryDirectory();
        var (store, recorder, baker) = Map(directory);
        var chunks = Enumerable.Range(0, 5).SelectMany(cz => Enumerable.Range(0, 5).Select(cx => new TerrainChunkCoordinate(cx, cz))).ToList();
        if (reversed)
        {
            chunks.Reverse();
        }

        foreach (var chunk in chunks)
        {
            Assert.Equal(ExplorationRecordResult.Recorded, recorder.RecordChunk(chunk));
            baker.MarkRecorded(chunk);
            baker.BakePending(int.MaxValue);
        }

        Assert.True(SunAt(store, 30, 30) < 128, $"shadow of the tower: {SunAt(store, 30, 30)}");
        Assert.True(SunAt(store, 15, 15) < 128, $"shadow crossing into chunk (0, 0): {SunAt(store, 15, 15)}");
        Assert.Equal(byte.MaxValue, SunAt(store, 52, 52));
        // (1, 1) sees explored land as far as its rays reach; (0, 0) borders unexplored land.
        Assert.False(store.GetOrLoad(0, 0).IsChunkReliefProvisional(16, 16));
        Assert.True(store.GetOrLoad(0, 0).IsChunkReliefProvisional(0, 0));
    }

    [Fact]
    public void A_chunk_worked_out_before_the_land_around_it_was_explored_is_finished_when_it_is()
    {
        using var directory = new TemporaryDirectory();
        var (store, recorder, baker) = Map(directory);
        var corner = new TerrainChunkCoordinate(1, 1);

        recorder.RecordChunk(corner);
        baker.MarkRecorded(corner);
        baker.BakePending(int.MaxValue);
        Assert.True(store.GetOrLoad(0, 0).IsChunkReliefProvisional(16, 16));
        Assert.Equal(byte.MaxValue, SunAt(store, 30, 30));

        foreach (var chunk in Enumerable.Range(0, 5).SelectMany(cz => Enumerable.Range(0, 5).Select(cx => new TerrainChunkCoordinate(cx, cz))))
        {
            if (chunk == corner)
            {
                continue;
            }

            recorder.RecordChunk(chunk);
            baker.MarkRecorded(chunk);
        }

        baker.BakePending(int.MaxValue);
        Assert.False(store.GetOrLoad(0, 0).IsChunkReliefProvisional(16, 16));
        Assert.True(SunAt(store, 30, 30) < 128);
    }

    [Fact]
    public void Unloaded_neighbours_are_taken_at_the_chunk_edge_height_not_as_open_ground()
    {
        // A pit: the chunk at 50, the loaded ground around it at 64. With the neighbours unloaded,
        // the pit's edge columns see their own height outside, not a drop to nothing.
        var calculator = new ReliefCalculator();
        for (var gz = 0; gz < ReliefCalculator.GridSize; gz++)
        {
            for (var gx = 0; gx < ReliefCalculator.GridSize; gx++)
            {
                var inside = gx >= ReliefCalculator.Before && gx < ReliefCalculator.Before + Size
                    && gz >= ReliefCalculator.Before && gz < ReliefCalculator.Before + Size;
                calculator.SetColumn(gx, gz, inside ? 50 : ReliefCalculator.Unknown, 0);
            }
        }

        var sun = new byte[Size * Size];
        var sky = new byte[Size * Size];
        calculator.Compute(sun, sky, new byte[Size * Size]);

        Assert.False(calculator.Complete);
        Assert.All(sky, value => Assert.Equal(byte.MaxValue, value));
    }

    // 2026-12-09: a chunk recorded again while the player slept (grass and water ticking over)
    // showed with no shadow or torch light until the baker caught up: a square flashing light.
    private static (MapRelief[] Relief, Rgba32[] Colors, byte[] Shades, byte[] Seasons) Chunk(byte sun, byte sky, byte glow, int height = 64)
    {
        var relief = Enumerable.Repeat(new MapRelief(MapRelief.EncodeHeight(height), sun, sky, 0, glow, 2), Size * Size).ToArray();
        return (relief, Enumerable.Repeat(new Rgba32(60, 120, 40, 255), Size * Size).ToArray(), new byte[Size * Size], new byte[Size * Size]);
    }

    private static void Record(MapTile tile, (MapRelief[] Relief, Rgba32[] Colors, byte[] Shades, byte[] Seasons) chunk, bool complete, out bool changed) =>
        changed = tile.SetRegion(0, 0, Size, Size, chunk.Colors, chunk.Shades, chunk.Seasons, chunk.Relief, reliefComplete: complete);

    [Fact]
    public void A_chunk_recorded_again_unchanged_keeps_its_light_and_its_version()
    {
        var tile = new MapTile(0, 0);
        Record(tile, Chunk(255, 255, 0), complete: false, out var first);
        Assert.True(first);
        Assert.True(tile.IsChunkReliefProvisional(0, 0));

        // The baker works the light out.
        Record(tile, Chunk(90, 140, 12), complete: true, out _);
        Assert.False(tile.IsChunkReliefProvisional(0, 0));
        var version = tile.Version;

        // Sampled again with placeholder light, nothing else different: nothing happens.
        Record(tile, Chunk(255, 255, 0), complete: false, out var again);
        Assert.False(again);
        Assert.Equal(version, tile.Version);
        Assert.False(tile.IsChunkReliefProvisional(0, 0));
        Assert.True(tile.TryGetTerrainPixel(3, 4, out var pixel));
        Assert.Equal((90, 140, 12), (pixel.Relief.Sun, pixel.Relief.Sky, pixel.Relief.Glow));
    }

    [Fact]
    public void A_changed_chunk_keeps_its_last_light_until_baked_again()
    {
        var tile = new MapTile(0, 0);
        Record(tile, Chunk(255, 255, 0), complete: false, out _);
        Record(tile, Chunk(90, 140, 12), complete: true, out _);
        var version = tile.Version;

        // A block was built: the height changed, the light is a placeholder again.
        Record(tile, Chunk(255, 255, 0, height: 66), complete: false, out var changed);
        Assert.True(changed);
        Assert.True(tile.Version > version);
        Assert.True(tile.IsChunkReliefProvisional(0, 0));
        Assert.True(tile.TryGetTerrainPixel(3, 4, out var pixel));
        Assert.Equal(66, pixel.Relief.Height);
        Assert.Equal((90, 140, 12), (pixel.Relief.Sun, pixel.Relief.Sky, pixel.Relief.Glow));
    }

    [Fact]
    public void A_chunk_never_recorded_takes_the_placeholder_light()
    {
        var tile = new MapTile(0, 0);
        Record(tile, Chunk(255, 255, 0), complete: false, out var changed);
        Assert.True(changed);
        Assert.True(tile.TryGetTerrainPixel(3, 4, out var pixel));
        Assert.Equal((255, 255, 0), (pixel.Relief.Sun, pixel.Relief.Sky, pixel.Relief.Glow));
    }

    [Fact]
    public void A_finished_record_always_counts_even_when_unchanged()
    {
        var tile = new MapTile(0, 0);
        Record(tile, Chunk(90, 140, 12), complete: true, out _);
        var version = tile.Version;
        Record(tile, Chunk(90, 140, 12), complete: true, out var changed);
        Assert.True(changed);
        Assert.True(tile.Version > version);
    }

}

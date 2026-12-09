using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Persistence;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

/// <summary>
/// Before 3.0.0 a chunk's edge pixels took the neighbouring chunk's height with its snow layer on:
/// flat snowfields were recorded with a one-block step along every chunk edge, a 16-block grid on
/// the map (user report, 2026-12-09). Tiles recorded since 2.9.1 hold the heights to work those
/// shades out again.
/// </summary>
public sealed class SnowSeamRepairTests
{
    private const int Size = MapTile.Size;
    private const int Ground = 64;
    private static readonly Rgba32 Snow = new(235, 240, 245, 255);

    /// <summary>The shade the old sampler gave a pixel of flat snowy ground: one block up across each chunk edge it sits on.</summary>
    private static byte OldShade(int x, int z) => TerrainHeightShading.Calculate(
        Ground + ((x & 15) == 0 ? 1 : 0),
        Ground + ((z & 15) == 0 ? 1 : 0),
        Ground + ((x & 15) == 15 ? 1 : 0),
        Ground + ((z & 15) == 15 ? 1 : 0),
        Ground);

    private static bool OnChunkEdge(int x, int z) => (x & 15) is 0 or 15 || (z & 15) is 0 or 15;

    /// <summary>Records a whole tile of flat ground at <see cref="Ground"/> the old way.</summary>
    private static void RecordFlat(MapTile tile, bool snow, Func<int, int, byte>? shade = null)
    {
        var colors = new Rgba32[Size * Size];
        var shades = new byte[Size * Size];
        var seasons = new byte[Size * Size];
        var relief = new MapRelief[Size * Size];
        for (var z = 0; z < Size; z++)
        {
            for (var x = 0; x < Size; x++)
            {
                var i = (z * Size) + x;
                colors[i] = Snow;
                shades[i] = shade?.Invoke(x, z) ?? (snow ? OldShade(x, z) : TerrainHeightShading.Neutral);
                seasons[i] = MapSeasonCode.Create(MapSeasonKind.Land, snow, -8);
                relief[i] = new MapRelief(MapRelief.EncodeHeight(Ground), byte.MaxValue, byte.MaxValue, 0, 0, 2, 0);
            }
        }

        tile.SetRegion(0, 0, Size, Size, colors, shades, seasons, relief);
    }

    private static byte ShadeAt(MapTile tile, int x, int z)
    {
        Assert.True(tile.TryGetTerrainPixel(x, z, out var pixel));
        return pixel.HeightShade;
    }

    [Fact]
    public void The_old_shades_put_a_step_on_every_chunk_edge()
    {
        Assert.NotEqual(TerrainHeightShading.Neutral, OldShade(0, 5));
        Assert.NotEqual(TerrainHeightShading.Neutral, OldShade(15, 5));
        Assert.NotEqual(TerrainHeightShading.Neutral, OldShade(5, 16));
        Assert.Equal(TerrainHeightShading.Neutral, OldShade(5, 5));
    }

    [Fact]
    public void Chunk_edges_inside_a_tile_are_flat_again_and_the_tile_redraws()
    {
        var tile = new MapTile(0, 0);
        RecordFlat(tile, snow: true);
        var version = tile.Version;

        Assert.True(tile.RepairSnowSeams());
        Assert.True(tile.Version > version);
        for (var z = 1; z < Size - 1; z++)
        {
            for (var x = 1; x < Size - 1; x++)
            {
                Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(tile, x, z));
            }
        }

        // The tile's own border waits for the tile next to it.
        Assert.Equal(OldShade(0, 5), ShadeAt(tile, 0, 5));
        Assert.Equal(OldShade(63, 5), ShadeAt(tile, 63, 5));

        // Done once, it has nothing more to do.
        version = tile.Version;
        Assert.False(tile.RepairSnowSeams());
        Assert.Equal(version, tile.Version);
    }

    [Fact]
    public void Ground_recorded_without_snow_is_left_as_it_is()
    {
        // Its shades say the edges are steps; without snow there is no reason to doubt them.
        var tile = new MapTile(0, 0);
        RecordFlat(tile, snow: false, shade: OldShade);
        var version = tile.Version;

        Assert.False(tile.RepairSnowSeams());
        Assert.Equal(version, tile.Version);
        Assert.Equal(OldShade(16, 5), ShadeAt(tile, 16, 5));
    }

    [Fact]
    public void A_pixel_recorded_neutral_stays_neutral()
    {
        // Cross plants are recorded Neutral whatever the ground does around them.
        var tile = new MapTile(0, 0);
        RecordFlat(tile, snow: true, shade: (x, z) => x == 16 && z == 5 ? TerrainHeightShading.Neutral : OldShade(x, z));
        var colors = new[] { Snow };
        var seasons = new[] { MapSeasonCode.Create(MapSeasonKind.Land, true, -8) };
        tile.SetRegion(17, 5, 1, 1, colors, [TerrainHeightShading.Neutral], seasons,
            [new MapRelief(MapRelief.EncodeHeight(Ground + 6), byte.MaxValue, byte.MaxValue, 0, 0, 2, 0)]);

        Assert.True(tile.RepairSnowSeams());
        Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(tile, 16, 5));
    }

    [Fact]
    public void The_border_two_tiles_share_is_repaired_on_both_sides()
    {
        var west = new MapTile(0, 0);
        var east = new MapTile(1, 0);
        var south = new MapTile(0, 1);
        RecordFlat(west, snow: true);
        RecordFlat(east, snow: true);
        RecordFlat(south, snow: true);

        Assert.True(MapTile.RepairSnowSeams(west, east, alongX: false));
        Assert.True(MapTile.RepairSnowSeams(west, south, alongX: true));
        for (var i = 1; i < Size - 1; i++)
        {
            Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(west, 63, i));
            Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(east, 0, i));
            Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(west, i, 63));
            Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(south, i, 0));
        }

        // Real steps across the border stay steps: the east tile one block higher.
        var low = new MapTile(4, 4);
        var high = new MapTile(5, 4);
        RecordFlat(low, snow: true);
        RecordFlat(high, snow: true);
        var raised = new MapRelief[Size * Size];
        Array.Fill(raised, new MapRelief(MapRelief.EncodeHeight(Ground + 1), byte.MaxValue, byte.MaxValue, 0, 0, 2, 0));
        var shades = new byte[Size * Size];
        Array.Fill(shades, TerrainHeightShading.Calculate(Ground + 1, Ground + 1, Ground + 1, Ground + 2, Ground + 1));
        high.SetRegion(0, 0, Size, Size, Enumerable.Repeat(Snow, Size * Size).ToArray(), shades,
            Enumerable.Repeat(MapSeasonCode.Create(MapSeasonKind.Land, true, -8), Size * Size).ToArray(), raised);
        MapTile.RepairSnowSeams(low, high, alongX: false);
        Assert.Equal(TerrainHeightShading.Calculate(Ground, Ground, Ground + 1, Ground, Ground), ShadeAt(low, 63, 5));
    }

    [Fact]
    public void An_edge_next_to_unexplored_ground_is_left_as_recorded()
    {
        // The game may have had that ground loaded when the edge was recorded: its shade was read
        // right then and can't be checked now.
        var west = new MapTile(0, 0);
        var east = new MapTile(1, 0);
        RecordFlat(west, snow: true);
        var version = west.Version;

        Assert.False(MapTile.RepairSnowSeams(west, east, alongX: false));
        Assert.Equal(version, west.Version);
        Assert.Equal(OldShade(63, 5), ShadeAt(west, 63, 5));
    }

    [Fact]
    public async Task A_store_repairs_tiles_as_it_reads_them_and_redraws_the_neighbour()
    {
        using var directory = new TemporaryDirectory();
        var store = new ExplorationTileStore(directory.Path);
        foreach (var (tx, tz) in new[] { (0, 0), (1, 0) })
        {
            using var lease = store.AcquireMutation(tx, tz);
            RecordFlat(lease.Tile, snow: true);
        }

        await store.FlushAsync(TestContext.Current.CancellationToken);
        var files = Files(directory.Path);

        // The world opened again: the first tile is repaired inside as it loads.
        var reopened = new ExplorationTileStore(directory.Path);
        var first = reopened.GetOrLoad(0, 0);
        Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(first, 16, 5));
        Assert.Equal(OldShade(63, 5), ShadeAt(first, 63, 5));
        var firstVersion = reopened.GetTileMutationVersion(0, 0);

        // Its neighbour loads: the border between them is repaired and the first tile redraws.
        var second = reopened.GetOrLoad(1, 0);
        Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(second, 0, 5));
        Assert.Equal(TerrainHeightShading.Neutral, ShadeAt(first, 63, 5));
        Assert.True(reopened.GetTileMutationVersion(0, 0) > firstVersion);

        // Nothing was written back: the files still hold what was recorded.
        await reopened.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Equal(files, Files(directory.Path));
    }

    private static Dictionary<string, string> Files(string root) => Directory
        .EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .ToDictionary(path => Path.GetRelativePath(root, path), path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
}

using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Persistence;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

/// <summary>
/// Chunks the game holds loaded show their snow and ice as recorded; only chunks it has let go show
/// the season's prediction (2026-12-09: winter came while the player stayed near, the map showed
/// snow all around, the ground stayed bare until snow fell).
/// </summary>
public sealed class LoadedChunkSeasonTests
{
    private const int Size = TerrainChunkCoordinate.Size;
    private static readonly Rgba32 Grass = new(60, 120, 40, 255);
    private static readonly MapSeason Winter = new(-24, PredictsFreezing: true, SnowFallsOnLoad: true);
    private static readonly MapSeason Summer = new(0, PredictsFreezing: true, SnowFallsOnLoad: true);

    /// <summary>Records local chunk (cx, cz) of a tile as land that freezes below -8, with or without snow seen.</summary>
    private static void RecordLand(MapTile tile, int cx, int cz, bool snowSeen, bool? loaded = null)
    {
        var colors = Enumerable.Repeat(Grass, Size * Size).ToArray();
        var seasons = Enumerable.Repeat(MapSeasonCode.Create(MapSeasonKind.Land, snowSeen, -8), Size * Size).ToArray();
        tile.SetRegion(cx * Size, cz * Size, Size, Size, colors, ReadOnlySpan<byte>.Empty, seasons, ReadOnlySpan<MapRelief>.Empty, loaded: loaded);
    }

    private static bool ShowsSnow(MapTerrainPixel pixel, MapSeason season) =>
        SeasonalTerrainColor.Resolve(pixel.Color, pixel.Season, season) != pixel.Color;

    private static bool TileShowsSnow(MapTile tile, int x, int z, MapSeason season)
    {
        Assert.True(tile.TryGetTerrainPixel(x, z, out var pixel));
        var shown = ShowsSnow(pixel, season);
        Assert.True(tile.CreateVersionedSnapshot().Snapshot.TryGetTerrainPixel(x, z, out var drawn));
        Assert.Equal(shown, ShowsSnow(drawn, season));
        return shown;
    }

    [Fact]
    public void A_loaded_chunk_shows_its_ground_as_recorded_and_a_let_go_one_as_the_season_will_have_it()
    {
        var tile = new MapTile(0, 0);
        RecordLand(tile, 0, 0, snowSeen: false);
        RecordLand(tile, 1, 0, snowSeen: false);

        // Neither marked: winter predicts the snow both will get as they load.
        Assert.True(TileShowsSnow(tile, 3, 3, Winter));
        Assert.True(TileShowsSnow(tile, Size + 3, 3, Winter));

        var version = tile.Version;
        Assert.True(tile.SetChunkLoaded(3, 3, loaded: true));
        Assert.True(tile.Version > version);
        Assert.True(tile.IsChunkLoaded(0, 0));
        Assert.False(TileShowsSnow(tile, 3, 3, Winter));
        Assert.True(TileShowsSnow(tile, Size + 3, 3, Winter));

        // Marking it again changes nothing.
        version = tile.Version;
        Assert.False(tile.SetChunkLoaded(0, 0, loaded: true));
        Assert.Equal(version, tile.Version);

        // Let go: it will snow as it loads again.
        Assert.True(tile.SetChunkLoaded(0, 0, loaded: false));
        Assert.True(TileShowsSnow(tile, 3, 3, Winter));
    }

    [Fact]
    public void Snow_seen_on_a_loaded_chunk_stays_on_the_map_until_it_is_seen_gone()
    {
        var tile = new MapTile(0, 0);
        RecordLand(tile, 0, 0, snowSeen: true, loaded: true);

        // The game thaws a loaded chunk only as its blocks scanner passes, recorded as it happens.
        Assert.True(TileShowsSnow(tile, 5, 5, Summer));
        Assert.True(TileShowsSnow(tile, 5, 5, Winter));
        RecordLand(tile, 0, 0, snowSeen: false, loaded: true);
        Assert.False(TileShowsSnow(tile, 5, 5, Summer));

        // Unloaded snow is predicted to melt in summer.
        RecordLand(tile, 0, 0, snowSeen: true, loaded: false);
        Assert.False(tile.IsChunkLoaded(0, 0));
        Assert.False(TileShowsSnow(tile, 5, 5, Summer));
        Assert.True(TileShowsSnow(tile, 5, 5, Winter));
    }

    [Fact]
    public void Recording_again_as_it_was_but_now_loaded_redraws_only_if_the_seasons_show_it()
    {
        var tile = new MapTile(0, 0);
        RecordLand(tile, 0, 0, snowSeen: false, loaded: false);
        var version = tile.Version;
        RecordLand(tile, 0, 0, snowSeen: false, loaded: true);
        Assert.True(tile.Version > version);

        // Rock and buildings: nothing seasonal, so marking it moves no version.
        var rock = new MapTile(1, 0);
        rock.SetRegion(
            0,
            0,
            Size,
            Size,
            Enumerable.Repeat(Grass, Size * Size).ToArray(),
            ReadOnlySpan<byte>.Empty,
            Enumerable.Repeat(MapSeasonCode.Create(MapSeasonKind.Fixed, false, 0), Size * Size).ToArray(),
            ReadOnlySpan<MapRelief>.Empty);
        version = rock.Version;
        Assert.False(rock.SetChunkLoaded(0, 0, loaded: true));
        Assert.Equal(version, rock.Version);
        Assert.True(rock.IsChunkLoaded(0, 0));
    }

    [Fact]
    public void Marks_for_several_chunks_of_a_tile_redraw_it_once()
    {
        using var directory = new TemporaryDirectory();
        var store = new ExplorationTileStore(directory.Path);
        using (var lease = store.AcquireMutation(0, 0))
        {
            RecordLand(lease.Tile, 0, 0, snowSeen: false);
            RecordLand(lease.Tile, 1, 0, snowSeen: false);
            RecordLand(lease.Tile, 2, 0, snowSeen: false, loaded: true);
        }

        var version = store.GetTileMutationVersion(0, 0);
        Assert.Equal(TileMutationAdmission.Acquired, store.SetChunksLoaded(0, 0, loaded: 0b011, letGo: 0b100));
        Assert.Equal(version + 1, store.GetTileMutationVersion(0, 0));
        Assert.True(store.IsChunkLoaded(0, 0, 0, 0));
        Assert.True(store.IsChunkLoaded(0, 0, Size, 0));
        Assert.False(store.IsChunkLoaded(0, 0, 2 * Size, 0));
    }

    [Fact]
    public void A_loaded_chunk_is_never_saved_as_such()
    {
        var tile = new MapTile(0, 0);
        RecordLand(tile, 0, 0, snowSeen: false, loaded: true);
        var saved = tile.CreateSnapshot();
        Assert.False(saved.IsChunkLoaded(0, 0));
        Assert.True(saved.TryGetTerrainPixel(3, 3, out var pixel));
        Assert.True(ShowsSnow(pixel, Winter));
    }

    [Fact]
    public async Task The_store_keeps_the_mark_when_a_tile_is_dropped_and_read_again()
    {
        using var directory = new TemporaryDirectory();
        var store = new ExplorationTileStore(directory.Path, capacity: 1);
        using (var lease = store.AcquireMutation(0, 0))
        {
            RecordLand(lease.Tile, 0, 0, snowSeen: false);
        }

        await store.FlushAsync(TestContext.Current.CancellationToken);
        var version = store.GetTileMutationVersion(0, 0);
        Assert.Equal(TileMutationAdmission.Acquired, store.SetChunkLoaded(0, 0, 0, 0, loaded: true));
        Assert.True(store.GetTileMutationVersion(0, 0) > version);
        Assert.True(store.IsChunkLoaded(0, 0, 0, 0));
        await store.FlushAsync(TestContext.Current.CancellationToken);

        // Another tile pushes it out of the one-tile cache; read again, it is still marked.
        using (var lease = store.AcquireMutation(5, 5))
        {
            RecordLand(lease.Tile, 0, 0, snowSeen: false);
        }

        await store.FlushAsync(TestContext.Current.CancellationToken);
        var reread = store.GetOrLoad(0, 0);
        Assert.True(reread.IsChunkLoaded(0, 0));
        Assert.True(reread.TryGetTerrainPixel(3, 3, out var pixel));
        Assert.False(ShowsSnow(pixel, Winter));

        // Saved without the mark: a new store (the world opened again) predicts.
        var reopened = new ExplorationTileStore(directory.Path);
        Assert.False(reopened.IsChunkLoaded(0, 0, 0, 0));
        Assert.True(reopened.GetOrLoad(0, 0).TryGetTerrainPixel(3, 3, out var fresh));
        Assert.True(ShowsSnow(fresh, Winter));
    }

    [Fact]
    public void Marking_where_nothing_is_recorded_makes_no_tile()
    {
        using var directory = new TemporaryDirectory();
        var store = new ExplorationTileStore(directory.Path);
        Assert.Equal(TileMutationAdmission.Acquired, store.SetChunkLoaded(3, 4, 16, 0, loaded: true));
        Assert.True(store.IsChunkLoaded(3, 4, 16, 0));
        Assert.False(store.ContainsKnownTile(3, 4));
        Assert.Equal(0, store.Diagnostics.TileMaterializations);

        // A tile made there later starts marked.
        using (var lease = store.AcquireMutation(3, 4))
        {
            Assert.True(lease.Tile.IsChunkLoaded(16, 0));
        }

        Assert.Equal(TileMutationAdmission.Acquired, store.SetChunkLoaded(3, 4, 16, 0, loaded: false));
        Assert.False(store.IsChunkLoaded(3, 4, 16, 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_recorder_marks_a_chunk_loaded_only_once_the_game_has_settled_it(bool settled)
    {
        using var directory = new TemporaryDirectory();
        var store = new ExplorationTileStore(directory.Path);
        var terrain = new FakeTerrainMapSource(defaultContent: 1) { Settled = settled, HoldsSnow = true };
        var recorder = new ExplorationRecorder(
            new TerrainMapSampler(terrain, TerrainMapSamplerTests.CreatePixelData(overrides: new Dictionary<int, BlockPixelData>
            {
                [1] = new BlockPixelData(1, Grass, false),
            })),
            store);

        Assert.Equal(ExplorationRecordResult.Recorded, recorder.RecordChunk(new TerrainChunkCoordinate(1, 0)));
        Assert.Equal(settled, store.IsChunkLoaded(0, 0, 16, 0));
        Assert.True(store.GetOrLoad(0, 0).TryGetTerrainPixel(20, 3, out var pixel));
        Assert.NotEqual(default, pixel.Season);
        Assert.Equal(!settled, ShowsSnow(pixel, Winter));
    }
}

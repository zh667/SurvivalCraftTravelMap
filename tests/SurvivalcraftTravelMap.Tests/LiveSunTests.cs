using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Settings;
using SurvivalcraftTravelMap.UI;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

/// <summary>
/// Shadows follow the game's sun (docs/plans/2026-12-07-live-sun-plan.md). In the map-top-patterns
/// collection, which runs alone: these tests set <see cref="LiveSun.Current"/>, which every map reads.
/// </summary>
[Collection("Map top patterns")]
public sealed class LiveSunTests
{
    private const float Midday = 0.5f;
    private static readonly float MidSummer = 0.5f;
    private const int Ground = 64;
    private static readonly Rgba32 Grass = new(90, 140, 60, 255);

    private static float Degrees(float radians) => radians * 180f / MathF.PI;

    [Fact]
    public void The_sun_rises_east_stands_south_at_midday_and_sets_west()
    {
        var morning = MapLight.ForTime(0.3f, Midday, MidSummer, MidSummer);
        var noon = MapLight.ForTime(0.5f, Midday, MidSummer, MidSummer);
        var evening = MapLight.ForTime(0.7f, Midday, MidSummer, MidSummer);

        // World -X is east (the map draws +X on the left), -Z south.
        Assert.True(morning.Dx < -0.5f, $"morning {morning}");
        Assert.True(noon.Dz < -0.99f, $"noon {noon}");
        Assert.True(evening.Dx > 0.5f, $"evening {evening}");
        Assert.All(new[] { morning, noon, evening }, light => Assert.True(light.Live));
        Assert.Equal(1f, noon.Strength, 3);
    }

    [Fact]
    public void The_midday_sun_stands_high_in_summer_and_low_in_winter()
    {
        var summer = MapLight.ForTime(Midday, Midday, MidSummer, MidSummer);
        var winter = MapLight.ForTime(Midday, Midday, MidSummer + 0.5f, MidSummer);

        Assert.InRange(Degrees(summer.Elevation), 64f, 70f);
        Assert.InRange(Degrees(winter.Elevation), 24f, 30f);
    }

    [Fact]
    public void At_night_the_moon_casts_faint_shadows()
    {
        var midnight = MapLight.ForTime(0f, Midday, MidSummer, MidSummer);

        Assert.True(midnight.Live);
        Assert.Equal(MapLight.MoonStrength, midnight.Strength, 3);
        Assert.True(midnight.Elevation > 0f);
    }

    [Fact]
    public void Near_the_horizon_shadows_fade_out()
    {
        // Sunrise: the sun is on the horizon a quarter day before midday.
        var sunrise = MapLight.ForTime(0.25f, Midday, MidSummer, MidSummer);

        Assert.True(sunrise.Strength < 0.05f, $"{sunrise}");
    }

    [Fact]
    public void The_light_changes_only_when_the_sun_moves_a_step()
    {
        var a = MapLight.ForTime(0.400f, Midday, MidSummer, MidSummer);
        var b = MapLight.ForTime(0.404f, Midday, MidSummer, MidSummer);
        var c = MapLight.ForTime(0.42f, Midday, MidSummer, MidSummer);

        Assert.Equal(a.Key, b.Key);
        Assert.NotEqual(a.Key, c.Key);
        Assert.NotEqual(MapLight.Fixed.Key, a.Key);
    }

    [Fact]
    public void Flat_ground_is_lit_and_keeps_the_neutral_slope_shade()
    {
        var light = MapLight.ForTime(0.4f, Midday, MidSummer, MidSummer);
        var (sun, shade) = Compute(light, (_, _) => Ground);

        Assert.All(sun, value => Assert.Equal(byte.MaxValue, value));
        Assert.All(shade, value => Assert.InRange(value, TerrainHeightShading.Neutral - 2, TerrainHeightShading.Neutral + 2));
    }

    [Fact]
    public void A_tower_throws_its_shadow_away_from_the_sun_as_long_as_the_sun_is_low()
    {
        // Noon in summer: the sun stands south (-Z), 67 degrees up; a tower 20 high throws a shadow
        // about 8.5 blocks long toward +Z (north).
        var light = MapLight.ForTime(Midday, Midday, MidSummer, MidSummer);
        var (sun, _) = Compute(light, (x, z) => x == 32 && z == 20 ? Ground + 20 : Ground);

        Assert.Equal(0, sun[Index(32, 24)]);
        Assert.Equal(0, sun[Index(32, 27)]);
        Assert.Equal(byte.MaxValue, sun[Index(32, 32)]);
        Assert.Equal(byte.MaxValue, sun[Index(32, 16)]);
        Assert.Equal(byte.MaxValue, sun[Index(28, 24)]);
    }

    [Fact]
    public void In_the_morning_the_shadow_falls_west()
    {
        var light = MapLight.ForTime(0.33f, Midday, MidSummer, MidSummer);
        var (sun, _) = Compute(light, (x, z) => x == 20 && z == 32 ? Ground + 20 : Ground);

        // West is +X; the sun stands a little south too, so the shadow drifts a little north.
        var west = Enumerable.Range(28, 9).Min(z => sun[Index(26, z)]);
        Assert.True(west < 64, $"west {west}");
        Assert.Equal(byte.MaxValue, sun[Index(14, 32)]);
    }

    [Fact]
    public void The_shadow_is_cast_by_land_in_the_neighbouring_tile()
    {
        // The tower stands in tile (0, -1), just south of tile (0, 0): at noon its shadow reaches north into it.
        var light = MapLight.ForTime(Midday, Midday, MidSummer, MidSummer);
        var (sun, _) = Compute(light, (x, z) => x == 32 && z == -2 ? Ground + 20 : Ground);

        Assert.Equal(0, sun[Index(32, 2)]);
    }

    [Fact]
    public void Moon_shadows_are_drawn_faint()
    {
        var light = MapLight.ForTime(0f, Midday, MidSummer, MidSummer);
        var (sun, _) = Compute(light, (x, z) => x == 32 && z == 20 ? Ground + 20 : Ground);
        var floor = (int)MathF.Round(255f * light.ShadowFloor);

        Assert.Equal(floor, sun[Index(32, 24)]);
        Assert.InRange(floor, 150, 180);
    }

    [Fact]
    public void A_slope_facing_the_sun_is_brighter_than_one_facing_away()
    {
        // A ridge along X at z = 32: its south face (toward the noon sun) and north face.
        var light = MapLight.ForTime(Midday, Midday, MidSummer + 0.5f, MidSummer);
        var (_, shade) = Compute(light, (_, z) => Ground + Math.Max(0, 8 - Math.Abs(z - 32)));

        Assert.True(shade[Index(10, 28)] > shade[Index(10, 36)] + 10, $"{shade[Index(10, 28)]} vs {shade[Index(10, 36)]}");
    }

    [Fact]
    public void A_tile_keeps_its_light_until_the_new_one_is_worked_out()
    {
        var previous = LiveSun.Current;
        try
        {
            var tile = Tile((x, z) => x == 32 && z == 20 ? Ground + 20 : Ground);
            var source = new TileStoreMapPixelSource(new SingleTile(tile), liveLight: true, liveLightInBackground: false);
            var versions = (IExploredMapTileVersionSource)source;
            var layer = source.LiveLight!;

            LiveSun.Current = MapLight.ForTime(Midday, Midday, MidSummer, MidSummer);
            var before = versions.GetTileMutationVersion(0, 0);
            Assert.Equal(0, layer.PendingCount);
            ReadSun(source, 32, 24);
            Assert.Equal(1, layer.PendingCount);
            Assert.Equal(before, versions.GetTileMutationVersion(0, 0));

            layer.BakeQueued();
            var afterNoon = versions.GetTileMutationVersion(0, 0);
            Assert.NotEqual(before, afterNoon);
            Assert.Equal(0, ReadSun(source, 32, 24));

            // The sun moves on: the old light stays (and the version with it) until worked out again.
            LiveSun.Current = MapLight.ForTime(0.7f, Midday, MidSummer, MidSummer);
            Assert.Equal(afterNoon, versions.GetTileMutationVersion(0, 0));
            Assert.Equal(0, ReadSun(source, 32, 24));
            layer.BakeQueued();
            Assert.NotEqual(afterNoon, versions.GetTileMutationVersion(0, 0));
            Assert.Equal(byte.MaxValue, ReadSun(source, 32, 24));
            var east = Enumerable.Range(16, 9).Min(z => ReadSun(source, 24, z));
            Assert.True(east < 64, $"east {east}");
        }
        finally
        {
            LiveSun.Current = previous;
        }
    }

    [Fact]
    public void Zoomed_far_out_slopes_are_lit_by_the_sun_of_the_moment()
    {
        // Past two blocks a texel the light layer is not worked out; the slopes used to fall back
        // to the recorded north-west light there, so zooming out turned them around.
        var previous = LiveSun.Current;
        try
        {
            // Ground rising toward +X faces -X, where the sun rises.
            var tile = Tile((x, _) => Ground + (x / 2));
            var source = new TileStoreMapPixelSource(new SingleTile(tile), liveLight: true, liveLightInBackground: false);
            int Brightness(MapLight light)
            {
                LiveSun.Current = light;
                var model = new MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions.ForLargeMap(LargeMapDetail.Standard))
                {
                    LookSource = static () => MapLook.Shaded,
                    RefillTimestampProvider = static () => 0L,
                    FillScheduler = static work =>
                    {
                        work();
                        return Task.CompletedTask;
                    },
                };
                var transform = new MapTransform(new System.Numerics.Vector2(32f, 32f), 8f, new System.Numerics.Vector2(200f, 120f));
                for (var frame = 0; frame < 200 && (frame < 2 || model.DirtyCellCount > 0); frame++)
                {
                    model.Update(source, transform, 1f, frame);
                }

                Assert.Equal(8, model.TexelBlocks);
                var texelX = (int)((24 - model.OriginX) / 8);
                var texelZ = (int)((24 - model.OriginZ) / 8);
                var color = model.Pixels[(texelZ * model.TextureSize) + texelX];
                Assert.Equal(byte.MaxValue, color.A);
                return color.R + color.G + color.B;
            }

            var morning = Brightness(MapLight.ForTime(0.3f, Midday, MidSummer, MidSummer));
            var evening = Brightness(MapLight.ForTime(0.7f, Midday, MidSummer, MidSummer));
            Assert.True(morning > evening + 20, $"morning {morning}, evening {evening}");
        }
        finally
        {
            LiveSun.Current = previous;
        }
    }

    [Theory]
    [InlineData(1.6f, 2)]
    [InlineData(8f, 8)]
    public void The_large_map_shows_the_sun_of_the_moment_at_every_zoom(float blocksPerPixel, int texelBlocks)
    {
        // Through the wrapper the game hands the maps (surface or caves), as in the game.
        var previous = LiveSun.Current;
        try
        {
            var tile = Tile((x, _) => Ground + (x / 2));
            var surface = new TileStoreMapPixelSource(new SingleTile(tile), liveLight: true, liveLightInBackground: false);
            var source = new MapViewPixelSource(surface, static () => MapViewMode.Surface, () => surface);
            int Brightness(MapLight light)
            {
                LiveSun.Current = light;
                var model = new MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions.ForLargeMap(LargeMapDetail.Standard))
                {
                    LookSource = static () => MapLook.Shaded,
                    RefillTimestampProvider = static () => 0L,
                    FillScheduler = static work =>
                    {
                        work();
                        return Task.CompletedTask;
                    },
                };
                var transform = new MapTransform(new System.Numerics.Vector2(32f, 32f), blocksPerPixel, new System.Numerics.Vector2(200f, 120f));
                for (var frame = 0; frame < 200 && (frame < 4 || model.DirtyCellCount > 0 || surface.LiveLight!.PendingCount > 0); frame++)
                {
                    model.Update(source, transform, 1f, frame);
                    surface.LiveLight!.BakeQueued();
                }

                Assert.Equal(texelBlocks, model.TexelBlocks);
                var texelX = (int)((24 - model.OriginX) / texelBlocks);
                var texelZ = (int)((24 - model.OriginZ) / texelBlocks);
                var color = model.Pixels[(texelZ * model.TextureSize) + texelX];
                Assert.Equal(byte.MaxValue, color.A);
                return color.R + color.G + color.B;
            }

            var morning = Brightness(MapLight.ForTime(0.3f, Midday, MidSummer, MidSummer));
            var evening = Brightness(MapLight.ForTime(0.7f, Midday, MidSummer, MidSummer));
            Assert.True(morning > evening + 20, $"morning {morning}, evening {evening}");
        }
        finally
        {
            LiveSun.Current = previous;
        }
    }

    [Fact]
    public void Polling_and_far_reads_of_many_tiles_keep_the_light_of_the_tiles_drawn_closely()
    {
        // Zoomed out to two blocks a texel the map polls some 3000 tiles, more than the layer
        // keeps; the polls used to push the worked-out light out, so it was never drawn.
        var previous = LiveSun.Current;
        try
        {
            var stored = new MapTile(0, 0).CreateVersionedSnapshot().Snapshot;
            var tile = Tile((x, z) => x == 32 && z == 20 ? Ground + 20 : Ground);
            var snapshot = tile.CreateVersionedSnapshot().Snapshot;
            var layer = new LiveLightLayer((x, z) => x == 0 && z == 0 ? snapshot : null, static (_, _) => 1L, capacity: 8, background: false);
            LiveSun.Current = MapLight.ForTime(Midday, Midday, MidSummer, MidSummer);

            Assert.False(layer.Resolve(0, 0, snapshot, queue: true).IsLit);
            Assert.Equal(1, layer.BakeQueued());
            var version = layer.GetTileVersion(0, 0);
            Assert.True(layer.Resolve(0, 0, snapshot, queue: true).IsLit);

            for (var x = 1; x < 3_000; x++)
            {
                layer.GetTileVersion(x, 7);
            }

            for (var x = 1; x < 20; x++)
            {
                layer.Resolve(x, 9, stored, queue: false);
            }

            Assert.True(layer.Resolve(0, 0, snapshot, queue: false).IsLit);
            Assert.Equal(version, layer.GetTileVersion(0, 0));
            Assert.Equal(0, layer.PendingCount);
        }
        finally
        {
            LiveSun.Current = previous;
        }
    }

    [Fact]
    public void Tiles_only_seen_from_far_out_are_never_worked_out()
    {
        var previous = LiveSun.Current;
        try
        {
            var tile = Tile((x, z) => x == 32 && z == 20 ? Ground + 20 : Ground);
            var source = new TileStoreMapPixelSource(new SingleTile(tile), liveLight: true, liveLightInBackground: false);
            var versions = (IExploredMapTileVersionSource)source;
            var layer = source.LiveLight!;
            LiveSun.Current = MapLight.ForTime(Midday, Midday, MidSummer, MidSummer);

            // A far zoom polls every tile of its texture and reads them a whole tile a texel.
            for (var x = -40; x < 40; x++)
            {
                for (var z = -40; z < 40; z++)
                {
                    versions.GetTileMutationVersion(x, z);
                }
            }

            using (var session = source.BeginReadSession())
            {
                Assert.True(((IExploredMapAggregateReadSession)session).TryGetExploredTerrainRegion(0, 0, 64, 64, out _));
            }

            Assert.Equal(0, layer.PendingCount);
            var version = versions.GetTileMutationVersion(0, 0);
            Assert.Equal(version, versions.GetTileMutationVersion(0, 0));

            // Drawn closely, it is worked out, and polled again when the sun moves on.
            ReadSun(source, 32, 24);
            Assert.Equal(1, layer.BakeQueued());
            LiveSun.Current = MapLight.ForTime(0.7f, Midday, MidSummer, MidSummer);
            versions.GetTileMutationVersion(0, 0);
            Assert.Equal(1, layer.PendingCount);
        }
        finally
        {
            LiveSun.Current = previous;
        }
    }

    [Fact]
    public void Region_averages_of_a_lit_tile_average_its_lit_pixels()
    {
        var previous = LiveSun.Current;
        try
        {
            var tile = Tile((x, z) => x == 32 && z == 20 ? Ground + 20 : Ground);
            var source = new TileStoreMapPixelSource(new SingleTile(tile), liveLight: true, liveLightInBackground: false);
            LiveSun.Current = MapLight.ForTime(Midday, Midday, MidSummer, MidSummer);
            ReadSun(source, 32, 24);
            source.LiveLight!.BakeQueued();

            using var session = source.BeginReadSession();
            var sum = 0;
            for (var z = 24; z < 28; z++)
            {
                for (var x = 32; x < 36; x++)
                {
                    Assert.True(session.TryGetExploredTerrainPixel(x, z, out var pixel));
                    sum += pixel.Relief.Sun;
                }
            }

            var region = (IExploredMapAggregateReadSession)session;
            Assert.True(region.TryGetExploredTerrainRegion(32, 24, 4, 4, out var average));
            Assert.InRange(average.Relief.Sun, (sum / 16) - 1, (sum / 16) + 1);
            Assert.True(average.Relief.Sun < 255);
        }
        finally
        {
            LiveSun.Current = previous;
        }
    }

    [Fact]
    public void Without_light_of_its_own_a_tile_shows_its_recorded_shadows_faint_by_night()
    {
        var previous = LiveSun.Current;
        try
        {
            var tile = Tile((_, _) => Ground, recordedSun: 0);
            var source = new TileStoreMapPixelSource(new SingleTile(tile), liveLight: true, liveLightInBackground: false);

            LiveSun.Current = MapLight.Fixed;
            Assert.Equal(0, ReadSun(source, 5, 5));

            LiveSun.Current = MapLight.ForTime(0f, Midday, MidSummer, MidSummer);
            Assert.InRange(ReadSun(source, 5, 5), 150, 180);
        }
        finally
        {
            LiveSun.Current = previous;
        }
    }

    [Fact]
    public void The_fixed_sun_leaves_the_recorded_light_alone()
    {
        var previous = LiveSun.Current;
        try
        {
            var tile = Tile((_, _) => Ground, recordedSun: 77);
            var source = new TileStoreMapPixelSource(new SingleTile(tile), liveLight: true, liveLightInBackground: false);
            LiveSun.Current = MapLight.Fixed;

            Assert.Equal(77, ReadSun(source, 5, 5));
            Assert.Equal(0, source.LiveLight!.PendingCount);
        }
        finally
        {
            LiveSun.Current = previous;
        }
    }

    [Fact]
    public async Task Shadows_keep_the_fixed_sun_by_default_and_the_choice_is_saved()
    {
        // Off by default (the user, 2026-12-07): the map's own fixed sun, as Diorama keeps its own.
        Assert.False(new TravelMapSettings().ShadowsFollowSun);
        using var directory = new UiTemporaryDirectory();
        var store = new TravelMapSettingsStore(directory.Path);
        await File.WriteAllTextAsync(store.SettingsPath, "{\"schemaVersion\":3}", TestContext.Current.CancellationToken);
        Assert.False((await store.LoadWithOutcomeAsync(TestContext.Current.CancellationToken)).Settings.ShadowsFollowSun);

        await store.SaveAsync(new TravelMapSettings { ShadowsFollowSun = true }, TestContext.Current.CancellationToken);
        var loaded = await new TravelMapSettingsStore(directory.Path).LoadWithOutcomeAsync(TestContext.Current.CancellationToken);
        Assert.True(loaded.Settings.ShadowsFollowSun);
    }

    private static int Index(int x, int z) => (z * MapTile.Size) + x;

    private static (byte[] Sun, byte[] Shade) Compute(MapLight light, Func<int, int, int> height)
    {
        var sun = new byte[MapTile.Size * MapTile.Size];
        var shade = new byte[MapTile.Size * MapTile.Size];
        new LiveLightCalculator().Compute(
            light,
            0,
            0,
            (int x, int z, out int h) =>
            {
                h = height(x, z);
                return true;
            },
            sun,
            shade);
        return (sun, shade);
    }

    private static MapTile Tile(Func<int, int, int> height, byte recordedSun = 255)
    {
        var tile = new MapTile(0, 0);
        const int size = MapTile.Size;
        var colors = new Rgba32[size * size];
        var shades = new byte[size * size];
        var seasons = new byte[size * size];
        var relief = new MapRelief[size * size];
        for (var z = 0; z < size; z++)
        {
            for (var x = 0; x < size; x++)
            {
                colors[(z * size) + x] = Grass;
                shades[(z * size) + x] = TerrainHeightShading.Neutral;
                relief[(z * size) + x] = new MapRelief(MapRelief.EncodeHeight(height(x, z)), recordedSun, 255, 0, 0, 8);
            }
        }

        tile.SetRegion(0, 0, size, size, colors, shades, seasons, relief);
        return tile;
    }

    private static int ReadSun(TileStoreMapPixelSource source, int x, int z)
    {
        using var session = source.BeginReadSession();
        Assert.True(session.TryGetExploredTerrainPixel(x, z, out var pixel));
        return pixel.Relief.Sun;
    }

    private sealed class SingleTile(MapTile tile) : IMapTileProvider
    {
        public MapTile GetOrLoad(int tileX, int tileZ) => tile;

        public bool IsKnownTile(int tileX, int tileZ) => tileX == 0 && tileZ == 0;

        public long GetTileMutationVersion(int tileX, int tileZ) => tileX == 0 && tileZ == 0 ? tile.Version : 0;
    }
}

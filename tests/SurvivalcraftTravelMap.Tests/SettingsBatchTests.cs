using System.Numerics;
using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Settings;
using SurvivalcraftTravelMap.UI;
using SurvivalcraftTravelMap.Waypoints;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

/// <summary>The 2.9.1 settings batch modelled on Diorama's settings (docs/plans/2026-12-07-settings-batch-plan.md).</summary>
public sealed class SettingsBatchTests
{
    [Fact]
    public void New_settings_have_the_planned_defaults()
    {
        var settings = TravelMapSettings.CreateDefaults();
        Assert.Equal(1f, settings.MiniMapOpacity);
        Assert.Equal(64, settings.CreatureMarkerRange);
        Assert.True(settings.ShowHostileCreatures && settings.ShowNeutralCreatures && settings.ShowPassiveCreatures);
        Assert.True(settings.ShowCreaturesOnMiniMap && settings.ShowCreaturesOnLargeMap);
        Assert.False(settings.ShowCreatureHeightArrows);
        Assert.Equal(0, settings.PlayerArrowColor);
        Assert.Equal(1f, settings.PlayerArrowScale);
        Assert.False(settings.ShowChunkGrid);
        Assert.Equal(1f, settings.MapTextScale);
        Assert.True(settings.ShowWaypointsInWorld);
        Assert.False(settings.ShowWaypointBeams);
        Assert.Equal(0, settings.WaypointWorldDistance);
        Assert.Equal(0, settings.WaypointLabelMode);
        Assert.False(settings.ShowSpawnMarker);
        Assert.False(settings.AutoCaveView);
        Assert.Equal(2f, settings.MiniMapEnlargeScale);
        Assert.False(settings.MiniMapEnlargeToggle);
        // 3.0.0 (the user's choice, 2026-12-09): light and shade, the spawn marker and the height
        // arrows start off.
        Assert.Equal(MapLook.Flat, settings.MapLook);
    }

    [Fact]
    public async Task New_settings_survive_a_save_and_reload_and_reset_to_defaults()
    {
        using var directory = new UiTemporaryDirectory();
        var store = new TravelMapSettingsStore(directory.Path);
        var settings = (await store.LoadWithOutcomeAsync(TestContext.Current.CancellationToken)).Settings;
        settings.MiniMapOpacity = 0.5f;
        settings.CreatureMarkerRange = 128;
        settings.ShowNeutralCreatures = false;
        settings.ShowCreaturesOnLargeMap = false;
        settings.PlayerArrowColor = 3;
        settings.PlayerArrowScale = 1.4f;
        settings.ShowChunkGrid = true;
        settings.MapTextScale = 1.5f;
        settings.ShowWaypointBeams = true;
        settings.WaypointWorldDistance = 500;
        settings.WaypointLabelMode = 2;
        settings.AutoCaveView = true;
        settings.MiniMapEnlargeScale = 2.5f;
        settings.MiniMapEnlargeToggle = true;
        settings.MapLook = MapLook.Shaded;
        settings.ShowSpawnMarker = true;
        settings.ShowCreatureHeightArrows = true;
        await store.SaveAsync(settings, TestContext.Current.CancellationToken);

        var reloaded = (await new TravelMapSettingsStore(directory.Path)
            .LoadWithOutcomeAsync(TestContext.Current.CancellationToken)).Settings;
        Assert.Equal(0.5f, reloaded.MiniMapOpacity);
        Assert.Equal(128, reloaded.CreatureMarkerRange);
        Assert.False(reloaded.ShowNeutralCreatures);
        Assert.False(reloaded.ShowCreaturesOnLargeMap);
        Assert.Equal(3, reloaded.PlayerArrowColor);
        Assert.Equal(1.4f, reloaded.PlayerArrowScale);
        Assert.True(reloaded.ShowChunkGrid);
        Assert.Equal(1.5f, reloaded.MapTextScale);
        Assert.True(reloaded.ShowWaypointBeams);
        Assert.Equal(500, reloaded.WaypointWorldDistance);
        Assert.Equal(2, reloaded.WaypointLabelMode);
        Assert.True(reloaded.AutoCaveView);
        Assert.Equal(2.5f, reloaded.MiniMapEnlargeScale);
        Assert.True(reloaded.MiniMapEnlargeToggle);
        Assert.Equal(MapLook.Shaded, reloaded.MapLook);
        Assert.True(reloaded.ShowSpawnMarker);
        Assert.True(reloaded.ShowCreatureHeightArrows);

        reloaded.ResetPresentationToDefaults();
        Assert.Equal(1f, reloaded.MiniMapOpacity);
        Assert.Equal(64, reloaded.CreatureMarkerRange);
        Assert.False(reloaded.AutoCaveView);
        Assert.False(reloaded.ShowChunkGrid);
        Assert.Equal(MapLook.Flat, reloaded.MapLook);
        Assert.False(reloaded.ShowSpawnMarker);
        Assert.False(reloaded.ShowCreatureHeightArrows);
    }

    [Fact]
    public async Task Settings_from_before_the_batch_load_with_the_defaults()
    {
        using var directory = new UiTemporaryDirectory();
        var store = new TravelMapSettingsStore(directory.Path);
        await File.WriteAllTextAsync(store.SettingsPath, "{\"schemaVersion\":3,\"ShowCreatureMarkers\":false}", TestContext.Current.CancellationToken);
        var settings = (await store.LoadWithOutcomeAsync(TestContext.Current.CancellationToken)).Settings;
        Assert.False(settings.ShowCreatureMarkers);
        Assert.Equal(1f, settings.MiniMapOpacity);
        Assert.Equal(64, settings.CreatureMarkerRange);
        Assert.True(settings.ShowWaypointsInWorld);
        Assert.False(settings.AutoCaveView);
        Assert.Equal(MapLook.Flat, settings.MapLook);
        Assert.False(settings.ShowSpawnMarker);
        Assert.False(settings.ShowCreatureHeightArrows);
    }

    [Fact]
    public void Out_of_range_values_are_brought_back_in_range()
    {
        var settings = new TravelMapSettings
        {
            MiniMapOpacity = 0f,
            CreatureMarkerRange = 5000,
            PlayerArrowColor = 99,
            PlayerArrowScale = float.NaN,
            MapTextScale = 9f,
            WaypointWorldDistance = 10,
            WaypointLabelMode = 7,
            MiniMapEnlargeScale = 0f,
        };
        settings.Normalize();
        Assert.Equal(0.2f, settings.MiniMapOpacity);
        Assert.Equal(256, settings.CreatureMarkerRange);
        Assert.Equal(0, settings.PlayerArrowColor);
        Assert.Equal(1f, settings.PlayerArrowScale);
        Assert.Equal(2f, settings.MapTextScale);
        Assert.Equal(50, settings.WaypointWorldDistance);
        Assert.Equal(2, settings.WaypointLabelMode);
        Assert.Equal(1.5f, settings.MiniMapEnlargeScale);
    }

    [Theory]
    [InlineData(CreatureMarkerAttitude.Chasing, true, false, false)]
    [InlineData(CreatureMarkerAttitude.Provokable, false, true, false)]
    [InlineData(CreatureMarkerAttitude.Passive, false, false, true)]
    [InlineData(CreatureMarkerAttitude.Friendly, false, false, true)]
    public void Each_attitude_answers_to_its_own_switch(CreatureMarkerAttitude attitude, bool hostile, bool neutral, bool passive)
    {
        var settings = new TravelMapSettings { ShowHostileCreatures = hostile, ShowNeutralCreatures = neutral, ShowPassiveCreatures = passive };
        Assert.True(CreatureMapMarkerStyle.IsShown(attitude, settings));
        settings = new TravelMapSettings { ShowHostileCreatures = !hostile, ShowNeutralCreatures = !neutral, ShowPassiveCreatures = !passive };
        Assert.False(CreatureMapMarkerStyle.IsShown(attitude, settings));
    }

    [Fact]
    public void Marker_colour_zero_and_out_of_range_keep_the_markers_own()
    {
        var own = new Rgba32(1, 2, 3, 255);
        Assert.Equal(own, TravelMapMarkerColors.Resolve(0, own));
        Assert.Equal(own, TravelMapMarkerColors.Resolve(TravelMapMarkerColors.Count, own));
        Assert.NotEqual(own, TravelMapMarkerColors.Resolve(1, own));
    }

    [Fact]
    public void Four_solid_blocks_overhead_is_a_cave_and_a_roof_is_not()
    {
        var detector = new AutoCaveDetector();
        // A one-block roof two above the eyes: open air.
        Assert.False(detector.Update(0.0, 70, 118, y => y == 72));
        // Four blocks of rock: underground.
        Assert.True(detector.Update(1.0, 40, 88, y => y is >= 45 and <= 60));
        // Two or three blocks: no change either way.
        Assert.True(detector.Update(2.0, 40, 88, y => y is 45 or 50));
        Assert.False(detector.Update(3.0, 40, 88, y => false));
        Assert.False(detector.Update(4.0, 40, 88, y => y is 45 or 50 or 55));
    }

    [Fact]
    public void The_detector_checks_twice_a_second_at_most()
    {
        var detector = new AutoCaveDetector();
        var calls = 0;
        bool Solid(int y)
        {
            calls++;
            return true;
        }

        Assert.True(detector.Update(10.0, 40, 88, Solid));
        var after = calls;
        Assert.Null(detector.Update(10.2, 40, 88, Solid));
        Assert.Equal(after, calls);
        Assert.True(detector.Update(10.5, 40, 88, Solid));
    }

    [Fact]
    public void Automatic_view_follows_the_player_in_and_out_unless_chosen_by_hand()
    {
        var view = new MapViewState();
        view.ApplyAutomatic(underground: true, 30f);
        Assert.Equal(MapViewMode.Cave, view.Mode);
        view.ApplyAutomatic(underground: false, 80f);
        Assert.Equal(MapViewMode.Surface, view.Mode);

        // Underground, the player picks the surface: it stays until they come out and go in again.
        view.ApplyAutomatic(underground: true, 30f);
        view.ShowSurface();
        view.MarkChosenByHand();
        view.ApplyAutomatic(underground: true, 30f);
        Assert.Equal(MapViewMode.Surface, view.Mode);
        view.ApplyAutomatic(underground: false, 80f);
        view.ApplyAutomatic(underground: true, 30f);
        Assert.Equal(MapViewMode.Cave, view.Mode);
    }

    [Fact]
    public void A_long_press_is_reported_once_and_its_release_does_not_open_the_map()
    {
        var state = new MiniMapTouchTapState();
        state.Update(1, new Vector2(10f, 10f), MiniMapTouchPhase.Pressed, true, 12f, time: 1.0);
        Assert.False(state.Update(1, new Vector2(11f, 10f), MiniMapTouchPhase.Moved, true, 12f, time: 1.2).LongPress);
        Assert.True(state.Update(1, new Vector2(11f, 10f), MiniMapTouchPhase.Moved, true, 12f, time: 1.6).LongPress);
        Assert.False(state.Update(1, new Vector2(11f, 10f), MiniMapTouchPhase.Moved, true, 12f, time: 1.8).LongPress);
        Assert.False(state.Update(1, new Vector2(11f, 10f), MiniMapTouchPhase.Released, true, 12f, time: 1.9).Activate);

        // A tap still opens the map.
        state.Update(2, new Vector2(10f, 10f), MiniMapTouchPhase.Pressed, true, 12f, time: 3.0);
        Assert.True(state.Update(2, new Vector2(10f, 10f), MiniMapTouchPhase.Released, true, 12f, time: 3.1).Activate);
    }

    [Fact]
    public async Task A_waypoints_colour_is_saved_and_files_without_one_keep_the_default()
    {
        using var directory = new UiTemporaryDirectory();
        var repository = new WaypointRepository(directory.Path);
        await repository.LoadAsync(TestContext.Current.CancellationToken);
        var plain = repository.Add("plain", new Vector3(1f, 2f, 3f));
        var coloured = repository.Add("coloured", new Vector3(4f, 5f, 6f));
        Assert.True(repository.SetColor(coloured.Id, 4));
        await repository.SaveAsync(TestContext.Current.CancellationToken);

        var text = await File.ReadAllTextAsync(Path.Combine(directory.Path, "waypoints.json"), TestContext.Current.CancellationToken);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(text, "\"color\"").Count);

        var reloaded = new WaypointRepository(directory.Path);
        await reloaded.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, reloaded.GetAll().Single(w => w.Id == plain.Id).Color);
        Assert.Equal(4, reloaded.GetAll().Single(w => w.Id == coloured.Id).Color);
    }
}

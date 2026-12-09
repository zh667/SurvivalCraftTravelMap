using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Engine;
using Engine.Input;
using Game;
#if TM_NET
using Game.NetWork;
#endif
using HarmonyLib;
using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Mod;
using SurvivalcraftTravelMap.Persistence;
using GameEntitySystem;
using SurvivalcraftTravelMap.Settings;
using SurvivalcraftTravelMap.UI;

namespace TravelMapLab;

// Isolated in-game checks for the travel map: plugin edition (SCAPI) and, built with -p:TmFlavor=net, the multiplayer
// edition (SurvivalcraftNet 2.4, run as a local game). Installed only into an isolated runtime by
// tools/isolated/run_isolated.py, never shipped. Mode in lab-mode.txt next to the exe:
//   "season": record a region in winter, leave until it unloads, switch to summer, compare the map's prediction with the
//             terrain the game actually produces on return; then the same from summer to winter. Frame times around each
//             season step are measured with the mini map and the large map on screen.
//   "touch":  a touch whose release never arrives sits in the engine's touch list; a real drag, pinch and long press on
//             the large map must still pan, zoom and open the teleport menu. Uses no type newer than 2.7.1, so the old
//             package can run it as the negative control.
public class Lab : ModLoader
{
    const string WorldName = "SctmLab";
    const float Winter = 0.625f;   // TemperatureCurve: -24
    const float Summer = 0.125f;   // 0
    static string mode = "season";
    static double began;
    static IEnumerator<bool>? script;
    static PlayerData data = null!;
    static readonly List<string> checks = [];
    static readonly Dictionary<string, object> metrics = [];
    static readonly List<string> notes = [];
    static double lastFrame;
    static List<double>? frameLog;
    static readonly List<string> longFrames = [];
    static string phase = "start";

    // The sun mode holds the game's clock at this time of day (both editions: through TimeOfDayOffset).
    static float? pinnedTime;

    static void PinClock()
    {
        if (pinnedTime is not { } target || GameManager.Project is null) return;
        var clock = GameManager.Project.FindSubsystem<SubsystemTimeOfDay>(false);
        if (clock is null) return;
        var difference = target - clock.TimeOfDay;
        difference -= MathF.Round(difference);
        if (MathF.Abs(difference) > 1e-5f) clock.TimeOfDayOffset += difference;
    }

    static string packageVersion = "";

    static float? texelCap;

    /// <summary>
    /// Where the lab reads its mode and writes its results: next to the exe on a PC; on a phone (the
    /// game's folder on shared storage, reachable over adb) sctm-lab/ in the game's folder.
    /// </summary>
    static string LabDirectory => OperatingSystem.IsAndroid()
        ? "/sdcard/Survivalcraft2.4_API1.9/sctm-lab"
        : AppContext.BaseDirectory;

    /// <summary>On a phone screenshots are skipped (they go to the gallery); frame times are what is measured.</summary>
    static bool Phone => OperatingSystem.IsAndroid();

    public override void __ModInitialize()
    {
#if TM_NET
        // The multiplayer edition ships no Harmony: run_isolated.py puts the plugin edition's Harmony and MonoMod
        // assemblies in labdeps/. Resolve them before any method that uses Harmony is compiled.
        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "labdeps", new System.Reflection.AssemblyName(args.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
#endif
        try
        {
            ApplyPatches();
        }
        catch (Exception e) when (Phone)
        {
            notes.Add("Harmony unavailable on this device: " + e.GetType().Name);
        }

        var v = Path.Combine(LabDirectory, "lab-package-version.txt");
        if (File.Exists(v)) packageVersion = File.ReadAllText(v).Trim();
#if !TM_NET
        SettingsManager.FileAssociationEnabled = false;
#endif
        var m = Path.Combine(LabDirectory, "lab-mode.txt");
        if (File.Exists(m)) mode = File.ReadAllText(m).Trim();

        // "zoom cap=1.0": compare texel caps (MiniMapTerrainTextureOptions.ScreenPixelsPerTexelCapOverride).
        var capAt = mode.IndexOf(" cap=", StringComparison.Ordinal);
        if (capAt > 0)
        {
            texelCap = float.Parse(mode[(capAt + 5)..], System.Globalization.CultureInfo.InvariantCulture);
            mode = mode[..capAt];
            typeof(TravelMapComponent).Assembly.GetType("SurvivalcraftTravelMap.UI.MiniMapTerrainTextureOptions")!
                .GetProperty("ScreenPixelsPerTexelCapOverride", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, texelCap);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void ApplyPatches() => new Harmony("local.sctmlab").PatchAll(typeof(Lab).Assembly);

    // The package under test predates 2.9.0 (upgrade-old with the 2.8.0 package).
    static bool OlderPackage => packageVersion.Length > 0 && packageVersion != "2.9.0";

    public override void OnLoadingFinished(List<Action> actions) =>
        actions.Add(() => { began = Time.RealTime; Window.Frame += Frame; });

    static string Output => Path.Combine(LabDirectory, "lab-result.json");

    static void Finish(object result)
    {
        File.WriteAllText(Output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Window.Frame -= Frame;
        Window.Close();
    }

    static void Check(bool ok, string description)
    {
        if (!ok) throw new Exception("FAILED: " + description);
        checks.Add(description);
    }

    // A check that lets the run go on to its later steps (for a negative control); the run fails at its end.
    static readonly List<string> softFailures = [];

    static void SoftCheck(bool ok, string description)
    {
        if (ok) checks.Add(description);
        else softFailures.Add("FAILED: " + description);
    }

    static void Frame()
    {
        try
        {
            var now = Time.RealTime;
            if (frameLog is not null && lastFrame > 0) frameLog.Add((now - lastFrame) * 1000.0);
            if (lastFrame > 0 && now - lastFrame > 0.25 && longFrames.Count < 40)
                longFrames.Add($"{(now - lastFrame) * 1000.0:0} ms at {now - began:0.0} s during {phase}");
            lastFrame = now;
            if (now - began > 900) throw new TimeoutException("lab timed out");
            PinClock();
            // A fresh profile every run: what the player sees before the script touches the settings, noted
            // once the player and the map component exist.
            if (!notedStartSettings && data?.ComponentPlayer?.Entity?.FindComponent<TravelMapComponent>(true) is { } startMap
                && Field<TravelMapSettings>(startMap, "_settings") is { } start)
            {
                notedStartSettings = true;
                notes.Add($"settings at start: look {start.MapLook}, spawn marker {start.ShowSpawnMarker}, height arrows {start.ShowCreatureHeightArrows}");
            }
            script ??= (mode switch
            {
                "touch" => Touch(),
                "markers" => Markers(),
                "shading" => Shading(),
                "upgrade-old" => UpgradeOld(),
                "upgrade-new" => UpgradeNew(),
                "attack" => Attack(),
                "look" => Look(),
                "colorcheck" => ColorCheck(),
                "settings" => SettingsBatch(),
                "zoom" => ZoomMode(),
                "sleep" => SleepMode(),
                "snowload" => SnowLoad(),
                "travel" => Travel(),
                "snowlook" => SnowLook(),
                "seam-old" => SeamOld(),
                "seam-new" => SeamNew(),
                _ => Season(),
            }).GetEnumerator();
            if (!script.MoveNext())
            {
                if (softFailures.Count > 0) throw new Exception(string.Join(" | ", softFailures));
                Finish(new { passed = true, mode, checks, metrics, notes, longFrames });
                return;
            }

#if TM_NET
            // No Harmony here: hand the touches to the engine's dispatcher from another thread, which queues them for
            // the next frame's Dispatcher.BeforeFrame — before any widget updates, like real touch events.
            if (PendingTouches.Count > 0)
                Task.Run(() => Dispatcher.Dispatch(DrainTouches)).Wait();
#endif
        }
        catch (Exception e)
        {
            Finish(new { passed = false, mode, checks, metrics, notes, longFrames, error = e.ToString() });
        }
    }

    // ---- zoom: how much the same land changes from one zoom to the next (against Diorama, where it hardly does) ----

    /// <summary>
    /// The user, 2026-12-07: the map flickers while the player sleeps (shadows not following the
    /// sun). Asleep, the game runs 20 updates a frame and the day races by; this logs the minimap's
    /// state every frame through a night's sleep and takes a picture every two seconds.
    /// </summary>
    static IEnumerable<bool> SleepMode()
    {
        foreach (var x in EnterWorld(Summer)) yield return x;
        NoteDataRoot();
        var settings = Field<TravelMapSettings>(Map, "_settings");
        settings.UseDayNightTint = true;
        settings.MapLook = MapLook.Shaded;
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        for (var dz = -1; dz <= 1; dz++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                phase = $"explore {dx},{dz}";
                Teleport(new Vector3(spawn.X + (dx * 64), 120f, spawn.Z + (dz * 64)));
                foreach (var x in Seconds(3)) yield return x;
            }
        }

        Teleport(new Vector3(spawn.X, 120f, spawn.Z));
        foreach (var x in Seconds(4)) yield return x;

        // In bed on the ground: a fall or a splash would wake the player.
        var groundTerrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true).Terrain;
        Teleport(new Vector3(spawn.X, groundTerrain.GetTopHeight((int)MathF.Floor(spawn.X), (int)MathF.Floor(spawn.Z)) + 1.2f, spawn.Z));
        foreach (var x in Seconds(3)) yield return x;
        var info = GameManager.Project.FindSubsystem<SubsystemGameInfo>(true);
        info.WorldSettings.TimeOfDayMode = TimeOfDayMode.Changing;
        var clock = GameManager.Project.FindSubsystem<SubsystemTimeOfDay>(true);
        var versionType = typeof(TileStoreMapPixelSource).Assembly.GetType("SurvivalcraftTravelMap.UI.IExploredMapTileVersionSource")!;
        var source = typeof(TravelMapComponent).GetProperty("SurfacePixelSource", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(Map);
        long Version() => source is null ? -1 : (long)versionType.GetProperty("MutationVersion")!.GetValue(source)!;
        var baker = FieldOrNull(Map, "_reliefBaker");
        int Baking() => baker?.GetType().GetProperty("PendingCount")?.GetValue(baker) is int n ? n : -1;
        var updates = GameManager.Project.FindSubsystem<SubsystemUpdate>(true);
        pinnedTime = 0.66f;
        foreach (var x in Seconds(1)) yield return x;
        pinnedTime = null;

        var miniMap = Field<MiniMapRenderer>(Map, "_miniMap");
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var modelField = typeof(MapSurfaceWidget).GetField("_terrainTextureModel", flags)!;
        var textureField = typeof(MapSurfaceWidget).GetField("_terrainTexture", flags);
        var glowField = typeof(MapSurfaceWidget).GetField("_glowTextureModel", flags);
        var brightness = typeof(TravelMapComponent).GetMethod("GetMapBrightness", flags);
        int Prop(object? o, string n) => o?.GetType().GetProperty(n, flags)?.GetValue(o) is int v ? v : -1;
        float FProp(object? o, string n) => o?.GetType().GetProperty(n, flags)?.GetValue(o) is float v ? v : float.NaN;
        var sleep = data.ComponentPlayer.ComponentSleep;
        var sleepFactor = sleep.GetType().GetProperty("SleepFactor");
        sleep.GetType().GetMethod("Sleep")!.Invoke(sleep, [true]);
        var log = new List<object>();
        var shots = new List<string>();
        var started = Time.RealTime;
        var last = started;
        var nextShot = started + 37;
        var shot = 0;
        var wakes = 0;

        // Growing plants and flowing water, stood in for: a block 6 below the ground changes every
        // 2 s in three chunks on the minimap. The map shows the ground's top, so nothing it draws
        // changes, but each change has the chunk recorded again (2026-12-09: the patches that
        // still flashed while the player slept).
        var hidden = new[] { (24, 24), (-40, 8), (8, -40) }
            .Select(o => ((int)MathF.Floor(spawn.X) + o.Item1, (int)MathF.Floor(spawn.Z) + o.Item2))
            .Select(p => (p.Item1, groundTerrain.GetTopHeight(p.Item1, p.Item2) - 6, p.Item2))
            .ToArray();
        var subsystemTerrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        var nextHidden = started + 3;
        var hiddenChanges = 0;
        object? lastTexture = null;
        var textureChanges = 0;
        frameLog = [];
        lock (RecordCountPatch.Counts) RecordCountPatch.Counts.Clear();
        phase = "sleep";
        while (Time.RealTime - started < 50)
        {
            var model = modelField.GetValue(miniMap);
            var texture = textureField?.GetValue(miniMap);
            if (!ReferenceEquals(texture, lastTexture)) { textureChanges++; lastTexture = texture; }
            var glow = glowField?.GetValue(miniMap);
            long sum = 0;
            if (model?.GetType().GetProperty("Pixels")?.GetValue(model) is SurvivalcraftTravelMap.Map.Rgba32[] pixels)
            {
                for (var i = 0; i < pixels.Length; i += 5)
                {
                    var c = pixels[i];
                    sum = (sum * 31) + c.R + (c.G << 8) + (c.B << 16) + (c.A << 24);
                }
            }

            log.Add(new
            {
                pixelSum = sum,
                version = Version(),
                baking = Baking(),
                t = Math.Round(Time.RealTime - started, 3),
                frameMs = Math.Round((Time.RealTime - last) * 1000, 1),
                tod = Math.Round(clock.TimeOfDay, 4),
                upf = updates.UpdatesPerFrame,
                asleep = sleep.IsSleeping,
                sleepFactor = sleepFactor?.GetValue(sleep) is float f ? Math.Round(f, 2) : -1,
                visible = miniMap.IsVisible,
                brightness = brightness?.Invoke(Map, null) is float b ? Math.Round(b, 3) : -1,
                rotation = Math.Round(miniMap.Transform.RotationRadians, 4),
                bpp = Math.Round(miniMap.Transform.BlocksPerPixel, 3),
                size = Prop(model, "TextureSize"),
                height = Prop(model, "TextureHeight"),
                texel = Prop(model, "TexelBlocks"),
                perBlock = Prop(model, "TexelsPerBlock"),
                dirty = Prop(model, "DirtyCellCount"),
                empty = Prop(model, "EmptyCellCount"),
                screenPerUnit = Math.Round(FProp(model, "ScreenPixelsPerUnit"), 3),
                glowSize = Prop(glow, "TextureSize"),
                glowDirty = Prop(glow, "DirtyCellCount"),
                textureChanges,
            });
            last = Time.RealTime;
            // No pictures while asleep (a capture repaints the minimap: the lab's own doing), three after.
            if (!sleep.IsSleeping && Time.RealTime >= nextShot && !Phone && shot < 3)
            {
                var name = $"sleep_{shot++:00}";
                Shot(name);
                shots.Add(name);
                nextShot = Time.RealTime + 2;
            }

            if (sleep.IsSleeping && Time.RealTime >= nextHidden && Time.RealTime - started < 33)
            {
                nextHidden = Time.RealTime + 2;
                foreach (var (hx, hy, hz) in hidden)
                {
                    subsystemTerrain.ChangeCell(hx, hy, hz, hiddenChanges % 2 == 0 ? 3 : 2);
                }

                hiddenChanges++;
            }

            // Kept asleep for 35 s (the game wakes a creative player at once in the morning), then awake.
            if (!sleep.IsSleeping && Time.RealTime - started < 35)
            {
                sleep.GetType().GetMethod("Sleep")!.Invoke(sleep, [true]);
                wakes++;
            }

            yield return true;
        }

        frameLog = null;
        metrics["sleepLog"] = log;
        metrics["sleepShots"] = shots;
        metrics["sleepWakes"] = wakes;
        metrics["hiddenChanges"] = hiddenChanges;
        lock (RecordCountPatch.Counts) metrics["recordResults"] = new Dictionary<string, int>(RecordCountPatch.Counts);
        Check(log.Count > 100, $"logged {log.Count} frames asleep");
    }

    static IEnumerable<bool> ZoomMode()
    {
        foreach (var x in EnterWorld(Summer)) yield return x;
        NoteDataRoot();
        var settings = Field<TravelMapSettings>(Map, "_settings");
        settings.ShowCreatureMarkers = false;
        settings.UseDayNightTint = true;
        settings.MapLook = MapLook.Shaded;
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        for (var dz = -2; dz <= 2; dz++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                phase = $"explore {dx},{dz}";
                Teleport(new Vector3(spawn.X + (dx * 64), 120f, spawn.Z + (dz * 64)));
                foreach (var x in Seconds(3)) yield return x;
            }
        }

        Teleport(new Vector3(spawn.X, 120f, spawn.Z));
        foreach (var x in Seconds(4)) yield return x;
        if (FieldOrNull(Map, "_reliefBaker") is { } baker)
        {
            var pendingRelief = baker.GetType().GetProperty("PendingCount")!;
            foreach (var x in Until(() => (int)pendingRelief.GetValue(baker)! == 0, 90, "relief bake idle")) yield return x;
        }

        var info = GameManager.Project.FindSubsystem<SubsystemGameInfo>(true);
        info.WorldSettings.TimeOfDayMode = TimeOfDayMode.Changing;
        var clock = GameManager.Project.FindSubsystem<SubsystemTimeOfDay>(true);
        var source = (TileStoreMapPixelSource?)typeof(TravelMapComponent)
            .GetProperty("SurfacePixelSource", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(Map);
        var layer = source is null ? null : typeof(TileStoreMapPixelSource).GetProperty("LiveLight", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(source);
        int Pending() => layer is null ? 0 : (int)layer.GetType().GetProperty("PendingCount")!.GetValue(layer)!;
        var follow = typeof(TravelMapSettings).GetProperty("ShadowsFollowSun");
        var center = new Vector2(MathF.Floor(spawn.X) + 0.5f, MathF.Floor(spawn.Z) + 0.5f);
        var shots = new List<object>();
        foreach (var (config, live, time) in new[] { ("fixed", false, clock.Midday), ("live", true, clock.Midday - 0.15f) })
        {
            if (follow is null && live) continue;
            follow?.SetValue(settings, live);
            pinnedTime = time;
            foreach (var x in Seconds(2)) yield return x;
            foreach (var zoom in new[] { 0.25f, 0.35f, 0.5f, 0.7f, 0.95f, 1.05f, 1.3f, 1.45f, 1.9f, 2.1f, 2.6f, 2.9f, 4f, 0.125f, 0.0625f })
            {
                phase = $"zoom {config} {zoom}";
                var dialog = OpenLargeMap(center);
                var mapSettings = FieldOrNull(dialog, "_settings")!;
                mapSettings.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(mapSettings, zoom);
                foreach (var x in Seconds(1)) yield return x;
                dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(center.X, center.Y)]);
                var surface = Field<MapSurfaceWidget>(dialog, "_surface");
                var modelField = typeof(MapSurfaceWidget).GetField("_terrainTextureModel", BindingFlags.Instance | BindingFlags.NonPublic)!;
                int Dirty() => modelField.GetValue(surface) is { } m ? (int)m.GetType().GetProperty("DirtyCellCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(m)! : -1;
                var started = Time.RealTime;
                foreach (var x in Seconds(1.5)) yield return x;
                while (Time.RealTime - started < 20 && !(Dirty() == 0 && Pending() == 0)) yield return true;
                foreach (var x in Seconds(1)) yield return x;
                var transform = surface.Transform;
                Vector2 At(float wx, float wz)
                {
                    var local = transform.WorldToScreen(new System.Numerics.Vector2(wx, wz));
                    return surface.WidgetToScreen(new Vector2(local.X, local.Y));
                }

                var a = At(center.X - 64, center.Y - 64);
                var b = At(center.X + 64, center.Y + 64);
                var size = Window.Size;
                var name = $"zoom_{config}_{zoom:0.00}.png";
                SettingsManager.ShowGuiInScreenshots = true;
                SettingsManager.ShowLogoInScreenshots = false;
                phase = $"zoom {config} {zoom} shot";
                if (!Phone) ScreenCaptureManager.Capture(size.X > 0 ? size.X : 1280, size.Y > 0 ? size.Y : 720, name);
                var model = modelField.GetValue(surface);
                int MProp(string n) => model?.GetType().GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(model) is int v ? v : -1;
                shots.Add(new { name, config, zoom, blocksPerPixel = transform.BlocksPerPixel, fillSeconds = Math.Round(Time.RealTime - started, 2), minus64 = new[] { a.X, a.Y }, plus64 = new[] { b.X, b.Y }, textureSize = MProp("TextureSize"), textureHeight = MProp("TextureHeight"), texelBlocks = MProp("TexelBlocks"), texelsPerBlock = MProp("TexelsPerBlock"), dirty = Dirty(), pending = Pending(), baked = layer is null ? -1L : (long)layer.GetType().GetProperty("BakedCount")!.GetValue(layer)! });
                yield return true;
                yield return true;
                CloseLargeMap();
                foreach (var x in Seconds(0.5)) yield return x;
            }
        }

        // A pinch: 0.25 -> 4 blocks a pixel over 4 s, a pause, and back, frame by frame.
        follow?.SetValue(settings, false);
        pinnedTime = clock.Midday;
        {
            phase = "zoom sweep";
            var dialog = OpenLargeMap(center);
            var mapSettings = FieldOrNull(dialog, "_settings")!;
            var bppProp = mapSettings.GetType().GetProperty("LargeMapBlocksPerPixel")!;
            bppProp.SetValue(mapSettings, 0.25f);
            foreach (var x in Seconds(1)) yield return x;
            dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(center.X, center.Y)]);
            var surface = Field<MapSurfaceWidget>(dialog, "_surface");
            var modelField = typeof(MapSurfaceWidget).GetField("_terrainTextureModel", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (var x in Seconds(4)) yield return x;
            var sweep = new List<object>();
            var sweepShots = new List<object>();
            var uploadProp = typeof(MapSurfaceWidget).GetProperty("LastTerrainUploadMilliseconds", BindingFlags.Instance | BindingFlags.NonPublic);
            var lastUpload = -1.0;
            double UploadMs()
            {
                // The upload of this frame, if there was one (the property keeps the last one's time).
                var ms = uploadProp?.GetValue(surface) is double v ? v : -1;
                var fresh = ms != lastUpload ? Math.Round(ms, 2) : 0;
                lastUpload = ms;
                return fresh;
            }
            var t0 = Time.RealTime;
            var last = t0;
            var shotAt = new Queue<double>([1.3, 2.6, 6.0, 7.3, 8.6]);
            while (Time.RealTime - t0 < 12)
            {
                var t = Time.RealTime - t0;
                var bpp = t < 4 ? 0.25f * MathF.Pow(16f, (float)(t / 4)) : t < 6 ? 4f : t < 10 ? 4f * MathF.Pow(1f / 16f, (float)((t - 6) / 4)) : 0.25f;
                bppProp.SetValue(mapSettings, bpp);
                var model = modelField.GetValue(surface);
                int MProp(string n) => model?.GetType().GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(model) is int v ? v : -1;
                sweep.Add(new { t = Math.Round(t, 3), bpp = Math.Round(bpp, 3), frameMs = Math.Round((Time.RealTime - last) * 1000, 1), texelBlocks = MProp("TexelBlocks"), texelsPerBlock = MProp("TexelsPerBlock"), textureSize = MProp("TextureSize"), textureHeight = MProp("TextureHeight"), dirty = MProp("DirtyCellCount"), empty = MProp("EmptyCellCount"), uploadMs = UploadMs() });
                last = Time.RealTime;
                if (shotAt.Count > 0 && t >= shotAt.Peek() && !Phone)
                {
                    shotAt.Dequeue();
                    var transform = surface.Transform;
                    Vector2 At(float wx, float wz)
                    {
                        var local = transform.WorldToScreen(new System.Numerics.Vector2(wx, wz));
                        return surface.WidgetToScreen(new Vector2(local.X, local.Y));
                    }

                    var a = At(center.X - 64, center.Y - 64);
                    var b = At(center.X + 64, center.Y + 64);
                    var size = Window.Size;
                    var name = $"sweep_{t:0.0}.png";
                    ScreenCaptureManager.Capture(size.X > 0 ? size.X : 1280, size.Y > 0 ? size.Y : 720, name);
                    sweepShots.Add(new { name, t, bpp, blocksPerPixel = transform.BlocksPerPixel, minus64 = new[] { a.X, a.Y }, plus64 = new[] { b.X, b.Y }, texelBlocks = MProp("TexelBlocks"), texelsPerBlock = MProp("TexelsPerBlock"), dirty = MProp("DirtyCellCount") });
                    t0 += Time.RealTime - last;
                    last = Time.RealTime;
                }

                yield return true;
            }

            metrics["zoomSweep"] = sweep;
            metrics["texelCap"] = texelCap ?? -1f;
            metrics["managedMb"] = Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1);
            metrics["processMb"] = Math.Round(System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576.0, 1);
            metrics["zoomSweepShots"] = sweepShots;
            CloseLargeMap();
        }

        pinnedTime = null;
        metrics["zoomShots"] = shots;
        metrics["center"] = $"{center.X},{center.Y}";
    }

    // ---- settings: the 2.9.1 settings batch (Diorama-style settings), pictures, checks and frame costs ----

    static IEnumerable<bool> SettingsBatch()
    {
        foreach (var x in EnterWorld(Summer)) yield return x;
        NoteDataRoot();
        var settings = Field<TravelMapSettings>(Map, "_settings");
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var sx = (int)MathF.Floor(spawn.X);
        var sz = (int)MathF.Floor(spawn.Z);
        int Top(int x, int z) => terrain.Terrain.GetTopHeight(x, z);

        // Map the area first (3 x 3 steps of 64 blocks).
        for (var dz = -1; dz <= 1; dz++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                phase = $"explore {dx},{dz}";
                Teleport(new Vector3(spawn.X + (dx * 64), 120f, spawn.Z + (dz * 64)));
                foreach (var x in Seconds(3)) yield return x;
            }
        }

        // Back over the spawn until its chunks are loaded (Top is 0 before that), then stand on the ground there.
        Teleport(new Vector3(spawn.X, 120f, spawn.Z));
        for (var wait = 0; wait < 20 && Top(sx, sz) < 8; wait++)
        {
            foreach (var x in Seconds(0.5)) yield return x;
        }

        foreach (var x in Seconds(2)) yield return x;
        Check(Top(sx, sz) >= 8, $"the spawn's ground is loaded (top {Top(sx, sz)})");

        // Saved points in a ring 25 and 70 blocks away (16), plus 8 far ones.
        var ground = new Vector3(sx + 0.5f, Top(sx, sz) + 1.05f, sz + 0.5f);
        Teleport(ground);
        var repository = FieldOrNull(Map, "_waypointRepository")!;
        var add = repository.GetType().GetMethod("Add")!;
        var setColor = repository.GetType().GetMethod("SetColor")!;
        for (var i = 0; i < 24; i++)
        {
            var angle = i * MathF.PI / 4f + (i >= 8 ? 0.4f : 0f);
            var r = i < 8 ? 25f : i < 16 ? 70f : 400f;
            var wx = (int)MathF.Floor(ground.X + (r * MathF.Cos(angle)));
            var wz = (int)MathF.Floor(ground.Z + (r * MathF.Sin(angle)));
            var point = add.Invoke(repository, [$"点{i + 1}", new System.Numerics.Vector3(wx + 0.5f, (Top(wx, wz) is > 8 and var t ? t : (int)ground.Y) + 1f, wz + 0.5f)])!;
            setColor.Invoke(repository, [(Guid)point.GetType().GetProperty("Id")!.GetValue(point)!, i % 9]);
        }

        Map.GetType().GetField("_waypoints", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Map, repository.GetType().GetMethod("GetAll")!.Invoke(repository, null));
        data.SpawnPosition = new Vector3(ground.X + 12f, ground.Y, ground.Z + 8f);
        foreach (var x in Seconds(3)) yield return x;

        // Frame cost: everything new off, then everything on (minimap visible, standing still).
        void AllNew(bool on)
        {
            settings.ShowWaypointsInWorld = on;
            settings.ShowWaypointBeams = on;
            settings.ShowChunkGrid = on;
            settings.ShowSpawnMarker = on;
            settings.MiniMapOpacity = on ? 0.6f : 1f;
            settings.PlayerArrowColor = on ? 1 : 0;
            settings.PlayerArrowScale = on ? 1.4f : 1f;
            settings.MapTextScale = on ? 1.4f : 1f;
            settings.WaypointLabelMode = on ? 1 : 0;
        }

        // Look straight ahead (the multiplayer edition starts looking at the ground), so the world pictures show points.
        data.ComponentPlayer.ComponentLocomotion.LookAngles = Vector2.Zero;
        AllNew(false);
        phase = "frames off";
        foreach (var x in Seconds(2)) yield return x;
        frameLog = [];
        foreach (var x in Seconds(10)) yield return x;
        metrics["frames_newOff"] = Stats(frameLog);
        Shot("settings_world_off");
        Shot("settings_minimap_off");
        phase = "after shots";
        frameLog = [];
        foreach (var x in Seconds(1)) yield return x;
        metrics["worstFrameRightAfterTwoShots"] = Math.Round(frameLog.Max(), 1);
        // One at a time, to see which one costs a long frame when it comes on.
        var steps = new (string Name, Action Apply)[]
        {
            ("worldPoints", () => settings.ShowWaypointsInWorld = true),
            ("beams", () => settings.ShowWaypointBeams = true),
            ("chunkGrid", () => settings.ShowChunkGrid = true),
            ("spawnMarker", () => settings.ShowSpawnMarker = true),
            ("opacity", () => settings.MiniMapOpacity = 0.6f),
            ("arrow", () => { settings.PlayerArrowColor = 1; settings.PlayerArrowScale = 1.4f; }),
            ("textScale", () => settings.MapTextScale = 1.4f),
            ("labelsAlways", () => settings.WaypointLabelMode = 1),
        };
        var stepCosts = new Dictionary<string, object>();
        foreach (var (name, apply) in steps)
        {
            phase = "on: " + name;
            apply();
            frameLog = [];
            foreach (var x in Seconds(1.5)) yield return x;
            var worst = frameLog.Count == 0 ? 0 : frameLog.Max();
            stepCosts[name] = Math.Round(worst, 1);
        }

        metrics["worstFrameAfterEachStep"] = stepCosts;

        // Where the first draw's long frame comes from: off and on again, then names never drawn before (new Chinese
        // characters, then plain ASCII). The list is swapped in as the component would after a rename.
        var waypointsField = Map.GetType().GetField("_waypoints", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var original = (System.Collections.IList)waypointsField.GetValue(Map)!;
        var withName = original[0]!.GetType().GetMethod("<Clone>$")!;
        object Renamed(Func<int, string> name)
        {
            var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(original[0]!.GetType()))!;
            for (var i = 0; i < original.Count; i++)
            {
                var copy = withName.Invoke(original[i], null)!;
                copy.GetType().GetProperty("Name")!.SetValue(copy, name(i));
                list.Add(copy);
            }

            return list;
        }

        var firstDraw = new Dictionary<string, object>();
        foreach (var (name, apply) in new (string, Action)[]
        {
            ("offAndOn", () => { settings.ShowWaypointsInWorld = false; }),
            ("onAgain", () => { settings.ShowWaypointsInWorld = true; }),
            ("newChinese", () => waypointsField.SetValue(Map, Renamed(i => "鹰隼雁鹤鸥鹭鸽鹊燕雀鸾凤麒麟貔貅狻猊螭蛟鲲鹏犀象豹".Substring(i % 24, 1) + "营"))),
            ("newAscii", () => waypointsField.SetValue(Map, Renamed(i => $"Camp{i + 100}"))),
        })
        {
            phase = "first draw: " + name;
            apply();
            frameLog = [];
            foreach (var x in Seconds(1.5)) yield return x;
            firstDraw[name] = Math.Round(frameLog.Count == 0 ? 0 : frameLog.Max(), 1);
        }

        metrics["worstFrameFirstDraw"] = firstDraw;
        waypointsField.SetValue(Map, original);
        AllNew(true);
        phase = "frames on";
        foreach (var x in Seconds(2)) yield return x;
        frameLog = [];
        foreach (var x in Seconds(10)) yield return x;
        metrics["frames_newOn"] = Stats(frameLog);
        metrics["groundPosition"] = $"{ground.X:0.0},{ground.Y:0.00},{ground.Z:0.0} now {data.ComponentPlayer.ComponentBody.Position.Y:0.00}";
        Shot("settings_world_on");

        // Saved point drawing alone, timed over many draws.
        var drawer = FieldOrNull(Map, "_worldWaypoints");
        metrics["worldWaypointsBroken"] = Map.GetType().GetField("_worldWaypointsBroken", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Map)!;
        Check(!(bool)metrics["worldWaypointsBroken"], "saved points in the world draw without error");

        // Turned to face a point north-east and one near the ground, then without beams.
        settings.ShowWaypointBeams = false;
        foreach (var x in Seconds(1)) yield return x;
        Shot("settings_world_nobeam");
        settings.ShowWaypointBeams = true;

        // Enlarged minimap (as a long press does on a phone).
        var miniMap = Field<MiniMapRenderer>(Map, "_miniMap");
        miniMap.TouchEnlarged = true;
        foreach (var x in Seconds(2)) yield return x;
        Check(miniMap.IsEnlarged && miniMap.EffectiveSize == (int)MathF.Round(settings.MiniMapSize * settings.MiniMapEnlargeScale), $"minimap enlarged to {miniMap.EffectiveSize}");
        Shot("settings_minimap_enlarged");
        miniMap.TouchEnlarged = false;
        foreach (var x in Seconds(1)) yield return x;
        Check(!miniMap.IsEnlarged, "minimap back to its size");

        // The same with fingers, through the engine's touch list: a tap opens the large map, a long press enlarges
        // the minimap (and its release opens nothing), a second long press shrinks it.
        bool LargeMapOpen() => DialogsManager.Dialogs.Contains(Field<Dialog>(Map, "_largeMapDialog"));
        Vector2 MapCenter() => miniMap.WidgetToScreen(miniMap.ActualSize / 2f);
        var touchLog = new List<string>();
        metrics["minimapTouches"] = touchLog;
        Press(70, MapCenter());
        yield return true; yield return true; yield return true;
        Release(70, MapCenter());
        foreach (var x in Seconds(0.5)) yield return x;
        touchLog.Add($"tap: largeMap {LargeMapOpen()} enlarged {miniMap.TouchEnlarged}");
        Check(LargeMapOpen() && !miniMap.TouchEnlarged, "a tap on the minimap opens the large map");
        CloseLargeMap();
        foreach (var x in Seconds(0.5)) yield return x;
        for (var round = 0; round < 2; round++)
        {
            var at = MapCenter();
            Press(71 + round, at);
            var frame = 0;
            foreach (var x in Seconds(0.9, () =>
            {
                if (round == 0 && frame++ % 6 == 0)
                {
                    var input = miniMap.Input;
                    var engineTouches = string.Join(",", Engine.Input.Touch.TouchLocations.Select(t => $"{t.Id}:{t.State}"));
                    var widgetTouches = string.Join(",", input.TouchLocations.Select(t => $"{t.Id}:{t.State}"));
                    touchLog.Add($"t{Time.FrameStartTime:0.00} hold {input.Hold?.ToString() ?? "-"} holdTime {input.HoldTime:0.00} press {input.Press?.ToString() ?? "-"} engine [{engineTouches}] widget [{widgetTouches}] device {input.Devices} enlarged {miniMap.TouchEnlarged} hit {miniMap.HitTestGlobal(at) == miniMap} mouseVisible {Engine.Input.Mouse.IsMouseVisible}");
                }
            })) yield return x;
            var whileHeld = miniMap.TouchEnlarged;
            Release(71 + round, at);
            foreach (var x in Seconds(0.6)) yield return x;
            touchLog.Add($"long press {round + 1}: enlarged while held {whileHeld}, after {miniMap.TouchEnlarged}, size {miniMap.EffectiveSize}, largeMap {LargeMapOpen()}");
            Check(miniMap.TouchEnlarged == (round == 0) && whileHeld == (round == 0) && !LargeMapOpen(),
                $"long press {round + 1} {(round == 0 ? "enlarges" : "shrinks")} the minimap without opening the large map");
            if (round == 0) Shot("settings_minimap_longpress");
        }

        metrics["minimapTouches"] = touchLog;

        // Large map: grid, spawn house, coloured points with names; frames with the grid on and off.
        var dialog = OpenLargeMap(new Vector2(ground.X, ground.Z));
        var mapSettings = FieldOrNull(dialog, "_settings")!;
        mapSettings.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(mapSettings, 0.5f);
        foreach (var x in Seconds(3)) yield return x;
        frameLog = [];
        foreach (var x in Seconds(6)) yield return x;
        metrics["frames_large_gridOn"] = Stats(frameLog);
        Shot("settings_large_grid");
        settings.ShowChunkGrid = false;
        frameLog = [];
        foreach (var x in Seconds(6)) yield return x;
        metrics["frames_large_gridOff"] = Stats(frameLog);
        settings.ShowChunkGrid = true;

        // The settings page, scrolled through.
        var settingsWidget = Field<Widget>(dialog, "_settingsWidget");
        settingsWidget.IsVisible = true;
        foreach (var x in Seconds(1)) yield return x;
        var scroll = FindScroll(settingsWidget);
        var shots = 0;
        if (scroll is not null)
        {
            for (var position = 0f; position < 4000f && shots < 12; position += 300f, shots++)
            {
                scroll.ScrollPosition = position;
                foreach (var x in Seconds(0.6)) yield return x;
                if (shots > 0 && MathF.Abs(scroll.ScrollPosition - (position - 300f)) < 1f) break;
                Shot($"settings_page_{shots:00}");
            }
        }

        metrics["settingsPageShots"] = shots;
        settingsWidget.IsVisible = false;
        CloseLargeMap();
        foreach (var x in Seconds(1)) yield return x;

        // Automatic cave view: a room 20 blocks under the spawn's ground; in, out, and a hand-picked view.
        var view = FieldOrNull(Map, "_mapViewState")!;
        string Mode() => view.GetType().GetProperty("Mode")!.GetValue(view)!.ToString()!;
        var gy = Top(sx, sz);
        for (var y = gy - 22; y <= gy - 19; y++)
            for (var dz = -2; dz <= 2; dz++)
                for (var dx = -2; dx <= 2; dx++)
                    terrain.ChangeCell(sx + dx, y, sz + dz, 0);
        var below = new Vector3(sx + 0.5f, gy - 21.95f, sz + 0.5f);

        // Off by default (the user, 2026-12-07; the default itself is a unit test, a test copy may
        // keep an earlier run's settings): underground the maps then stay on the surface.
        settings.AutoCaveView = false;
        Teleport(below);
        foreach (var x in Seconds(1.5)) yield return x;
        metrics["caveAuto_offIn"] = Mode();
        Check(Mode() == "Surface", $"with it off the maps stay on the surface underground ({Mode()})");
        Teleport(new Vector3(sx + 0.5f, gy + 1.5f, sz + 0.5f));
        foreach (var x in Seconds(1.5)) yield return x;
        settings.AutoCaveView = true;
        Teleport(below);
        foreach (var x in Seconds(1.5)) yield return x;
        metrics["caveAuto_in"] = Mode();
        Check(Mode() == "Cave", $"underground the maps switch to the caves ({Mode()})");
        Shot("settings_minimap_cave");
        view.GetType().GetMethod("ShowSurface")!.Invoke(view, null);
        view.GetType().GetMethod("MarkChosenByHand")!.Invoke(view, null);
        foreach (var x in Seconds(1.5)) yield return x;
        Check(Mode() == "Surface", $"a view picked by hand holds underground ({Mode()})");
        var detector = FieldOrNull(Map, "_autoCave")!;
        string CaveState()
        {
            var p = data.ComponentPlayer.ComponentBody.Position;
            var eye = (int)MathF.Floor(p.Y + (data.ComponentPlayer.ComponentBody.BoxSize.Y * 0.9f));
            var solid = new List<int>();
            for (var y = eye + 1; y <= eye + 48; y++)
            {
                var v = terrain.Terrain.GetCellValue((int)MathF.Floor(p.X), y, (int)MathF.Floor(p.Z));
                var c = Terrain.ExtractContents(v);
                if (c != 0 && BlocksManager.Blocks[c].IsCollidable_(v)) solid.Add(y - eye);
            }
            var held = view.GetType().GetField("_chosenWhileUnderground", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view);
            return $"pos {p.X:0.0},{p.Y:0.00},{p.Z:0.0} eye {eye} solid above +[{string.Join(",", solid.Take(8))}] detector {detector.GetType().GetProperty("Underground")!.GetValue(detector)} held {held?.ToString() ?? "-"} mode {Mode()}";
        }

        Teleport(ground);
        foreach (var x in Seconds(1.5)) yield return x;
        metrics["caveAuto_outAfterHand"] = CaveState();
        Teleport(below);
        foreach (var x in Seconds(1.5)) yield return x;
        metrics["caveAuto_inAgain"] = CaveState();
        Check(Mode() == "Cave", $"going in again switches to the caves ({Mode()})");
        Teleport(ground);
        foreach (var x in Seconds(1.5)) yield return x;
        metrics["caveAuto_out"] = Mode();
        Check(Mode() == "Surface", $"out in the open the maps go back to the surface ({Mode()})");

        // Under a 1-block roof: still the surface.
        for (var dz = -2; dz <= 2; dz++)
            for (var dx = -2; dx <= 2; dx++)
                terrain.ChangeCell(sx + dx, (int)ground.Y + 3, sz + dz, 3);
        foreach (var x in Seconds(1.5)) yield return x;
        Check(Mode() == "Surface", $"a roof is not a cave ({Mode()})");
        _ = drawer;
    }

    static ScrollPanelWidget? FindScroll(Widget widget)
    {
        if (widget is ScrollPanelWidget scroll) return scroll;
        if (widget is ContainerWidget container)
            foreach (var child in container.Children)
                if (FindScroll(child) is { } found) return found;
        return null;
    }

    // ---- look: before/after pictures of the map's colours -------------------------------------

    /// <summary>
    /// Explores a fixed-seed area, then photographs the minimap and the large map by day and by night.
    /// Nothing is checked beyond the run itself: the pictures are compared between packages by eye.
    /// </summary>
    static IEnumerable<bool> Look()
    {
        foreach (var x in EnterWorld(Summer)) yield return x;
        NoteDataRoot();
        var settings = Field<TravelMapSettings>(Map, "_settings");
        settings.ShowCreatureMarkers = false;
        settings.UseDayNightTint = true;
        var lookProperty = settings.GetType().GetProperty("MapLook");
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);

        // Something to cast a shadow and something to glow: a 25-block granite pillar east-south of
        // the spawn and a ring of torches around it, on the ground as generated.
        var sx = (int)MathF.Floor(spawn.X);
        var sz = (int)MathF.Floor(spawn.Z);
        int Top(int x, int z) => terrain.Terrain.GetTopHeight(x, z);
        for (var dz = 0; dz < 3; dz++)
        {
            for (var dx = 0; dx < 3; dx++)
            {
                var px = sx + 6 + dx;
                var pz = sz + 6 + dz;
                var ground = Top(px, pz);
                for (var y = ground + 1; y <= ground + 25; y++) terrain.ChangeCell(px, y, pz, 3);
            }
        }

        // Torches standing on dry ground (data 4: on a floor), the nearest land to a few spots.
        var torches = new List<string>();
        foreach (var (dx, dz) in new[] { (-6, -6), (-6, 0), (0, -6), (-10, -3), (-3, -10), (12, -4) })
        {
            for (var r = 0; r < 6; r++)
            {
                var tx = sx + dx + r;
                var tz = sz + dz;
                var top = Top(tx, tz);
                var below = terrain.Terrain.GetCellContents(tx, top, tz);
                if (below is 18 or 31 or 0) continue;
                terrain.ChangeCell(tx, top + 1, tz, Terrain.ReplaceData(31, 4));
                torches.Add($"{tx},{top + 1},{tz}:{terrain.Terrain.GetCellContents(tx, top + 1, tz)}");
                break;
            }
        }

        metrics["torches"] = torches;

        foreach (var x in Seconds(2)) yield return x;
        frameLog = [];
        const int step = 64;
        for (var dz = -2; dz <= 2; dz++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                phase = $"explore {dx},{dz}";
                Teleport(new Vector3(spawn.X + (dx * step), 120f, spawn.Z + (dz * step)));
                foreach (var x in Seconds(4)) yield return x;
            }
        }

        Teleport(new Vector3(spawn.X, 120f, spawn.Z));
        foreach (var x in Seconds(6)) yield return x;
        metrics["framesWhileExploring"] = Stats(frameLog);
        frameLog = null;

        // What was recorded around the spawn.
        int known = 0, total = 0, shaded = 0, pits = 0, water = 0, glowing = 0;
        for (var z = sz - 128; z < sz + 128; z += 2)
        {
            for (var x = sx - 128; x < sx + 128; x += 2)
            {
                var tile = Store.GetOrLoad((int)MathF.Floor(x / 64f), (int)MathF.Floor(z / 64f));
                if (!tile.TryGetTerrainPixel(x - (64 * (int)MathF.Floor(x / 64f)), z - (64 * (int)MathF.Floor(z / 64f)), out var pixel)) continue;
                total++;
                var relief = pixel.GetType().GetProperty("Relief")?.GetValue(pixel);
                if (relief is null) continue;
                var t = relief.GetType();
                if (!(bool)t.GetProperty("IsKnown")!.GetValue(relief)!) continue;
                known++;
                if ((byte)t.GetProperty("Sun")!.GetValue(relief)! < 128) shaded++;
                if ((byte)t.GetProperty("Sky")!.GetValue(relief)! < 200) pits++;
                if ((byte)t.GetProperty("WaterDepth")!.GetValue(relief)! > 0) water++;
                if ((byte)t.GetProperty("Glow")!.GetValue(relief)! > 0) glowing++;
            }
        }

        metrics["relief"] = new { total, known, inShadow = shaded, lowSky = pits, water, glowing };

        // What recording one chunk costs (sampling plus relief), over the 5 x 5 chunks around the spawn.
        var recorder = Field<ExplorationRecorder>(Map, "_explorationRecorder");
        var timer = Stopwatch.StartNew();
        var recorded = 0;
        for (var round = 0; round < 2; round++)
        {
            for (var cz = -2; cz <= 2; cz++)
            {
                for (var cx = -2; cx <= 2; cx++)
                {
                    if (recorder.RecordChunk(new TerrainChunkCoordinate((sx >> 4) + cx, (sz >> 4) + cz)) == ExplorationRecordResult.Recorded) recorded++;
                }
            }
        }

        metrics["recordChunkMs"] = recorded == 0 ? -1 : Math.Round(timer.Elapsed.TotalMilliseconds / recorded, 3);

        // And what working out one chunk's sun, sky and glow costs (2.9.1+, on a worker thread in game).
        if (FieldOrNull(Map, "_reliefBaker") is { } baker)
        {
            var bake = baker.GetType().GetMethod("Bake")!;
            var pending = baker.GetType().GetProperty("PendingCount")!;
            // The game's own bake runs on a worker; wait until it is idle (one baker, one caller).
            foreach (var x in Until(() => (int)pending.GetValue(baker)! == 0, 60, "relief bake idle")) yield return x;
            foreach (var x in Seconds(1)) yield return x;
            timer.Restart();
            var baked = 0;
            for (var cz = -2; cz <= 2; cz++)
            {
                for (var cx = -2; cx <= 2; cx++)
                {
                    if ((bool)bake.Invoke(baker, [new TerrainChunkCoordinate((sx >> 4) + cx, (sz >> 4) + cz)])!) baked++;
                }
            }

            metrics["bakeChunkMs"] = baked == 0 ? -1 : Math.Round(timer.Elapsed.TotalMilliseconds / baked, 3);
            foreach (var x in Seconds(3)) yield return x;
        }

        var info = GameManager.Project.FindSubsystem<SubsystemGameInfo>(true);
        var looks = lookProperty is null
            ? new object?[] { null }
            // The oblique look was taken out before 2.9.1 shipped; its code stays, unreachable from settings.
            : Enum.GetNames(lookProperty.PropertyType).Where(name => name != "Oblique").Cast<object?>().ToArray();
        foreach (var lookName in looks)
        {
            var prefix = lookName is null ? "look" : "look_" + ((string)lookName).ToLowerInvariant();
            if (lookName is not null) lookProperty!.SetValue(settings, Enum.Parse(lookProperty.PropertyType, (string)lookName));
            phase = $"look {lookName}";
            foreach (var (time, label) in new[] { (TimeOfDayMode.Day, "day"), (TimeOfDayMode.Night, "night") })
            {
                info.WorldSettings.TimeOfDayMode = time;
                foreach (var x in Seconds(3)) yield return x;
                Shot($"{prefix}_minimap_{label}");

                // The mini map at its closest zoom (2.9.1: two texels a block with light on).
                var miniZoom = settings.GetType().GetProperty("MiniMapBlocksPerPixel")!;
                var miniBefore = miniZoom.GetValue(settings)!;
                miniZoom.SetValue(settings, 0.5f);
                foreach (var x in Seconds(3)) yield return x;
                Shot($"{prefix}_minimap_0.5_{label}");
                miniZoom.SetValue(settings, miniBefore);
                foreach (var zoom in new[] { 0.5f, 0.2f })
                {
                    var dialog = OpenLargeMap(new Vector2(spawn.X, spawn.Z));
                    var mapSettings = FieldOrNull(dialog, "_settings")!;
                    mapSettings.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(mapSettings, zoom);
                    foreach (var x in Seconds(2)) yield return x;
                    dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(spawn.X, spawn.Z)]);
                    frameLog = [];
                    foreach (var x in Seconds(10)) yield return x;
                    metrics[$"{prefix}_large_{zoom:0.0}_{label}_frames"] = Stats(frameLog);
                    frameLog = null;
                    var size = Window.Size;
                    SettingsManager.ShowGuiInScreenshots = true;
                    SettingsManager.ShowLogoInScreenshots = false;
                    if (!Phone) ScreenCaptureManager.Capture(size.X > 0 ? size.X : 1280, size.Y > 0 ? size.Y : 720, $"{prefix}_large_{zoom:0.0}_{label}.png");
                    yield return true;
                    if (lookName as string == "Oblique" && zoom == 0.2f && label == "day")
                    {
                        // Picking on the oblique map: the pillar's top is drawn ~21 blocks north of its
                        // foot; turning that map point back must find the pillar's column.
                        var surface = FieldOrNull(dialog, "_surface")!;
                        var toPlane = surface.GetType().GetMethod("ToPlane")!;
                        var planeToWorld = surface.GetType().GetMethod("PlaneToWorld")!;
                        var pillarTop = new System.Numerics.Vector3(sx + 7.5f, Top(sx + 7, sz + 7) + 0.5f, sz + 7.5f);
                        var plane = (System.Numerics.Vector2)toPlane.Invoke(surface, [pillarTop])!;
                        var picked = (System.Numerics.Vector2)planeToWorld.Invoke(surface, [plane])!;
                        metrics["obliquePick"] = new { pillarTop = $"{pillarTop.X},{pillarTop.Y},{pillarTop.Z}", plane = $"{plane.X:0.0},{plane.Y:0.0}", picked = $"{picked.X:0.0},{picked.Y:0.0}" };
                        Check((int)MathF.Floor(picked.X) == sx + 7 && (int)MathF.Floor(picked.Y) == sz + 7, $"oblique pick finds the pillar: {picked}");
                    }
                    CloseLargeMap();
                    foreach (var x in Seconds(1)) yield return x;
                }

                // 2.9.1: a pinch from 1 to 0.25 blocks a pixel over 5 s (the detail fades in on the way,
                // a repaint each quarter step), then how long the closest zoom takes to fill.
                if (lookName as string == "Shaded" && label == "day")
                {
                    var dialog = OpenLargeMap(new Vector2(spawn.X, spawn.Z));
                    var mapSettings = FieldOrNull(dialog, "_settings")!;
                    var zoomProperty = mapSettings.GetType().GetProperty("LargeMapBlocksPerPixel")!;
                    zoomProperty.SetValue(mapSettings, 1f);
                    foreach (var x in Seconds(2)) yield return x;
                    dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(spawn.X, spawn.Z)]);
                    foreach (var x in Seconds(4)) yield return x;
                    var surface = Field<MapSurfaceWidget>(dialog, "_surface");
                    var modelField = typeof(MapSurfaceWidget).GetField("_terrainTextureModel", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    int Dirty() => modelField.GetValue(surface) is { } m ? (int)m.GetType().GetProperty("DirtyCellCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(m)! : -1;
                    frameLog = [];
                    var began = Time.RealTime;
                    while (Time.RealTime - began < 5.0)
                    {
                        var t = (float)((Time.RealTime - began) / 5.0);
                        var zoomNow = 1f / (1f + (3f * t));
                        zoomProperty.SetValue(mapSettings, zoomNow);
                        yield return true;
                    }

                    zoomProperty.SetValue(mapSettings, 0.25f);
                    metrics["zoomSweep_frames"] = Stats(frameLog);
                    frameLog = [];
                    var settledAt = Time.RealTime;
                    while (Time.RealTime - settledAt < 20 && !(Dirty() == 0 && Time.RealTime - settledAt > 1.0)) yield return true;
                    metrics["zoomSweep_fill"] = new { seconds = Math.Round(Time.RealTime - settledAt, 2), cellsLeft = Dirty(), frames = Stats(frameLog), zoom = surface.Transform.BlocksPerPixel };
                    frameLog = null;
                    CloseLargeMap();
                    foreach (var x in Seconds(1)) yield return x;
                }
            }
        }

        metrics["spawn"] = $"{spawn.X:0},{spawn.Y:0},{spawn.Z:0}";

        // Texture colours (2.9.1+): read every block's top texture, vanilla ones too, so run_isolated's caller can
        // compare them with the bundled palette (a flipped or shifted read shows up as unrelated colours).
        var colorsType = typeof(TravelMapComponent).Assembly.GetType("SurvivalcraftTravelMap.Map.BlockTextureColors");
        if (colorsType is not null)
        {
            var texture = GameManager.Project.FindSubsystem<SubsystemBlocksTexture>(true).BlocksTexture;
            var build = colorsType.GetMethod("Build")!;
            object?[] arguments = build.GetParameters().Length == 3 ? [texture, (Func<int, bool>)(_ => false), 4] : [texture, (Func<int, bool>)(_ => false)];
            var all = (System.Collections.IDictionary)build.Invoke(null, arguments)!;
            var sample = new Dictionary<string, int[]>();
            foreach (System.Collections.DictionaryEntry e in all)
            {
                var c = (Rgba32)e.Value!;
                sample[e.Key.ToString()!] = [c.R, c.G, c.B];
            }

            metrics["textureColors"] = sample;
            var source = FieldOrNull(Map, "_terrainMapSource");
            var used = source?.GetType().GetProperty("TextureColors", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(source) as System.Collections.ICollection;
            metrics["unlistedBlocksWithTextureColor"] = used?.Count ?? -1;
            metrics["blocksTextureSize"] = $"{texture.Width}x{texture.Height}";
        }
    }

    // ---- colorcheck: the map's colours against the game's own picture ---------------------

    /// <summary>
    /// Finds a few areas each covered mostly by one kind of ground (grass, forest, sand, water, snow), photographs each
    /// straight down with the game's own renderer (a fixed camera, no GUI) and then on the large map, flat and shaded.
    /// For every block whose top is not hidden by a taller neighbour it reports where its top lands in each picture;
    /// colorcheck.py samples the pictures there and compares the colours block by block.
    /// </summary>
    static IEnumerable<bool> ColorCheck()
    {
        foreach (var x in EnterWorld(Summer)) yield return x;
        NoteDataRoot();
        var settings = Field<TravelMapSettings>(Map, "_settings");
        settings.ShowCreatureMarkers = false;
        settings.UseDayNightTint = true;
        var lookProperty = settings.GetType().GetProperty("MapLook");
        var info = GameManager.Project.FindSubsystem<SubsystemGameInfo>(true);
        info.WorldSettings.AreWeatherEffectsEnabled = false;
        info.WorldSettings.TimeOfDayMode = TimeOfDayMode.Day;
        SettingsManager.VisibilityRange = 128;
        data.ComponentPlayer.ComponentLocomotion.IsCreativeFlyEnabled = true;
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        int Top(int x, int z) => terrain.Terrain.GetTopHeight(x, z);
        int Content(int x, int z) => terrain.Terrain.GetCellContents(x, Top(x, z), z);

        const int step = 64, reach = 3;
        frameLog = [];
        for (var dz = -reach; dz <= reach; dz++)
        {
            for (var dx = -reach; dx <= reach; dx++)
            {
                phase = $"explore {dx},{dz}";
                Teleport(new Vector3(spawn.X + (dx * step), 140f, spawn.Z + (dz * step)));
                foreach (var x in Seconds(3)) yield return x;
            }
        }

        metrics["framesWhileExploring"] = Stats(frameLog);
        frameLog = null;

        // Pick, per kind, the 24 x 24 window (on an 8-block grid) with the most blocks of that kind on top, among
        // blocks the map has recorded.
        var kinds = new (string Name, int[] Ids)[]
        {
            ("grass", [8, 19]), ("forest", [12, 13, 14, 225, 256]), ("sand", [7]), ("water", [18]), ("snow", [61, 62]),
        };
        const int half = 12, span = 2 * half;
        var sx = (int)MathF.Floor(spawn.X);
        var sz = (int)MathF.Floor(spawn.Z);
        var extent = (reach * step) - 16;
        bool Recorded(int x, int z)
        {
            var c = TileCoordinate.FromWorld(x, z);
            return Store.GetOrLoad(c.TileX, c.TileZ).TryGetTerrainPixel(c.LocalX, c.LocalZ, out var p) && p.Color.A > 0;
        }

        var sites = new List<(string Name, int X, int Z, double Share)>();
        foreach (var (name, ids) in kinds)
        {
            (int X, int Z, double Share) best = (0, 0, 0);
            for (var cz = sz - extent; cz <= sz + extent; cz += 8)
            {
                for (var cx = sx - extent; cx <= sx + extent; cx += 8)
                {
                    int hits = 0, seen = 0;
                    for (var z = cz - half; z < cz + half; z += 2)
                    for (var x = cx - half; x < cx + half; x += 2)
                    {
                        seen++;
                        if (Array.IndexOf(ids, Content(x, z)) >= 0 && Recorded(x, z)) hits++;
                    }

                    var share = hits / (double)seen;
                    if (share > best.Share) best = (cx, cz, share);
                }
            }

            notes.Add($"site {name}: {best.X},{best.Z} share {best.Share:0.00}");
            if (best.Share >= 0.4) sites.Add((name, best.X, best.Z, best.Share));
        }

        // And the most uneven ground: steps, cliffs and their shadows.
        {
            (int X, int Z, double Share) best = (0, 0, 0);
            for (var cz = sz - extent; cz <= sz + extent; cz += 8)
            {
                for (var cx = sx - extent; cx <= sx + extent; cx += 8)
                {
                    int lo = int.MaxValue, hi = int.MinValue, known = 0, seen = 0;
                    for (var z = cz - half; z < cz + half; z += 2)
                    for (var x = cx - half; x < cx + half; x += 2)
                    {
                        seen++;
                        if (!Recorded(x, z) || Content(x, z) == 18) continue;
                        known++;
                        lo = Math.Min(lo, Top(x, z)); hi = Math.Max(hi, Top(x, z));
                    }

                    if (known < seen * 0.8) continue;
                    var spread = hi - lo;
                    if (spread > best.Share) best = (cx, cz, spread);
                }
            }

            notes.Add($"site hill: {best.X},{best.Z} spread {best.Share}");
            if (best.Share >= 6) sites.Add(("hill", best.X, best.Z, best.Share));
        }

        var gameWidget = data.ComponentPlayer.GameWidget;
        var previousCamera = gameWidget.ActiveCamera;
        var size = Window.Size;
        var width = size.X > 0 ? size.X : 1280;
        var height = size.Y > 0 ? size.Y : 720;
        var looks = lookProperty is null ? new object?[] { null } : new object?[] { "Flat", "Shaded", "Shaded@0.5", "ShadedB" };

        // Texture grain (step 3's option B) is a static of the map's; looked up by name so the lab
        // still runs against builds without it.
        // From 2.9.1's grain setting on, the component sets the strength from the setting every frame,
        // so the setting is what to change; the bare strength is for the build before the setting.
        var grainSetting = settings.GetType().GetProperty("UseTextureGrain");
        var grainStrength = typeof(TravelMapComponent).Assembly.GetType("SurvivalcraftTravelMap.Map.MapTopPatterns")?.GetProperty("Strength");
        var hasGrain = grainSetting is not null || grainStrength is not null;
        void SetGrain(bool on)
        {
            if (grainSetting is not null) grainSetting.SetValue(settings, on);
            else grainStrength?.SetValue(null, on ? 1f : 0f);
        }

        notes.Add("texture grain " + (!hasGrain ? "not in this build" : grainSetting is not null ? "available (setting)" : "available"));
        var results = new List<object>();
        var textures = new List<object>();
        var perSite = new List<(string Name, int X, int Z, double Share, int Ground, List<Dictionary<string, object>> Blocks, Dictionary<string, string> MapShots)>();

        // First the map's pictures, before the game's camera is touched: the large map over each site, zoomed in as
        // far as it goes (4 pixels a block), flat and shaded.
        foreach (var site in sites)
        {
            phase = "colorcheck map " + site.Name;
            var ground = Top(site.X, site.Z);
            Teleport(new Vector3(site.X + 0.5f, ground + 70f, site.Z + 0.5f));
            foreach (var x in Seconds(6)) yield return x;
            var blocks = new List<Dictionary<string, object>>();
            for (var z = site.Z - half; z < site.Z + half; z++)
            {
                for (var x = site.X - half; x < site.X + half; x++)
                {
                    var top = Top(x, z);
                    var hidden = false;
                    for (var nz = -1; nz <= 1 && !hidden; nz++)
                    for (var nx = -1; nx <= 1 && !hidden; nx++)
                        hidden = Top(x + nx, z + nz) > top;
                    var c = TileCoordinate.FromWorld(x, z);
                    var mapped = Store.GetOrLoad(c.TileX, c.TileZ).TryGetTerrainPixel(c.LocalX, c.LocalZ, out var pixel) && pixel.Color.A > 0;
                    blocks.Add(new Dictionary<string, object>
                    {
                        ["x"] = x, ["z"] = z, ["top"] = top, ["content"] = Content(x, z), ["hidden"] = hidden, ["mapped"] = mapped,
                        ["mapColor"] = mapped ? new[] { (int)pixel.Color.R, pixel.Color.G, pixel.Color.B } : Array.Empty<int>(),
                    });
                }
            }

            var mapShots = new Dictionary<string, string>();
            foreach (var lookName in looks)
            {
                var spec = (lookName as string ?? "default").Split('@');
                var key = spec.Length > 1 ? spec[0] + "_half" : spec[0];
                var zoom = spec.Length > 1 ? float.Parse(spec[1], System.Globalization.CultureInfo.InvariantCulture) : 0.25f;
                var optionB = spec[0].EndsWith("B");
                if (optionB && !hasGrain) continue;
                if (hasGrain) SetGrain(optionB);
                if (lookName is not null) lookProperty!.SetValue(settings, Enum.Parse(lookProperty.PropertyType, optionB ? spec[0][..^1] : spec[0]));
                var dialog = OpenLargeMap(new Vector2(site.X, site.Z));
                var mapSettings = FieldOrNull(dialog, "_settings")!;
                mapSettings.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(mapSettings, zoom);
                foreach (var x in Seconds(2)) yield return x;
                dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(site.X, site.Z)]);

                // How long the map takes to fill in at this zoom, and what the frames cost meanwhile.
                var surface = Field<MapSurfaceWidget>(dialog, "_surface");
                var opened = Time.RealTime;
                frameLog = [];
                object? model = null;
                int Dirty() => model is null ? -1 : (int)model.GetType().GetProperty("DirtyCellCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!;
                var modelField = typeof(MapSurfaceWidget).GetField("_terrainTextureModel", BindingFlags.Instance | BindingFlags.NonPublic)!;
                while (Time.RealTime - opened < 15 && !((model = modelField.GetValue(surface)) is not null && Dirty() == 0 && Time.RealTime - opened > 1.0)) yield return true;
                if (Time.RealTime - opened >= 15)
                {
                    string F(object? owner, string name) => owner?.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner) switch
                    {
                        null => "null",
                        Task t => $"task {t.Status} {t.Exception?.InnerException?.GetType().Name} {t.Exception?.InnerException?.Message}",
                        var v => v.ToString() ?? "?",
                    };
                    notes.Add($"map {site.Name} {key} not filled after 15 s ({Dirty()} cells left): surface size {surface.ActualSize} visible {surface.IsVisible} parent {surface.ParentWidget?.IsVisible} "
                        + $"broken {F(surface, "_terrainTexturePathBroken")} fill {F(model, "_fillTask")} rebuild {F(model, "_rebuildInFlight")} bgBroken {F(model, "_backgroundFillBroken")} "
                        + $"size {F(model, "_textureSize")} shift {F(model, "_texelShift")} presented {F(model, "_presentedTextureSize")} pending {F(model, "_pendingTextureSize")}/{F(model, "_pendingTexelShift")} "
                        + $"origin {F(model, "_originX")},{F(model, "_originZ")} look {F(model, "_paintedLook")} oblique {F(model, "_oblique")} transform {surface.Transform}");
                }
                var filled = Time.RealTime - opened;
                var frames = Stats(frameLog);
                frameLog = null;
                foreach (var x in Seconds(2)) yield return x;
                if (model is not null)
                {
                    int Prop(string name) => model.GetType().GetProperty(name)?.GetValue(model) is int v ? v : -1;
                    textures.Add(new { site = site.Name, look = key, zoom, textureSize = Prop("TextureSize"), texelsPerBlock = Prop("TexelsPerBlock"), texelBlocks = Prop("TexelBlocks"), fillSeconds = Math.Round(filled, 2), frames });
                }

                var transform = surface.Transform;
                foreach (var b in blocks)
                {
                    // The oblique view draws a top up the picture by its height.
                    var planeZ = spec[0].StartsWith("Oblique")
                        ? SurvivalcraftTravelMap.Map.ObliqueProjection.PlaneZ((int)b["z"] + 0.5f, (int)b["top"] + 1)
                        : (int)b["z"] + 0.5f;
                    var local = transform.WorldToScreen(new System.Numerics.Vector2((int)b["x"] + 0.5f, planeZ));
                    var at = surface.WidgetToScreen(new Vector2(local.X, local.Y));
                    b["map_" + key] = new[] { Finite(at.X), Finite(at.Y) };
                }

                SettingsManager.ShowGuiInScreenshots = true;
                SettingsManager.ShowLogoInScreenshots = false;
                var shot = $"color_{site.Name}_map_{key.ToLowerInvariant()}.png";
                ScreenCaptureManager.Capture(width, height, shot);
                mapShots[key] = shot;
                yield return true;
                CloseLargeMap();
                foreach (var x in Seconds(1)) yield return x;
            }

            perSite.Add((site.Name, site.X, site.Z, site.Share, ground, blocks, mapShots));
        }

        // Then the game's pictures: straight down from 40 blocks above each site, the camera's up pointing to -Z, no GUI.
        foreach (var site in perSite)
        {
            phase = "colorcheck game " + site.Name;
            var cameraHeight = site.Ground + 40f;
            Teleport(new Vector3(site.X + 0.5f, cameraHeight + 30f, site.Z + 0.5f));
            foreach (var x in Seconds(6)) yield return x;
            var camera = gameWidget.FindCamera<FixedCamera>();
            gameWidget.ActiveCamera = camera;
            camera.SetupPerspectiveCamera(new Vector3(site.X + 0.5f, cameraHeight, site.Z + 0.5f), new Vector3(0f, -1f, 0f), new Vector3(0f, 0f, -1f));
            foreach (var x in Seconds(3)) yield return x;
            foreach (var b in site.Blocks)
            {
                var x = (int)b["x"];
                var z = (int)b["z"];
                var top = (int)b["top"];
                var screen = camera.WorldToScreen(new Vector3(x + 0.5f, top + 1f, z + 0.5f), Matrix.Identity);
                var corner = camera.WorldToScreen(new Vector3(x + 1f, top + 1f, z + 1f), Matrix.Identity);
                b["game"] = new[] { Finite(screen.X), Finite(screen.Y), Finite(MathF.Abs(corner.X - screen.X) * 2f) };
            }

            SettingsManager.ShowGuiInScreenshots = false;
            SettingsManager.ShowLogoInScreenshots = false;
            var gameShot = $"color_{site.Name}_game.png";
            ScreenCaptureManager.Capture(width, height, gameShot);
            yield return true;
            gameWidget.ActiveCamera = previousCamera;
            foreach (var x in Seconds(1)) yield return x;
            results.Add(new { site.Name, site.X, site.Z, site.Share, ground = site.Ground, gameShot, mapShots = site.MapShots, blocks = site.Blocks });
        }

        if (lookProperty is not null) lookProperty.SetValue(settings, Enum.Parse(lookProperty.PropertyType, "Shaded"));
        metrics["colorcheck"] = new { width, height, sites = results };
        metrics["mapTextures"] = textures;
        Check(results.Count >= 3, $"colorcheck found {results.Count} sites");
    }

    /// <summary>A screen coordinate for the result file: JSON has no infinity, so a point that does not project is -1.</summary>
    static float Finite(float value) => float.IsFinite(value) ? MathF.Round(value, 1) : -1f;

    // ---- shared ----------------------------------------------------------------------------

    static ContainerWidget Games => ScreensManager.FindScreen<GameScreen>("Game").Children.Find<ContainerWidget>("GamesWidget");

    static IEnumerable<bool> Seconds(double seconds, Action? each = null)
    {
        var until = Time.RealTime + seconds;
        while (Time.RealTime < until) { each?.Invoke(); yield return true; }
    }

    static IEnumerable<bool> Until(Func<bool> done, double timeout, string what)
    {
        var until = Time.RealTime + timeout;
        while (!done())
        {
            if (Time.RealTime > until) throw new TimeoutException(what);
            yield return true;
        }
    }

    internal static void DrainTouches()
    {
        while (PendingTouches.Count > 0) PendingTouches.Dequeue()();
    }

    static IEnumerable<bool> EnterWorld(
        float timeOfYear,
        TerrainGenerationMode generation = TerrainGenerationMode.Continent,
        bool existing = false,
        GameMode gameMode = GameMode.Creative)
    {
        while (ScreensManager.CurrentScreen is not MainMenuScreen) yield return true;
#if TM_NET
        // Switching screens during the menu's entry animation lands back on the menu; also close the update notice.
        foreach (var x in Seconds(3)) yield return x;
        DialogsManager.HideAllDialogs();
#endif
        SettingsManager.VisibilityRange = 64;
        SettingsManager.SoundsVolume = 0;
        SettingsManager.MusicVolume = 0;
        WorldInfo world;
        if (existing)
        {
            // Reopen the world an earlier run saved (upgrade test: recorded by 2.8.0, opened by 2.9.0).
            WorldsManager.UpdateWorldsList();
            world = WorldsManager.WorldInfos.FirstOrDefault(w => w.WorldSettings.Name == WorldName)
                ?? throw new InvalidOperationException("no saved world " + WorldName);
        }
        else
        {
            world = WorldsManager.CreateWorld(new WorldSettings
            {
                Name = WorldName,
                Seed = "20261114",
                GameMode = gameMode,
                TerrainGenerationMode = generation,
                EnvironmentBehaviorMode = EnvironmentBehaviorMode.Living,
                AreWeatherEffectsEnabled = true,
                TimeOfDayMode = TimeOfDayMode.Day,
                AreSeasonsChanging = false,
                TimeOfYear = timeOfYear,
            });
        }
#if TM_NET
        CommonLib.Net.StartLocal();   // normally done by the loading screen, which the lab skips
#endif
        // Also normally set by the loading screen: the Ghoul mod reads the world from it while its subsystems load.
        if (ScreensManager.FindScreen<Screen>("GameLoading") is { } loading
            && loading.GetType().GetField("m_worldInfo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is { } worldField)
            worldField.SetValue(loading, world);
        LoadProject(world);
        var players = GameManager.Project.FindSubsystem<SubsystemPlayers>(true);
        if (existing && players.PlayersData.Count > 0)
        {
            // The saved player, so the map opens the same per-player storage it wrote before.
            data = players.PlayersData[0];
        }
        else
        {
            data = new PlayerData(GameManager.Project) { Name = "Lab", InputDevice = WidgetInputDevice.All };
#if TM_NET
            data.SetMain();
#endif
            players.AddPlayerData(data);
        }
        ScreensManager.SwitchScreen("Game");
        var entered = Time.RealTime;
        while (!data.IsReadyForPlaying)
        {
            if (Time.RealTime - entered > 120) throw new TimeoutException("player ready");
            if (ScreensManager.CurrentScreen is MainMenuScreen && Time.RealTime - entered > 3)
            {
                DialogsManager.HideAllDialogs();
                ScreensManager.SwitchScreen("Game");
                entered = Time.RealTime;
                notes.Add("retried entering the game");
            }

            yield return true;
        }
        var l = data.ComponentPlayer.ComponentLocomotion;
        l.IsCreativeFlyEnabled = true;
        foreach (var x in Seconds(3)) yield return x;
    }

    /// <summary>
    /// GameManager.LoadProject(world, games), whatever extra parameters this build's overload has (the
    /// phone's 1.9.3.2 multiplayer build differs from the PC's 1.9.3.1); extra parameters get their
    /// defaults.
    /// </summary>
    static void LoadProject(WorldInfo world)
    {
        var overloads = typeof(GameManager).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == "LoadProject")
            .OrderBy(m => m.GetParameters().Length)
            .ToArray();
        notes.Add("LoadProject overloads: " + string.Join(" | ", overloads.Select(m => string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)))));
        foreach (var method in overloads)
        {
            var parameters = method.GetParameters();
            if (parameters.Length < 2 || parameters[0].ParameterType != typeof(WorldInfo) || !parameters[1].ParameterType.IsInstanceOfType(Games))
            {
                continue;
            }

            var arguments = parameters.Select((p, i) => i == 0 ? world : i == 1 ? Games
                : p.HasDefaultValue ? p.DefaultValue
                : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
            method.Invoke(null, arguments);
            return;
        }

        throw new MissingMethodException("no usable GameManager.LoadProject: " + notes[^1]);
    }

    static bool notedStartSettings;
    static TravelMapComponent Map => data.ComponentPlayer.Entity.FindComponent<TravelMapComponent>(true);

    static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    static object? FieldOrNull(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner);

    static void Shot(string name)
    {
        if (Phone) return;
        SettingsManager.ShowGuiInScreenshots = true;
        ScreenCaptureManager.Capture(1280, 720, name + ".png");
    }

    static void Teleport(Vector3 position)
    {
        var body = data.ComponentPlayer.ComponentBody;
        body.Position = position;
        body.Velocity = Vector3.Zero;
    }

    static Dialog OpenLargeMap(Vector2 world)
    {
        var dialog = Field<Dialog>(Map, "_largeMapDialog");
        if (!DialogsManager.Dialogs.Contains(dialog)) DialogsManager.ShowDialog(data.ComponentPlayer.GuiWidget, dialog);
        dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(world.X, world.Y)]);
        return dialog;
    }

    static void CloseLargeMap()
    {
        var dialog = Field<Dialog>(Map, "_largeMapDialog");
        if (DialogsManager.Dialogs.Contains(dialog)) DialogsManager.HideDialog(dialog);
    }

    static object Stats(List<double> frames)
    {
        if (frames.Count == 0) return new { count = 0 };
        var sorted = frames.OrderBy(v => v).ToArray();
        double P(double q) => sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))];
        return new { count = sorted.Length, p50 = Math.Round(P(.5), 3), p99 = Math.Round(P(.99), 3), max = Math.Round(sorted[^1], 3) };
    }

    // ---- season ----------------------------------------------------------------------------

    static IEnumerable<bool> Season()
    {
        foreach (var x in EnterWorld(Winter)) yield return x;
        var info = GameManager.Project.FindSubsystem<SubsystemGameInfo>(true);
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        foreach (var x in Until(() => terrain.Terrain.SeasonTemperature == -24, 10, "winter season temperature")) yield return x;

        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var home = new Point2((int)MathF.Floor(spawn.X), (int)MathF.Floor(spawn.Z));
        notes.Add($"spawn {home.X},{home.Y}");

        // Let the map record the neighbourhood in winter.
        foreach (var x in Until(() => RecordedCount(home, 40) > 0.9 * 81 * 81, 120, "winter recording around spawn")) yield return x;
        foreach (var x in Seconds(5)) yield return x;
        var region = RegionPixels(home, 40);
        notes.Add($"region pixels {region.Count}, land {region.Count(p => p.Kind == (int)MapSeasonKind.Land)}, water {region.Count(p => p.Kind == (int)MapSeasonKind.Water)}, fixed {region.Count(p => p.Kind == (int)MapSeasonKind.Fixed)}, legacy {region.Count(p => p.Kind == (int)MapSeasonKind.None)}");
        Check(region.Count(p => p.Kind is (int)MapSeasonKind.Land or (int)MapSeasonKind.Water) > region.Count / 4, "winter: most of the recorded neighbourhood is seasonal (land or shore water)");
        metrics["winterSnowObserved"] = region.Count(p => p.ObservedFrozen);
        // Informational only: chunks around spawn were generated before the terrain updater first published the
        // winter temperature (it does so once a second), so they carry no snow yet although the map, rightly, predicts
        // what they will look like the next time they load.
        Agreement(region, MapSeason.Current, out var agreeHere, out _);
        metrics["winter_on_site_first_load"] = agreeHere;

        foreach (var phase in new[] { (Summer, 0, "summer"), (Winter, -24, "winter") })
        {
            // Leave until the region is unloaded, step the season, look from afar, then go back.
            Teleport(new Vector3(home.X + 3000, 150, home.Y));
            foreach (var x in Until(() => terrain.Terrain.GetChunkAtCell(home.X, home.Y) == null, 120, "region unloaded")) yield return x;
            foreach (var x in Seconds(2)) yield return x;

            frameLog = [];
            foreach (var x in Seconds(3)) yield return x;
            var before = frameLog;
            frameLog = [];
            info.WorldSettings.TimeOfYear = phase.Item1;
            foreach (var x in Until(() => terrain.Terrain.SeasonTemperature == phase.Item2, 10, phase.Item3 + " season temperature")) yield return x;
            foreach (var x in Seconds(3)) yield return x;
            metrics[$"frames_minimap_{phase.Item3}"] = new { before = Stats(before), after = Stats(frameLog) };
            frameLog = null;
            Check(MapSeason.Current.Temperature == phase.Item2, $"{phase.Item3}: the map sees season temperature {phase.Item2}");

            var predicted = RegionPixels(home, 56);
            var predictedFrozen = predicted.Count(p => IsFrozenOnMap(p, MapSeason.Current));
            metrics[$"{phase.Item3}_predictedFrozen"] = predictedFrozen;

            // The large map over the region, from afar, with a season step while it is open.
            OpenLargeMap(new Vector2(home.X, home.Y));
            foreach (var x in Seconds(3)) yield return x;
            Shot($"largemap_from_afar_{phase.Item3}");
            yield return true;
            frameLog = [];
            info.WorldSettings.TimeOfYear = phase.Item1 == Summer ? Winter : Summer;
            foreach (var x in Seconds(3)) yield return x;
            var flipped = frameLog;
            frameLog = [];
            info.WorldSettings.TimeOfYear = phase.Item1;
            foreach (var x in Seconds(3)) yield return x;
            metrics[$"frames_largemap_{phase.Item3}"] = new { stepAway = Stats(flipped), stepBack = Stats(frameLog) };
            frameLog = null;
            Shot($"largemap_from_afar_{phase.Item3}_again");
            yield return true;
            CloseLargeMap();

            Teleport(new Vector3(home.X + 0.5f, 150, home.Y + 0.5f));
            var reloadStarted = Time.RealTime;
            while (!ColumnsReady(terrain, home, 40))
            {
                if (Time.RealTime - reloadStarted > 180)
                {
                    var states = new Dictionary<string, int>();
                    for (var z = home.Y - 40; z <= home.Y + 40; z += 16)
                    for (var x = home.X - 40; x <= home.X + 40; x += 16)
                    {
                        var key = terrain.Terrain.GetChunkAtCell(x, z) is { } c ? c.State.ToString() : "null";
                        states[key] = states.GetValueOrDefault(key) + 1;
                    }

                    throw new TimeoutException($"region reloaded: player at {data.ComponentPlayer.ComponentBody.Position}, home {home}, chunk states "
                        + string.Join(", ", states.Select(kv => $"{kv.Key}={kv.Value}")));
                }

                yield return true;
            }
            foreach (var x in Seconds(4)) yield return x;
            var agreement = Agreement(predicted, MapSeason.Current, out var detail, out var land);
            metrics[$"{phase.Item3}_agreement"] = detail;
            Check(land >= 0.99, $"{phase.Item3}: snow on land predicted from afar matches the terrain on return ({detail})");

            // Water: melting is certain, freezing on load is random (about half), so the map never guesses new ice and
            // only the summer comparison covers water.
            if (phase.Item3 == "summer")
                Check(agreement >= 0.99, $"summer: everything predicted from afar, water included, matches on return ({detail})");
            OpenLargeMap(new Vector2(home.X, home.Y));
            foreach (var x in Seconds(3)) yield return x;
            Shot($"largemap_on_site_{phase.Item3}");
            yield return true;
            CloseLargeMap();
        }

        Check(metrics["summer_predictedFrozen"] is int s && metrics["winter_predictedFrozen"] is int w && w > s,
            "more of the region shows frozen in winter than in summer");
    }

    // Kind is a MapSeasonKind stored as int: the game enumerates every type of this assembly, and a field typed with a
    // 2.8-only enum would stop the lab loading next to the 2.7.1 package (the touch negative control).
    readonly record struct RegionPixel(int X, int Z, int Kind, bool ObservedFrozen, MapTerrainPixel Pixel);

    static ExplorationTileStore Store => Field<ExplorationTileStore>(Map, "_tileStore");

    static int RecordedCount(Point2 center, int radius) => RegionPixels(center, radius).Count;

    static List<RegionPixel> RegionPixels(Point2 center, int radius)
    {
        var list = new List<RegionPixel>();
        var store = Store;
        for (var z = center.Y - radius; z <= center.Y + radius; z++)
        for (var x = center.X - radius; x <= center.X + radius; x++)
        {
            var c = TileCoordinate.FromWorld(x, z);
            if (!store.GetOrLoad(c.TileX, c.TileZ).TryGetTerrainPixel(c.LocalX, c.LocalZ, out var p)) continue;
            var s = p.Season;
            var kind = s.Land != 0 ? MapSeasonKind.Land : s.Water != 0 ? MapSeasonKind.Water : (s.IsSeasonal ? MapSeasonKind.None : MapSeasonKind.Fixed);
            list.Add(new RegionPixel(x, z, (int)kind, s.LandFrozen != 0 || s.WaterFrozen != 0, p));
        }

        return list;
    }

    static bool IsFrozenOnMap(RegionPixel p, MapSeason season) =>
        SeasonalTerrainColor.Resolve(p.Pixel.Color, p.Pixel.Season, season) != p.Pixel.Color;

    static bool ColumnsReady(SubsystemTerrain terrain, Point2 center, int radius)
    {
        for (var z = center.Y - radius; z <= center.Y + radius; z += 16)
        for (var x = center.X - radius; x <= center.X + radius; x += 16)
        {
            // The game loads only chunks whose centre lies within 64 blocks (VisibilityRange 64): the square's corners
            // reach past that from some spawn points, and their chunks never load (2026-12-09).
            var centreX = ((x >> 4) * 16) + 8 - center.X;
            var centreZ = ((z >> 4) * 16) + 8 - center.Y;
            if ((centreX * centreX) + (centreZ * centreZ) > 62 * 62) continue;
            // Freezing and snowing happen when the chunk initialises, long before it is fully lit; on 1.9.5.1 some chunks
            // under a player hovering high up stayed short of Valid for minutes, so wait only until the surface is readable
            // (the threshold the map itself records at).
            if (terrain.Terrain.GetChunkAtCell(x, z) is not { } chunk || chunk.State < TerrainChunkState.InvalidPropagatedLight) return false;
        }
        return true;
    }

    static double Agreement(List<RegionPixel> pixels, MapSeason season, out string detail, out double landRatio)
    {
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true).Terrain;
        int agree = 0, total = 0, mapOnly = 0, terrainOnly = 0, landTotal = 0, landAgree = 0, waterTotal = 0, waterAgree = 0;
        var groups = new Dictionary<string, int>();
        var skipped = 0;
        foreach (var p in pixels)
        {
            // The square's corners lie past the 64-block view range; only loaded columns can be checked.
            if (terrain.GetChunkAtCell(p.X, p.Z) is not { } chunk || chunk.State < TerrainChunkState.InvalidPropagatedLight) { skipped++; continue; }
            var top = terrain.GetTopHeight(p.X, p.Z);
            var content = terrain.GetCellContents(p.X, top, p.Z);
            var actual = content is 61 or 62;
            var shown = IsFrozenOnMap(p, season);
            total++;
            if (actual == shown) agree++;
            else
            {
                if (shown) mapOnly++; else terrainOnly++;
                var below = terrain.GetCellContents(p.X, top - 1, p.Z);
                var key = $"{(shown ? "mapOnly" : "terrainOnly")} kind={(MapSeasonKind)p.Kind} seenFrozen={p.ObservedFrozen} limit={p.Pixel.Season.LandLimit}/{p.Pixel.Season.WaterLimit} top={content} below={below} y={top} t={terrain.GetTemperature(p.X, p.Z)}";
                groups[key] = groups.GetValueOrDefault(key) + 1;
            }
            if (p.Kind == (int)MapSeasonKind.Land) { landTotal++; if (actual == shown) landAgree++; }
            if (p.Kind == (int)MapSeasonKind.Water) { waterTotal++; if (actual == shown) waterAgree++; }
        }

        detail = $"{agree}/{total} agree ({skipped} not loaded); map-only frozen {mapOnly}, terrain-only frozen {terrainOnly}; land {landAgree}/{landTotal}, shore water {waterAgree}/{waterTotal}";
        notes.Add("mismatch groups: " + string.Join(" | ", groups.OrderByDescending(g => g.Value).Take(14).Select(g => $"{g.Value}x {g.Key}")));
        landRatio = landTotal == 0 ? 0 : landAgree / (double)landTotal;
        return total == 0 ? 0 : agree / (double)total;
    }

    // ---- snow on load ----------------------------------------------------------------------
    //   "snowload": the plugin edition snows a chunk as it loads (weather effects on) or while it snows, so a chunk that
    //               stays loaded when winter comes stays bare until snow falls. Record in summer, turn winter in place
    //               with no snowfall: the map must show the loaded ground bare, there and after a short teleport that
    //               keeps it loaded; away until it unloads, the map must predict the snow, and on return the reloaded
    //               ground must match.

    // ---- snowlook: how snow looks on the maps, as seen (loaded) and as predicted (unloaded), light on and off ----
    static IEnumerable<bool> SnowLook()
    {
        foreach (var x in EnterWorld(Winter)) yield return x;
        var weather = GameManager.Project.FindSubsystem<SubsystemWeather>(true);
        void Dry()
        {
            weather.m_precipitationStartTime = double.PositiveInfinity;
            weather.m_precipitationEndTime = double.PositiveInfinity;
            weather.PrecipitationIntensity = 0f;
        }

        Dry();
        var settings = Field<TravelMapSettings>(Map, "_settings");
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var home = new Point2((int)MathF.Floor(spawn.X), (int)MathF.Floor(spawn.Z));
        notes.Add($"spawn {home.X},{home.Y}");
        foreach (var x in Until(() => RecordedCount(home, 40) > 0.9 * 81 * 81, 120, "winter recording around spawn")) { Dry(); yield return x; }
        foreach (var x in Seconds(4, Dry)) yield return x;
        var seen = RegionPixels(home, 40);
        metrics["seen_frozen"] = seen.Count(p => IsFrozenOnMap(p, MapSeason.Current));
        metrics["seen_pixels"] = seen.Count;
        metrics["seen_seam"] = SeamStrength("seen", seen);

        IEnumerable<bool> Pictures(string tag)
        {
            foreach (var look in new[] { MapLook.Shaded, MapLook.Flat })
            {
                settings.MapLook = look;
                foreach (var x in Seconds(2, Dry)) yield return x;
                Shot($"{tag}_{look}_minimap");
                yield return true;
                foreach (var zoom in new[] { 1f, 0.5f, 0.25f })
                {
                    phase = $"{tag} {look} {zoom}";
                    var dialog = OpenLargeMap(new Vector2(home.X + 0.5f, home.Y + 0.5f));
                    FieldOrNull(dialog, "_settings")!.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(FieldOrNull(dialog, "_settings"), zoom);
                    foreach (var x in Seconds(1, Dry)) yield return x;
                    dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(home.X + 0.5f, home.Y + 0.5f)]);
                    foreach (var x in Seconds(4, Dry)) yield return x;
                    Shot($"{tag}_{look}_large_{zoom:0.00}");
                    yield return true;
                    CloseLargeMap();
                    foreach (var x in Seconds(1, Dry)) yield return x;
                }
            }
        }

        foreach (var x in Pictures("seen")) yield return x;

        // Far away: home is unloaded and drawn as predicted.
        Teleport(new Vector3(home.X + 3000.5f, 150, home.Y + 0.5f));
        foreach (var x in Seconds(15, Dry)) yield return x;
        var predicted = RegionPixels(home, 40);
        metrics["predicted_frozen"] = predicted.Count(p => IsFrozenOnMap(p, MapSeason.Current));
        foreach (var x in Pictures("predicted")) yield return x;
        Teleport(new Vector3(home.X + 0.5f, 150, home.Y + 0.5f));
        foreach (var x in Seconds(15, Dry)) yield return x;
        Shot("back_world");
        yield return true;
    }

    /// <summary>
    /// Stored slope shade by position inside the chunk (0..15) for land the map shows frozen, noted
    /// per row and column; returns the largest gap between an edge position's mean and the
    /// interior's. Before 3.0.0 snowfields were recorded with a step on every chunk edge (about 7
    /// to 12); flat-again ground is near 0.
    /// </summary>
    static double SeamStrength(string tag, List<RegionPixel> pixels)
    {
        var frozen = pixels.Where(p => IsFrozenOnMap(p, MapSeason.Current) && p.Pixel.HeightShade != 0).ToList();
        if (frozen.Count == 0) return 0;
        var worst = 0.0;
        foreach (var (axis, pos) in new (string, Func<RegionPixel, int>)[] { ("x", p => p.X & 15), ("z", p => p.Z & 15) })
        {
            var means = Enumerable.Range(0, 16).Select(i => frozen.Where(p => pos(p) == i).Select(p => (double)p.Pixel.HeightShade).DefaultIfEmpty(double.NaN).Average()).ToArray();
            var interior = means.Skip(2).Take(12).Where(m => !double.IsNaN(m)).DefaultIfEmpty(128).Average();
            foreach (var edge in new[] { means[0], means[15] })
            {
                if (!double.IsNaN(edge)) worst = Math.Max(worst, Math.Abs(edge - interior));
            }

            notes.Add($"{tag} shade by {axis} in chunk: {string.Join(" ", means.Select(m => double.IsNaN(m) ? "-" : m.ToString("0")))}");
        }

        return Math.Round(worst, 1);
    }

    static string SeamFile => Path.Combine(LabDirectory, "lab-seam.json");

    // ---- seam-old / seam-new: a snowfield recorded by an older package, read again by this one ----
    static IEnumerable<bool> SeamOld()
    {
        foreach (var x in EnterWorld(Winter)) yield return x;
        var weather = GameManager.Project.FindSubsystem<SubsystemWeather>(true);
        void Dry()
        {
            weather.m_precipitationStartTime = double.PositiveInfinity;
            weather.m_precipitationEndTime = double.PositiveInfinity;
            weather.PrecipitationIntensity = 0f;
        }

        Dry();
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var home = new Point2((int)MathF.Floor(spawn.X), (int)MathF.Floor(spawn.Z));
        foreach (var x in Until(() => RecordedCount(home, 40) > 0.9 * 81 * 81, 120, "winter recording around spawn")) { Dry(); yield return x; }
        foreach (var x in Seconds(4, Dry)) yield return x;
        metrics["recorded_seam"] = SeamStrength("recorded", RegionPixels(home, 40));

        // Save with the player far away: home is unloaded when the world reopens.
        Teleport(new Vector3(home.X + 3000.5f, 150, home.Y + 0.5f));
        foreach (var x in Seconds(10, Dry)) yield return x;
        GameManager.SaveProject(true, false);
        foreach (var x in Seconds(2)) yield return x;
        File.WriteAllText(SeamFile, JsonSerializer.Serialize(new { home = new[] { home.X, home.Y } }));
    }

    static IEnumerable<bool> SeamNew()
    {
        var site = JsonDocument.Parse(File.ReadAllText(SeamFile)).RootElement;
        var home = new Point2(site.GetProperty("home")[0].GetInt32(), site.GetProperty("home")[1].GetInt32());
        foreach (var x in EnterWorld(Winter, existing: true)) yield return x;
        foreach (var x in Seconds(5)) yield return x;
        var player = data.ComponentPlayer.ComponentBody.Position;
        notes.Add($"player at {player}, home {home.X},{home.Y}");
        Check(Vector2.Distance(new Vector2(player.X, player.Z), new Vector2(home.X, home.Y)) > 1000, "the player reopens far from home");
        RegionPixels(home, 40);   // loads the tiles around home: each repaired as it loads, borders once both are in
        var reread = RegionPixels(home, 40);
        metrics["reread_seam"] = SeamStrength("reread", reread);
        Check((double)metrics["reread_seam"] < 3, $"the snowfield recorded before is flat again on chunk edges (seam {metrics["reread_seam"]})");
        var dialog = OpenLargeMap(new Vector2(home.X + 0.5f, home.Y + 0.5f));
        var mapSettings = FieldOrNull(dialog, "_settings")!;
        mapSettings.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(mapSettings, 0.5f);
        foreach (var x in Seconds(1)) yield return x;
        dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(home.X + 0.5f, home.Y + 0.5f)]);
        foreach (var x in Seconds(4)) yield return x;
        Shot("seam_new_large");
        yield return true;
        CloseLargeMap();
    }

    static IEnumerable<bool> SnowLoad()
    {
        foreach (var x in EnterWorld(Summer)) yield return x;
        var info = GameManager.Project.FindSubsystem<SubsystemGameInfo>(true);
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        var weather = GameManager.Project.FindSubsystem<SubsystemWeather>(true);
        void Dry()
        {
            weather.m_precipitationStartTime = double.PositiveInfinity;
            weather.m_precipitationEndTime = double.PositiveInfinity;
            weather.PrecipitationIntensity = 0f;
        }

        Dry();
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var home = new Point2((int)MathF.Floor(spawn.X), (int)MathF.Floor(spawn.Z));
        notes.Add($"spawn {home.X},{home.Y}");
        foreach (var x in Until(() => RecordedCount(home, 40) > 0.9 * 81 * 81, 120, "summer recording around spawn")) { Dry(); yield return x; }
        foreach (var x in Seconds(3, Dry)) yield return x;

        // Winter in place: the chunks stay loaded and no snow falls.
        info.WorldSettings.TimeOfYear = Winter;
        foreach (var x in Until(() => MapSeason.Current.Temperature == -24, 10, "winter season on the map")) { Dry(); yield return x; }
        foreach (var x in Seconds(8, Dry)) yield return x;
        var here = RegionPixels(home, 40);
        metrics["inPlace_landPixels"] = here.Count(p => p.Kind == (int)MapSeasonKind.Land);
        metrics["inPlace_shownFrozen"] = here.Count(p => IsFrozenOnMap(p, MapSeason.Current));
        Agreement(here, MapSeason.Current, out var hereDetail, out var hereLand);
        metrics["inPlace_agreement"] = hereDetail;
        SoftCheck(hereLand >= 0.99, $"winter in place, no snowfall: the map shows the loaded ground as it is ({hereDetail})");
        Shot("winter_in_place_minimap");
        yield return true;
        OpenLargeMap(new Vector2(home.X, home.Y));
        foreach (var x in Seconds(3, Dry)) yield return x;
        Shot("winter_in_place_largemap");
        yield return true;
        CloseLargeMap();

        // A short teleport: the ground there was loaded all along.
        var near = new Point2(home.X + 24, home.Y + 8);
        Teleport(new Vector3(near.X + 0.5f, 150, near.Y + 0.5f));
        foreach (var x in Seconds(5, Dry)) yield return x;
        Agreement(RegionPixels(near, 24), MapSeason.Current, out var nearDetail, out var nearLand);
        metrics["near_agreement"] = nearDetail;
        SoftCheck(nearLand >= 0.99, $"short teleport within view: the map shows the ground there as it is ({nearDetail})");

        // Away until the region unloads: it will snow as it loads again.
        Teleport(new Vector3(home.X + 3000, 150, home.Y));
        foreach (var x in Until(() => terrain.Terrain.GetChunkAtCell(home.X, home.Y) == null, 120, "region unloaded")) { Dry(); yield return x; }
        foreach (var x in Seconds(4, Dry)) yield return x;
        var predicted = RegionPixels(home, 40);
        var land = predicted.Count(p => p.Kind == (int)MapSeasonKind.Land);
        var landShownFrozen = predicted.Count(p => p.Kind == (int)MapSeasonKind.Land && IsFrozenOnMap(p, MapSeason.Current));
        metrics["away_land"] = land;
        metrics["away_landShownFrozen"] = landShownFrozen;
#if TM_NET
        // This edition snows nothing as a chunk loads: the bare ground stays bare on return.
        SoftCheck(landShownFrozen == 0, $"from afar the map shows no snow the game will not lay ({landShownFrozen}/{land})");
#else
        SoftCheck(landShownFrozen > land / 2, $"from afar the map shows snow on the land that will load snowed ({landShownFrozen}/{land})");
#endif
        OpenLargeMap(new Vector2(home.X, home.Y));
        foreach (var x in Seconds(3, Dry)) yield return x;
        Shot("away_largemap");
        yield return true;
        CloseLargeMap();

        Teleport(new Vector3(home.X + 0.5f, 150, home.Y + 0.5f));
        var started = Time.RealTime;
        while (!ColumnsReady(terrain, home, 40))
        {
            if (Time.RealTime - started > 180) throw new TimeoutException("region reloaded");
            Dry();
            yield return true;
        }

        foreach (var x in Seconds(4, Dry)) yield return x;
        Agreement(predicted, MapSeason.Current, out var backDetail, out var backLand);
        metrics["back_predicted_agreement"] = backDetail;
        SoftCheck(backLand >= 0.99, $"back after the reload: the snow predicted from afar is there ({backDetail})");
        Agreement(RegionPixels(home, 40), MapSeason.Current, out var nowDetail, out var nowLand);
        metrics["back_now_agreement"] = nowDetail;
        SoftCheck(nowLand >= 0.99, $"back after the reload: the map shows the ground as it is ({nowDetail})");
        Shot("back_minimap");
        yield return true;
    }

    // ---- travel ----------------------------------------------------------------------------
    //   "travel": in winter, fly 30 s east at 12 blocks a second over new land, then 30 s back over what was just
    //             explored, minimap on screen: frame times, chunk records and map versions per leg (for comparing
    //             packages; the loaded-chunk marks of 2026-12-09 cost no sampling, only redraws).

    static IEnumerable<bool> Travel()
    {
        foreach (var x in EnterWorld(Winter)) yield return x;
        var body = data.ComponentPlayer.ComponentBody;
        var spawn = body.Position;
        var home = new Point2((int)MathF.Floor(spawn.X), (int)MathF.Floor(spawn.Z));
        foreach (var x in Until(() => RecordedCount(home, 40) > 0.9 * 81 * 81, 120, "recording around spawn")) yield return x;
        foreach (var x in Seconds(5)) yield return x;
        var storeVersion = typeof(ExplorationTileStore).GetProperty("MutationVersion", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        long Versions() => (long)storeVersion.GetValue(Store)!;
        var from = (float)home.X;
        foreach (var (direction, leg) in new[] { (1f, "out"), (-1f, "back") })
        {
            lock (RecordCountPatch.Counts) RecordCountPatch.Counts.Clear();
            var versions = Versions();
            frameLog = [];
            var started = Time.RealTime;
            while (Time.RealTime - started < 30)
            {
                body.Position = new Vector3(from + (direction * 12f * (float)(Time.RealTime - started)), 110f, home.Y + 0.5f);
                body.Velocity = Vector3.Zero;
                yield return true;
            }

            from = body.Position.X;
            metrics[$"{leg}_frames"] = Stats(frameLog);
            frameLog = null;
            metrics[$"{leg}_mapVersions"] = Versions() - versions;
            lock (RecordCountPatch.Counts) metrics[$"{leg}_records"] = new Dictionary<string, int>(RecordCountPatch.Counts);
            Shot($"travel_{leg}");
            yield return true;
            foreach (var x in Seconds(3)) yield return x;
        }
    }

    // ---- shading ---------------------------------------------------------------------------
    //   "shading":     flat world, a 5x5 platform 3 high and a 5x5 pit 3 deep; on the north-up large map the platform's
    //                  screen top-left neighbours must be brighter than its bottom-right ones and the pit's top-left inner
    //                  walls darker than its bottom-right ones, in the map data and (checked by run_isolated.py) in the
    //                  screenshot pixels.
    //   "upgrade-old": the same site recorded and saved by an older package (2.8.0); uses nothing newer than 2.8.0.
    //   "upgrade-new": 2.9.0 reopens that world: the old area must show mirrored shading and be flagged for re-recording
    //                  until the player comes near, then carry freshly computed shades; the 2.8.0 files stay untouched.

    const int Dirt = 2, Grass = 8, Air = 0;
    static Point2 platform, pit;
    static readonly List<object> pixelChecks = [];

    static string SiteFile => Path.Combine(LabDirectory, "lab-site.json");

    // The eight cells compared: the platform's outside neighbours (distance 3 from its centre) and the pit's inner edge
    // cells (distance 2), each on the four sides. Which one is screen-left etc. is decided through the map transform.
    static IEnumerable<(string Name, Point2 Cell)> SampleCells()
    {
        foreach (var (site, name, d) in new[] { (platform, "platform", 3), (pit, "pit", 2) })
        {
            yield return (name + "+x", new Point2(site.X + d, site.Y));
            yield return (name + "-x", new Point2(site.X - d, site.Y));
            yield return (name + "+z", new Point2(site.X, site.Y + d));
            yield return (name + "-z", new Point2(site.X, site.Y - d));
        }
    }

    static IEnumerable<bool> BuildSite(SubsystemTerrain terrain, Point2 home)
    {
        // Two chunks east of the player's, side by side, well inside the 64-block visibility range.
        var chunkX = (int)MathF.Floor(home.X / 16f) + 2;
        var chunkZ = (int)MathF.Floor(home.Y / 16f);
        platform = new Point2((chunkX * 16) + 8, (chunkZ * 16) + 8);
        pit = new Point2((chunkX * 16) + 8, ((chunkZ + 1) * 16) + 8);
        foreach (var x in Until(() => ColumnsReady(terrain, platform, 8) && ColumnsReady(terrain, pit, 8), 120, "site chunks loaded")) yield return x;

        foreach (var (site, delta) in new[] { (platform, 3), (pit, -3) })
        {
            // Level a 9x9 patch of grass first (flat worlds may still carry plants or snow), then raise or dig 5x5.
            var heights = new List<int>();
            for (var dz = -4; dz <= 4; dz++)
            for (var dx = -4; dx <= 4; dx++)
                heights.Add(terrain.Terrain.GetTopHeight(site.X + dx, site.Y + dz));
            var ground = heights.GroupBy(h => h).OrderByDescending(g => g.Count()).First().Key;
            for (var dz = -4; dz <= 4; dz++)
            for (var dx = -4; dx <= 4; dx++)
            {
                for (var y = ground + 1; y <= ground + 8; y++) terrain.ChangeCell(site.X + dx, y, site.Y + dz, Air);
                terrain.ChangeCell(site.X + dx, ground, site.Y + dz, Grass);
            }

            for (var dz = -2; dz <= 2; dz++)
            for (var dx = -2; dx <= 2; dx++)
            {
                if (delta > 0)
                    for (var y = ground + 1; y <= ground + delta; y++) terrain.ChangeCell(site.X + dx, y, site.Y + dz, Dirt);
                else
                    for (var y = ground + delta + 1; y <= ground; y++) terrain.ChangeCell(site.X + dx, y, site.Y + dz, Air);
            }

            notes.Add($"site {site.X},{site.Y}: ground {ground}, {(delta > 0 ? "platform" : "pit")} {Math.Abs(delta)}");
        }

        foreach (var x in Seconds(2)) yield return x;
    }

    // The mini map records every chunk it shows as soon as the chunk loads, so both site chunks were recorded before the
    // site was built. Mark them unexplored again (public store API, present in 2.8.0 too) and let the map record them.
    static IEnumerable<bool> VisitSite(SubsystemTerrain terrain, Point2 home)
    {
        foreach (var site in new[] { platform, pit })
        {
            var c = TileCoordinate.FromWorld(site.X - 8, site.Y - 8);
            using var lease = Store.AcquireMutation(c.TileX, c.TileZ);
            lease.Tile.SetRegion(c.LocalX, c.LocalZ, 16, 16, new Rgba32[256]);
        }

        foreach (var site in new[] { platform, pit })
        {
            Teleport(new Vector3(site.X + 0.5f, terrain.Terrain.GetTopHeight(site.X, site.Y) + 25, site.Y + 0.5f));
            foreach (var x in Until(() => RecordedCount(site, 4) == 81, 90, $"site {site.X},{site.Y} recorded")) yield return x;
        }

        Teleport(new Vector3(home.X + 0.5f, terrain.Terrain.GetTopHeight(home.X, home.Y) + 20, home.Y + 0.5f));
        foreach (var x in Seconds(2)) yield return x;
    }

    static Dictionary<string, MapTerrainPixel> ReadSamples()
    {
        var result = new Dictionary<string, MapTerrainPixel>();
        foreach (var (name, cell) in SampleCells())
        {
            var c = TileCoordinate.FromWorld(cell.X, cell.Y);
            Check(Store.GetOrLoad(c.TileX, c.TileZ).TryGetTerrainPixel(c.LocalX, c.LocalZ, out var p), $"{name} cell {cell.X},{cell.Y} is on the map");
            result[name] = p;
        }

        return result;
    }

    // What the current shading code makes of the terrain as it stands (the sites are level grass around them).
    static byte FreshShade(SubsystemTerrain terrain, Point2 cell)
    {
        int H(int x, int z) => terrain.Terrain.GetTopHeight(x, z);
        return TerrainHeightShading.Calculate(H(cell.X - 1, cell.Y), H(cell.X, cell.Y - 1), H(cell.X + 1, cell.Y), H(cell.X, cell.Y + 1), H(cell.X, cell.Y));
    }

    /// <summary>
    /// Opens the north-up large map over the site, takes a screenshot at window size and returns, per sample cell, its
    /// screen side ("platform left" ...), map shade and screenshot pixel position. Checks the light direction in the map
    /// data; run_isolated.py checks it again in the screenshot's pixels.
    /// </summary>
    static IEnumerable<bool> LookAtSite(string shot, bool expectTopLeftLight, string label)
    {
        Field<TravelMapSettings>(Map, "_settings").ShowCreatureMarkers = false;
        var center = new Vector2(platform.X, (platform.Y + pit.Y) / 2f);
        var dialog = OpenLargeMap(center);
        var settings = FieldOrNull(dialog, "_settings")!;
        settings.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(settings, 0.25f);
        foreach (var x in Seconds(3)) yield return x;
        dialog.GetType().GetMethod("ResetToWorld")!.Invoke(dialog, [new System.Numerics.Vector2(center.X, center.Y)]);
        foreach (var x in Seconds(3)) yield return x;

        var surface = Field<MapSurfaceWidget>(dialog, "_surface");
        var transform = surface.Transform;
        Check(transform.RotationRadians == 0f, "large map is north-up");
        var samples = ReadSamples();
        var screen = new Dictionary<string, Vector2>();
        foreach (var (name, cell) in SampleCells())
        {
            var local = transform.WorldToScreen(new System.Numerics.Vector2(cell.X + 0.5f, cell.Y + 0.5f));
            screen[name] = surface.WidgetToScreen(new Vector2(local.X, local.Y));
        }

        var size = Window.Size;
        var width = size.X > 0 ? size.X : 1280;
        var height = size.Y > 0 ? size.Y : 720;
        SettingsManager.ShowGuiInScreenshots = true;
        SettingsManager.ShowLogoInScreenshots = false;
        ScreenCaptureManager.Capture(width, height, shot + ".png");
        yield return true;

        // Name the four cells of each site by where they land on screen.
        var sides = new Dictionary<string, object>();
        foreach (var site in new[] { "platform", "pit" })
        {
            var names = new[] { "+x", "-x", "+z", "-z" }.Select(n => site + n).ToArray();
            string Pick(Func<string, float> key, bool max) => (max ? names.OrderByDescending(key) : names.OrderBy(key)).First();
            var left = Pick(n => screen[n].X, false);
            var right = Pick(n => screen[n].X, true);
            var top = Pick(n => screen[n].Y, false);
            var bottom = Pick(n => screen[n].Y, true);
            object Point(string n) => new
            {
                cell = n,
                x = (int)MathF.Round(screen[n].X),
                y = (int)MathF.Round(screen[n].Y),
                shade = (int)samples[n].HeightShade,
                color = new[] { (int)samples[n].Color.R, samples[n].Color.G, samples[n].Color.B },
            };
            sides[site] = new { left = Point(left), right = Point(right), top = Point(top), bottom = Point(bottom) };

            var lighter = site == "platform" == expectTopLeftLight;   // platform: top-left brighter; pit: darker
            byte S(string n) => samples[n].HeightShade;
            var horizontal = lighter ? S(left) > S(right) : S(left) < S(right);
            var vertical = lighter ? S(top) > S(bottom) : S(top) < S(bottom);
            Check(horizontal && vertical,
                $"{label}: map data, {site} screen-left {S(left)} vs right {S(right)}, top {S(top)} vs bottom {S(bottom)} "
                + (lighter ? "(top-left brighter)" : "(top-left darker)"));
        }

        pixelChecks.Add(new { shot = shot + ".png", width, height, topLeftLight = expectTopLeftLight, label, sides });
        metrics["pixelChecks"] = pixelChecks;
        metrics["window"] = $"{size.X}x{size.Y}";
        CloseLargeMap();
    }

    static void NoteDataRoot() => notes.Add("map data under " + Field<string>(Store, "_directory"));

    static IEnumerable<bool> Shading()
    {
        foreach (var x in EnterWorld(Summer, TerrainGenerationMode.FlatContinent)) yield return x;
        NoteDataRoot();
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var home = new Point2((int)MathF.Floor(spawn.X), (int)MathF.Floor(spawn.Z));
        foreach (var x in BuildSite(terrain, home)) yield return x;
        foreach (var x in VisitSite(terrain, home)) yield return x;
        foreach (var (name, cell) in SampleCells())
        {
            var mapShade = ReadSamples()[name].HeightShade;
            Check(mapShade == FreshShade(terrain, cell), $"{name}: map shade {mapShade} equals the shade of the terrain as built");
        }

        foreach (var x in LookAtSite("shading_large_map", expectTopLeftLight: true, "2.9.0")) yield return x;
    }

    static IEnumerable<bool> UpgradeOld()
    {
        foreach (var x in EnterWorld(Summer, TerrainGenerationMode.FlatContinent)) yield return x;
        NoteDataRoot();
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var home = new Point2((int)MathF.Floor(spawn.X), (int)MathF.Floor(spawn.Z));
        foreach (var x in BuildSite(terrain, home)) yield return x;
        foreach (var x in VisitSite(terrain, home)) yield return x;

        // The bug being fixed: the older package lights relief from the screen's bottom-right.
        // (Run with the current package too, on the multiplayer edition, where the lab cannot load next to 2.8.0.)
        foreach (var x in LookAtSite("upgrade_old_large_map", expectTopLeftLight: !OlderPackage, OlderPackage ? "older package" : "current package")) yield return x;

        // Save with the player far away, so the site is neither loaded nor on the mini map when the world reopens.
        Teleport(new Vector3(home.X + 400.5f, 150, home.Y + 0.5f));
        foreach (var x in Seconds(8)) yield return x;   // the tile store flushes every 5 s
        GameManager.SaveProject(true, false);
        foreach (var x in Seconds(2)) yield return x;

        var directory = Field<string>(Store, "_directory");
        File.WriteAllText(SiteFile, JsonSerializer.Serialize(new
        {
            platform = new[] { platform.X, platform.Y },
            pit = new[] { pit.X, pit.Y },
            home = new[] { home.X, home.Y },
            shades = ReadSamples().ToDictionary(kv => kv.Key, kv => (int)kv.Value.HeightShade),
            legacy = OlderPackage,
            tiles = directory,
            worldDirectory = GameManager.Project.FindSubsystem<SubsystemGameInfo>(true).DirectoryName,
            files = Directory.GetFiles(directory, "*.sctm").ToDictionary(Path.GetFileName, f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))),
        }));
        metrics["tileFiles"] = Directory.GetFiles(directory, "*.sctm").Select(Path.GetFileName).ToArray();
    }

    static IEnumerable<bool> UpgradeNew()
    {
        var site = JsonDocument.Parse(File.ReadAllText(SiteFile)).RootElement;
        platform = new Point2(site.GetProperty("platform")[0].GetInt32(), site.GetProperty("platform")[1].GetInt32());
        pit = new Point2(site.GetProperty("pit")[0].GetInt32(), site.GetProperty("pit")[1].GetInt32());
        var oldShades = site.GetProperty("shades").EnumerateObject().ToDictionary(p => p.Name, p => (byte)p.Value.GetInt32());
        var oldFiles = site.GetProperty("files").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        var legacy = site.GetProperty("legacy").GetBoolean();
        var oldTiles = site.GetProperty("tiles").GetString()!;

        // Where the map cache lived before it was keyed by the world's full path. A 2.8.0 run left it there already;
        // a current-package run (multiplayer edition) wrote it under the new key, so move it back to the old one.
        var playerDirectory = Path.GetDirectoryName(oldTiles)!;
        var mapsDirectory = Path.GetDirectoryName(Path.GetDirectoryName(playerDirectory)!)!;
        var legacyKey = WorldKey.ForLocal(site.GetProperty("worldDirectory").GetString()!);
        var legacyPlayerDirectory = Path.Combine(mapsDirectory, legacyKey, Path.GetFileName(playerDirectory));
        if (!string.Equals(Path.GetFullPath(playerDirectory), Path.GetFullPath(legacyPlayerDirectory), StringComparison.OrdinalIgnoreCase))
        {
            Check(!Directory.Exists(Path.Combine(mapsDirectory, legacyKey)), "no old-key cache before the move");
            Directory.Move(Path.GetDirectoryName(playerDirectory)!, Path.Combine(mapsDirectory, legacyKey));
            notes.Add($"moved the current-key cache to the old key {legacyKey} to stand in for an older build's");
        }

        var legacyTiles = Path.Combine(legacyPlayerDirectory, "tiles");
        Check(oldFiles.All(f => File.Exists(Path.Combine(legacyTiles, f.Key))), "the old-key cache holds the recorded tiles");

        foreach (var x in EnterWorld(Summer, existing: true)) yield return x;
        NoteDataRoot();
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        foreach (var x in Seconds(3)) yield return x;
        notes.Add($"player at {data.ComponentPlayer.ComponentBody.Position}");

        // The cache was found under the new, path-based key: copied from the old key, which stays as it was.
        var newTiles = Field<string>(Store, "_directory");
        Check(!string.Equals(Path.GetFullPath(newTiles), Path.GetFullPath(legacyTiles), StringComparison.OrdinalIgnoreCase),
            $"the map now lives under a new key ({Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(newTiles)!)!)})");
        foreach (var (file, hash) in oldFiles)
            Check(File.Exists(Path.Combine(newTiles, file)) && Hash(Path.Combine(newTiles, file)) == hash, $"{file} was copied to the new key unchanged");
        metrics["cacheKeys"] = new { legacy = legacyTiles, current = newTiles };

        if (!legacy)
        {
            // Data already in the current format: the far-away site must be on the map straight away (it was not
            // recorded again: the player is 400 blocks away), with the shades it had.
            var shown = ReadSamples();
            foreach (var (name, cell) in SampleCells())
                Check(shown[name].HeightShade == oldShades[name], $"{name}: migrated map shows shade {shown[name].HeightShade} as recorded");
            Check(ShadeCurrent(platform) && ShadeCurrent(pit), "current-format chunks are not flagged for re-recording");
            foreach (var x in LookAtSite("cachekey_migrated", expectTopLeftLight: true, "current package, migrated cache")) yield return x;
            foreach (var x in Seconds(8)) yield return x;
            foreach (var (file, hash) in oldFiles)
                Check(File.Exists(Path.Combine(legacyTiles, file)) && Hash(Path.Combine(legacyTiles, file)) == hash, $"old-key file {file} is still there, unchanged");

            // 2.9.1 on 2.9.0 data: no relief until the player comes near, then recorded again as .v6, the .v5 files
            // left exactly as they were (a downgrade still finds them).
            if (oldFiles.Keys.Any(f => f.EndsWith(".v5.sctm", StringComparison.Ordinal)))
            {
                Check(!ReliefKnown(platform), "2.9.0 data has no relief before the player comes near");
                Teleport(new Vector3(platform.X + 0.5f, 90, platform.Y + 0.5f));
                foreach (var x in Until(() => ReliefKnown(platform) && ReliefKnown(pit), 90, "old site recorded again with relief")) yield return x;
                foreach (var x in Seconds(8)) yield return x;
                var c = TileCoordinate.FromWorld(platform.X, platform.Y);
                Check(File.Exists(Path.Combine(newTiles, $"{c.TileX}_{c.TileZ}.v6.sctm")), $"tile {c.TileX}_{c.TileZ} is written as .v6");
                foreach (var (file, hash) in oldFiles)
                    Check(File.Exists(Path.Combine(newTiles, file)) && Hash(Path.Combine(newTiles, file)) == hash, $"2.9.0 file {file} is still there, unchanged");
                metrics["v6Files"] = Directory.GetFiles(newTiles, "*.v6.sctm").Select(Path.GetFileName).ToArray();
            }

            yield break;
        }

        // Before the player comes near: mirrored old shades, chunks flagged.
        var before = ReadSamples();
        foreach (var (name, _) in SampleCells())
            Check(before[name].HeightShade == Mirror(oldShades[name]),
                $"{name}: old shade {oldShades[name]} shows mirrored as {before[name].HeightShade}");
        Check(!ShadeCurrent(platform) && !ShadeCurrent(pit), "the old site's chunks are flagged for re-recording");
        foreach (var x in LookAtSite("upgrade_before_rerecord", expectTopLeftLight: true, "2.9.0 on 2.8.0 data, before re-recording")) yield return x;

        // The player comes near: the chunks are recorded again with the new light.
        foreach (var s in new[] { platform, pit })
        {
            Teleport(new Vector3(s.X + 0.5f, 90, s.Y + 0.5f));   // the site may not be loaded yet; flat ground is at 64
            foreach (var x in Until(() => ShadeCurrent(s), 90, $"site {s.X},{s.Y} re-recorded")) yield return x;
        }

        var home = site.GetProperty("home");
        Teleport(new Vector3(home[0].GetInt32() + 0.5f, 85, home[1].GetInt32() + 0.5f));
        foreach (var x in Seconds(2)) yield return x;
        var after = ReadSamples();
        foreach (var (name, cell) in SampleCells())
            Check(after[name].HeightShade == FreshShade(terrain, cell),
                $"{name}: re-recorded shade {after[name].HeightShade} equals the new shade of the terrain (was {before[name].HeightShade} mirrored)");
        metrics["shades"] = SampleCells().ToDictionary(c => c.Name, c => $"2.8.0 {oldShades[c.Name]} -> mirrored {before[c.Name].HeightShade} -> re-recorded {after[c.Name].HeightShade}");
        foreach (var x in LookAtSite("upgrade_after_rerecord", expectTopLeftLight: true, "2.9.0 after re-recording")) yield return x;

        foreach (var x in Seconds(8)) yield return x;
        var directory = Field<string>(Store, "_directory");
        foreach (var (file, hash) in oldFiles)
        {
            Check(File.Exists(Path.Combine(directory, file)) && Hash(Path.Combine(directory, file)) == hash,
                $"2.8.0 file {file} (copied to the new key) is still there, unchanged");
            Check(File.Exists(Path.Combine(legacyTiles, file)) && Hash(Path.Combine(legacyTiles, file)) == hash,
                $"2.8.0 file {file} under the old key is still there, unchanged");
        }

        var v5 = Directory.GetFiles(directory, "*.v5.sctm").Select(Path.GetFileName).ToArray();
        metrics["v5Files"] = v5;
        foreach (var s in new[] { platform, pit })
        {
            var c = TileCoordinate.FromWorld(s.X, s.Y);
            Check(v5.Contains($"{c.TileX}_{c.TileZ}.v5.sctm"), $"re-recorded tile {c.TileX}_{c.TileZ} is written as .v5");
        }
    }

    // 2.9.1-only API.
    static bool ReliefKnown(Point2 site)
    {
        var c = TileCoordinate.FromWorld(site.X, site.Y);
        return Store.GetOrLoad(c.TileX, c.TileZ).TryGetTerrainPixel(c.LocalX, c.LocalZ, out var pixel) && pixel.Relief.IsKnown;
    }

    static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    static byte Mirror(byte shade) => shade == 0 ? (byte)0 : (byte)Math.Clamp(256 - shade, 1, 255);

    // 2.9.0-only API, kept out of the methods the older package runs.
    static bool ShadeCurrent(Point2 site)
    {
        var c = TileCoordinate.FromWorld(site.X, site.Y);
        return Store.IsChunkShadeCurrent(c.TileX, c.TileZ, c.LocalX, c.LocalZ);
    }

    // ---- attack ----------------------------------------------------------------------------
    //   "attack": a challenging-mode world. (1) A cow, green by the marker rules, is provoked through the game's own chase
    //             behaviour and hits the player; (2) an arrow fired with a camel as its owner hits the player (projectiles
    //             must lead back to whoever fired them). Each attacker must show red right after the hit, its template must
    //             be remembered in hostile-templates.txt in the world's map cache, and another of its kind far away, not
    //             chasing, must show yellow instead of green.

    static readonly List<string> attackers = [];

    static void NoteAttacker(ComponentCreature? attacker) =>
        attackers.Add(attacker is null ? "-" : attacker.Entity.ValuesDictionary.DatabaseObject.Name);

    static Entity? SpawnAt(string template, Vector3 position)
    {
        Entity? entity;
        try { entity = DatabaseManager.CreateEntity(GameManager.Project, template, false); }
        catch (Exception e) { notes.Add($"{template}: {e.GetType().Name} {e.Message}"); return null; }
        entity.FindComponent<ComponentBody>(true).Position = position;
        if (entity.FindComponent<ComponentSpawn>() is { } spawn) spawn.SpawnDuration = 0f;
        GameManager.Project.AddEntity(entity);
        return entity;
    }

    static string KindOf(ComponentCreature creature) =>
        typeof(TravelMapComponent).GetMethod("GetCreatureMarkerKind", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Map, [creature])!.ToString()!;

    static IEnumerable<bool> Attack()
    {
        foreach (var x in EnterWorld(Summer, gameMode: GameMode.Challenging)) yield return x;
        NoteDataRoot();
        var player = data.ComponentPlayer;
        var health = player.ComponentHealth;
#if TM_NET
        health.Attacked += NoteAttacker;
#else
        health.Injured += injury => NoteAttacker(injury.Attacker);
#endif
        var terrain = GameManager.Project.FindSubsystem<SubsystemTerrain>(true);
        var time = GameManager.Project.FindSubsystem<SubsystemTime>(true);
        var at = player.ComponentBody.Position;
        var ground = terrain.Terrain.GetTopHeight((int)MathF.Floor(at.X), (int)MathF.Floor(at.Z)) + 1;
        player.ComponentLocomotion.IsCreativeFlyEnabled = false;
        var stand = new Vector3(MathF.Floor(at.X) + 0.5f, ground + 0.1f, MathF.Floor(at.Z) + 0.5f);
        Teleport(stand);
        void KeepAlive() { health.Health = 1f; }
        foreach (var x in Seconds(2, KeepAlive)) yield return x;
        var hostility = Field<CreatureHostilityMemory>(Map, "_hostility");
        var file = Path.Combine(Path.GetDirectoryName(Field<string>(Store, "_directory"))!, CreatureHostilityMemory.FileName);

        foreach (var (template, how) in new[] { ("Cow_Brown", "melee"), ("Camel", "arrow") })
        {
            var entity = SpawnAt(template, stand + new Vector3(3f, 0.5f, 0f));
            Check(entity is not null, $"{template} spawned");
            var creature = entity!.FindComponent<ComponentCreature>(true);
            foreach (var x in Seconds(1, KeepAlive)) yield return x;
            var before = KindOf(creature);
            metrics[$"{template}_beforeHit"] = before;
            Check(before == "Passive/Land", $"{template} starts green ({before})");

            double hitAt = 0;
            var kindAtHit = "";
            var until = Time.RealTime + 60;
            var lastShot = 0.0;
            while (Time.RealTime < until)
            {
                KeepAlive();
                if (how == "melee")
                {
                    // Provoke it as hitting it would (the game's chase behaviour, "chase when attacked").
                    var chase = entity.FindComponent<ComponentChaseBehavior>(true);
                    if (chase.Target is null) chase.Attack(player, 30f, 60f, true);
                }
                else if (Time.RealTime - lastShot > 1.5)
                {
                    // An arrow owned by the camel, fired from just beside the player at its chest.
                    lastShot = Time.RealTime;
                    var from = player.ComponentBody.Position + new Vector3(1.5f, 1.2f, 0f);
                    var to = player.ComponentBody.Position + new Vector3(0f, 1.0f, 0f);
                    GameManager.Project.FindSubsystem<SubsystemProjectiles>(true)
                        .FireProjectile(Terrain.MakeBlockValue(192, 0, 2), from, Vector3.Normalize(to - from) * 30f, Vector3.Zero, creature);
                }

                if (hostility.IsRecentAttacker(creature, time.GameTime))
                {
                    hitAt = time.GameTime;
                    kindAtHit = KindOf(creature);
                    break;
                }

                yield return true;
            }

            metrics[$"{template}_attackersSeen"] = attackers.Distinct().ToArray();
            Check(hitAt > 0, $"{template} ({how}) hit the player and the map took it as the attacker (injuries came from: {string.Join(", ", attackers.Distinct())})");
            Check(kindAtHit.StartsWith("Chasing/"), $"{template} shows red right after the hit ({kindAtHit})");
            Check(hostility.IsAttackerTemplate(template), $"{template} is remembered as a template that attacks");
            Check(File.Exists(file) && File.ReadAllLines(file).Contains(template), $"{CreatureHostilityMemory.FileName} in the world's map cache names {template}");

            GameManager.Project.RemoveEntity(entity, true);
            var far = SpawnAt(template, stand + new Vector3(40f, 0.5f, 40f));
            Check(far is not null, $"second {template} spawned far away");
            foreach (var x in Seconds(2, KeepAlive)) yield return x;
            var farKind = KindOf(far!.FindComponent<ComponentCreature>(true));
            metrics[$"{template}_anotherOfItsKind"] = farKind;
            Check(farKind == "Provokable/Land", $"another {template}, far away and not chasing, shows yellow ({farKind})");
            GameManager.Project.RemoveEntity(far, true);
        }

        metrics["rememberedTemplates"] = File.ReadAllLines(file);
    }

    // ---- markers ---------------------------------------------------------------------------

    // Template, expected marker kind (attitude/body; "a|b" = either, for creatures that may
    // already be chasing the player when asked). Mod templates are only checked when their mod is
    // installed.
    static readonly (string Template, string Expected)[] MarkerCases =
    [
        ("Wolf_Gray", "Provokable/Land|Chasing/Land"),
        ("Bull_Black", "Provokable/Land|Chasing/Land"),
        ("Cow_Brown", "Passive/Land"),
        ("Camel", "Passive/Land"),
        ("Horse_Bay_Saddled", "Friendly/Land"),
        ("Horse_Bay", "Passive/Land"),
        ("Pigeon", "Passive/Bird"),
        ("Bass_Freshwater", "Passive/Fish"),
        ("Shark_Bull", "Provokable/Fish|Chasing/Fish"),
        ("SAGhoul_Weak_01", "Provokable/Land|Chasing/Land"),        // Ghoul mod: registered as a bird
        // Ghoul mod: the shooting head, registered as a bird. It has no chase behaviour and no component the map knows
        // (only ComponentCorpsificeHead), so the 2.9.0 rules make it green; see the plan's execution record.
        // Since it may aim at the player when spawned, red is accepted too; the attack mode checks what happens after a hit.
        ("SAG_CorpsificeHead", "Passive/Land|Chasing/Land"),
        ("ScTacticalEnemy", "Chasing/Land"),        // CS weapons: bandit, registered as LandOther
        ("ScTacticalCT", "Friendly/Land"),          // CS weapons: teammate, registered as LandOther
        ("ScTacticalHostage", "Friendly/Land"),
    ];

    static IEnumerable<bool> Markers()
    {
        foreach (var x in EnterWorld(Summer)) yield return x;
        var origin = data.ComponentPlayer.ComponentBody.Position;
        var spawned = new List<(string Template, string Expected, Entity Entity)>();
        var missing = new List<string>();
        for (var i = 0; i < MarkerCases.Length; i++)
        {
            var (template, expected) = MarkerCases[i];
            Entity? entity = null;
            try { entity = DatabaseManager.CreateEntity(GameManager.Project, template, false); }
            catch (Exception e) { notes.Add($"{template}: {e.GetType().Name} {e.Message}"); }
            if (entity is null) { missing.Add(template); continue; }
            var position = origin + new Vector3(6f + (i % 5) * 7f, 2f, (i / 5) * 9f - 4f);
            entity.FindComponent<ComponentBody>(true).Position = position;
            if (entity.FindComponent<ComponentSpawn>() is { } spawn) spawn.SpawnDuration = 0f;
            GameManager.Project.AddEntity(entity);
            spawned.Add((template, expected, entity));
        }

        notes.Add("not installed: " + string.Join(", ", missing));
        foreach (var x in Seconds(1.5)) yield return x;

        // Ask the map for each spawned entity's kind directly (matching markers by position mixed up creatures that had
        // already walked towards each other), and record what the classifier saw.
        var kindOf = typeof(TravelMapComponent).GetMethod("GetCreatureMarkerKind", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var traitsOf = typeof(TravelMapComponent).GetMethod("ReadCreatureMarkerTraits", BindingFlags.Static | BindingFlags.NonPublic)!;
        var results = new Dictionary<string, string>();
        var why = new Dictionary<string, string>();
        foreach (var (template, expected, entity) in spawned)
        {
            var creature = entity.FindComponent<ComponentCreature>(true);
            var chase = entity.FindComponent<ComponentChaseBehavior>();
            var kind = kindOf.Invoke(Map, [creature])!.ToString()!;
            var traits = (CreatureMarkerTraits)traitsOf.Invoke(null, [creature, chase])!;
            results[template] = kind;
            why[template] = $"predator={traits.IsPredator} aquatic={traits.IsAquatic} flies={traits.Flies} "
                + $"chase={traits.DayChaseRange}/{traits.NightChaseRange} touch={traits.ChaseOnTouchProbability} attacked={traits.ChaseWhenAttackedProbability} "
                + $"attacksPlayer={traits.AttacksPlayer} template={traits.TemplateName} "
                + $"target={(chase?.Target is { } t ? (ReferenceEquals(t, data.ComponentPlayer) ? "player" : "other creature") : "-")} "
                + $"components={string.Join(",", traits.ComponentTypeNames.Where(n => n.Contains("Tactical") || n.Contains("Chase") || n.Contains("MD")))}";
        }

        metrics["why"] = why;
        foreach (var (template, expected, _) in spawned)
            Check(expected.Split('|').Contains(results[template]), $"{template} shows as {results[template]} (expected {expected})");
        metrics["kinds"] = results;
        OpenLargeMap(new Vector2(origin.X + 18f, origin.Z));
        var dialog = Field<Dialog>(Map, "_largeMapDialog");
        var settings = FieldOrNull(dialog, "_settings")!;
        settings.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(settings, 0.25f);
        foreach (var x in Seconds(2)) yield return x;
        Shot("markers_large_map");
        yield return true;
    }

    // ---- touch -----------------------------------------------------------------------------

    static IEnumerable<bool> Touch()
    {
        foreach (var x in EnterWorld(Summer)) yield return x;
        foreach (var x in Seconds(5)) yield return x;
        var spawn = data.ComponentPlayer.ComponentBody.Position;
        var dialog = OpenLargeMap(new Vector2(spawn.X, spawn.Z));

        // The runtime is reused between runs and the map remembers its zoom; start each run at 2 blocks per pixel so
        // the pinch below always has room to zoom in.
        var settings = FieldOrNull(dialog, "_settings")!;
        settings.GetType().GetProperty("LargeMapBlocksPerPixel")!.SetValue(settings, 2f);
        foreach (var x in Seconds(2)) yield return x;
        var surface = Field<MapSurfaceWidget>(dialog, "_surface");
        var size = surface.ActualSize;
        Vector2 Screen(float fx, float fy) => surface.WidgetToScreen(new Vector2(size.X * fx, size.Y * fy));
        float Zoom() => surface.Transform.BlocksPerPixel;
        System.Numerics.Vector2 Center() => surface.Transform.Center;
        notes.Add($"surface {size}, window active {Window.IsActive}");

        // The ghost: a finger that went down on the top bar, its release dropped (keyboard up, window inactive).
        Press(99, dialog.WidgetToScreen(new Vector2(dialog.ActualSize.X * 0.9f, 10)));
        foreach (var x in Seconds(0.3)) yield return x;
        Check(Engine.Input.Touch.TouchLocations.Count == 1, "ghost touch sits in the engine's touch list");

        // A drag with one finger pans.
        var center0 = Center();
        Press(1, Screen(.5f, .5f));
        yield return true; yield return true;
        for (var i = 1; i <= 10; i++) { Move(1, Screen(.5f + (i * .02f), .5f)); yield return true; }
        Release(1, Screen(.7f, .5f));
        foreach (var x in Seconds(0.3)) yield return x;
        var panned = Center() != center0;
        metrics["drag_panned"] = panned;

        // A pinch with two fingers zooms in.
        var zoom0 = Zoom();
        Press(2, Screen(.45f, .5f)); Press(3, Screen(.55f, .5f));
        yield return true; yield return true;
        var trace = new List<string>();
        void Trace(string tag)
        {
            var gesture = FieldOrNull(dialog, "_touchGesture");
            var mode = gesture?.GetType().GetProperty("Mode")?.GetValue(gesture);
            var live = FieldOrNull(dialog, "_liveTouches") is System.Collections.ICollection c ? c.Count : -1;
            var engine = string.Join(",", Engine.Input.Touch.TouchLocations.Select(t => $"{t.Id}:{t.State}"));
            trace.Add($"{tag} mode={mode} live={live} engine=[{engine}] zoom={Zoom()}");
        }

        Trace("pressed-queued");
        for (var i = 1; i <= 10; i++) { Move(2, Screen(.45f - (i * .02f), .5f)); Move(3, Screen(.55f + (i * .02f), .5f)); yield return true; Trace("move" + i); }
        metrics["pinch_trace"] = trace;
        Release(2, Screen(.25f, .5f)); Release(3, Screen(.75f, .5f));
        foreach (var x in Seconds(0.3)) yield return x;
        var zoomed = Zoom() < zoom0 * 0.8f;
        metrics["pinch_zoom"] = $"{zoom0} -> {Zoom()}";

        // A second drag after the pinch still pans (the stuck state used to start right here).
        var center1 = Center();
        Press(4, Screen(.5f, .5f));
        yield return true; yield return true;
        for (var i = 1; i <= 10; i++) { Move(4, Screen(.5f, .5f + (i * .02f))); yield return true; }
        Release(4, Screen(.5f, .7f));
        foreach (var x in Seconds(0.3)) yield return x;
        var pannedAgain = Center() != center1;
        metrics["drag_after_pinch_panned"] = pannedAgain;

        // A long press on explored ground (back over the player: the drags and the zoom left unexplored land in the
        // middle, where a long press only says "not explored yet") opens the teleport menu.
        dialog.GetType().GetMethod("ResetToPlayer")!.Invoke(dialog, null);
        foreach (var x in Seconds(0.5)) yield return x;
        var ground = Screen(.5f, .5f) + new Vector2(24, 0);
        Press(5, ground);
        foreach (var x in Seconds(0.9, () => Move(5, ground))) yield return x;
        var menu = FieldOrNull(dialog, "_activeMenu") is not null;
        Release(5, ground);
        metrics["long_press_menu"] = menu;
        Shot("touch_after_gestures");
        yield return true;

        Check(panned, "with a ghost touch present: one-finger drag pans the large map");
        Check(zoomed, "with a ghost touch present: pinch zooms the large map");
        Check(pannedAgain, "with a ghost touch present: drag after the pinch still pans (no stuck gesture)");
        Check(menu, "with a ghost touch present: long press opens the teleport menu");
    }

    static void Press(int id, Vector2 p) => PendingTouches.Enqueue(() => Inject(id, p, TouchLocationState.Pressed));
    static void Move(int id, Vector2 p) => PendingTouches.Enqueue(() => Inject(id, p, TouchLocationState.Moved));
    static void Release(int id, Vector2 p) => PendingTouches.Enqueue(() => Inject(id, p, TouchLocationState.Released));

    /// <summary>
    /// Applied at the start of the next frame (Touch.BeforeFrame), where the OS delivers real touch events — before any
    /// widget updates. Injecting from Window.Frame instead runs after the game's own update in that frame, so the engine
    /// turns "pressed" into "moved" before a widget ever sees the press.
    /// </summary>
    internal static readonly Queue<Action> PendingTouches = new();

    /// <summary>
    /// Writes the engine's touch list the way Touch.ProcessTouch* would (those return early while the window is not
    /// active, which a hidden test window may not be).
    /// </summary>
    static void Inject(int id, Vector2 p, TouchLocationState state)
    {
        var list = (List<TouchLocation>)typeof(Engine.Input.Touch)
            .GetField("m_touchLocations", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(null)!;
        var index = list.FindIndex(t => t.Id == id);
        if (index < 0)
        {
            if (state == TouchLocationState.Released) return;
            list.Add(new TouchLocation { Id = id, Position = p, State = TouchLocationState.Pressed });
            return;
        }

        var current = list[index];
        list[index] = state switch
        {
#if TM_NET
            TouchLocationState.Released => new TouchLocation { Id = id, Position = p, State = TouchLocationState.Released },
#else
            TouchLocationState.Released => current.State == TouchLocationState.Pressed
                ? new TouchLocation { Id = id, Position = p, State = TouchLocationState.Pressed, ReleaseQueued = true }
                : new TouchLocation { Id = id, Position = p, State = TouchLocationState.Released },
#endif
            _ => current.State == TouchLocationState.Moved
                ? new TouchLocation { Id = id, Position = p, State = TouchLocationState.Moved }
                : current,
        };
    }
}

#if !TM_NET
[HarmonyPatch(typeof(Engine.Input.Touch), "BeforeFrame")]
public static class InjectTouchesAtFrameStart
{
    public static void Prefix()
    {
        while (Lab.PendingTouches.Count > 0) Lab.PendingTouches.Dequeue()();
    }
}

// The test game runs while the user keeps working: keep the system cursor free (see MechDefense's isolated tests).
[HarmonyPatch(typeof(Engine.Input.Mouse), "BeforeFrame")]
public static class KeepCursorFree { public static void Prefix() => Engine.Input.Mouse.IsMouseVisible = true; }

[HarmonyPatch(typeof(Engine.Input.Mouse), "AfterFrame")]
public static class KeepCursorFreeAfter { public static void Prefix() => Engine.Input.Mouse.IsMouseVisible = true; }
#endif

/// <summary>Counts the recorder's answers (sleep mode: chunks recorded again, changed or as they were).</summary>
[HarmonyPatch(typeof(SurvivalcraftTravelMap.Map.ExplorationRecorder), "RecordChunk")]
static class RecordCountPatch
{
    public static readonly Dictionary<string, int> Counts = new();

    static void Postfix(object __result)
    {
        var key = __result?.ToString() ?? "null";
        lock (Counts) Counts[key] = Counts.GetValueOrDefault(key) + 1;
    }
}

// data:/ is %LOCALAPPDATA%/Survivalcraft, shared with the user's own games: the travel map keeps its settings and every
// world's map there. Point it at a folder inside the isolated runtime instead (run_isolated.py clears it per run, except
// for upgrade-new, which reopens what upgrade-old left). Both editions (the multiplayer one through labdeps/).
[HarmonyPatch(typeof(Engine.Storage), "GetDataDirectory")]
public static class IsolatedDataDirectory
{
    public static bool Prefix(ref string __result)
    {
        __result = Path.Combine(OperatingSystem.IsAndroid() ? "/sdcard/Survivalcraft2.4_API1.9/sctm-lab" : AppContext.BaseDirectory, "isolated-data");
        Directory.CreateDirectory(__result);
        return false;
    }
}

using System.Reflection;

namespace SurvivalcraftTravelMap.Mod;

/// <summary>
/// Frees the game from MIUI's smart refresh rate trap on Android (2026-12-08).
///
/// MIUI's DisplayFeatureHal counts the frames shown each second and drops the panel to 50 Hz when
/// the game loads slowly, while SurfaceFlinger still says 120 Hz. At 50 Hz the game can show at
/// most 50 frames, so the count never reaches the level that brings the panel back up, and the
/// game stays at 49.9 fps until the player leaves it and comes back. Asking for 120 Hz changes
/// nothing (SurfaceFlinger thinks it is there already), and nor does asking for another mode.
///
/// What does bring it back, measured on a Redmi (M2007J17C, MIUI 14): another window appearing
/// over the game, as the notification shade does. So when the game runs at 49 to 50.5 fps for a
/// few seconds while the display says it runs faster, an empty, see-through dialog that takes
/// neither the focus nor touches shows for half a second. Within about three seconds the panel
/// goes back to 120 Hz (seven of seven tries). It takes no focus because the engine treats a lost
/// focus as the app going to the background: the game saves the world and drops held touches.
/// </summary>
public static class RefreshRateRescue
{
    private const double WindowSeconds = 3;
    private const double HoldSeconds = 0.5;
    private const double CooldownSeconds = 20;
    private const int MaxNudges = 5;
    private const int LoggedWindows = 4;

    private static bool s_installed;
    private static bool s_broken;
    private static double s_last;
    private static double s_windowStart;
    private static int s_frames;
    private static double s_releaseAt = -1;
    private static double s_lastNudge = double.NegativeInfinity;
    private static int s_nudges;
    private static bool s_checkAfterNudge;
    private static int s_loggedWindows;

    public static void Install()
    {
        if (s_installed || !OperatingSystem.IsAndroid())
        {
            return;
        }

        s_installed = true;
        Engine.Window.Frame += OnFrame;
        Engine.Window.Deactivated += () =>
        {
            if (s_releaseAt >= 0)
            {
                Engine.Log.Warning("[TravelMap] The game lost the focus during the refresh-rate nudge");
            }
        };
        Engine.Log.Information("[TravelMap] Refresh-rate rescue armed (MIUI 50 Hz trap)");
    }

    /// <summary>
    /// Whether a few seconds of frames show the trap: 49 to 50.5 frames a second on average while
    /// the display says it runs faster than 55 Hz.
    /// </summary>
    public static bool LooksLocked(int frames, double seconds, float displayRefreshRate)
    {
        if (seconds <= 0 || frames < 100)
        {
            return false;
        }

        var fps = frames / seconds;
        return fps >= 49 && fps <= 50.5 && displayRefreshRate > 55f;
    }

    private static void OnFrame()
    {
        if (s_broken)
        {
            return;
        }

        try
        {
            Tick(Engine.Time.RealTime);
        }
        catch (Exception exception)
        {
            s_broken = true;
            Engine.Log.Warning($"[TravelMap] Refresh-rate rescue stopped: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void Tick(double now)
    {
        if (s_releaseAt >= 0 && now >= s_releaseAt)
        {
            s_releaseAt = -1;
            AndroidWindow.ShowBlankDialog(false);
            ResetWindow(now);
            s_last = now;
            return;
        }

        var dt = now - s_last;
        s_last = now;
        if (dt <= 0 || dt > 0.1)
        {
            ResetWindow(now);
            return;
        }

        s_frames++;
        if (now - s_windowStart < WindowSeconds)
        {
            return;
        }

        var frames = s_frames;
        var seconds = now - s_windowStart;
        ResetWindow(now);
        if (s_checkAfterNudge)
        {
            s_checkAfterNudge = false;
            Engine.Log.Information($"[TravelMap] After the refresh-rate nudge: {frames / seconds:0.0} fps");
        }

        if (s_releaseAt >= 0 || s_nudges >= MaxNudges || now - s_lastNudge < CooldownSeconds)
        {
            return;
        }

        var refresh = AndroidWindow.RefreshRate();
        if (s_loggedWindows < LoggedWindows)
        {
            s_loggedWindows++;
            Engine.Log.Information($"[TravelMap] Refresh-rate check: {frames / seconds:0.00} fps, display {refresh:0.0} Hz");
        }

        if (!LooksLocked(frames, seconds, refresh))
        {
            return;
        }

        s_nudges++;
        s_lastNudge = now;
        s_releaseAt = now + HoldSeconds;
        s_checkAfterNudge = true;
        AndroidWindow.ShowBlankDialog(true);
        Engine.Log.Information(
            $"[TravelMap] Frames held at 50 Hz ({frames / seconds:0.0} fps, display says {refresh:0} Hz): showing an empty dialog for {HoldSeconds} s");
    }

    private static void ResetWindow(double now)
    {
        s_windowStart = now;
        s_frames = 0;
    }

    /// <summary>The game activity, reached by reflection: the mod is built without Android references.</summary>
    private static class AndroidWindow
    {
        private const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance;
        private static object? s_dialog;

        private static object Activity() =>
            typeof(Engine.Window).GetProperty("Activity", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
            ?? throw new InvalidOperationException("Engine.Window.Activity is missing");

        private static object Get(object target, string name) =>
            target.GetType().GetProperty(name, Public)?.GetValue(target)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{name} is missing");

        private static Type AndroidType(string name) =>
            Type.GetType($"{name}, Mono.Android") ?? throw new InvalidOperationException($"{name} is missing");

        public static float RefreshRate() =>
            Convert.ToSingle(Get(Get(Get(Activity(), "WindowManager"), "DefaultDisplay"), "RefreshRate"));

        /// <summary>Shows (or takes away) an empty, see-through dialog over the game.</summary>
        public static void ShowBlankDialog(bool show)
        {
            var activity = Activity();
            var run = activity.GetType().GetMethod("RunOnUiThread", Public, new[] { typeof(Action) })
                ?? throw new InvalidOperationException("Activity.RunOnUiThread(Action) is missing");
            run.Invoke(activity, new object[] { (Action)(() => OnUiThread(activity, show)) });
        }

        private static void OnUiThread(object activity, bool show)
        {
            try
            {
                if (!show)
                {
                    s_dialog?.GetType().GetMethod("Dismiss", Public, Type.EmptyTypes)?.Invoke(s_dialog, null);
                    s_dialog = null;
                    return;
                }

                var dialogType = AndroidType("Android.App.Dialog");
                var dialog = dialogType.GetConstructor(new[] { AndroidType("Android.Content.Context") })!.Invoke(new[] { activity });
                var window = Get(dialog, "Window");
                var color = AndroidType("Android.Graphics.Color");
                var transparent = color.GetProperty("Transparent", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
                var drawable = AndroidType("Android.Graphics.Drawables.ColorDrawable").GetConstructor(new[] { color })!.Invoke(new[] { transparent });
                window.GetType().GetMethod("SetBackgroundDrawable", Public)!.Invoke(window, new[] { drawable });
                window.GetType().GetMethod("SetDimAmount", Public)?.Invoke(window, new object[] { 0f });
                MatchGameWindow(activity, window);
                dialogType.GetMethod("Show", Public, Type.EmptyTypes)!.Invoke(dialog, null);
                s_dialog = dialog;
            }
            catch (Exception exception)
            {
                Engine.Log.Warning($"[TravelMap] Refresh-rate dialog ({show}) failed: {exception.GetType().Name}: {exception.Message}");
            }
        }

        /// <summary>
        /// Leaves the focus and every touch with the game, and keeps the system bars as the game
        /// keeps them (hidden), so nothing shows.
        /// </summary>
        private static void MatchGameWindow(object activity, object dialogWindow)
        {
            const int notFocusable = 0x8;
            const int notTouchable = 0x10;
            const int notTouchModal = 0x20;
            const int layoutInScreen = 0x100;
            const int layoutNoLimits = 0x200;
            const int fullscreen = 0x400;
            var flagsType = AndroidType("Android.Views.WindowManagerFlags");
            dialogWindow.GetType().GetMethod("AddFlags", Public, new[] { flagsType })!.Invoke(
                dialogWindow,
                new[] { Enum.ToObject(flagsType, notFocusable | notTouchable | notTouchModal | layoutInScreen | layoutNoLimits | fullscreen) });

            var gameWindow = Get(activity, "Window");
            var visibility = Get(gameWindow, "DecorView").GetType().GetProperty("SystemUiVisibility", Public)!;
            visibility.SetValue(Get(dialogWindow, "DecorView"), visibility.GetValue(Get(gameWindow, "DecorView")));

            var attributesProperty = dialogWindow.GetType().GetProperty("Attributes", Public)!;
            var attributes = attributesProperty.GetValue(dialogWindow)!;
            var cutout = attributes.GetType().GetProperty("LayoutInDisplayCutoutMode", Public);
            if (cutout is not null)
            {
                cutout.SetValue(attributes, cutout.GetValue(Get(gameWindow, "Attributes")));
                attributesProperty.SetValue(dialogWindow, attributes);
            }
        }
    }
}

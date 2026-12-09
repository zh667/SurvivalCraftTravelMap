using SurvivalcraftTravelMap.Mod;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

public class RefreshRateRescueTests
{
    [Theory]
    [InlineData(149, 3.0, 120f, true)] // 49.7 fps on a 120 Hz display: the MIUI trap
    [InlineData(151, 3.0, 120f, true)] // 50.3 fps
    [InlineData(150, 3.0, 90f, true)]
    [InlineData(146, 3.0, 120f, false)] // 48.7 fps: a slow game wanders below
    [InlineData(153, 3.0, 120f, false)] // 51 fps
    [InlineData(360, 3.0, 120f, false)] // running free
    [InlineData(150, 3.0, 50f, false)] // a display that really runs at 50 Hz
    [InlineData(99, 2.0, 120f, false)] // too few frames to tell
    [InlineData(150, 0.0, 120f, false)]
    public void LooksLockedOnlyAtFiftyFramesUnderAFasterDisplay(int frames, double seconds, float refresh, bool locked) =>
        Assert.Equal(locked, RefreshRateRescue.LooksLocked(frames, seconds, refresh));

    [Fact]
    public void InstallDoesNothingOffAndroid()
    {
        RefreshRateRescue.Install();
        RefreshRateRescue.Install();
    }
}

using SurvivalcraftTravelMap.Map;
using Xunit;
using EngineColor = Engine.Color;

namespace SurvivalcraftTravelMap.Tests;

public sealed class BlockTextureColorsTests
{
    [Fact]
    public void Average_reads_only_the_slot_and_skips_transparent_pixels()
    {
        // A 4x4 texture split into 2x2 slots of 2x2 pixels; slot 3 is the bottom-right one.
        var red = new EngineColor(200, 0, 0, 255);
        var hole = new EngineColor(0, 0, 255, 0);
        var other = new EngineColor(0, 255, 0, 255);
        var pixels = new EngineColor[16];
        Array.Fill(pixels, other);
        pixels[(2 * 4) + 2] = red;
        pixels[(2 * 4) + 3] = red;
        pixels[(3 * 4) + 2] = red;
        pixels[(3 * 4) + 3] = hole;

        Assert.True(BlockTextureColors.TryAverage(pixels, 4, 4, 2, 3, out var color));
        Assert.Equal(new Rgba32(200, 0, 0, 255), color);
    }

    [Fact]
    public void Average_is_taken_in_linear_light()
    {
        var pixels = new[] { new EngineColor(0, 0, 0, 255), new EngineColor(255, 255, 255, 255) };

        Assert.True(BlockTextureColors.TryAverage(pixels, 2, 1, 1, 0, out var color));
        // Half way in linear light is sRGB 188, not 128.
        Assert.InRange(color.R, 186, 190);
    }

    [Fact]
    public void A_slot_with_no_opaque_pixel_has_no_colour()
    {
        var pixels = new EngineColor[4];

        Assert.False(BlockTextureColors.TryAverage(pixels, 2, 2, 1, 0, out _));
    }
}

using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Settings;
using SurvivalcraftTravelMap.UI;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

public sealed class TextureMipsTests
{
    [Theory]
    [InlineData(2432, 1280, 12)]
    [InlineData(1, 1, 1)]
    [InlineData(64, 64, 7)]
    [InlineData(5, 3, 3)]
    public void A_full_chain_halves_down_to_one_texel_as_the_engine_counts(int width, int height, int levels)
    {
        Assert.Equal(levels, TextureMips.LevelCount(width, height));
        var built = new TextureMips().Build(new Rgba32[width * height], width, height);
        Assert.Equal(levels - 1, built.Count);
        for (var level = 1; level < levels; level++)
        {
            var (w, h) = TextureMips.LevelSize(width, height, level);
            Assert.Equal(w * h, built[level - 1].Length);
        }

        Assert.Single(levels > 1 ? built[^1] : new Rgba32[1]);
    }

    [Fact]
    public void Each_texel_is_the_rounded_average_of_four_channel_by_channel()
    {
        var source = new[]
        {
            new Rgba32(255, 0, 10, 255), new Rgba32(255, 1, 11, 255), new Rgba32(9, 9, 9, 9),
            new Rgba32(0, 0, 0, 0), new Rgba32(255, 2, 13, 255), new Rgba32(9, 9, 9, 9),
        };
        var level1 = new TextureMips().Build(source, 3, 2)[0];
        Assert.Single(level1);
        Assert.Equal(new Rgba32(191, 1, 9, 191), level1[0]);
    }

    [Fact]
    public void A_one_texel_side_repeats_its_texels()
    {
        var source = new[] { new Rgba32(100, 100, 100, 255), new Rgba32(201, 201, 201, 255) };
        var levels = new TextureMips().Build(source, 1, 2);
        Assert.Equal(new Rgba32(151, 151, 151, 255), Assert.Single(levels[0]));
    }

    [Fact]
    public void Buffers_follow_a_new_size()
    {
        var mips = new TextureMips();
        mips.Build(new Rgba32[64 * 32], 64, 32);
        var levels = mips.Build(new Rgba32[16 * 16], 16, 16);
        Assert.Equal(4, levels.Count);
        Assert.Equal(64, levels[0].Length);
    }

    [Fact]
    public void Only_a_texture_whose_texels_may_shrink_below_a_pixel_wants_mipmaps()
    {
        Assert.True(new MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions.ForLargeMap(LargeMapDetail.Standard, phone: false)).WantsMipmaps);
        Assert.False(new MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions.ForLargeMap(LargeMapDetail.Standard, phone: true)).WantsMipmaps);
    }
}

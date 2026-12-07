using Engine;
using Engine.Graphics;
using Game;

namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// Map colours for blocks the bundled palette does not list (mod blocks), taken from the average of
/// their top face's texture, the way Diorama colours every block from its own texture. Without this
/// such blocks got a colour hashed from their index, unrelated to how they look.
/// <para>
/// Vanilla blocks keep the bundled palette: tiles store resolved colours, so changing a vanilla
/// colour would leave explored land in the old colour beside newly explored land in the new one.
/// </para>
/// Must run on the main thread: textures are read back through a render target.
/// </summary>
internal static class BlockTextureColors
{
    /// <summary>Pixels with less alpha than this are holes in the texture (a plant's background) and don't count.</summary>
    private const byte MinimumAlpha = 128;

    /// <param name="face">The block face to read: 4 for the top, 2 for the south side the oblique view shows.</param>
    public static Dictionary<int, Rgba32> Build(Texture2D? worldTexture, Func<int, bool> hasPaletteColor, int face = 4)
    {
        var colors = new Dictionary<int, Rgba32>();
        var textures = new Dictionary<Texture2D, Color[]?>();
        var blocks = BlocksManager.Blocks;
        for (var index = 1; index < blocks.Length; index++)
        {
            var block = blocks[index];
            if (block is null or AirBlock || hasPaletteColor(index))
            {
                continue;
            }

            try
            {
                var value = Terrain.MakeBlockValue(index);
                var texture = GetTexture(block, value, worldTexture);
                var slotsPerRow = GetSlotsPerRow(block, value);
                var slot = block.GetFaceTextureSlot(face, value);
                if (texture is null || slotsPerRow <= 0 || slot < 0 || slot >= slotsPerRow * slotsPerRow)
                {
                    continue;
                }

                if (!textures.TryGetValue(texture, out var pixels))
                {
                    pixels = ReadPixels(texture);
                    textures[texture] = pixels;
                }

                if (pixels is not null
                    && TryAverage(pixels, texture.Width, texture.Height, slotsPerRow, slot, out var color))
                {
                    colors[index] = color;
                }
            }
            catch (Exception exception)
            {
                // One mod block's odd override must not cost the others their colours.
                Log.Warning($"[TravelMap] No texture colour for block {index}: {exception.Message}");
            }
        }

        return colors;
    }

    /// <summary>
    /// Each block's top texture boiled down to <see cref="MapTopPatterns.Size"/> x <see cref="MapTopPatterns.Size"/>
    /// brightness factors (a cell's mean luminance over the whole face's), for blocks whose top is
    /// solid. The map multiplies a block's colour by them when it draws the block several texels
    /// across, which brings the texture's grain back without moving the block's average colour.
    /// </summary>
    public static Dictionary<int, float[]> BuildPatterns(Texture2D? worldTexture)
    {
        var patterns = new Dictionary<int, float[]>();
        var textures = new Dictionary<Texture2D, Rgba32[]?>();
        var blocks = BlocksManager.Blocks;
        for (var index = 1; index < blocks.Length; index++)
        {
            var block = blocks[index];
            if (block is null or AirBlock)
            {
                continue;
            }

            try
            {
                var value = Terrain.MakeBlockValue(index);
                var texture = GetTexture(block, value, worldTexture);
                var slotsPerRow = GetSlotsPerRow(block, value);
                var slot = block.GetFaceTextureSlot(4, value);
                if (texture is null || slotsPerRow <= 0 || slot < 0 || slot >= slotsPerRow * slotsPerRow)
                {
                    continue;
                }

                if (!textures.TryGetValue(texture, out var pixels))
                {
                    pixels = ReadPixels(texture)?.Select(static c => new Rgba32(c.R, c.G, c.B, c.A)).ToArray();
                    textures[texture] = pixels;
                }

                if (pixels is not null
                    && MapTopPatterns.TryMeasure(pixels, texture.Width, texture.Height, slotsPerRow, slot, out var pattern))
                {
                    patterns[index] = pattern;
                }
            }
            catch (Exception exception)
            {
                Log.Warning($"[TravelMap] No texture pattern for block {index}: {exception.Message}");
            }
        }

        return patterns;
    }

    // A mod block may draw from a texture of its own (null: the world's blocks texture), split into its own grid.
    private static Texture2D? GetTexture(Block block, int value, Texture2D? worldTexture) =>
        block.GetDefaultTexture(value) ?? worldTexture;

    private static int GetSlotsPerRow(Block block, int value) => block.GetTextureSlotCount(value);

    /// <summary>The mean colour of the slot's opaque pixels, averaged in linear light.</summary>
    internal static bool TryAverage(Color[] pixels, int width, int height, int slotsPerRow, int slot, out Rgba32 color)
    {
        color = default;
        var cellWidth = width / slotsPerRow;
        var cellHeight = height / slotsPerRow;
        if (cellWidth <= 0 || cellHeight <= 0 || pixels.Length < width * height)
        {
            return false;
        }

        var startX = slot % slotsPerRow * cellWidth;
        var startY = slot / slotsPerRow * cellHeight;
        double r = 0, g = 0, b = 0;
        var count = 0;
        for (var y = startY; y < startY + cellHeight; y++)
        {
            for (var x = startX; x < startX + cellWidth; x++)
            {
                var pixel = pixels[(y * width) + x];
                if (pixel.A < MinimumAlpha)
                {
                    continue;
                }

                r += ToLinear(pixel.R);
                g += ToLinear(pixel.G);
                b += ToLinear(pixel.B);
                count++;
            }
        }

        if (count == 0)
        {
            return false;
        }

        color = new Rgba32(ToSrgb(r / count), ToSrgb(g / count), ToSrgb(b / count), byte.MaxValue);
        return true;
    }

    /// <summary>Draws the texture unblended into a render target of its size and reads the pixels back.</summary>
    private static Color[]? ReadPixels(Texture2D texture)
    {
        if (texture.Width <= 0 || texture.Height <= 0 || texture.Width > 8192 || texture.Height > 8192)
        {
            return null;
        }

        var previous = Display.RenderTarget;
        using var target = new RenderTarget2D(texture.Width, texture.Height, 1, ColorFormat.Rgba8888, DepthFormat.None);
        try
        {
            Display.RenderTarget = target;
            Display.Clear(new Vector4(0f, 0f, 0f, 0f));
            var renderer = new PrimitivesRenderer2D();
            renderer.TexturedBatch(
                    texture,
                    useAlphaTest: false,
                    0,
                    DepthStencilState.None,
                    rasterizerState: RasterizerState.CullNone,
                    blendState: BlendState.Opaque,
                    samplerState: SamplerState.PointClamp)
                .QueueQuad(
                    Vector2.Zero,
                    new Vector2(texture.Width, texture.Height),
                    0f,
                    Vector2.Zero,
                    Vector2.One,
                    Color.White);
            renderer.Flush();
        }
        finally
        {
            Display.RenderTarget = previous;
        }

        var pixels = new Color[texture.Width * texture.Height];
        target.GetData(pixels, 0, new Rectangle(0, 0, texture.Width, texture.Height));
        return pixels;
    }

    private static double ToLinear(byte value)
    {
        var v = value / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static byte ToSrgb(double linear)
    {
        var s = linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
        return (byte)Math.Round(Math.Clamp(s, 0, 1) * 255);
    }
}

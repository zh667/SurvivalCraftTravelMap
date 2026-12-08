namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// The grain of blocks' top textures (<see cref="Size"/> x <see cref="Size"/> brightness factors per
/// block, from BlockTextureColors.BuildPatterns), for drawing a block several texels across with
/// its texture's light and dark patches rather than one flat colour. A factor is a patch's mean
/// brightness over the whole face's, so the block's average colour, which the map matches to the
/// game (MapColorMatch), stays where it is.
/// </summary>
public static class MapTopPatterns
{
    public const int Size = 4;

    /// <summary>A texture whose top is less opaque than this (a plant, a fence) gets no pattern.</summary>
    private const float MinimumOpaqueShare = 0.9f;

    private const byte MinimumAlpha = 128;

    private static IReadOnlyDictionary<int, float[]> s_patterns = new Dictionary<int, float[]>();
    private static float s_strength;
    private static int s_version;

    /// <summary>Changes whenever the patterns or their strength do, so cached pictures know to repaint.</summary>
    public static int Version => Volatile.Read(ref s_version);

    /// <summary>How much of the texture's contrast is drawn: 0 draws plain faces, 1 the texture's own.</summary>
    public static float Strength
    {
        get => Volatile.Read(ref s_strength);
        set
        {
            var clamped = float.IsFinite(value) ? Math.Clamp(value, 0f, 1.5f) : 0f;
            if (clamped != s_strength)
            {
                Volatile.Write(ref s_strength, clamped);
                Interlocked.Increment(ref s_version);
            }
        }
    }

    public static void Set(IReadOnlyDictionary<int, float[]> patterns)
    {
        Volatile.Write(ref s_patterns, patterns ?? throw new ArgumentNullException(nameof(patterns)));
        Interlocked.Increment(ref s_version);
    }

    /// <summary>The block's pattern, when patterns are drawn at all and the block has one.</summary>
    public static bool TryGet(int content, out float[] pattern)
    {
        pattern = null!;
        return Strength > 0f && Volatile.Read(ref s_patterns).TryGetValue(content, out pattern!);
    }

    /// <summary>
    /// The brightness factor for texel (<paramref name="tx"/>, <paramref name="tz"/>) of a block drawn
    /// <paramref name="texelsPerBlock"/> texels across (4: one patch each, 2: four patches each).
    /// </summary>
    public static float Factor(float[] pattern, int tx, int tz, int texelsPerBlock, float strength) =>
        Factor(pattern, tx, tz, texelsPerBlock, strength, 0);

    /// <summary>
    /// As above, with the block's patch grid turned one of eight ways (<paramref name="orientation"/>,
    /// see <see cref="OrientationAt"/>): the same grain repeated block after block read as a woven
    /// grid on open sand (isolated run, 2026-12-07).
    /// </summary>
    public static float Factor(float[] pattern, int tx, int tz, int texelsPerBlock, float strength, int orientation)
    {
        if (orientation != 0 && texelsPerBlock > 1)
        {
            var last = texelsPerBlock - 1;
            if ((orientation & 1) != 0) tx = last - tx;
            if ((orientation & 2) != 0) tz = last - tz;
            if ((orientation & 4) != 0) (tx, tz) = (tz, tx);
        }

        float factor;
        if (texelsPerBlock >= Size)
        {
            factor = pattern[(tz * Size) + tx];
        }
        else if (texelsPerBlock == 2)
        {
            var x = tx * 2;
            var z = tz * 2;
            factor = (pattern[(z * Size) + x] + pattern[(z * Size) + x + 1] + pattern[((z + 1) * Size) + x] + pattern[((z + 1) * Size) + x + 1]) / 4f;
        }
        else
        {
            return 1f;
        }

        return 1f + (strength * (factor - 1f));
    }

    /// <summary>The factor a block's texels average to at <paramref name="strength"/>, whichever way it is turned.</summary>
    public static float MeanFactor(float[] pattern, float strength)
    {
        var sum = 0f;
        for (var i = 0; i < Size * Size; i++)
        {
            sum += pattern[i];
        }

        return 1f + (strength * ((sum / (Size * Size)) - 1f));
    }

    /// <summary>One of eight ways to turn a block's grain, fixed per block position.</summary>
    public static int OrientationAt(int x, int z)
    {
        var h = (x * 73_856_093) ^ (z * 83_492_791);
        h ^= h >>> 13;
        h *= 0x5bd1e995;
        h ^= h >>> 15;
        return h & 7;
    }

    public static Rgba32 Apply(Rgba32 color, float factor) => factor == 1f
        ? color
        : new Rgba32(Scale(color.R, factor), Scale(color.G, factor), Scale(color.B, factor), color.A);

    private static byte Scale(byte value, float factor) => (byte)Math.Clamp(MathF.Round(value * factor), 0f, 255f);

    /// <summary>
    /// Measures a texture slot (the slot's square of <paramref name="pixels"/>, which is
    /// <paramref name="width"/> x <paramref name="height"/> split into <paramref name="slotsPerRow"/>
    /// slots a side): the brightness of the 2 x 2 pixels in the middle of each patch over the face's
    /// mean, kept within 0.5..1.5.
    /// <para>
    /// Not the patch's mean: Survivalcraft's ground textures are fine noise (a pixel strays about 10%
    /// from the face's mean, a whole patch about 2%), so averaged patches came out flat in game
    /// (isolated run, 2026-12-07). A few pixels per patch is what the game itself shows from afar.
    /// </para>
    /// </summary>
    public static bool TryMeasure(Rgba32[] pixels, int width, int height, int slotsPerRow, int slot, out float[] pattern)
    {
        pattern = null!;
        var cellWidth = width / slotsPerRow;
        var cellHeight = height / slotsPerRow;
        if (cellWidth < Size || cellHeight < Size || pixels.Length < width * height)
        {
            return false;
        }

        var startX = slot % slotsPerRow * cellWidth;
        var startY = slot / slotsPerRow * cellHeight;
        var sums = new double[Size * Size];
        var counts = new int[Size * Size];
        var patchWidth = cellWidth / Size;
        var patchHeight = cellHeight / Size;
        var total = 0.0;
        var opaque = 0;
        for (var y = 0; y < cellHeight; y++)
        {
            for (var x = 0; x < cellWidth; x++)
            {
                var pixel = pixels[((startY + y) * width) + startX + x];
                if (pixel.A < MinimumAlpha)
                {
                    continue;
                }

                var luma = (0.2126 * pixel.R) + (0.7152 * pixel.G) + (0.0722 * pixel.B);
                total += luma;

                // Only the pixels at the patch's middle (the two either side of it each way).
                var px = (x % patchWidth) - (patchWidth / 2);
                var py = (y % patchHeight) - (patchHeight / 2);
                if (px is -1 or 0 && py is -1 or 0 && x / patchWidth < Size && y / patchHeight < Size)
                {
                    var patch = ((y / patchHeight) * Size) + (x / patchWidth);
                    sums[patch] += luma;
                    counts[patch]++;
                }
                opaque++;
            }
        }

        if (opaque < MinimumOpaqueShare * cellWidth * cellHeight || total / opaque < 1.0)
        {
            return false;
        }

        var mean = total / opaque;
        pattern = new float[Size * Size];
        for (var i = 0; i < pattern.Length; i++)
        {
            pattern[i] = counts[i] == 0 ? 1f : (float)Math.Clamp(sums[i] / counts[i] / mean, 0.5, 1.5);
        }

        return true;
    }
}

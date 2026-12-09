using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SurvivalcraftTravelMap.Map;

namespace SurvivalcraftTravelMap.UI;

/// <summary>
/// The smaller copies (mipmaps) of the terrain texture, each 2 x 2 texels of the one before
/// averaged, down to a single texel (2026-12-08). With them the GPU samples a zoomed-out map
/// trilinearly, blending the two sizes nearest the screen's, as Diorama does: without them a
/// texel switching from a little under a screen pixel (sampled from a texture too large, so
/// sharp and grainy) to a little over one (magnified, so soft) made the map's contrast jump by a
/// quarter at every power of two, the breathing seen while zooming.
/// <para>
/// The texels are premultiplied (the terrain is drawn with One, InverseSourceAlpha), so a plain
/// average is right at an explored edge too. Odd sizes drop their last row or column, as GL's own
/// level sizes do (each is the one before halved, rounded down, at least 1). Buffers are kept
/// between builds; not thread-safe.
/// </para>
/// </summary>
internal sealed class TextureMips
{
    /// <summary>More levels than any texture has: the engine clamps it to a full chain.</summary>
    public const int FullChain = 32;

    private readonly List<Rgba32[]> _levels = new();

    /// <summary>Levels built by the last <see cref="Build"/>, level 1 first.</summary>
    public IReadOnlyList<Rgba32[]> Levels => _levels;

    /// <summary>How many levels a full chain for a texture of this size has, level 0 included.</summary>
    public static int LevelCount(int width, int height)
    {
        var count = 0;
        for (var size = Math.Max(width, height); size >= 1; size /= 2)
        {
            count++;
        }

        return count;
    }

    public static (int Width, int Height) LevelSize(int width, int height, int level) =>
        (Math.Max(width >> level, 1), Math.Max(height >> level, 1));

    /// <summary>Builds levels 1 and onward of <paramref name="level0"/> (rows of <paramref name="width"/>).</summary>
    public IReadOnlyList<Rgba32[]> Build(Rgba32[] level0, int width, int height)
    {
        var count = LevelCount(width, height) - 1;
        while (_levels.Count > count)
        {
            _levels.RemoveAt(_levels.Count - 1);
        }

        var source = level0;
        var (sourceWidth, sourceHeight) = (width, height);
        for (var level = 1; level <= count; level++)
        {
            var (targetWidth, targetHeight) = LevelSize(width, height, level);
            var length = targetWidth * targetHeight;
            if (_levels.Count < level)
            {
                _levels.Add(new Rgba32[length]);
            }
            else if (_levels[level - 1].Length != length)
            {
                _levels[level - 1] = new Rgba32[length];
            }

            var target = _levels[level - 1];
            Halve(source, sourceWidth, sourceHeight, target, targetWidth, targetHeight);
            source = target;
            (sourceWidth, sourceHeight) = (targetWidth, targetHeight);
        }

        return _levels;
    }

    /// <summary>
    /// Averages 2 x 2 texels into one, four channels at a time in two halves of a 32-bit word
    /// (each channel's sum fits in 16 bits), rounding to nearest. A side of one texel repeats it.
    /// </summary>
    internal static void Halve(Rgba32[] source, int sourceWidth, int sourceHeight, Rgba32[] target, int targetWidth, int targetHeight)
    {
        var from = MemoryMarshal.Cast<Rgba32, uint>(source.AsSpan(0, sourceWidth * sourceHeight));
        var to = MemoryMarshal.Cast<Rgba32, uint>(target.AsSpan(0, targetWidth * targetHeight));
        if (sourceWidth < 2 || sourceHeight < 2)
        {
            HalveThin(from, sourceWidth, sourceHeight, to, targetWidth, targetHeight);
            return;
        }

        // The common case, without bounds checks: the spans above have checked the extents, and
        // every index below stays within them (2 * targetWidth <= sourceWidth, likewise heights).
        ref var input = ref MemoryMarshal.GetReference(from);
        ref var output = ref MemoryMarshal.GetReference(to);
        for (var z = 0; z < targetHeight; z++)
        {
            ref var upper = ref Unsafe.Add(ref input, z * 2 * sourceWidth);
            ref var lower = ref Unsafe.Add(ref upper, sourceWidth);
            ref var row = ref Unsafe.Add(ref output, z * targetWidth);
            for (var x = 0; x < targetWidth; x++)
            {
                Unsafe.Add(ref row, x) = Average(
                    Unsafe.Add(ref upper, 2 * x),
                    Unsafe.Add(ref upper, (2 * x) + 1),
                    Unsafe.Add(ref lower, 2 * x),
                    Unsafe.Add(ref lower, (2 * x) + 1));
            }
        }
    }

    /// <summary>A source one texel wide or high: its texels repeat.</summary>
    private static void HalveThin(ReadOnlySpan<uint> from, int sourceWidth, int sourceHeight, Span<uint> to, int targetWidth, int targetHeight)
    {
        var stepX = sourceWidth > 1 ? 1 : 0;
        var stepZ = sourceHeight > 1 ? sourceWidth : 0;
        for (var z = 0; z < targetHeight; z++)
        {
            var row = (sourceHeight > 1 ? z * 2 : 0) * sourceWidth;
            for (var x = 0; x < targetWidth; x++)
            {
                var i = row + (sourceWidth > 1 ? x * 2 : 0);
                to[(z * targetWidth) + x] = Average(from[i], from[i + stepX], from[i + stepZ], from[i + stepZ + stepX]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Average(uint a, uint b, uint c, uint d)
    {
        var low = (a & 0x00FF00FFu) + (b & 0x00FF00FFu) + (c & 0x00FF00FFu) + (d & 0x00FF00FFu) + 0x00020002u;
        var high = ((a >> 8) & 0x00FF00FFu) + ((b >> 8) & 0x00FF00FFu) + ((c >> 8) & 0x00FF00FFu) + ((d >> 8) & 0x00FF00FFu) + 0x00020002u;
        return ((low >> 2) & 0x00FF00FFu) | (((high >> 2) & 0x00FF00FFu) << 8);
    }
}

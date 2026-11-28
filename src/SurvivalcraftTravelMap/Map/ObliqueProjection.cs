namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// The oblique ("立体") view: the map seen from the south and above, so that higher ground moves up
/// the picture and south faces show below it (Diorama's camera, MIT, github.com/SunkenInTime/diorama,
/// <c>Projection.java</c>, looks north and 50 degrees down).
/// <para>
/// The map draws +Z (north) up. A point at height y is drawn where flat ground at
/// z + <see cref="Slope"/> * (y - <see cref="ReferenceHeight"/>) would be: a shear rather than
/// Diorama's rotation, so ground at the reference height stays exactly where the flat map puts it
/// and the map keeps its scale; only what stands higher or lies lower moves.
/// </para>
/// </summary>
public static class ObliqueProjection
{
    /// <summary>How far up the picture one block of height moves things: cot(50 degrees).</summary>
    public const float Slope = 0.839f;

    /// <summary>Height drawn in its flat-map place: sea level.</summary>
    public const int ReferenceHeight = 64;

    /// <summary>Highest ground looked for above the reference height when drawing.</summary>
    public const int MaximumRise = 128;

    /// <summary>Lowest ground looked for below the reference height when drawing.</summary>
    public const int MaximumDrop = 64;

    /// <summary>The map-plane z (picture row) of a world point.</summary>
    public static float PlaneZ(float z, float y) => z + (Slope * (y - ReferenceHeight));

    /// <summary>The world z of a map-plane z at a given height.</summary>
    public static float WorldZ(float planeZ, float y) => planeZ - (Slope * (y - ReferenceHeight));

    /// <summary>Reads the stored pixel (or a region of <c>step</c> x <c>step</c> pixels) at a world column.</summary>
    public delegate bool ColumnReader(int x, int z, out MapTerrainPixel pixel);

    /// <summary>What a picture cell shows: a block's top, its south face, or the ground under a tree crown.</summary>
    public enum Face : byte
    {
        None,
        Top,
        Side,
        Floor,
    }

    /// <summary>How thick a tree crown is drawn, in blocks: the map knows only its top and the ground under it.</summary>
    public const int CrownThickness = 3;

    /// <summary>
    /// Sweeps one map column: for the picture cells whose centres lie at plane z
    /// <paramref name="planeStart"/> + (i + 0.5) * <paramref name="step"/>, i in [0, count), finds the
    /// column and face each shows, calling <paramref name="emit"/> once per covered cell.
    /// <para>
    /// Walks the world columns from the south (nearest the viewer) to the north. Each column is solid
    /// from far below up to its surface, except under a tree crown, where the crown floats a few
    /// blocks thick over open space down to the ground; a column claims the cells its solid parts
    /// cover that nothing nearer has claimed, top faces at the top of each part and south faces
    /// below. So nearer columns hide what stands behind them, and the ground behind a tree shows
    /// under its crown.
    /// </para>
    /// </summary>
    /// <param name="step">World blocks per picture cell; column z positions stay aligned to it.</param>
    public static void SweepColumn(
        int x,
        double planeStart,
        int step,
        int count,
        ColumnReader read,
        Action<int, Face, int, MapTerrainPixel> emit)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(emit);
        if (count <= 0 || step <= 0)
        {
            return;
        }

        Span<bool> claimed = count <= 256 ? stackalloc bool[count] : new bool[count];
        var remaining = count;
        var lowest = 0;
        var planeEnd = planeStart + ((double)count * step);
        var first = FloorToStep(planeStart - (Slope * MaximumRise) - step, step);
        var last = (long)Math.Ceiling(planeEnd + (Slope * MaximumDrop));
        for (long z = first; z <= last && remaining > 0; z += step)
        {
            if (z < int.MinValue || z > int.MaxValue || !read(x, (int)z, out var pixel))
            {
                // Unexplored ground is taken as flat at the reference height and left transparent,
                // so a cliff at the edge of the explored land doesn't hang its face over the gap.
                Claim(planeStart, step, z, double.NegativeInfinity, z + step, z + step, Face.None, Face.None, default, emit, claimed, ref remaining, ref lowest);
                continue;
            }

            var height = pixel.Relief.IsKnown ? pixel.Relief.Height : ReferenceHeight - 1;
            var ground = pixel.Relief.HasGroundBelow ? pixel.Relief.GroundHeight : int.MaxValue;
            var crownBottom = height - CrownThickness + 1;
            if (ground < crownBottom - 1)
            {
                // A crown over open ground: the ground first (it lies lower, so further down the
                // picture), then the crown, which may hide part of the ground's top behind it.
                var groundTop = z + (Slope * (ground + 1 - ReferenceHeight));
                Claim(planeStart, step, z, double.NegativeInfinity, groundTop, groundTop + step, Face.Floor, Face.Floor, pixel, emit, claimed, ref remaining, ref lowest);
                var crownTop = z + (Slope * (height + 1 - ReferenceHeight));
                Claim(planeStart, step, z, z + (Slope * (crownBottom - ReferenceHeight)), crownTop, crownTop + step, Face.Top, Face.Side, pixel, emit, claimed, ref remaining, ref lowest);
            }
            else
            {
                var top = z + (Slope * (height + 1 - ReferenceHeight));
                Claim(planeStart, step, z, double.NegativeInfinity, top, top + step, Face.Top, Face.Side, pixel, emit, claimed, ref remaining, ref lowest);
            }
        }
    }

    /// <summary>
    /// Gives the unclaimed cells with centres in [<paramref name="lower"/>, <paramref name="upper"/>)
    /// to column <paramref name="z"/>: <paramref name="topFace"/> from <paramref name="topLower"/> up,
    /// <paramref name="sideFace"/> below.
    /// </summary>
    private static void Claim(
        double planeStart,
        int step,
        long z,
        double lower,
        double topLower,
        double upper,
        Face topFace,
        Face sideFace,
        MapTerrainPixel pixel,
        Action<int, Face, int, MapTerrainPixel> emit,
        Span<bool> claimed,
        ref int remaining,
        ref int lowest)
    {
        for (var index = lowest; index < claimed.Length; index++)
        {
            var centre = planeStart + ((index + 0.5) * step);
            if (centre >= upper)
            {
                break;
            }

            if (claimed[index] || centre < lower)
            {
                continue;
            }

            claimed[index] = true;
            remaining--;
            var face = centre >= topLower ? topFace : sideFace;
            if (face != Face.None)
            {
                emit(index, face, (int)z, pixel);
            }
        }

        while (lowest < claimed.Length && claimed[lowest])
        {
            lowest++;
        }
    }

    /// <summary>
    /// The world column (and its height) a map-plane point shows, for clicks and long presses; false
    /// over unexplored ground.
    /// </summary>
    public static bool TryPick(int x, float planeZ, ColumnReader read, out int worldZ, out int height)
    {
        ArgumentNullException.ThrowIfNull(read);
        var found = false;
        var pickedZ = 0;
        var pickedHeight = 0;
        // One cell centred exactly on the point: a cell starting at its whole block could land
        // half a block off and pick the column in front.
        SweepColumn(
            x,
            planeZ - 0.5,
            1,
            1,
            read,
            (_, _, z, pixel) =>
            {
                found = true;
                pickedZ = z;
                pickedHeight = pixel.Relief.IsKnown ? pixel.Relief.Height : ReferenceHeight - 1;
            });
        worldZ = pickedZ;
        height = pickedHeight;
        return found;
    }

    private static long FloorToStep(double value, int step) => (long)Math.Floor(value / step) * step;
}

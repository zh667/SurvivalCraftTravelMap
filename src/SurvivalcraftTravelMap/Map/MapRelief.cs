namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// What the map knows about a pixel's shape and light besides its colour, recorded with it since
/// 2.9.1 for the light-and-shade and oblique views (see docs/plans/2026-11-27-map-depth-plan.md).
/// </summary>
/// <param name="EncodedHeight">The surface height plus one; 0 for a pixel recorded before 2.9.1.</param>
/// <param name="Sun">How much of the sun reaches the surface, 0 (in shadow) to 255.</param>
/// <param name="Sky">How much of the sky the surface sees, 0 (a deep pit) to 255 (open ground).</param>
/// <param name="WaterDepth">Blocks of water over the floor, 0 for dry land.</param>
/// <param name="Glow">Light from nearby torches, lamps, lava and the like, 0 to 15.</param>
/// <param name="Content">The surface block, or the floor under water.</param>
/// <param name="EncodedGround">
/// Under a tree crown, the height of the ground below the open space plus one; 0 where the column is
/// solid down from its surface. The oblique view draws the crown floating over it instead of as a
/// solid pillar of leaves.
/// </param>
public readonly record struct MapRelief(
    byte EncodedHeight,
    byte Sun,
    byte Sky,
    byte WaterDepth,
    byte Glow,
    ushort Content,
    byte EncodedGround = 0)
{
    internal const int ByteCount = 8;

    /// <summary>True when open space lies under the surface (a tree crown over the ground).</summary>
    public bool HasGroundBelow => EncodedGround != 0;

    /// <summary>The ground under a crown; meaningful only when <see cref="HasGroundBelow"/>.</summary>
    public int GroundHeight => EncodedGround - 1;

    public bool IsKnown => EncodedHeight != 0;

    /// <summary>The surface height in blocks; meaningful only when <see cref="IsKnown"/>.</summary>
    public int Height => EncodedHeight - 1;

    public static byte EncodeHeight(int height) => (byte)(Math.Clamp(height, 0, 254) + 1);

    internal void Write(Span<byte> destination)
    {
        destination[0] = EncodedHeight;
        destination[1] = Sun;
        destination[2] = Sky;
        destination[3] = WaterDepth;
        destination[4] = Glow;
        destination[5] = (byte)Content;
        destination[6] = (byte)(Content >> 8);
        destination[7] = EncodedGround;
    }

    internal static MapRelief Read(ReadOnlySpan<byte> source) => new(
        source[0],
        source[1],
        source[2],
        source[3],
        source[4],
        (ushort)(source[5] | (source[6] << 8)),
        source[7]);
}

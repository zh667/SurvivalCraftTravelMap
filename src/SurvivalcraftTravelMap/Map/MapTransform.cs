using System.Numerics;

namespace SurvivalcraftTravelMap.Map;

public readonly record struct MapTransform(
    Vector2 Center,
    float BlocksPerPixel,
    Vector2 ViewportSize,
    float RotationRadians = 0f)
{
    // The map plane is rotated 180 degrees from raw Survivalcraft world (X, Z). In-game the sun
    // rises toward -X and sets toward +X, so the real (sun-based) cardinal directions are
    // East = -X, West = +X, North = +Z, South = -Z -- exactly opposite to the block-face normals
    // (which call +X "east", -Z "north"). Mapping the plane as (Center - world) instead of
    // (world - Center) puts +Z (north) up and -X (east) to the right, so the minimap matches the
    // sun and the player's sense of direction. See MapTransformTests / GetPlayerPose (heading is
    // rotated 180 degrees to match).
    /// <summary>
    /// For the oblique view, how far up the picture one block of height moves a point (see
    /// <see cref="ObliqueProjection"/>); 0 for the flat map. <see cref="Center"/> and the 2D
    /// conversions are then in map-plane coordinates, where height is already folded into z.
    /// </summary>
    public float ObliqueSlope { get; init; }

    /// <summary>A world point's place on the map plane: (x, z) on the flat map, z moved up by its height on the oblique one.</summary>
    public Vector2 ToPlane(Vector3 world) => new(
        world.X,
        ObliqueSlope == 0f ? world.Z : world.Z + (ObliqueSlope * (world.Y - ObliqueProjection.ReferenceHeight)));

    /// <summary>Where a world point is drawn, its height included on the oblique map.</summary>
    public Vector2 WorldToScreen(Vector3 world) => WorldToScreen(ToPlane(world));

    public Vector2 WorldToScreen(Vector2 world) =>
        Rotate(Center - world, RotationRadians) / BlocksPerPixel + (ViewportSize / 2f);

    public Vector2 ScreenToWorld(Vector2 screen) =>
        Center - Rotate(
            (screen - (ViewportSize / 2f)) * BlocksPerPixel,
            -RotationRadians);

    public MapTransform ZoomAt(Vector2 screen, float factor)
    {
        var worldUnderCursor = ScreenToWorld(screen);
        var newBlocksPerPixel = BlocksPerPixel * factor;
        var worldOffset = Rotate(
            (screen - (ViewportSize / 2f)) * newBlocksPerPixel,
            -RotationRadians);
        var newCenter = worldUnderCursor + worldOffset;
        return new MapTransform(newCenter, newBlocksPerPixel, ViewportSize, RotationRadians)
        {
            ObliqueSlope = ObliqueSlope,
        };
    }

    private static Vector2 Rotate(Vector2 value, float radians)
    {
        if (radians == 0f)
        {
            return value;
        }

        var sine = MathF.Sin(radians);
        var cosine = MathF.Cos(radians);
        return new Vector2(
            (value.X * cosine) - (value.Y * sine),
            (value.X * sine) + (value.Y * cosine));
    }
}

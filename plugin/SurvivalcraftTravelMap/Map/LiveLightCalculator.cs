namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// Works out a map tile's share of sun and slope shade for the sun of the moment from the heights
/// the map has stored (docs/plans/2026-12-07-live-sun-plan.md).
/// <para>
/// The shadows are swept rather than traced: going away from the light one column at a time, each
/// block carries the lowest height a ray toward the light still has to clear, the higher of the
/// block one step nearer the light and what that block itself had to clear, less the ray's climb
/// over one step. Each block is visited once, where tracing a ray from every block cost the reach
/// over and over. A block is in shadow by how far that height stands over its top, over one block
/// from lit to dark, so shadow edges come out soft.
/// </para>
/// </summary>
public sealed class LiveLightCalculator
{
    /// <summary>How far toward the light the shadows are looked for, in blocks.</summary>
    public const int Reach = 48;

    private const float Unknown = -10_000f;

    private float[] _heights = [];
    private float[] _clear = [];

    /// <summary>The surface height at a world block, or false where the map has none.</summary>
    public delegate bool HeightReader(int worldX, int worldZ, out int height);

    /// <summary>
    /// Fills <paramref name="sun"/> and <paramref name="shade"/> (64 x 64, row by row) for tile
    /// (<paramref name="tileX"/>, <paramref name="tileZ"/>): the share of sun as drawn under
    /// <paramref name="light"/> (fully shadowed blocks at <see cref="MapLight.ShadowFloor"/>) and the
    /// slope shade (<see cref="TerrainHeightShading"/>'s encoding, its relief scaled by the light's
    /// strength); a shade of 0 where the map has no height.
    /// </summary>
    public void Compute(MapLight light, int tileX, int tileZ, HeightReader heights, Span<byte> sun, Span<byte> shade)
    {
        ArgumentNullException.ThrowIfNull(light);
        ArgumentNullException.ThrowIfNull(heights);
        const int size = MapTile.Size;
        if (sun.Length < size * size || shade.Length < size * size)
        {
            throw new ArgumentException("A tile's light needs 64 x 64 values.", nameof(sun));
        }

        // Sweep along the light's major axis (u), drifting along the other (v) by up to a block a step.
        var majorX = MathF.Abs(light.Dx) >= MathF.Abs(light.Dz);
        var du = majorX ? light.Dx : light.Dz;
        var dv = majorX ? light.Dz : light.Dx;
        if (MathF.Abs(du) < 1e-4f)
        {
            du = -1f;
            dv = 0f;
        }

        var su = du > 0f ? 1 : -1;
        var shift = dv / MathF.Abs(du);
        var drop = light.Rise / MathF.Abs(du);
        var uBefore = su < 0 ? Reach : 1;
        var uAfter = su > 0 ? Reach : 1;
        var vBefore = shift < -1e-4f ? Reach + 1 : 1;
        var vAfter = shift > 1e-4f ? Reach + 1 : 1;
        var nu = uBefore + size + uAfter;
        var nv = vBefore + size + vAfter;
        var count = nu * nv;
        if (_heights.Length < count)
        {
            _heights = new float[count];
            _clear = new float[count];
        }

        var originX = tileX * size;
        var originZ = tileZ * size;
        for (var v = 0; v < nv; v++)
        {
            for (var u = 0; u < nu; u++)
            {
                var x = majorX ? originX - uBefore + u : originX - vBefore + v;
                var z = majorX ? originZ - vBefore + v : originZ - uBefore + u;
                _heights[(v * nu) + u] = heights(x, z, out var height) ? height : Unknown;
            }
        }

        // _clear holds the higher of a block's height and the height a ray from it has to clear.
        var first = su > 0 ? nu - 1 : 0;
        for (var v = 0; v < nv; v++)
        {
            _clear[(v * nu) + first] = _heights[(v * nu) + first];
        }

        for (var step = 1; step < nu; step++)
        {
            var u = su > 0 ? nu - 1 - step : step;
            var previous = u + su;
            for (var v = 0; v < nv; v++)
            {
                var position = v + shift;
                var v0 = (int)MathF.Floor(position);
                var fraction = position - v0;
                var a = (uint)v0 < (uint)nv ? _clear[(v0 * nu) + previous] : Unknown;
                var b = (uint)(v0 + 1) < (uint)nv ? _clear[((v0 + 1) * nu) + previous] : Unknown;
                var blocker = a + ((b - a) * fraction) - drop;
                var index = (v * nu) + u;
                _clear[index] = MathF.Max(_heights[index], blocker);
            }
        }

        var (lightX, lightY, lightZ) = light.Vector;
        var strength = Math.Clamp(light.Strength, 0f, 1f);
        for (var lz = 0; lz < size; lz++)
        {
            for (var lx = 0; lx < size; lx++)
            {
                var u = majorX ? uBefore + lx : uBefore + lz;
                var v = majorX ? vBefore + lz : vBefore + lx;
                var index = (v * nu) + u;
                var pixel = (lz * size) + lx;
                var height = _heights[index];
                if (height <= Unknown)
                {
                    sun[pixel] = byte.MaxValue;
                    shade[pixel] = 0;
                    continue;
                }

                var depth = _clear[index] - height;
                var share = depth <= 0f ? 1f : MathF.Max(0f, 1f - depth);
                sun[pixel] = (byte)Math.Clamp((int)MathF.Round(255f * (1f - (strength * (1f - share)))), 0, 255);

                var center = (int)height;
                var west = HeightAt(majorX, nu, nv, u, v, -1, 0, center);
                var east = HeightAt(majorX, nu, nv, u, v, 1, 0, center);
                var north = HeightAt(majorX, nu, nv, u, v, 0, -1, center);
                var south = HeightAt(majorX, nu, nv, u, v, 0, 1, center);
                var slope = TerrainHeightShading.Calculate(west, north, east, south, center, lightX, lightY, lightZ);
                shade[pixel] = MapTileSnapshot.ContrastShade(slope, strength);
            }
        }
    }

    private int HeightAt(bool majorX, int nu, int nv, int u, int v, int worldDx, int worldDz, int fallback)
    {
        var nuIndex = u + (majorX ? worldDx : worldDz);
        var nvIndex = v + (majorX ? worldDz : worldDx);
        if ((uint)nuIndex >= (uint)nu || (uint)nvIndex >= (uint)nv)
        {
            return fallback;
        }

        var h = _heights[(nvIndex * nu) + nuIndex];
        return h <= Unknown ? fallback : (int)h;
    }
}

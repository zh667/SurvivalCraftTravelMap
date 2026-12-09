namespace SurvivalcraftTravelMap.Map;

/// <summary>
/// Works out a chunk's sun, sky and glow from the surface heights around it, when the chunk is
/// recorded. Diorama (MIT, github.com/SunkenInTime/diorama, <c>bake/TileBaker.java</c>) traces rays
/// through every block; the map only keeps one surface per column, so these rays walk a height
/// grid instead: a cliff or a tree crown casts its shadow, an overhang does not.
/// <para>
/// Done once per chunk when it is recorded, with the terrain around it loaded, rather than each
/// time the map is drawn: drawing then needs nothing beyond the pixel itself, and the minimap,
/// filled on the main thread, pays nothing for it.
/// </para>
/// </summary>
public sealed class ReliefCalculator
{
    /// <summary>Longest shadow, in blocks along the ground (Diorama: 40).</summary>
    public const int SunReach = 40;

    /// <summary>How far sky occlusion looks for higher ground (Diorama: 12).</summary>
    public const int SkyReach = 12;

    /// <summary>How far a light source lights the ground around it, in blocks (a torch, 14, reaches 9).</summary>
    public const int GlowReach = 10;

    /// <summary>Glow lost per block of distance from the source.</summary>
    private const double GlowFalloff = 1.5;

    /// <summary>The grid reaches this far before the chunk's origin on both axes.</summary>
    public const int Before = SkyReach;

    /// <summary>The grid reaches this far past the chunk's far edge (toward the sun).</summary>
    public const int After = SunReach;

    public const int GridSize = Before + TerrainChunkCoordinate.Size + After;

    /// <summary>Marks a column whose height is not known (its chunk isn't loaded): it blocks nothing.</summary>
    public const int Unknown = int.MinValue;

    // The sun stands toward world +X / +Z, where the relief shading's light comes from (the screen's
    // top-left in north-up view), 38 degrees up (Diorama's default style).
    private const double SunElevationDegrees = 38;
    private const double SunAzimuthDegrees = 45;

    /// <summary>Small nudges of the sun per ray (azimuth, elevation in degrees), which soften shadow edges.</summary>
    private static readonly (double Azimuth, double Elevation)[] SunJitter =
    [
        (-5, -2), (5, 2), (4, -3), (-4, 3),
    ];

    private static readonly (double Dx, double Dz, double Rise)[] SunRays = CreateSunRays();

    private static readonly double[] SkyElevations = [25, 55];

    private static readonly (double Dx, double Dz, double Rise, double Weight)[] SkyRays = CreateSkyRays();

    /// <summary>The weight of the straight-up ray, which a height grid never blocks (Diorama: 1.5).</summary>
    private const double ZenithWeight = 1.5;

    private const double Step = 0.5;

    private readonly int[] _heights = new int[GridSize * GridSize];
    private readonly byte[] _emission = new byte[GridSize * GridSize];
    private readonly List<(int X, int Z, int Height, int Light)> _emitters = [];
    private int _maximumHeight;

    /// <summary>Surface height of grid column (gx, gz), whose world column is the chunk origin minus <see cref="Before"/> plus (gx, gz).</summary>
    public void SetColumn(int gx, int gz, int height, int emittedLight)
    {
        var index = (gz * GridSize) + gx;
        _heights[index] = height;
        _emission[index] = (byte)Math.Clamp(emittedLight, 0, 15);
    }

    /// <summary>Sets a column's height, keeping its light.</summary>
    public void SetHeight(int gx, int gz, int height) => _heights[(gz * GridSize) + gx] = height;

    /// <summary>
    /// Fills the grid from <paramref name="read"/>, which gets a world column and returns false
    /// when that column's chunk isn't loaded.
    /// </summary>
    public void Fill(TerrainChunkCoordinate chunk, ColumnReader read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var originX = chunk.OriginX - Before;
        var originZ = chunk.OriginZ - Before;
        for (var gz = 0; gz < GridSize; gz++)
        {
            for (var gx = 0; gx < GridSize; gx++)
            {
                if (read(originX + gx, originZ + gz, out var height, out var light))
                {
                    SetColumn(gx, gz, height, light);
                }
                else
                {
                    SetColumn(gx, gz, Unknown, 0);
                }
            }
        }
    }

    public delegate bool ColumnReader(int x, int z, out int height, out int emittedLight);

    /// <summary>
    /// True when every column around the chunk was known when <see cref="Compute"/> ran. Otherwise
    /// the unknown ones were taken at the height of the chunk's nearest edge column (no trees, no
    /// hills), and the chunk should be worked out again once its neighbours are loaded.
    /// </summary>
    public bool Complete { get; private set; }

    /// <summary>
    /// Chunks the grid reaches into, relative to the chunk itself: one before it on each axis, three
    /// past it (toward the sun).
    /// </summary>
    public const int ChunksBefore = 1;

    public const int ChunksAfter = 3;

    /// <summary>
    /// Sun, sky and glow for each of the chunk's 16 x 16 columns, row by row (z, then x), into
    /// <paramref name="sun"/>, <paramref name="sky"/> and <paramref name="glow"/>.
    /// </summary>
    public void Compute(Span<byte> sun, Span<byte> sky, Span<byte> glow)
    {
        const int size = TerrainChunkCoordinate.Size;
        if (sun.Length != size * size || sky.Length != size * size || glow.Length != size * size)
        {
            throw new ArgumentException("Each output must hold one value per chunk column.");
        }

        // Columns of chunks that aren't loaded yet are taken at the height of the nearest column of
        // the chunk itself. Treating them as open ground (blocking nothing) drew chunk-sized squares
        // in forests, depending on which neighbours happened to be loaded (seen in the game).
        Complete = true;
        for (var gz = 0; gz < GridSize; gz++)
        {
            for (var gx = 0; gx < GridSize; gx++)
            {
                var index = (gz * GridSize) + gx;
                if (_heights[index] != Unknown)
                {
                    continue;
                }

                Complete = false;
                var ix = Math.Clamp(gx, Before, Before + TerrainChunkCoordinate.Size - 1);
                var iz = Math.Clamp(gz, Before, Before + TerrainChunkCoordinate.Size - 1);
                _heights[index] = _heights[(iz * GridSize) + ix];
                _emission[index] = 0;
            }
        }

        _maximumHeight = int.MinValue;
        _emitters.Clear();
        for (var gz = 0; gz < GridSize; gz++)
        {
            for (var gx = 0; gx < GridSize; gx++)
            {
                var index = (gz * GridSize) + gx;
                var height = _heights[index];
                if (height == Unknown)
                {
                    continue;
                }

                _maximumHeight = Math.Max(_maximumHeight, height);
                if (_emission[index] > 0)
                {
                    _emitters.Add((gx, gz, height, _emission[index]));
                }
            }
        }

        for (var z = 0; z < size; z++)
        {
            for (var x = 0; x < size; x++)
            {
                var gx = Before + x;
                var gz = Before + z;
                var height = _heights[(gz * GridSize) + gx];
                var index = (z * size) + x;
                if (height == Unknown)
                {
                    sun[index] = byte.MaxValue;
                    sky[index] = byte.MaxValue;
                    glow[index] = 0;
                    continue;
                }

                sun[index] = SunAt(gx, gz, height);
                sky[index] = SkyAt(gx, gz, height);
                glow[index] = GlowAt(gx, gz, height);
            }
        }
    }

    private byte SunAt(int gx, int gz, int height)
    {
        var lit = 0;
        foreach (var ray in SunRays)
        {
            if (!Blocked(gx, gz, height, ray.Dx, ray.Dz, ray.Rise, SunReach))
            {
                lit++;
            }
        }

        return (byte)((lit * byte.MaxValue) / SunRays.Length);
    }

    private byte SkyAt(int gx, int gz, int height)
    {
        var open = ZenithWeight;
        var total = ZenithWeight;
        foreach (var ray in SkyRays)
        {
            if (!Blocked(gx, gz, height, ray.Dx, ray.Dz, ray.Rise, SkyReach))
            {
                open += ray.Weight;
            }

            total += ray.Weight;
        }

        return (byte)Math.Round(open / total * byte.MaxValue);
    }

    /// <summary>
    /// Walks from the top of column (gx, gz) along a ray that climbs <paramref name="rise"/> blocks per
    /// block across the ground; true if a higher surface stands in its way within <paramref name="reach"/>.
    /// </summary>
    private bool Blocked(int gx, int gz, int height, double dx, double dz, double rise, int reach)
    {
        var startY = height + 1.0;
        var x = gx + 0.5;
        var z = gz + 0.5;
        for (var travelled = Step; travelled <= reach; travelled += Step)
        {
            var rayY = startY + (travelled * rise);
            if (rayY > _maximumHeight + 1)
            {
                return false;
            }

            var cx = (int)Math.Floor(x + (dx * travelled));
            var cz = (int)Math.Floor(z + (dz * travelled));
            if ((uint)cx >= GridSize || (uint)cz >= GridSize)
            {
                return false;
            }

            var other = _heights[(cz * GridSize) + cx];
            if (other != Unknown && other + 1 > rayY)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Light from the nearest strong source, falling off with distance (in game, a fall of one
    /// level per block lit whole clearings, and a square cut-off drew square patches), so a torch
    /// lights a round patch about nine blocks across.
    /// </summary>
    private byte GlowAt(int gx, int gz, int height)
    {
        var best = 0;
        foreach (var emitter in _emitters)
        {
            var dx = Math.Abs(emitter.X - gx);
            var dz = Math.Abs(emitter.Z - gz);
            if (dx > GlowReach || dz > GlowReach)
            {
                continue;
            }

            var distance = Math.Sqrt((dx * dx) + (dz * dz)) + (Math.Abs(emitter.Height - height) * 0.5);
            best = Math.Max(best, emitter.Light - (int)Math.Ceiling(distance * GlowFalloff));
        }

        return (byte)Math.Clamp(best, 0, 15);
    }

    private static (double, double, double)[] CreateSunRays()
    {
        var rays = new (double, double, double)[SunJitter.Length];
        for (var i = 0; i < SunJitter.Length; i++)
        {
            var azimuth = (SunAzimuthDegrees + SunJitter[i].Azimuth) * Math.PI / 180;
            var elevation = (SunElevationDegrees + SunJitter[i].Elevation) * Math.PI / 180;
            rays[i] = (Math.Cos(azimuth), Math.Sin(azimuth), Math.Tan(elevation));
        }

        return rays;
    }

    private static (double, double, double, double)[] CreateSkyRays()
    {
        const int ring = 8;
        var rays = new List<(double, double, double, double)>();
        for (var r = 0; r < SkyElevations.Length; r++)
        {
            var elevation = SkyElevations[r] * Math.PI / 180;
            for (var i = 0; i < ring; i++)
            {
                var azimuth = (i + (r * 0.5)) * 2 * Math.PI / ring;
                rays.Add((Math.Cos(azimuth), Math.Sin(azimuth), Math.Tan(elevation), Math.Sin(elevation)));
            }
        }

        return [.. rays];
    }
}

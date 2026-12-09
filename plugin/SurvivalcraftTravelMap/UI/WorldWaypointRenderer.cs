using Engine;
using Engine.Graphics;
using Engine.Media;
using Game;
using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Settings;
using SurvivalcraftTravelMap.Waypoints;

namespace SurvivalcraftTravelMap.UI;

/// <summary>
/// Saved points in the world: a diamond over each, its name and distance under it, all the same size
/// on screen at any distance and seen through terrain (as in Diorama and Xaero's Minimap), and an
/// optional beam of light standing on it, hidden by terrain like anything else.
/// <para>
/// Performance first: only the <see cref="MaximumShown"/> nearest within the distance setting are
/// drawn, the label strings are rebuilt only when the whole-block distance changes, and nothing is
/// done at all without a saved point or with the setting off.
/// </para>
/// </summary>
internal sealed class WorldWaypointRenderer
{
    public const int MaximumShown = 16;

    /// <summary>Screen-size factor: text units per block of view distance (about 15 pixels high on a 720 p screen).</summary>
    private const float SizePerDistance = 0.0018f;

    private const float MarkerHeight = 2.2f;
    private const float BeamHeight = 96f;
    private const float BeamHalfWidth = 0.18f;

    private static readonly Rgba32 DefaultColor = TravelMapPalette.HazardAmber;

    private readonly PrimitivesRenderer3D _renderer = new();
    private readonly List<(float DistanceSquared, Waypoint Waypoint)> _near = [];
    private readonly Dictionary<Guid, (int Distance, string Name, string Text)> _labels = [];
    private BitmapFont? _font;

    public void Draw(Camera camera, IReadOnlyList<Waypoint> waypoints, TravelMapSettings settings, System.Numerics.Vector3 player)
    {
        if (!settings.ShowWaypointsInWorld || waypoints.Count == 0)
        {
            return;
        }

        var limit = settings.WaypointWorldDistance;
        var limitSquared = limit <= 0 ? float.PositiveInfinity : (float)limit * limit;
        _near.Clear();
        foreach (var waypoint in waypoints)
        {
            var d = System.Numerics.Vector3.DistanceSquared(waypoint.Position, player);
            if (d <= limitSquared && float.IsFinite(d))
            {
                _near.Add((d, waypoint));
            }
        }

        if (_near.Count == 0)
        {
            return;
        }

        if (_near.Count > MaximumShown)
        {
            _near.Sort(static (a, b) => a.DistanceSquared.CompareTo(b.DistanceSquared));
            _near.RemoveRange(MaximumShown, _near.Count - MaximumShown);
        }

        _font ??= ContentManager.Get<BitmapFont>("Fonts/Pericles");
        var view = camera.ViewMatrix;
        var beams = settings.ShowWaypointBeams
            ? _renderer.FlatBatch(0, DepthStencilState.DepthRead, RasterizerState.CullNone, BlendState.AlphaBlend)
            : null;
        var marks = _renderer.FlatBatch(1, DepthStencilState.None, RasterizerState.CullNone, BlendState.AlphaBlend);
        var text = _renderer.FontBatch(_font, 2, DepthStencilState.None, RasterizerState.CullNoneScissor, BlendState.AlphaBlend, SamplerState.LinearClamp);
        var beamSide = Vector3.Normalize(Vector3.Cross(camera.ViewDirection, Vector3.UnitY));
        if (!float.IsFinite(beamSide.X))
        {
            beamSide = Vector3.UnitX;
        }

        foreach (var (distanceSquared, waypoint) in _near)
        {
            var rgba = TravelMapMarkerColors.Resolve(waypoint.Color, DefaultColor);
            var p = waypoint.Position;
            var foot = new Vector3(p.X, p.Y, p.Z);
            var distance = MathF.Sqrt(distanceSquared);

            // Up close the pin would sit in the player's face: it fades out within 3 blocks.
            var fade = Math.Clamp((distance - 2f) / 3f, 0f, 1f);
            if (fade <= 0f)
            {
                continue;
            }

            if (beams is not null)
            {
                var beamColor = Premultiplied(rgba, 0.35f * fade);
                var a = Vector3.Transform(foot - (beamSide * BeamHalfWidth), view);
                var b = Vector3.Transform(foot + (beamSide * BeamHalfWidth), view);
                var c = Vector3.Transform(foot + (beamSide * BeamHalfWidth) + new Vector3(0f, BeamHeight, 0f), view);
                var d = Vector3.Transform(foot - (beamSide * BeamHalfWidth) + new Vector3(0f, BeamHeight, 0f), view);
                beams.QueueQuad(a, b, c, d, beamColor);
            }

            var at = Vector3.Transform(foot + new Vector3(0f, MarkerHeight, 0f), view);
            if (at.Z >= -0.1f)
            {
                continue;
            }

            // View space: x right, y up. A size proportional to the distance stays the same on screen.
            var unit = MathF.Max(0.004f, -at.Z * SizePerDistance);
            var right = new Vector3(unit, 0f, 0f);
            var down = new Vector3(0f, -unit, 0f);
            var r = 7f * unit;
            var outline = Premultiplied(new Rgba32(18, 18, 18, 255), fade);
            var fill = Premultiplied(rgba, fade);
            var o = r + (1.5f * unit);
            marks.QueueQuad(at + new Vector3(0f, o, 0f), at + new Vector3(o, 0f, 0f), at + new Vector3(0f, -o, 0f), at + new Vector3(-o, 0f, 0f), outline);
            marks.QueueQuad(at + new Vector3(0f, r, 0f), at + new Vector3(r, 0f, 0f), at + new Vector3(0f, -r, 0f), at + new Vector3(-r, 0f, 0f), fill);

            if (settings.WaypointLabelMode != 2)
            {
                text.QueueText(Label(waypoint, distance), at - new Vector3(0f, o + (2f * unit), 0f), right, down, Premultiplied(new Rgba32(245, 245, 235, 255), fade), TextAnchor.HorizontalCenter | TextAnchor.Top);
            }
        }

        _renderer.Flush(camera.ProjectionMatrix);
    }

    private string Label(Waypoint waypoint, float distance)
    {
        var whole = (int)MathF.Round(distance);
        if (_labels.TryGetValue(waypoint.Id, out var cached) && cached.Distance == whole && ReferenceEquals(cached.Name, waypoint.Name))
        {
            return cached.Text;
        }

        var label = $"{waypoint.Name}  {whole} m";
        if (_labels.Count > 256)
        {
            _labels.Clear();
        }

        _labels[waypoint.Id] = (whole, waypoint.Name, label);
        return label;
    }

    /// <summary>Engine colours blend premultiplied (One, InverseSourceAlpha).</summary>
    private static Color Premultiplied(Rgba32 c, float alpha)
    {
        var a = Math.Clamp(alpha, 0f, 1f) * (c.A / 255f);
        return new Color((byte)MathF.Round(c.R * a), (byte)MathF.Round(c.G * a), (byte)MathF.Round(c.B * a), (byte)MathF.Round(255f * a));
    }
}

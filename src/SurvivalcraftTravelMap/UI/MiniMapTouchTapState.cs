using System.Numerics;

namespace SurvivalcraftTravelMap.UI;

internal enum MiniMapTouchPhase
{
    Pressed,
    Moved,
    Released,
}

/// <param name="LongPress">Held still for <see cref="MiniMapTouchTapState.LongPressSeconds"/>: reported once, and the release that follows does not activate.</param>
internal readonly record struct MiniMapTouchTapUpdate(bool Consumed, bool Activate, bool LongPress = false);

internal sealed class MiniMapTouchTapState
{
    private int? _touchId;
    private Vector2 _startPosition;
    private bool _moved;
    private double _pressedAt;
    private bool _longPressed;

    public const double LongPressSeconds = 0.5;

    public bool IsTracking => _touchId.HasValue;

    public MiniMapTouchTapUpdate Update(
        int touchId,
        Vector2 position,
        MiniMapTouchPhase phase,
        bool isInside,
        float dragThreshold,
        double time = double.NaN)
    {
        if (!float.IsFinite(dragThreshold) || dragThreshold < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(dragThreshold));
        }

        if (phase == MiniMapTouchPhase.Pressed)
        {
            if (_touchId.HasValue || !isInside)
            {
                return default;
            }

            _touchId = touchId;
            _startPosition = position;
            _moved = false;
            _pressedAt = time;
            _longPressed = false;
            return new MiniMapTouchTapUpdate(Consumed: true, Activate: false);
        }

        if (_touchId != touchId)
        {
            return default;
        }

        if (phase == MiniMapTouchPhase.Moved)
        {
            _moved |= Vector2.DistanceSquared(_startPosition, position)
                > dragThreshold * dragThreshold;
            if (!_moved && !_longPressed && double.IsFinite(time) && time - _pressedAt >= LongPressSeconds)
            {
                _longPressed = true;
                return new MiniMapTouchTapUpdate(Consumed: true, Activate: false, LongPress: true);
            }

            return new MiniMapTouchTapUpdate(Consumed: true, Activate: false);
        }

        var activate = !_moved && !_longPressed && isInside;
        Reset();
        return new MiniMapTouchTapUpdate(Consumed: true, Activate: activate);
    }

    public void Reset()
    {
        _touchId = null;
        _moved = false;
        _longPressed = false;
    }
}

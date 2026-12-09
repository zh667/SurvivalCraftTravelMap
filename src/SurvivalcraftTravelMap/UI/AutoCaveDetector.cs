namespace SurvivalcraftTravelMap.UI;

/// <summary>
/// Whether the player is underground, for switching the maps to the cave view by themselves: rock
/// overhead, not a roof. Counted twice a second up the player's column, from above their eyes to the
/// top of the ground, at most <see cref="MaximumScan"/> blocks.
/// <para>
/// A house's roof is one or two blocks: four or more solid blocks overhead is a cave, one or none is
/// open air, and in between nothing changes, so a jump under an overhang doesn't flip the view.
/// </para>
/// </summary>
internal sealed class AutoCaveDetector
{
    public const int EnterDepth = 4;
    public const int LeaveDepth = 1;
    public const int MaximumScan = 48;
    public const double Interval = 0.5;

    private double _nextCheck = double.NegativeInfinity;

    public bool Underground { get; private set; }

    /// <summary>
    /// Counts the solid blocks over <paramref name="eyeY"/> up to <paramref name="topY"/>, when
    /// <see cref="Interval"/> has passed; null when it has not (nothing checked).
    /// </summary>
    public bool? Update(double time, int eyeY, int topY, Func<int, bool> isSolidAt)
    {
        ArgumentNullException.ThrowIfNull(isSolidAt);
        if (time < _nextCheck)
        {
            return null;
        }

        _nextCheck = time + Interval;
        var last = Math.Min(topY, eyeY + MaximumScan);
        var solid = 0;
        for (var y = eyeY + 1; y <= last && solid < EnterDepth; y++)
        {
            if (isSolidAt(y))
            {
                solid++;
            }
        }

        if (solid >= EnterDepth)
        {
            Underground = true;
        }
        else if (solid <= LeaveDepth)
        {
            Underground = false;
        }

        return Underground;
    }
}

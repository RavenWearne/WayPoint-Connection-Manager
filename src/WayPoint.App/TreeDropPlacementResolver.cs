namespace WayPoint.App;

/// <summary>Converts a pointer position within a tree row to its drop target.</summary>
internal static class TreeDropPlacementResolver
{
    public static double GetVerticalFraction(double pointerY, double headerHeight)
    {
        if (!double.IsFinite(pointerY) || !double.IsFinite(headerHeight) || headerHeight <= 0) return 0.5;
        return Math.Clamp(pointerY / headerHeight, 0, 1);
    }

    public static TreeDropPlacement Resolve(bool targetIsFolder, double verticalFraction)
    {
        double fraction = double.IsFinite(verticalFraction) ? Math.Clamp(verticalFraction, 0, 1) : 0.5;
        if (targetIsFolder && fraction is >= 0.3 and <= 0.7) return TreeDropPlacement.Into;
        return fraction < 0.5 ? TreeDropPlacement.Before : TreeDropPlacement.After;
    }
}

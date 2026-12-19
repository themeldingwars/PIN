namespace Shared.Collision.ZoneLoading;

public static class NewEdenSplit
{
    private static readonly Dictionary<uint, (int X, int MinY, int MaxY)[]> _kept = new()
    {
        [448] =
        [
            (240, 919, 921),
            (241, 915, 921),
            (242, 914, 920),
            (243, 914, 920),
            (244, 914, 920),
            (245, 914, 920),
            (246, 914, 916),
            (247, 915, 916),
        ],
        [1030] =
        [
            (235, 917, 920),
            (236, 917, 920),
            (237, 917, 921),
            (238, 917, 921),
            (239, 915, 921),
            (240, 915, 918),
            (241, 915, 915),
        ],
    };

    public static bool Applies(uint zoneId)
    {
        return _kept.ContainsKey(zoneId);
    }

    public static bool Keeps(uint zoneId, long x, long y)
    {
        if (!_kept.TryGetValue(zoneId, out var columns))
        {
            return true;
        }

        foreach (var column in columns)
        {
            if (column.X == x && y >= column.MinY && y <= column.MaxY)
            {
                return true;
            }
        }

        return false;
    }
}

using System.Numerics;

namespace Shared.Collision.Navigation;

public struct NavWindingCounts
{
    public int Total { get; set; }

    public int FacingUp { get; set; }

    public int FacingDown { get; set; }

    public int Steep { get; set; }
}

public sealed class NavTriangleHeader
{
    public int RadialSegments { get; init; }

    public bool MovementBlockers { get; init; }

    public long SourceLength { get; init; }

    public long SourceTicks { get; init; }

    public int TriangleCount { get; init; }

    public int OverhangCount { get; init; }

    public Vector3 Min { get; init; }

    public Vector3 Max { get; init; }

    public Dictionary<int, NavWindingCounts> Audit { get; init; } = [];

    public int ShapeCount { get; init; }

    public int InstanceCount { get; init; }

    public long ShapeBytes { get; init; }

    public long Stamp
    {
        get
        {
            var stamp = NavStamp.Start;
            stamp = NavStamp.Mix(stamp, NavTriangleCache.FormatVersion);
            stamp = NavStamp.Mix(stamp, RadialSegments);
            stamp = NavStamp.Mix(stamp, MovementBlockers ? 1 : 0);
            stamp = NavStamp.Mix(stamp, SourceLength);
            stamp = NavStamp.Mix(stamp, SourceTicks);
            stamp = NavStamp.Mix(stamp, TriangleCount);
            return stamp;
        }
    }

    public bool IsCurrentFor(int radialSegments, bool movementBlockers, long sourceLength, long sourceTicks)
    {
        return RadialSegments == radialSegments && MovementBlockers == movementBlockers && SourceLength == sourceLength && SourceTicks == sourceTicks;
    }
}

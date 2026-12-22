using System.Globalization;

namespace Shared.Collision.Navigation;

/// <summary>
///     Parameters controlling the navmesh bake (Recast settings) and the
///     tessellation of primitive collision shapes. World units are the
///     physics simulation's units (~meters).
/// </summary>
public sealed record NavMeshBuildParams
{
    public const int DropLinkArea = 5;
    public const int DropLinkFlag = 2;

    public static readonly NavMeshBuildParams Default = new();

    public static readonly NavMeshBuildParams Medium = new()
    {
        Name = "medium",
        AgentHeight = 3f,
        AgentRadius = 0.75f,
    };

    public static readonly NavMeshBuildParams Large = new()
    {
        Name = "large",
        AgentHeight = 4f,
        AgentRadius = 1.25f,
    };

    public static readonly NavMeshBuildParams Huge = new()
    {
        Name = "huge",
        CellSize = 0.5f,
        AgentHeight = 6f,
        AgentRadius = 2f,
        AgentMaxClimb = 1.5f,
    };

    // Brontodons. Slopes stop at 30°, a body this heavy stalls on anything steeper with the physics' friction of 0.5 (a guess
    // between the 27° it can stand on and the 45° a biped walks).
    public static readonly NavMeshBuildParams Giant = new()
    {
        Name = "giant",
        CellSize = 1f,
        AgentHeight = 8f,
        AgentRadius = 4.5f,
        AgentMaxClimb = 1.5f,
        WalkableSlopeAngle = 30f,
    };

    public static readonly NavMeshBuildParams Flyer = new()
    {
        Name = "flyer",
        Kind = NavMeshAgentKind.Flyer,
        CellSize = 0.5f,
        AgentHeight = 5f,
        AgentRadius = 1f,
        AgentMaxClimb = 4f,
        WalkableSlopeAngle = 60f,
        DropLinkMaxHeight = 12f,
    };

    public static readonly NavMeshBuildParams Climber = new()
    {
        Name = "climber",
        Kind = NavMeshAgentKind.Climber,
        AgentRadius = 0.75f,
        AgentMaxClimb = 2f,
        WalkableSlopeAngle = 80f,
    };

    /// <summary>Every agent size that gets baked, the default first and then by radius.</summary>
    public static readonly IReadOnlyList<NavMeshBuildParams> All = [Default, Medium, Large, Huge, Giant, Flyer, Climber];

    public NavMeshAgentKind Kind { get; init; }

    public float DropLinkMaxHeight { get; init; } = 5f;

    /// <summary>Goes into the file names, empty for the default so its files keep the zone id alone.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Navmesh tile size in world units, the size of a sub-chunk: 8 by 8 tiles per 512-unit chunk.</summary>
    public float TileSize { get; init; } = 64f;

    /// <summary>Size of xz-plane cells in the Recast heightfield.</summary>
    public float CellSize { get; init; } = 0.25f;

    /// <summary>Height of each cell along the y-axis.</summary>
    public float CellHeight { get; init; } = 0.25f;

    /// <summary>Maximum walkable slope in degrees.</summary>
    public float WalkableSlopeAngle { get; init; } = 45f;

    /// <summary>Agent height.</summary>
    public float AgentHeight { get; init; } = 2.0f;

    /// <summary>Agent radius; the walkable area is eroded by this amount.</summary>
    public float AgentRadius { get; init; } = 0.5f;

    /// <summary>Maximum ledge height the agent can climb.</summary>
    public float AgentMaxClimb { get; init; } = 0.9f;

    /// <summary>Minimum region area (world units squared) allowed to form isolated islands.</summary>
    public float MinRegionArea { get; init; } = 10f;

    /// <summary>Regions smaller than this (world units squared) are merged into larger regions.</summary>
    public float MergeRegionArea { get; init; } = 20f;

    /// <summary>Maximum contour edge length along the mesh border (world units).</summary>
    public float EdgeMaxLen { get; init; } = 12f;

    /// <summary>Maximum deviation of a simplified contour from the raw contour (world units).</summary>
    public float EdgeMaxError { get; init; } = 1.3f;

    /// <summary>Maximum number of vertices per navigation polygon.</summary>
    public int MaxVertsPerPoly { get; init; } = 6;

    /// <summary>Detail mesh sampling distance (multiple of cell size).</summary>
    public float DetailSampleDist { get; init; } = 6.5f;

    /// <summary>Detail mesh maximum sampling error (multiple of cell height).</summary>
    public float DetailSampleMaxError { get; init; } = 1f;

    /// <summary>
    ///     Builds Recast's per-polygon detail mesh. Without it the navmesh carries only the coarse
    ///     convex polygons, so <c>DtNavMesh.GetPolyHeight</c> and anything rendering the mesh falls
    ///     back to a flat approximation of each polygon instead of the real surface.
    /// </summary>
    public bool BuildDetailMesh { get; init; } = true;

    /// <summary>Radial segment count used when tessellating cylinder/capsule/sphere shapes.</summary>
    public int PrimitiveRadialSegments { get; init; } = 16;

    public static IReadOnlyList<NavMeshBuildParams> Enabled(bool flyers, bool climbers)
    {
        return [.. All.Where(agent => agent.Kind == NavMeshAgentKind.Walker || (agent.Kind == NavMeshAgentKind.Flyer && flyers) || (agent.Kind == NavMeshAgentKind.Climber && climbers))];
    }

    /// <summary>The file name without extension, e.g. <c>448</c> or <c>448.large</c>.</summary>
    public string FileStem(uint zoneId)
    {
        return Name.Length == 0 ? zoneId.ToString(CultureInfo.InvariantCulture) : FormattableString.Invariant($"{zoneId}.{Name}");
    }

    /// <summary>
    ///     Builds a stable identity for the parameters. <see cref="NavMeshMetadata" /> stores it next
    ///     to each baked <c>.nav</c> so the game server can tell whether the file was produced by
    ///     these settings and refuse to use a stale one.
    /// </summary>
    /// <returns>A stable 64-bit hash of all walkability and tessellation settings.</returns>
    public long ComputeHash()
    {
        unchecked
        {
            long hash = 17;
            hash = Mix(hash, CellSize);
            hash = Mix(hash, CellHeight);
            hash = Mix(hash, WalkableSlopeAngle);
            hash = Mix(hash, AgentHeight);
            hash = Mix(hash, AgentRadius);
            hash = Mix(hash, AgentMaxClimb);
            hash = Mix(hash, MinRegionArea);
            hash = Mix(hash, MergeRegionArea);
            hash = Mix(hash, EdgeMaxLen);
            hash = Mix(hash, EdgeMaxError);
            hash = Mix(hash, TileSize);
            if (DropLinkMaxHeight > 0f)
            {
                hash = Mix(hash, DropLinkMaxHeight);
                hash = (hash * 31) + DropLinkFlag;
            }

            hash = Mix(hash, DetailSampleDist);
            hash = Mix(hash, DetailSampleMaxError);
            hash = (hash * 31) + MaxVertsPerPoly;
            hash = (hash * 31) + PrimitiveRadialSegments;
            hash = (hash * 31) + (BuildDetailMesh ? 1 : 0);

            // Left out for the default, so meshes baked before there were several sizes stay valid
            foreach (var c in Name)
            {
                hash = (hash * 31) + c;
            }

            return hash;
        }
    }

    private static long Mix(long hash, float value)
    {
        return (hash * 31) + BitConverter.SingleToInt32Bits(value);
    }
}

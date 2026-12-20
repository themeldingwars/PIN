using System.Numerics;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Extras.Jumplink;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using Serilog;
using Shared.Collision.Utilities;

namespace Shared.Collision.Navigation;

/// <summary>
///     Builds a tiled <see cref="DtNavMesh" /> from world-space <see cref="NavTriangle" />
///     using Recast's native tiled pipeline. Tiles of one grid match along their borders, whichever
///     geometry they were built from, as long as it holds every triangle within the tile's border.
/// </summary>
public sealed class NavMeshTileBuilder
{
    private const float _dropGroundTolerance = 0.3f;
    private const float _dropDistance = 0.4f;

    private static readonly ILogger _logger = Log.ForContext<NavMeshTileBuilder>();

    private readonly NavMeshBuildParams _params;
    private readonly RcBuilder _builder;
    private readonly RcAreaModification _walkableArea;

    public NavMeshTileBuilder(NavMeshBuildParams parameters)
    {
        _params = parameters;
        _builder = new RcBuilder();
        _walkableArea = new RcAreaModification(RcRecast.RC_WALKABLE_AREA);
    }

    public int TileCells => (int)(_params.TileSize / _params.CellSize);

    public int BorderCells => RcConfig.CalcBorder(_params.AgentRadius, _params.CellSize);

    public float BorderWidth => BorderCells * _params.CellSize;

    public static bool SharesVoxels(NavMeshBuildParams a, NavMeshBuildParams b)
    {
        return a.CellSize == b.CellSize
               && a.CellHeight == b.CellHeight
               && a.TileSize == b.TileSize
               && a.WalkableSlopeAngle == b.WalkableSlopeAngle
               && a.AgentMaxClimb == b.AgentMaxClimb;
    }

    public static List<NavTileBytes>[] BuildTiles(IReadOnlyList<NavMeshTileBuilder> builders, NavCellGeometry geom, RcVec3f gridMin, RcVec3f gridMax, int firstTileX, int firstTileZ, int tilesPerSide, ParallelOptions options)
    {
        int border = builders.Max(builder => builder.BorderCells);
        var cfgs = builders.Select(builder => builder.CreateRcConfig(builder.TileCells, builder._params.BuildDetailMesh, border)).ToArray();
        var tileData = new NavTileBytes?[builders.Count][];
        for (int k = 0; k < builders.Count; k++)
        {
            tileData[k] = new NavTileBytes?[tilesPerSide * tilesPerSide];
        }

        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        Parallel.For(0, tilesPerSide * tilesPerSide, options, index =>
        {
            int tx = firstTileX + (index % tilesPerSide);
            int tz = firstTileZ + (index / tilesPerSide);
            try
            {
                var solid = geom.BuildSolidHeightfield(new RcContext(), new RcBuilderConfig(cfgs[0], gridMin, gridMax, tx, tz));
                var areas = builders.Count > 1 ? SpanAreas(solid) : null;
                for (int k = 0; k < builders.Count; k++)
                {
                    if (k > 0)
                    {
                        RestoreSpanAreas(solid, areas!);
                    }

                    var builder = builders[k];
                    var result = builder._builder.Build(new RcContext(), tx, tz, null, cfgs[k], solid, builder._params.DropLinkMaxHeight > 0f);
                    var data = builder.CreateTileData(result);
                    tileData[k][index] = data == null ? null : NavTileCache.Serialize(data);
                }
            }
            catch (Exception e) when (!MemoryExceptions.IsOutOfMemory(e))
            {
                _logger.Error(e, "Failed to build navmesh tile ({Tx},{Tz})", tx, tz);
                failures.Enqueue(e);
            }
        });

        if (!failures.IsEmpty)
        {
            throw new AggregateException("Navmesh tiles failed to build", failures);
        }

        var tiles = new List<NavTileBytes>[builders.Count];
        for (int k = 0; k < builders.Count; k++)
        {
            tiles[k] = [];
            foreach (var data in tileData[k])
            {
                if (data != null)
                {
                    tiles[k].Add(data);
                }
            }
        }

        return tiles;
    }

    private static List<int> SpanAreas(RcHeightfield solid)
    {
        var areas = new List<int>();
        foreach (var column in solid.spans)
        {
            for (var span = column; span != null; span = span.next)
            {
                areas.Add(span.area);
            }
        }

        return areas;
    }

    private static void RestoreSpanAreas(RcHeightfield solid, List<int> areas)
    {
        int index = 0;
        foreach (var column in solid.spans)
        {
            for (var span = column; span != null; span = span.next)
            {
                span.area = areas[index++];
            }
        }
    }

    /// <summary>
    ///     Copies Recast's per-polygon detail mesh into the flattened arrays
    ///     <see cref="DtNavMeshCreateParams" /> expects. DotRecast stores detail vertices as
    ///     (x, y, z) rather than C++ recast's (x, y, z, area), which is already the stride the create
    ///     parameters want, so the arrays copy straight across. They are capacity-sized, so only the
    ///     first <c>nmeshes</c>/<c>nverts</c>/<c>ntris</c> records are taken. Without this the navmesh
    ///     carries only the coarse convex polygons, and <c>DtNavMesh.GetPolyHeight</c> falls back to a
    ///     flat approximation of each polygon.
    /// </summary>
    private static void ApplyDetailMesh(RcPolyMeshDetail detail, DtNavMeshCreateParams createParams)
    {
        if (detail?.meshes == null || detail.verts == null || detail.tris == null)
        {
            return;
        }

        // The builder indexes detailMeshes by polygon index, so a partial record set would read past
        // the end of it. Anything short of one record per polygon means no detail mesh at all.
        int meshCount = Math.Min(detail.nmeshes, detail.meshes.Length / 4);
        int vertCount = Math.Min(detail.nverts, detail.verts.Length / 3);
        int triCount = Math.Min(detail.ntris, detail.tris.Length / 4);
        if (meshCount != createParams.polyCount || vertCount == 0 || triCount == 0)
        {
            return;
        }

        createParams.detailMeshes = new int[meshCount * 4];
        Array.Copy(detail.meshes, 0, createParams.detailMeshes, 0, meshCount * 4);

        createParams.detailVerts = new float[vertCount * 3];
        Array.Copy(detail.verts, 0, createParams.detailVerts, 0, vertCount * 3);
        createParams.detailVertsCount = vertCount;

        createParams.detailTris = new int[triCount * 4];
        Array.Copy(detail.tris, 0, createParams.detailTris, 0, triCount * 4);
        createParams.detailTriCount = triCount;
    }

    private void ApplyDropLinks(RcBuilderResult result, DtNavMeshCreateParams createParams)
    {
        if (_params.DropLinkMaxHeight <= 0f || result.SolidHeightfiled == null)
        {
            return;
        }

        var config = new DtJumpLinkBuilderConfig(
            _params.CellSize,
            _params.CellHeight,
            _params.AgentRadius,
            _params.AgentHeight,
            _params.AgentMaxClimb,
            _dropGroundTolerance,
            -_params.AgentRadius * 0.2f,
            _params.CellSize + (2f * _params.AgentRadius) + _dropDistance,
            -_params.DropLinkMaxHeight,
            -_params.AgentMaxClimb,
            0f);
        var verts = new List<float>();
        foreach (var (start, end) in NavDropLinkSampler.Build(config, result))
        {
            var previous = default(RcVec3f);
            for (int i = 0; i < start.Length; i++)
            {
                var from = start[i].p;
                var to = end[i].p;
                if (i > 0 && RcVec.Dist2D(previous, from) <= _params.AgentRadius)
                {
                    continue;
                }

                verts.AddRange([from.X, from.Y, from.Z, to.X, to.Y, to.Z]);
                previous = from;
            }
        }

        int count = verts.Count / 6;
        if (count == 0)
        {
            return;
        }

        createParams.offMeshConVerts = [.. verts];
        createParams.offMeshConRad = Enumerable.Repeat(_params.AgentRadius, count).ToArray();
        createParams.offMeshConDir = new int[count];
        createParams.offMeshConAreas = Enumerable.Repeat(NavMeshBuildParams.DropLinkArea, count).ToArray();
        createParams.offMeshConFlags = Enumerable.Repeat(NavMeshBuildParams.DropLinkFlag, count).ToArray();
        createParams.offMeshConUserID = new int[count];
        createParams.offMeshConCount = count;
    }

    private DtMeshData? CreateTileData(RcBuilderResult result)
    {
        var pmesh = result.Mesh;
        if (pmesh.npolys == 0)
        {
            return null;
        }

        for (int i = 0; i < pmesh.npolys; i++)
        {
            pmesh.flags[i] = 1;
        }

        var createParams = new DtNavMeshCreateParams
        {
            verts = pmesh.verts,
            vertCount = pmesh.nverts,
            polys = pmesh.polys,
            polyFlags = pmesh.flags,
            polyAreas = pmesh.areas,
            polyCount = pmesh.npolys,
            nvp = pmesh.nvp,
            bmin = pmesh.bmin,
            bmax = pmesh.bmax,
            cs = pmesh.cs,
            ch = pmesh.ch,
            walkableHeight = _params.AgentHeight,
            walkableRadius = _params.AgentRadius,
            walkableClimb = _params.AgentMaxClimb,
            tileX = result.TileX,
            tileZ = result.TileZ,
            tileLayer = 0,
            userId = 0,
            buildBvTree = true,
        };

        ApplyDetailMesh(result.MeshDetail, createParams);
        ApplyDropLinks(result, createParams);

        return DtNavMeshBuilder.CreateNavMeshData(createParams);
    }

    private RcConfig CreateRcConfig(int tileCells, bool detailMesh, int borderCells)
    {
        return new RcConfig(
            useTiles: true,
            tileSizeX: tileCells,
            tileSizeZ: tileCells,
            borderSize: borderCells,
            partition: RcPartition.WATERSHED,
            cellSize: _params.CellSize,
            cellHeight: _params.CellHeight,
            agentMaxSlope: _params.WalkableSlopeAngle,
            agentHeight: _params.AgentHeight,
            agentRadius: _params.AgentRadius,
            agentMaxClimb: _params.AgentMaxClimb,
            minRegionArea: _params.MinRegionArea,
            mergeRegionArea: _params.MergeRegionArea,
            edgeMaxLen: _params.EdgeMaxLen,
            edgeMaxError: _params.EdgeMaxError,
            vertsPerPoly: _params.MaxVertsPerPoly,
            detailSampleDist: _params.DetailSampleDist,
            detailSampleMaxError: _params.DetailSampleMaxError,
            filterLowHangingObstacles: true,
            filterLedgeSpans: true,
            filterWalkableLowHeightSpans: true,
            walkableAreaMod: _walkableArea,
            buildMeshDetail: detailMesh);
    }
}

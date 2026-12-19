using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Extras.Jumplink;
using DotRecast.Recast;

namespace Shared.Collision.Navigation;

public sealed class NavDropLinkSampler : DtAbstractGroundSampler
{
    private readonly DtNavMeshQuery? _query;

    private NavDropLinkSampler(DtJumpLinkBuilderConfig config, RcBuilderResult result)
    {
        var mesh = result.Mesh;
        var detail = result.MeshDetail;
        var createParams = new DtNavMeshCreateParams
        {
            verts = mesh.verts,
            vertCount = mesh.nverts,
            polys = mesh.polys,
            polyAreas = mesh.areas,
            polyFlags = mesh.flags,
            polyCount = mesh.npolys,
            nvp = mesh.nvp,
            detailMeshes = detail.meshes,
            detailVerts = detail.verts,
            detailVertsCount = detail.nverts,
            detailTris = detail.tris,
            detailTriCount = detail.ntris,
            walkableRadius = config.agentRadius,
            walkableHeight = config.agentHeight,
            walkableClimb = config.agentClimb,
            bmin = mesh.bmin,
            bmax = mesh.bmax,
            cs = mesh.cs,
            ch = mesh.ch,
            buildBvTree = true,
        };

        var navMesh = new DtNavMesh();
        _query = navMesh.Init(DtNavMeshBuilder.CreateNavMeshData(createParams), createParams.nvp, 0).Failed() ? null : new DtNavMeshQuery(navMesh);
    }

    public static List<(DtGroundSample[] Start, DtGroundSample[] End)> Build(DtJumpLinkBuilderConfig config, RcBuilderResult result)
    {
        var links = new List<(DtGroundSample[] Start, DtGroundSample[] End)>();
        var ground = new NavDropLinkSampler(config, result);
        if (ground._query == null)
        {
            return links;
        }

        var samplers = new DtEdgeSamplerFactory();
        var trajectories = new DtTrajectorySampler();
        var segments = new DtJumpSegmentBuilder();
        float minLength = 4f * config.agentRadius * config.agentRadius;
        foreach (var edge in new DtEdgeExtractor().ExtractEdges(result.Mesh))
        {
            var sampler = samplers.Get(config, DtJumpLinkType.EDGE_CLIMB_DOWN, edge);
            ground.Sample(config, result, sampler);
            trajectories.Sample(config, result.SolidHeightfiled, sampler);
            foreach (var segment in segments.Build(config, sampler))
            {
                var start = sampler.start.gsamples;
                var end = sampler.end[segment.groundSegment].gsamples;
                int last = segment.startSample + segment.samples - 1;
                if (MathF.Min(RcVec.Dist2DSqr(start[segment.startSample].p, start[last].p), RcVec.Dist2DSqr(end[segment.startSample].p, end[last].p)) >= minLength)
                {
                    links.Add((start[segment.startSample..(last + 1)], end[segment.startSample..(last + 1)]));
                }
            }
        }

        return links;
    }

    public override void Sample(DtJumpLinkBuilderConfig acfg, RcBuilderResult result, DtEdgeSampler es)
    {
        SampleGround(acfg, es, (RcVec3f point, float heightRange, out float height) => Height(point, acfg.cellSize, heightRange, out height));
    }

    private bool Height(RcVec3f point, float cellSize, float heightRange, out float height)
    {
        float maxHeight = point.Y + heightRange;
        float best = point.Y;
        bool found = false;
        var query = new DtCallbackPolyQuery((_, _, polyRef) =>
        {
            if (_query!.GetPolyHeight(polyRef, point, out float polyHeight).Succeeded() && polyHeight > best && polyHeight < maxHeight)
            {
                best = polyHeight;
                found = true;
            }
        });
        _query!.QueryPolygons(point, new RcVec3f(cellSize, heightRange, cellSize), DtQueryNoOpFilter.Shared, ref query);
        height = best;
        return found;
    }
}

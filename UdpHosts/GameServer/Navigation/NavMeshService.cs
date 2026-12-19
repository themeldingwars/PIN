#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using Serilog;
using Shared.Collision.Navigation;

namespace GameServer.Navigation;

public sealed class NavMeshService
{
    private const float _maxRouteSpan = 2048f;
    private const float _routeMargin = 64f;

    private readonly ILogger _logger;
    private readonly DtQueryDefaultFilter _filter = new();
    private readonly DtQueryDefaultFilter _noDropFilter = new(0xffff, NavMeshBuildParams.DropLinkFlag, [.. Enumerable.Repeat(1f, 64)]);
    private readonly RcVec3f _searchExt = new(200, 200, 200);

    // A lookup in the 200 m box takes about 4 ms on zone 1003, a path search itself a tenth of that
    private readonly RcVec3f _nearExt = new(8, 8, 8);
    private readonly RcRand _rand = new();
    private readonly object _lock = new();
    private DtNavMesh? _navMesh;
    private DtNavMeshQuery? _query;
    private NavMeshTileStreamer? _streamer;
    private bool _dropLinks = true;
    private NavIslands? _islands;

    public NavMeshService(ILogger logger)
    {
        _logger = logger;
    }

    public bool IsLoaded { get; private set; }

    public bool DropLinks
    {
        set
        {
            _dropLinks = value;
            _filter.SetExcludeFlags(value ? 0 : NavMeshBuildParams.DropLinkFlag);
        }
    }

    public int LoadedTiles => _streamer?.LoadedTiles ?? 0;

    public long TileRevision => _streamer?.Revision ?? 0;

    public int AreaCount => _islands?.Count ?? 0;

    /// <summary>
    ///     The loaded mesh, for collaborators that must build their own query on it (the crowd owns its own
    ///     <see cref="DtNavMeshQuery" />). Null when no navmesh is loaded. Reads outside <see cref="_lock" /> are safe
    ///     because the mesh is only assigned during <see cref="Load" />, which runs once at shard construction.
    /// </summary>
    public DtNavMesh? NavMesh => _navMesh;

    // World Z-up → Nav Y-up: (x, y, z) → (x, z, y)
    public static RcVec3f ToRc(Vector3 v)
    {
        return new RcVec3f(v.X, v.Z, v.Y);
    }

    // Nav Y-up → World Z-up: (x, y, z) → (x, z, y)
    public static Vector3 FromRc(RcVec3f v)
    {
        return new Vector3(v.X, v.Z, v.Y);
    }

    public bool Load(uint zoneId, string cachePath, NavMeshBuildParams parameters, bool streaming, long unloadAfterTicks)
    {
        var navmeshDir = Path.Combine(cachePath, "navmesh");
        var stem = parameters.FileStem(zoneId);
        var rebakeHint = FormattableString.Invariant(
            $"CollisionGenerator -c {cachePath} -m <maps-path> -z {zoneId} --navmesh{(parameters.Kind == NavMeshAgentKind.Flyer ? " --flyers" : parameters.Kind == NavMeshAgentKind.Climber ? " --climbers" : string.Empty)}");
        var metadata = NavMeshMetadata.Load(navmeshDir, stem);
        if (metadata == null)
        {
            _logger.Information("No navmesh {Stem} in {Path} — navmesh disabled. Bake with: {Rebake}", stem, navmeshDir, rebakeHint);
            return false;
        }

        if (!metadata.IsCurrentFor(parameters))
        {
            _logger.Error(
                "Navmesh {Stem} was baked with different settings (baked params hash {Baked}, current {Current}, format {Format}) — navmesh disabled. Re-bake with: {Rebake}",
                stem,
                metadata.ParamsHash,
                parameters.ComputeHash(),
                metadata.FormatVersion,
                rebakeHint);
            return false;
        }

        try
        {
            var origin = new RcVec3f(metadata.OriginX, metadata.OriginY, metadata.OriginZ);
            var navMesh = new DtNavMesh();
            var meshParams = new DtNavMeshParams
            {
                orig = origin,
                tileWidth = metadata.TileSize,
                tileHeight = metadata.TileSize,
                maxTiles = metadata.MaxTiles,
                maxPolys = metadata.MaxPolys,
            };

            if (navMesh.Init(meshParams, parameters.MaxVertsPerPoly).Failed())
            {
                _logger.Error("Failed to init the navmesh {Stem}", stem);
                return false;
            }

            var islands = NavIslands.Load(NavIslands.PathFor(navmeshDir, stem));
            _islands = islands != null && islands.ParamsHash == parameters.ComputeHash() && islands.InputStamp == metadata.InputStamp ? islands : null;
            _navMesh = navMesh;
            _query = new DtNavMeshQuery(_navMesh);
            _streamer = new NavMeshTileStreamer(navMesh, metadata, parameters, cachePath, stem, unloadAfterTicks, _logger);
            if (!streaming)
            {
                _streamer.RequireAll();
            }

            IsLoaded = true;
            _logger.Information(
                "NavMesh ready: zone={ZoneId} agentRadius={Radius} tiles={Tiles} of {TotalTiles} loaded, streaming={Streaming}",
                zoneId,
                parameters.AgentRadius,
                _streamer.LoadedTiles,
                metadata.TileCount,
                streaming);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load the navmesh {Stem}", stem);
            _navMesh = null;
            _query = null;
            _streamer = null;
            IsLoaded = false;
            return false;
        }
    }

    public void Update()
    {
        if (!IsLoaded)
        {
            return;
        }

        lock (_lock)
        {
            _streamer!.Update();
        }
    }

    public void Prefetch(Vector3 position, float radius)
    {
        if (!IsLoaded)
        {
            return;
        }

        lock (_lock)
        {
            _streamer!.Require(position.X - radius, position.Y - radius, position.X + radius, position.Y + radius, false);
        }
    }

    public void RequireRoute(Vector3 from, Vector3 to)
    {
        if (!IsLoaded)
        {
            return;
        }

        lock (_lock)
        {
            RequireRoute(from, to, _routeMargin);
        }
    }

    /// <summary>
    ///     Extracts the navmesh's walkable-surface triangles (each poly fan-triangulated) in world Z-up
    ///     space, plus the world-space AABB center and the bounding radius (distance from the center to the
    ///     farthest vertex) used for frustum culling. Returns false when no navmesh is loaded. Used only by
    ///     the physics debug renderer to draw the navmesh overlay; it does not add any shape to the Bepu
    ///     simulation.
    /// </summary>
    /// <param name="triangles">Receives the world-space (Z-up) walkable-surface triangles, fan-triangulated per poly.</param>
    /// <param name="center">Receives the world-space AABB center of the navmesh.</param>
    /// <param name="radius">Receives the bounding radius (center to farthest vertex) used for frustum culling.</param>
    /// <returns>True when a navmesh is loaded and its triangles were extracted; false otherwise.</returns>
    public bool TryExtractTriangles(out List<Vector3> triangles, out Vector3 center, out float radius)
    {
        triangles = new List<Vector3>();
        center = default;
        radius = 0f;
        if (!IsLoaded || _navMesh == null)
        {
            return false;
        }

        var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        lock (_lock)
        {
            for (int i = 0; i < _navMesh.GetMaxTiles(); i++)
            {
                var data = _navMesh.GetTile(i)?.data;
                if (data?.header == null)
                {
                    continue;
                }

                var verts = data.verts;
                foreach (var poly in data.polys)
                {
                    if (poly.vertCount < 3)
                    {
                        continue;
                    }

                    for (int j = 2; j < poly.vertCount; j++)
                    {
                        var ia = poly.verts[0] * 3;
                        var ib = poly.verts[j - 1] * 3;
                        var ic = poly.verts[j] * 3;

                        // Recast Y-up → world Z-up: (rx, ry, rz) → (rx, rz, ry), matching FromRc.
                        var a = new Vector3(verts[ia], verts[ia + 2], verts[ia + 1]);
                        var b = new Vector3(verts[ib], verts[ib + 2], verts[ib + 1]);
                        var c = new Vector3(verts[ic], verts[ic + 2], verts[ic + 1]);
                        triangles.Add(a);
                        triangles.Add(b);
                        triangles.Add(c);
                        min = Vector3.Min(min, a);
                        min = Vector3.Min(min, b);
                        min = Vector3.Min(min, c);
                        max = Vector3.Max(max, a);
                        max = Vector3.Max(max, b);
                        max = Vector3.Max(max, c);
                    }
                }
            }
        }

        if (triangles.Count == 0)
        {
            return false;
        }

        center = (min + max) * 0.5f;
        var half = (max - min) * 0.5f;
        radius = half.Length();
        return true;
    }

    public bool FindNearestPoly(Vector3 position, float maxRadius, out long polyRef, out Vector3 closestPoint)
    {
        return FindNearestPoly(position, maxRadius, maxRadius, out polyRef, out closestPoint);
    }

    public bool FindNearestPoly(Vector3 position, float maxRadius, float maxHeight, out long polyRef, out Vector3 closestPoint)
    {
        polyRef = 0;
        closestPoint = position;
        if (!IsLoaded)
        {
            return false;
        }

        lock (_lock)
        {
            RequireAround(position, maxRadius);
            var rc = ToRc(position);
            var ext = new RcVec3f(maxRadius, maxHeight, maxRadius);
            if (_query!.FindNearestPoly(rc, ext, _filter, out polyRef, out var nearest, out _).Failed() || polyRef == 0)
            {
                return false;
            }

            closestPoint = FromRc(nearest);
            return true;
        }
    }

    public bool FindNearestPoly(Vector3 position, float maxRadius, int area, out long polyRef, out Vector3 closestPoint)
    {
        return FindNearestPoly(position, maxRadius, new AreaFilter(this, area, true), out polyRef, out closestPoint);
    }

    public bool FindNearestReachable(Vector3 position, float maxRadius, int fromArea, bool dropLinks, out long polyRef, out Vector3 closestPoint)
    {
        return FindNearestPoly(position, maxRadius, new AreaFilter(this, fromArea, !dropLinks), out polyRef, out closestPoint);
    }

    public int AreaOf(long polyRef)
    {
        if (polyRef == 0 || _islands == null || _navMesh == null)
        {
            return -1;
        }

        DtDetour.DecodePolyId(polyRef, out _, out int tileIndex, out int poly);
        var header = tileIndex < _navMesh.GetMaxTiles() ? _navMesh.GetTile(tileIndex)?.data?.header : null;
        return header != null && _islands.Tiles.TryGetValue((header.x, header.y), out var ids) && poly < ids.Length ? ids[poly] : -1;
    }

    public int AreaSize(int area)
    {
        return _islands != null && area >= 0 && area < _islands.Count ? _islands.PolyCounts[area] : 0;
    }

    public int AreaAt(Vector3 position, float maxRadius)
    {
        return FindNearestPoly(position, maxRadius, out var polyRef, out _) ? AreaOf(polyRef) : -1;
    }

    public bool CanReach(int fromArea, int toArea, bool dropLinks = true)
    {
        return _islands == null || fromArea < 0 || toArea < 0 || fromArea == toArea || (dropLinks && _dropLinks && _islands.CanReach(fromArea, toArea));
    }

    /// <summary>
    ///     Distance from a world position to the nearest point on the walkable mesh, or null when the mesh is not
    ///     loaded. Diagnostic: an NPC far from the mesh can still get a route (the search extent is wide) but that
    ///     route starts from a polygon nowhere near it, which is worth being able to see rather than infer.
    /// </summary>
    /// <param name="position">The world-space position to measure from.</param>
    /// <returns>The distance in world units, or null when no walkable point was found.</returns>
    public float? NearestMeshDistance(Vector3 position)
    {
        return FindNearestPoly(position, 400f, out _, out var closest)
            ? (closest - position).Length()
            : null;
    }

    public List<Vector3>? FindPath(Vector3 from, Vector3 to, bool dropLinks = true)
    {
        if (!IsLoaded)
        {
            return null;
        }

        lock (_lock)
        {
            RequireRoute(from, to, _routeMargin);
            var rcFrom = ToRc(from);
            var rcTo = ToRc(to);

            var startRef = NearestRef(rcFrom);
            var endRef = NearestRef(rcTo);
            if (startRef == 0 || endRef == 0 || !CanReach(AreaOf(startRef), AreaOf(endRef), dropLinks))
            {
                return null;
            }

            var path = new long[256];
            if (_query!.FindPath(startRef, endRef, rcFrom, rcTo, dropLinks ? _filter : _noDropFilter, path, out int pathCount, 256).Failed())
            {
                return null;
            }

            var straight = new DtStraightPath[256];
            if (_query.FindStraightPath(rcFrom, rcTo, path, pathCount, straight, out int straightCount, 256, 0).Failed())
            {
                return null;
            }

            var result = new List<Vector3>(straightCount);
            for (int i = 0; i < straightCount; i++)
            {
                result.Add(FromRc(straight[i].pos));
            }

            return result;
        }
    }

    public bool IsWalkable(Vector3 position)
    {
        return FindNearestPoly(position, 5f, out _, out _);
    }

    /// <summary>
    ///     Picks a random walkable point on the navmesh within <paramref name="radius" /> of <paramref name="center" />
    ///     (polygons chosen weighted by area, strictly constrained to the circle, reachable from the center's poly).
    ///     Used by wander mode to choose a roam target. Returns false when no navmesh is loaded or no reachable
    ///     polygon lies in the circle.
    /// </summary>
    /// <param name="center">The circle center to search around.</param>
    /// <param name="radius">The circle radius the chosen point must lie within.</param>
    /// <param name="point">Receives the chosen random walkable point.</param>
    /// <returns>True when a reachable walkable point in the circle was found; false otherwise.</returns>
    public bool TryFindRandomPointWithinCircle(Vector3 center, float radius, out Vector3 point)
    {
        point = center;
        if (!IsLoaded || radius <= 0f)
        {
            return false;
        }

        lock (_lock)
        {
            RequireAround(center, radius);
            var rc = ToRc(center);
            var ext = new RcVec3f(radius, radius, radius);
            if (_query!.FindNearestPoly(rc, ext, _filter, out var startRef, out _, out _).Failed() || startRef == 0)
            {
                return false;
            }

            if (_query.FindRandomPointWithinCircle(startRef, rc, radius, _filter, _rand, out var randRef, out var randPt).Failed() || randRef == 0)
            {
                return false;
            }

            point = FromRc(randPt);
            return true;
        }
    }

    public bool Raycast(Vector3 from, Vector3 to, out Vector3 hitPoint, out float hitT)
    {
        hitPoint = to;
        hitT = 1f;
        if (!IsLoaded)
        {
            return false;
        }

        lock (_lock)
        {
            RequireRoute(from, to, _routeMargin);
            var rcFrom = ToRc(from);
            var rcTo = ToRc(to);
            var startRef = NearestRef(rcFrom);
            if (startRef == 0)
            {
                return false;
            }

            var path = new long[64];

            // Detour hands back the wall's normal, not where the ray hit it
            if (_query!.Raycast(startRef, rcFrom, rcTo, _filter, out var t, out _, path, out _, 64).Failed())
            {
                return false;
            }

            hitT = t;
            hitPoint = t < 1f ? Vector3.Lerp(from, to, t) : to;
            return t < 1f;
        }
    }

    public float? GetPolyHeight(long polyRef, Vector3 position)
    {
        if (!IsLoaded || !_navMesh!.IsValidPolyRef(polyRef))
        {
            return null;
        }

        lock (_lock)
        {
            var rc = ToRc(position);
            if (_navMesh.GetTileAndPolyByRef(polyRef, out var tile, out var poly).Succeeded())
            {
                if (_navMesh.GetPolyHeight(tile, poly, rc, out var y))
                {
                    return y;
                }
            }

            return null;
        }
    }

    private void RequireAround(Vector3 position, float radius)
    {
        _streamer!.Require(position.X - radius, position.Y - radius, position.X + radius, position.Y + radius, true);
    }

    private void RequireRoute(Vector3 from, Vector3 to, float margin)
    {
        var min = Vector3.Min(from, to);
        var max = Vector3.Max(from, to);
        if (max.X - min.X > _maxRouteSpan || max.Y - min.Y > _maxRouteSpan)
        {
            RequireAround(from, margin);
            RequireAround(to, margin);
            return;
        }

        _streamer!.Require(min.X - margin, min.Y - margin, max.X + margin, max.Y + margin, true);
    }

    private bool FindNearestPoly(Vector3 position, float maxRadius, IDtQueryFilter filter, out long polyRef, out Vector3 closestPoint)
    {
        polyRef = 0;
        closestPoint = position;
        if (!IsLoaded)
        {
            return false;
        }

        lock (_lock)
        {
            RequireAround(position, maxRadius);
            var ext = new RcVec3f(maxRadius, maxRadius, maxRadius);
            if (_query!.FindNearestPoly(ToRc(position), ext, filter, out polyRef, out var nearest, out _).Failed() || polyRef == 0)
            {
                return false;
            }

            closestPoint = FromRc(nearest);
            return true;
        }
    }

    private long NearestRef(RcVec3f position)
    {
        if (_query!.FindNearestPoly(position, _nearExt, _filter, out var polyRef, out _, out _).Succeeded() && polyRef != 0)
        {
            return polyRef;
        }

        RequireAround(FromRc(position), _searchExt.X);
        return _query.FindNearestPoly(position, _searchExt, _filter, out polyRef, out _, out _).Succeeded() ? polyRef : 0;
    }

    private sealed class AreaFilter : IDtQueryFilter
    {
        private readonly NavMeshService _service;
        private readonly int _area;
        private readonly bool _exact;

        public AreaFilter(NavMeshService service, int area, bool exact)
        {
            _service = service;
            _area = area;
            _exact = exact;
        }

        public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
        {
            if (!_service._filter.PassFilter(refs, tile, poly))
            {
                return false;
            }

            int area = _service.AreaOf(refs);
            return _exact ? area == _area : _service.CanReach(_area, area);
        }

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
        {
            return _service._filter.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);
        }
    }
}

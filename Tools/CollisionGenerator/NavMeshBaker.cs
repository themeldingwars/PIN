using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities;
using BepuUtilities.Memory;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using FauFau.Formats;
using Serilog;
using Shared.Collision.Cache;
using Shared.Collision.Navigation;
using Shared.Collision.Utilities;
using Shared.Collision.ZoneLoading;

namespace CollisionGenerator;

public static class NavMeshBaker
{
    private static readonly ILogger _logger = Log.ForContext(typeof(NavMeshBaker));

    private static int _failures;

    public static int Failures => _failures;

    public static void Bake(uint zoneId, string mapsPath, string cachePath, bool force, int jobs, IReadOnlySet<string> excluded, bool movementBlockers, bool splitNewEden, IReadOnlyList<NavMeshBuildParams> agents, bool exportObj = false, bool objYUp = false, bool exportInputObj = false)
    {
        var zoneFilePath = Path.Combine(mapsPath, $"{zoneId}.zone");
        if (!File.Exists(zoneFilePath))
        {
            _logger.Error("Zone file not found: {Path}", zoneFilePath);
            return;
        }

        var zone = new Zone();
        zone.Read(zoneFilePath);
        if (zone.Magic != "ZONE" || zone.Root?.Id != WorldLayerIds.ZoneRoot)
        {
            _logger.Error("Invalid zone root layer for zone {ZoneId}", zoneId);
            return;
        }

        var chunkRefs = ChunkOriginCalculator.ExtractChunks(zone, zoneId, splitNewEden);
        _logger.Information("Zone {ZoneId}: {Count} chunks", zoneId, chunkRefs.Length);

        var navmeshDir = Path.Combine(cachePath, "navmesh");
        Directory.CreateDirectory(navmeshDir);

        var headers = PrepareTriangles(chunkRefs, mapsPath, cachePath, force, jobs, movementBlockers, objYUp, exportInputObj);

        var builders = agents.Select(agent => new NavMeshTileBuilder(agent)).ToArray();
        var pad = builders.Max(builder => builder.BorderWidth) + agents.Max(agent => agent.CellSize);
        var sources = chunkRefs
            .Where(chunkRef => headers.ContainsKey(chunkRef.Name))
            .Select(chunkRef => new NavMeshSource(chunkRef.Name, chunkRef.Origin, headers[chunkRef.Name]));
        var layout = NavMeshZoneLayout.Create(sources, pad, excluded);
        if (layout == null)
        {
            _logger.Warning("No triangles to bake — aborting.");
            return;
        }

        _logger.Information("Total triangles: {Count}", layout.TriangleCount);
        _logger.Information(
            "Bake grid: {CellsX}x{CellsY} chunk cells from ({MinX},{MinY}), {Cells} with geometry, heights {HeightMin} to {HeightMax}",
            layout.CellsX,
            layout.CellsY,
            layout.GridMin.X,
            layout.GridMin.Y,
            layout.Cells.Length,
            layout.HeightMin,
            layout.HeightMax);

        int excludedCells = layout.Cells.Count(cell => cell.Excluded);
        if (excludedCells > 0)
        {
            _logger.Information("{Count} chunk cell(s) are excluded from pathing and get no navmesh", excludedCells);
        }

        var audit = MergeWindingAudits(layout.Sources.Select(source => source.Header.Audit));
        LogWindingAudit(audit, agents[0].WalkableSlopeAngle);

        var rebuilt = BakeCells(zoneId, cachePath, layout, agents, builders, pad, force, jobs);
        for (int i = 0; i < agents.Count; i++)
        {
            Assemble(zoneId, cachePath, navmeshDir, layout, agents[i], rebuilt[i] > 0 || force, exportObj, objYUp);
        }
    }

    public static void SelfTest(uint zoneId, string cachePath, IReadOnlyList<NavMeshBuildParams> agents)
    {
        foreach (var agent in agents)
        {
            SelfTest(Path.Combine(cachePath, "navmesh", $"{agent.FileStem(zoneId)}.nav"));
        }
    }

    public static NavTriangleHeader TriangulateChunk(string chunkName, string gtchunkPath, string cachePath, Simulation sim, BufferPool pool, StaticDescription[] statics, bool movementBlockers, string objPath = null, Vector3 origin = default, bool objYUp = false)
    {
        var radialSegments = NavMeshBuildParams.Default.PrimitiveRadialSegments;
        var source = new FileInfo(ChunkCache.GetCachePath(cachePath, chunkName));
        var triangulator = new ShapeTriangulator(sim.Shapes, radialSegments);
        var instances = new List<NavInstance>();
        var world = objPath == null ? null : new List<NavTriangle>();
        using var writer = new NavTriangleWriter(NavTriangleCache.GetCachePath(cachePath, chunkName), radialSegments, movementBlockers, source.Length, source.LastWriteTimeUtc.Ticks);
        using var obj = objPath == null ? null : new InputObjWriter(objPath, origin, objYUp);
        void Add(in StaticDescription stat, bool blocker)
        {
            instances.Clear();
            triangulator.Describe(stat.Shape, stat.Pose, blocker, instances);
            foreach (var instance in instances)
            {
                world?.Clear();
                writer.Add(instance, world);
                if (world != null)
                {
                    obj!.Add(world);
                }
            }
        }

        for (int i = 0; i < statics.Length; i++)
        {
            Add(statics[i], false);
        }

        var blockers = movementBlockers && File.Exists(gtchunkPath) ? ChunkProcessor.LoadMovementBlockers(gtchunkPath, sim, pool, null) : [];
        for (int i = 0; i < blockers.Length; i++)
        {
            Add(blockers[i], true);
        }

        var header = writer.Finish();
        _logger.Information("Chunk {Name}: {Count} statics, {Blockers} movement blockers, {Triangles} triangles from {Shapes} shapes", chunkName, statics.Length, blockers.Length, header.TriangleCount, header.ShapeCount);
        return header;
    }

    private static Dictionary<string, NavTriangleHeader> PrepareTriangles(ZoneChunkRef[] chunkRefs, string mapsPath, string cachePath, bool force, int jobs, bool movementBlockers, bool objYUp, bool exportInputObj)
    {
        var radialSegments = NavMeshBuildParams.Default.PrimitiveRadialSegments;
        var inputDir = Path.Combine(cachePath, "navmesh", "input");
        if (exportInputObj)
        {
            Directory.CreateDirectory(inputDir);
        }

        var headers = new Dictionary<string, NavTriangleHeader>();
        var pending = new List<(ZoneChunkRef ChunkRef, long Bytes)>();
        foreach (var chunkRef in chunkRefs.DistinctBy(chunkRef => chunkRef.Name))
        {
            var source = new FileInfo(ChunkCache.GetCachePath(cachePath, chunkRef.Name));
            var gtchunk = new FileInfo(Path.Combine(mapsPath, "chunks", $"{chunkRef.Name}.gtchunk"));
            if (!source.Exists && !gtchunk.Exists)
            {
                _logger.Warning("Chunk file not found: {Path}", gtchunk.FullName);
                continue;
            }

            var wantsObj = exportInputObj && !File.Exists(Path.Combine(inputDir, $"{chunkRef.Name}.obj"));
            if (!force && !wantsObj && source.Exists)
            {
                var header = NavTriangleCache.ReadHeader(NavTriangleCache.GetCachePath(cachePath, chunkRef.Name));
                if (header != null && header.IsCurrentFor(radialSegments, movementBlockers, source.Length, source.LastWriteTimeUtc.Ticks))
                {
                    headers[chunkRef.Name] = header;
                    continue;
                }
            }

            pending.Add((chunkRef, source.Exists ? MemoryBudget.TriangulationBytes(source.Length) : MemoryBudget.ChunkBytes(gtchunk.Length)));
        }

        _logger.Information("Triangles: {Current} chunk(s) current, {Pending} to triangulate", headers.Count, pending.Count);
        var built = new NavTriangleHeader[pending.Count];
        var failed = MemoryBudget.Run(
            "Triangulation",
            Enumerable.Range(0, pending.Count).ToArray(),
            index => pending[index].Bytes,
            jobs,
            TaskScheduler.Default,
            index =>
            {
                var chunkRef = pending[index].ChunkRef;
                try
                {
                    built[index] = BuildTriangles(chunkRef, mapsPath, cachePath, movementBlockers, exportInputObj ? Path.Combine(inputDir, $"{chunkRef.Name}.obj") : null, objYUp);
                }
                catch (Exception e) when (!MemoryExceptions.IsOutOfMemory(e))
                {
                    Interlocked.Increment(ref _failures);
                    _logger.Error(e, "Failed to triangulate chunk {Name}", chunkRef.Name);
                }
            });
        _failures += failed;

        for (int i = 0; i < pending.Count; i++)
        {
            if (built[i] != null)
            {
                headers[pending[i].ChunkRef.Name] = built[i];
            }
        }

        return headers;
    }

    private static NavTriangleHeader BuildTriangles(ZoneChunkRef chunkRef, string mapsPath, string cachePath, bool movementBlockers, string objPath, bool objYUp)
    {
        var gtchunkPath = Path.Combine(mapsPath, "chunks", $"{chunkRef.Name}.gtchunk");
        var pool = new BufferPool();
        var sim = Simulation.Create(pool, new NarrowPhaseCallbacks(), new PoseIntegratorCallbacks(new Vector3(0, 0, -8)), new SolveDescription(8, 1));

        try
        {
            var statics = ChunkProcessor.ProcessChunk(gtchunkPath, cachePath, sim, pool, null, false);
            var header = TriangulateChunk(chunkRef.Name, gtchunkPath, cachePath, sim, pool, statics, movementBlockers, objPath, chunkRef.Origin, objYUp);
            MemoryBudget.ReportItemBytes((long)pool.GetTotalAllocatedByteCount());
            return header;
        }
        finally
        {
            sim.Dispose();
            pool.Clear();
        }
    }

    private static int[] BakeCells(uint zoneId, string cachePath, NavMeshZoneLayout layout, IReadOnlyList<NavMeshBuildParams> agents, NavMeshTileBuilder[] builders, float pad, bool force, int jobs)
    {
        var tilesPerSide = (int)(NavTriangleCache.ChunkSize / agents[0].TileSize);
        var gridMin = new RcVec3f(layout.GridMin.X, layout.HeightMin, layout.GridMin.Y);
        var gridMax = new RcVec3f(
            layout.GridMin.X + (layout.CellsX * NavTriangleCache.ChunkSize),
            layout.HeightMax,
            layout.GridMin.Y + (layout.CellsY * NavTriangleCache.ChunkSize));

        var pending = new List<(NavMeshCell Cell, long[] Stamps, bool[] Stale, long Columns)>();
        var rebuilt = new int[agents.Count];
        foreach (var cell in layout.Cells)
        {
            var stamps = new long[agents.Count];
            var stale = new bool[agents.Count];
            long columns = 0;
            for (int i = 0; i < agents.Count; i++)
            {
                stamps[i] = layout.CellStamp(cell, agents[i]);
                var path = NavTileCache.GetCachePath(cachePath, agents[i].FileStem(zoneId), cell.X, cell.Y);
                stale[i] = force || NavTileCache.ReadHeader(path)?.Stamp != stamps[i];
                if (stale[i])
                {
                    long side = builders[i].TileCells + (2 * builders.Where((_, other) => NavMeshTileBuilder.SharesVoxels(agents[other], agents[i])).Max(builder => builder.BorderCells));
                    columns = Math.Max(columns, side * side);
                    rebuilt[i]++;
                }
            }

            if (columns > 0)
            {
                pending.Add((cell, stamps, stale, columns));
            }
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = jobs,
            TaskScheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, jobs).ConcurrentScheduler,
        };

        _logger.Information("Tiles: {Current} chunk cell(s) current, {Pending} to build", layout.Cells.Length - pending.Count, pending.Count);
        int done = 0;
        var failed = MemoryBudget.Run(
            "Tile build",
            pending,
            work => MemoryBudget.CellBytes(work.Cell.EstimatedTriangles),
            jobs,
            options.TaskScheduler,
            work =>
            {
                var cell = work.Cell;
                try
                {
                    var min = cell.Min - new Vector2(pad);
                    var max = cell.Min + new Vector2(NavTriangleCache.ChunkSize + pad);
                    var sources = (cell.Excluded ? [] : cell.Sources).Select(index => (NavTriangleCache.GetCachePath(cachePath, layout.Sources[index].Name), layout.Sources[index].Origin));
                    var geom = NavCellGeometry.Build(sources, min, max, cell.EstimatedTriangles, 1);
                    var summary = new List<string>();
                    foreach (var group in Enumerable.Range(0, agents.Count).Where(i => work.Stale[i]).GroupBy(i => Enumerable.Range(0, agents.Count).First(first => NavMeshTileBuilder.SharesVoxels(agents[first], agents[i]))))
                    {
                        var members = group.ToArray();
                        try
                        {
                            var tiles = geom == null
                                ? members.Select(_ => new List<NavTileBytes>()).ToArray()
                                : NavMeshTileBuilder.BuildTiles(members.Select(i => builders[i]).ToArray(), geom, gridMin, gridMax, cell.X * tilesPerSide, cell.Y * tilesPerSide, tilesPerSide, options);
                            for (int k = 0; k < members.Length; k++)
                            {
                                var stem = agents[members[k]].FileStem(zoneId);
                                var header = NavTileCache.Save(NavTileCache.GetCachePath(cachePath, stem, cell.X, cell.Y), work.Stamps[members[k]], tiles[k]);
                                summary.Add($"{stem} {header.TileCount} tiles {header.PolyCount} polys");
                            }
                        }
                        catch (Exception e) when (!MemoryExceptions.IsOutOfMemory(e))
                        {
                            Interlocked.Increment(ref _failures);
                            var stems = string.Join(", ", members.Select(i => agents[i].FileStem(zoneId)));
                            _logger.Error(e, "Failed to build the navmesh {Stems} of cell ({X},{Y})", stems, cell.X, cell.Y);
                            summary.Add($"{stems} failed");
                        }
                    }

                    _logger.Information(
                        "Cell ({X},{Y}): {Summary} from {Triangles} triangles ({Done}/{Total})",
                        cell.X,
                        cell.Y,
                        string.Join(", ", summary),
                        geom?.TriangleCount ?? 0,
                        Interlocked.Increment(ref done),
                        pending.Count);
                }
                catch (Exception e) when (!MemoryExceptions.IsOutOfMemory(e))
                {
                    Interlocked.Increment(ref _failures);
                    _logger.Error(e, "Failed to build the navmesh of cell ({X},{Y})", cell.X, cell.Y);
                }
            },
            pending.Count == 0 ? 0 : MemoryBudget.TileWorkerBytes(pending.Max(work => work.Columns)));
        _failures += failed;

        return rebuilt;
    }

    private static void Assemble(uint zoneId, string cachePath, string navmeshDir, NavMeshZoneLayout layout, NavMeshBuildParams agent, bool rebuilt, bool exportObj, bool objYUp)
    {
        var stem = agent.FileStem(zoneId);
        var navPath = Path.Combine(navmeshDir, $"{stem}.nav");
        var tilesPerSide = (int)(NavTriangleCache.ChunkSize / agent.TileSize);

        var inputStamp = NavStamp.Mix(NavStamp.Start, layout.Cells.Length);
        var cellPaths = new List<string>();
        long cacheLength = 0;
        int maxPolys = 0;
        foreach (var cell in layout.Cells)
        {
            var stamp = layout.CellStamp(cell, agent);
            var path = NavTileCache.GetCachePath(cachePath, stem, cell.X, cell.Y);
            var header = NavTileCache.ReadHeader(path);
            if (header?.Stamp != stamp)
            {
                _logger.Error("The tiles of cell ({X},{Y}) are missing for {Stem} - aborting.", cell.X, cell.Y, stem);
                _failures++;
                return;
            }

            inputStamp = NavStamp.Mix(inputStamp, stamp);
            if (header.TileCount > 0)
            {
                cellPaths.Add(path);
                cacheLength += new FileInfo(path).Length;
                maxPolys = Math.Max(maxPolys, header.MaxPolys);
            }
        }

        var existing = NavMeshMetadata.Load(navmeshDir, stem);
        var islandsPath = NavIslands.PathFor(navmeshDir, stem);
        if (!rebuilt && File.Exists(navPath) && existing?.IsCurrentFor(agent) == true && existing.InputStamp == inputStamp && NavIslands.StampOf(islandsPath) == inputStamp)
        {
            _logger.Information("{Stem}.nav is current, nothing to assemble", stem);
            return;
        }

        if (cellPaths.Count == 0)
        {
            _logger.Error("No navmesh tiles produced for {Stem} from {Triangles} triangles - aborting.", stem, layout.TriangleCount);
            _failures++;
            return;
        }

        _logger.Information("Assembling {Stem}.nav for agents of radius {Radius} and height {Height}", stem, agent.AgentRadius, agent.AgentHeight);
        using var meter = MemoryBudget.Single("Assembly", MemoryBudget.AssemblyBytes(cacheLength));

        var navMesh = new DtNavMesh();
        var meshParams = new DtNavMeshParams
        {
            orig = new RcVec3f(layout.GridMin.X, layout.HeightMin, layout.GridMin.Y),
            tileWidth = agent.TileSize,
            tileHeight = agent.TileSize,
            maxTiles = NextPow2(layout.CellsX * layout.CellsY * tilesPerSide * tilesPerSide),
            maxPolys = maxPolys,
        };

        if (navMesh.Init(meshParams, agent.MaxVertsPerPoly).Failed())
        {
            _logger.Error("Failed to init DtNavMesh");
            return;
        }

        int tileCount = 0;
        int totalPolys = 0;
        int detailTris = 0;
        foreach (var path in cellPaths)
        {
            foreach (var data in NavTileCache.Load(path, agent.MaxVertsPerPoly))
            {
                if (navMesh.AddTile(data, 0, 0, out _).Failed())
                {
                    _logger.Error("Failed to add tile ({Tx},{Tz}) to DtNavMesh", data.header.x, data.header.y);
                    return;
                }

                tileCount++;
                totalPolys += data.header.polyCount;
                detailTris += data.header.detailTriCount;
            }
        }

        using (var fs = File.Create(navPath))
        using (var bw = new BinaryWriter(fs))
        {
            new DtMeshSetWriter().Write(bw, navMesh, RcByteOrder.LITTLE_ENDIAN, false);
        }

        _logger.Information("Navmesh written: {Path} ({Tiles} tiles, {Polys} polys, {DetailTris} detail tris)", navPath, tileCount, totalPolys, detailTris);

        var islands = NavIslands.Build(navMesh, agent.ComputeHash(), inputStamp);
        islands.Save(islandsPath);
        _logger.Information(
            "Islands written: {Path} ({Islands} islands, the largest {Largest} of {Polys} polys, {Drops} drop connections between islands)",
            islandsPath,
            islands.Count,
            islands.Count == 0 ? 0 : islands.PolyCounts.Max(),
            islands.PolyCounts.Sum(),
            islands.Drops.Length);

        var metadata = new NavMeshMetadata
        {
            ParamsHash = agent.ComputeHash(),
            InputStamp = inputStamp,
            ZoneId = zoneId,
            TileCount = tileCount,
            PolyCount = totalPolys,
            DetailTriCount = detailTris,
            OriginX = meshParams.orig.X,
            OriginY = meshParams.orig.Y,
            OriginZ = meshParams.orig.Z,
            TileSize = agent.TileSize,
            MaxTiles = meshParams.maxTiles,
            MaxPolys = meshParams.maxPolys,
            CellsX = layout.CellsX,
            CellsY = layout.CellsY,
            BuiltUtc = DateTime.UtcNow,
        };

        metadata.Save(navmeshDir, stem);
        _logger.Information("Navmesh metadata written: {Path} (params hash {Hash})", NavMeshMetadata.PathFor(navmeshDir, stem), metadata.ParamsHash);

        if (exportObj)
        {
            ExportObj(navMesh, Path.Combine(navmeshDir, $"{stem}.obj"), objYUp);
        }
    }

    private static void SelfTest(string navPath)
    {
        if (!File.Exists(navPath))
        {
            _logger.Error("Navmesh file not found: {Path}", navPath);
            return;
        }

        using var fs = File.OpenRead(navPath);
        using var br = new BinaryReader(fs);
        var navMesh = new DtMeshSetReader().Read(br, 64);

        int tileCount = 0;
        for (int i = 0; i < navMesh.GetMaxTiles(); i++)
        {
            if (navMesh.GetTile(i)?.data != null)
            {
                tileCount++;
            }
        }

        _logger.Information("Self-test: loaded {Tiles} tiles from {Path}", tileCount, navPath);
        if (tileCount == 0)
        {
            _logger.Error("Self-test FAILED: no tiles loaded");
            return;
        }

        var query = new DtNavMeshQuery(navMesh);
        var filter = new DtQueryDefaultFilter();
        var ext = new RcVec3f(200, 200, 200);

        RcVec3f? startPt = null;
        long startRef = 0;
        for (int i = 0; i < navMesh.GetMaxTiles(); i++)
        {
            var tile = navMesh.GetTile(i);
            if (tile?.data?.header == null)
            {
                continue;
            }

            var center = new RcVec3f(
                (tile.data.header.bmin.X + tile.data.header.bmax.X) / 2f,
                (tile.data.header.bmin.Y + tile.data.header.bmax.Y) / 2f,
                (tile.data.header.bmin.Z + tile.data.header.bmax.Z) / 2f);

            if (!query.FindNearestPoly(center, ext, filter, out var ref_, out _, out _).Failed() && ref_ != 0)
            {
                startPt = center;
                startRef = ref_;
                break;
            }
        }

        if (startRef == 0)
        {
            _logger.Error("Self-test FAILED: no walkable polygons found");
            return;
        }

        _logger.Information("Start poly found near ({X:F1},{Y:F1},{Z:F1})", startPt!.Value.X, startPt.Value.Y, startPt.Value.Z);

        var target = new RcVec3f(startPt.Value.X + 50, startPt.Value.Y, startPt.Value.Z + 50);
        if (query.FindNearestPoly(target, ext, filter, out var endRef, out _, out _).Failed() || endRef == 0)
        {
            _logger.Information("Self-test PASSED (partial): navmesh loaded and queryable, but no target polygon found");
            return;
        }

        var path = new long[256];
        if (query.FindPath(startRef, endRef, startPt.Value, target, filter, path, out int pathCount, 256).Failed())
        {
            _logger.Error("Self-test FAILED: FindPath failed");
            return;
        }

        var straight = new DtStraightPath[256];
        if (query.FindStraightPath(startPt.Value, target, path, pathCount, straight, out int straightCount, 256, 0).Failed())
        {
            _logger.Error("Self-test FAILED: FindStraightPath failed");
            return;
        }

        _logger.Information("Self-test PASSED: path found with {Count} segments, {PathCount} polys", straightCount, pathCount);
    }

    /// <summary>
    ///     Writes the navmesh as an OBJ. Prefers Recast's detail mesh, which follows the source
    ///     surface, so the result looks like what Recast's editor draws; falls back to fan-triangulating
    ///     the coarse polygons for tiles that have no detail triangles.
    /// </summary>
    private static void ExportObj(DtNavMesh navMesh, string objPath, bool yUp)
    {
        using var sb = new StreamWriter(objPath);
        sb.WriteLine(yUp ? "# Navmesh OBJ export (Recast space, Y-up)" : "# Navmesh OBJ export (world space, Z-up)");
        int vertexOffset = 0;
        int detailTriangles = 0;
        int polyTriangles = 0;
        for (int tileIndex = 0; tileIndex < navMesh.GetMaxTiles(); tileIndex++)
        {
            var data = navMesh.GetTile(tileIndex)?.data;
            if (data?.header == null)
            {
                continue;
            }

            var verts = data.verts;
            for (int i = 0; i < data.header.vertCount; i++)
            {
                if (yUp)
                {
                    sb.WriteLine($"v {verts[i * 3]:F3} {verts[(i * 3) + 1]:F3} {verts[(i * 3) + 2]:F3}");
                }
                else
                {
                    // Recast Y-up → World Z-up: (x, y, z) → (x, z, y)
                    float x = verts[i * 3];
                    float worldZ = verts[(i * 3) + 1];
                    float worldY = verts[(i * 3) + 2];
                    sb.WriteLine($"v {x:F3} {worldY:F3} {worldZ:F3}");
                }
            }

            // Detail vertices are stored after the polygon vertices, and are absolute positions.
            var detailVertBase = vertexOffset + data.header.vertCount;
            for (int i = 0; i < data.header.detailVertCount; i++)
            {
                var dv = data.detailVerts;
                if (yUp)
                {
                    sb.WriteLine($"v {dv[i * 3]:F3} {dv[(i * 3) + 1]:F3} {dv[(i * 3) + 2]:F3}");
                }
                else
                {
                    float x = dv[i * 3];
                    float worldZ = dv[(i * 3) + 1];
                    float worldY = dv[(i * 3) + 2];
                    sb.WriteLine($"v {x:F3} {worldY:F3} {worldZ:F3}");
                }
            }

            for (int p = 0; p < data.header.polyCount; p++)
            {
                var poly = data.polys[p];
                var hasDetail = data.detailMeshes != null && p < data.detailMeshes.Length && data.detailMeshes[p].triCount > 0;
                if (hasDetail)
                {
                    var detail = data.detailMeshes[p];
                    for (int j = 0; j < detail.triCount; j++)
                    {
                        int t = (detail.triBase + j) * 4;

                        // Detail triangle corners below the polygon vertex count refer to the polygon's
                        // own vertices; the rest index the tile's extra detail vertices.
                        var indices = new int[3];
                        for (int c = 0; c < 3; c++)
                        {
                            int corner = data.detailTris[t + c];
                            indices[c] = corner < poly.vertCount
                                ? vertexOffset + poly.verts[corner]
                                : detailVertBase + detail.vertBase + (corner - poly.vertCount);
                        }

                        // OBJ vertex indices are 1-based
                        sb.WriteLine($"f {indices[0] + 1} {indices[1] + 1} {indices[2] + 1}");
                        detailTriangles++;
                    }

                    continue;
                }

                for (int j = 2; j < poly.vertCount; j++)
                {
                    sb.WriteLine($"f {poly.verts[0] + vertexOffset + 1} {poly.verts[j - 1] + vertexOffset + 1} {poly.verts[j] + vertexOffset + 1}");
                    polyTriangles++;
                }
            }

            vertexOffset += data.header.vertCount + data.header.detailVertCount;
        }

        _logger.Information("OBJ export: {Path} ({Detail} detail tris, {Polys} polygon tris)", objPath, detailTriangles, polyTriangles);
    }

    private static Dictionary<int, NavWindingCounts> MergeWindingAudits(IEnumerable<Dictionary<int, NavWindingCounts>> chunkAudits)
    {
        var merged = new Dictionary<int, NavWindingCounts>();
        foreach (var chunkAudit in chunkAudits)
        {
            foreach (var (typeId, counts) in chunkAudit)
            {
                merged.TryGetValue(typeId, out var total);
                total.Total += counts.Total;
                total.FacingUp += counts.FacingUp;
                total.FacingDown += counts.FacingDown;
                total.Steep += counts.Steep;
                merged[typeId] = total;
            }
        }

        return merged;
    }

    private static void LogWindingAudit(Dictionary<int, NavWindingCounts> audit, float slopeThreshold)
    {
        long walkable = audit.Values.Sum(counts => (long)counts.FacingDown);
        long upFacing = audit.Values.Sum(counts => (long)counts.FacingUp);
        if (walkable == 0)
        {
            _logger.Error(
                "ZERO walkable triangles — the input winding convention does not match the bake's. No navmesh will be produced.");
        }

        if (upFacing > walkable)
        {
            _logger.Warning(
                "More surfaces were rejected for facing up ({Up}) than accepted ({Accepted}) — the bake is generating navmesh on undersides rather than tops.",
                upFacing,
                walkable);
        }

        _logger.Information("Winding audit by shape type (walkable slope limit {Slope:F0} degrees):", slopeThreshold);
        foreach (var (typeId, counts) in audit.OrderByDescending(kv => kv.Value.FacingUp))
        {
            _logger.Information(
                "  {Shape,-12} total {Total,9}  facing-up {Up,9} (LOST)  facing-down {Down,9} (baked)  steep {Steep,9}",
                ShapeTypeName(typeId),
                counts.Total,
                counts.FacingUp,
                counts.FacingDown,
                counts.Steep);
        }
    }

    private static string ShapeTypeName(int typeId)
    {
        if (typeId == NavTriangleCache.BlockerShapeType)
        {
            return "Blocker";
        }

        if (typeId == Mesh.Id)
        {
            return "Mesh";
        }

        if (typeId == Triangle.Id)
        {
            return "Triangle";
        }

        if (typeId == Box.Id)
        {
            return "Box";
        }

        if (typeId == Sphere.Id)
        {
            return "Sphere";
        }

        if (typeId == Cylinder.Id)
        {
            return "Cylinder";
        }

        if (typeId == Capsule.Id)
        {
            return "Capsule";
        }

        if (typeId == ConvexHull.Id)
        {
            return "ConvexHull";
        }

        if (typeId == Compound.Id)
        {
            return "Compound";
        }

        if (typeId == BigCompound.Id)
        {
            return "BigCompound";
        }

        return $"type#{typeId}";
    }

    private static int NextPow2(int value)
    {
        int p = 1;
        while (p < value)
        {
            p <<= 1;
        }

        return p;
    }

    private sealed class InputObjWriter : IDisposable
    {
        private readonly StreamWriter _writer;
        private readonly Vector3 _origin;
        private readonly bool _yUp;
        private int _index = 1;

        public InputObjWriter(string objPath, Vector3 origin, bool yUp)
        {
            _writer = new StreamWriter(objPath);
            _origin = origin;
            _yUp = yUp;
            _writer.WriteLine(yUp ? "# Input geometry OBJ (Recast space, Y-up)" : "# Input geometry OBJ (world space, Z-up)");
        }

        public void Add(List<NavTriangle> triangles)
        {
            foreach (var tri in triangles)
            {
                WriteVertex(tri.A + _origin);
                WriteVertex(tri.B + _origin);
                WriteVertex(tri.C + _origin);
                _writer.WriteLine($"f {_index} {_index + 1} {_index + 2}");
                _index += 3;
            }
        }

        public void Dispose()
        {
            _writer.Dispose();
        }

        private void WriteVertex(Vector3 v)
        {
            _writer.WriteLine(_yUp ? $"v {v.X:F3} {v.Z:F3} {v.Y:F3}" : $"v {v.X:F3} {v.Y:F3} {v.Z:F3}");
        }
    }
}

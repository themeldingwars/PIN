using BepuPhysics;
using BepuUtilities;
using BepuUtilities.Memory;
using FauFau.Formats;
using Serilog;
using Shared.Collision.Cache;
using Shared.Collision.Tagfile;

namespace Shared.Collision.ZoneLoading;

public static class ChunkProcessor
{
    private const uint _collisionLod = 3;

    private static readonly ILogger _logger = Log.ForContext(typeof(ChunkProcessor));

    public static StaticDescription[] ProcessChunk(
        string chunkPath,
        string cachePath,
        Simulation simulation,
        BufferPool pool,
        ThreadDispatcher? dispatcher,
        bool forceReload = false)
    {
        var chunkName = Path.GetFileNameWithoutExtension(chunkPath);
        var cacheFile = ChunkCache.GetCachePath(cachePath, chunkName);

        if (!forceReload && ChunkCache.TryLoad(simulation, pool, dispatcher, cacheFile, out var cached))
        {
            return cached;
        }

        var chunk = new GtChunkV8();
        chunk.Load(chunkPath);

        var collisionMeshes = FindAllLod3CollisionMeshes(chunk, chunkName);

        if (collisionMeshes.Length == 0)
        {
            _logger.Warning("Chunk {Name} has no LOD3 collision layers, what?", chunkName);
            return [];
        }

        var loader = new TagfileLoader(simulation, pool, dispatcher);
        var share = new MeshShare();

        List<StaticDescription> allStatics = [];

        foreach (var mesh in collisionMeshes)
        {
            var hkxBytes = mesh.HavokData;

            if (hkxBytes.Length == 0)
            {
                continue;
            }

            var vertBlocks = EnwfToBepuConverter.ConvertVertBlocks(mesh.VertBlocks);
            var indiceBlocks = EnwfToBepuConverter.ConvertIndiceBlocks(mesh.IndiceBlocks);
            var statics = loader.ProcessTagfileBytes(hkxBytes, vertBlocks, indiceBlocks);

            if (statics.Length > 0)
            {
                share.Deduplicate(simulation.Shapes, pool, statics);
                allStatics.AddRange(statics);
            }
        }

        if (loader.Failures > 0)
        {
            throw new InvalidDataException($"Chunk {chunkName}: {loader.Failures} collision object(s) failed to load, the chunk is not cached");
        }

        var result = allStatics.ToArray();

        ChunkCache.Save(simulation, pool, result, cacheFile);

        return result;
    }

    public static StaticDescription[] LoadMovementBlockers(string chunkPath, Simulation simulation, BufferPool pool, ThreadDispatcher? dispatcher)
    {
        var chunk = new GtChunkV8();
        chunk.Load(chunkPath);
        var loader = new TagfileLoader(simulation, pool, dispatcher);
        List<StaticDescription> statics = [];
        foreach (var mesh in FindAllLod3CollisionMeshes(chunk, Path.GetFileNameWithoutExtension(chunkPath), WorldLayerIds.MovementBlockerCollision))
        {
            if (mesh.HavokData.Length == 0)
            {
                continue;
            }

            statics.AddRange(loader.ProcessTagfileBytes(mesh.HavokData, EnwfToBepuConverter.ConvertVertBlocks(mesh.VertBlocks), EnwfToBepuConverter.ConvertIndiceBlocks(mesh.IndiceBlocks)));
        }

        return [.. statics];
    }

    private static EnwfLayer[] FindAllLod3CollisionMeshes(GtChunkV8 chunk, string chunkName, uint layerId = WorldLayerIds.StaticGeometryCollision)
    {
        List<EnwfLayer> result = [];

        for (int lod = 0; lod < chunk.Root.LodLayers.Length; lod++)
        {
            if (chunk.Root.LodLayers[lod].LodIdx != _collisionLod)
            {
                continue;
            }

            var layers = chunk.GetLodLayers(lod)
                .Concat(chunk.LodDataMap[lod].DatBlockIds.SelectMany(subChunk => chunk.GetSubChunkLayers(subChunk)));

            foreach (var layer in layers)
            {
                if (layer.Id != layerId)
                {
                    continue;
                }

                // FauFau keeps a layer that doesn't parse as raw data
                if (layer is EnwfLayer enwf)
                {
                    result.Add(enwf);
                }
                else
                {
                    _logger.Warning("Chunk {Name} has a collision layer that can't be read", chunkName);
                }
            }
        }

        return [.. result];
    }
}

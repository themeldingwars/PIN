using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities;
using BepuUtilities.Memory;
using Serilog;
using Shared.Collision.Cache;

namespace Shared.Collision.ZoneLoading;

public sealed class SharedChunkStore
{
    private static readonly ILogger _logger = Log.ForContext<SharedChunkStore>();

    private readonly object _lock = new();
    private readonly BufferPool _pool = new();
    private readonly Simulation _simulation;
    private readonly Dictionary<string, Entry> _chunks = [];

    public SharedChunkStore(Func<BufferPool, Simulation> createSimulation)
    {
        _simulation = createSimulation(_pool);
    }

    public int ChunkCount
    {
        get
        {
            lock (_lock)
            {
                return _chunks.Count;
            }
        }
    }

    public ulong AllocatedBytes
    {
        get
        {
            lock (_lock)
            {
                return _pool.GetTotalAllocatedByteCount();
            }
        }
    }

    public StaticDescription[] Acquire(string chunkPath, string cachePath, Simulation target, ThreadDispatcher dispatcher, bool forceReload, out string key)
    {
        key = ChunkCache.GetCachePath(cachePath, Path.GetFileNameWithoutExtension(chunkPath));

        lock (_lock)
        {
            if (!_chunks.TryGetValue(key, out var entry))
            {
                var before = _pool.GetTotalAllocatedByteCount();
                entry = new Entry(ChunkProcessor.ProcessChunk(chunkPath, cachePath, _simulation, _pool, dispatcher, forceReload));
                _chunks[key] = entry;
                _logger.Debug("Shared chunk {Key}: {Count} statics, {Bytes} bytes", key, entry.Statics.Length, _pool.GetTotalAllocatedByteCount() - before);
            }

            entry.Users++;
            return CopyInto(entry.Statics, target.Shapes);
        }
    }

    public void Release(string key)
    {
        lock (_lock)
        {
            if (!_chunks.TryGetValue(key, out var entry) || --entry.Users > 0)
            {
                return;
            }

            var disposed = new HashSet<TypedIndex>();
            foreach (var stat in entry.Statics)
            {
                if (disposed.Add(stat.Shape))
                {
                    _simulation.Shapes.RecursivelyRemoveAndDispose(stat.Shape, _pool);
                }
            }

            _chunks.Remove(key);
        }
    }

    private StaticDescription[] CopyInto(StaticDescription[] statics, Shapes target)
    {
        var copies = new Dictionary<TypedIndex, TypedIndex>();
        var result = new StaticDescription[statics.Length];

        for (int i = 0; i < statics.Length; i++)
        {
            var source = statics[i].Shape;
            if (!copies.TryGetValue(source, out var copy))
            {
                copy = CopyShape(_simulation.Shapes, target, source);
                copies[source] = copy;
            }

            result[i] = new StaticDescription(statics[i].Pose, copy);
        }

        return result;
    }

    private static TypedIndex CopyShape(Shapes source, Shapes target, TypedIndex index)
    {
        return index.Type switch
        {
            Sphere.Id => target.Add(source.GetShape<Sphere>(index.Index)),
            Capsule.Id => target.Add(source.GetShape<Capsule>(index.Index)),
            Box.Id => target.Add(source.GetShape<Box>(index.Index)),
            Cylinder.Id => target.Add(source.GetShape<Cylinder>(index.Index)),
            Mesh.Id => target.Add(source.GetShape<Mesh>(index.Index)),
            ConvexHull.Id => target.Add(source.GetShape<ConvexHull>(index.Index)),
            _ => throw new NotSupportedException($"Shared chunk shape type {index.Type}"),
        };
    }

    private sealed class Entry(StaticDescription[] statics)
    {
        public StaticDescription[] Statics { get; } = statics;

        public int Users { get; set; }
    }
}

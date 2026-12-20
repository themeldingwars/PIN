using System.Numerics;
using System.Runtime.InteropServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.Trees;
using BepuUtilities;
using BepuUtilities.Memory;
using Serilog;
using Shared.Collision.Cache;
using Shared.Collision.Tagfile;

namespace Shared.Collision.ZoneLoading;

public sealed class SharedChunkStore
{
    private static readonly ILogger _logger = Log.ForContext<SharedChunkStore>();

    private readonly object _lock = new();
    private readonly BufferPool _pool = new();
    private readonly Simulation _simulation;
    private readonly Dictionary<string, Entry> _chunks = [];
    private readonly Dictionary<int, List<MeshData>> _meshesByHash = [];
    private readonly Dictionary<TypedIndex, MeshData> _meshOf = [];
    private readonly Dictionary<TypedIndex, int> _meshUsers = [];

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

    public int MeshCount
    {
        get
        {
            lock (_lock)
            {
                return _meshUsers.Count;
            }
        }
    }

    public int SharedMeshes { get; private set; }

    public int ScaledMeshes { get; private set; }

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
                entry = new Entry(Deduplicate(ChunkProcessor.ProcessChunk(chunkPath, cachePath, _simulation, _pool, dispatcher, forceReload)));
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

            foreach (var shape in entry.Statics.Select(stat => stat.Shape).Distinct())
            {
                if (!_meshOf.TryGetValue(shape, out var data))
                {
                    _simulation.Shapes.RecursivelyRemoveAndDispose(shape, _pool);
                    continue;
                }

                if (--_meshUsers[shape] > 0)
                {
                    continue;
                }

                _meshUsers.Remove(shape);
                _meshOf.Remove(shape);
                data.Shapes.Remove(_simulation.Shapes.GetShape<Mesh>(shape.Index).Scale);
                _simulation.Shapes.Remove(shape);
                if (data.Shapes.Count == 0)
                {
                    _meshesByHash[data.Hash].Remove(data);
                    var triangles = data.Triangles;
                    var tree = data.Tree;
                    _pool.Return(ref triangles);
                    tree.Dispose(_pool);
                }
            }

            _chunks.Remove(key);
        }
    }

    private static ReadOnlySpan<byte> Bytes(Buffer<Triangle> triangles)
    {
        return triangles.Length == 0 ? [] : MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref triangles[0], triangles.Length));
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

    private StaticDescription[] Deduplicate(StaticDescription[] statics)
    {
        var replaced = new Dictionary<TypedIndex, TypedIndex>();
        var buffers = new Dictionary<nint, MeshData>();
        for (int i = 0; i < statics.Length; i++)
        {
            var shape = statics[i].Shape;
            if (shape.Type != Mesh.Id)
            {
                continue;
            }

            if (!replaced.TryGetValue(shape, out var existing))
            {
                existing = FindMesh(shape, buffers);
                replaced[shape] = existing;
            }

            statics[i].Shape = existing;
        }

        foreach (var shape in replaced.Values.Distinct())
        {
            _meshUsers[shape] = _meshUsers.GetValueOrDefault(shape) + 1;
        }

        return statics;
    }

    private TypedIndex FindMesh(TypedIndex shape, Dictionary<nint, MeshData> buffers)
    {
        var mesh = _simulation.Shapes.GetShape<Mesh>(shape.Index);
        var address = MeshShare.Address(mesh.Triangles);
        if (!buffers.TryGetValue(address, out var data))
        {
            var hash = default(HashCode);
            hash.AddBytes(Bytes(mesh.Triangles));
            var hashCode = hash.ToHashCode();

            if (!_meshesByHash.TryGetValue(hashCode, out var candidates))
            {
                candidates = [];
                _meshesByHash[hashCode] = candidates;
            }

            data = candidates.FirstOrDefault(candidate => Bytes(candidate.Triangles).SequenceEqual(Bytes(mesh.Triangles)));
            if (data == null)
            {
                data = new MeshData(hashCode, mesh.Triangles, mesh.Tree);
                candidates.Add(data);
                data.Shapes[mesh.Scale] = shape;
                _meshOf[shape] = data;
                buffers[address] = data;
                return shape;
            }

            buffers[address] = data;
            _simulation.Shapes.Remove(shape);
            if (!MeshShare.SameData(mesh.Triangles, data.Triangles))
            {
                mesh.Dispose(_pool);
            }
        }
        else
        {
            _simulation.Shapes.Remove(shape);
        }

        if (data.Shapes.TryGetValue(mesh.Scale, out var existing))
        {
            SharedMeshes++;
            return existing;
        }

        var scaled = new Mesh { Triangles = data.Triangles, Tree = data.Tree, Scale = mesh.Scale };
        existing = _simulation.Shapes.Add(scaled);
        data.Shapes[mesh.Scale] = existing;
        _meshOf[existing] = data;
        ScaledMeshes++;
        return existing;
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

    private sealed class MeshData(int hash, Buffer<Triangle> triangles, Tree tree)
    {
        public Buffer<Triangle> Triangles { get; } = triangles;

        public Tree Tree { get; } = tree;

        public int Hash { get; } = hash;

        public Dictionary<Vector3, TypedIndex> Shapes { get; } = [];
    }

    private sealed class Entry(StaticDescription[] statics)
    {
        public StaticDescription[] Statics { get; } = statics;

        public int Users { get; set; }
    }
}

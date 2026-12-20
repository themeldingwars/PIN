using System.Runtime.InteropServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;

namespace Shared.Collision.Tagfile;

public sealed class MeshShare
{
    private readonly Dictionary<int, List<Mesh>> _meshesByHash = [];

    public static ReadOnlySpan<byte> Bytes(Buffer<Triangle> triangles)
    {
        return triangles.Length == 0 ? [] : MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref triangles[0], triangles.Length));
    }

    public static unsafe bool SameData(Buffer<Triangle> a, Buffer<Triangle> b)
    {
        return a.Memory == b.Memory;
    }

    public static unsafe nint Address(Buffer<Triangle> triangles)
    {
        return (nint)triangles.Memory;
    }

    public void Deduplicate(Shapes shapes, BufferPool pool, IEnumerable<StaticDescription> statics)
    {
        foreach (var stat in statics)
        {
            if (stat.Shape.Type != Mesh.Id)
            {
                continue;
            }

            ref var mesh = ref shapes.GetShape<Mesh>(stat.Shape.Index);
            var hash = Hash(mesh.Triangles);
            if (!_meshesByHash.TryGetValue(hash, out var candidates))
            {
                candidates = [];
                _meshesByHash[hash] = candidates;
            }

            var found = false;
            foreach (var candidate in candidates)
            {
                if (SameData(candidate.Triangles, mesh.Triangles))
                {
                    found = true;
                    break;
                }

                if (Bytes(candidate.Triangles).SequenceEqual(Bytes(mesh.Triangles)))
                {
                    mesh.Dispose(pool);
                    mesh.Triangles = candidate.Triangles;
                    mesh.Tree = candidate.Tree;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                candidates.Add(mesh);
            }
        }
    }

    private static int Hash(Buffer<Triangle> triangles)
    {
        var hash = default(HashCode);
        hash.AddBytes(Bytes(triangles));
        return hash.ToHashCode();
    }
}

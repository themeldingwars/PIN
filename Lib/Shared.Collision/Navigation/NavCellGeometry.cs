using System.Numerics;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Recast;

namespace Shared.Collision.Navigation;

public sealed class NavCellGeometry
{
    private const int _trisPerChunk = 32;

    private const int _parallelThreshold = 1 << 16;

    private static readonly int[] _identity = Enumerable.Range(0, _trisPerChunk * 3).ToArray();

    private readonly CellInstance[] _instances;
    private readonly TriangleRef[] _refs;
    private readonly Node[] _nodes;

    private NavCellGeometry(CellInstance[] instances, TriangleRef[] refs, Node[] nodes)
    {
        _instances = instances;
        _refs = refs;
        _nodes = nodes;
    }

    public int TriangleCount => _refs.Length;

    public static NavCellGeometry? Build(IEnumerable<(string Path, Vector3 Origin)> sources, Vector2 min, Vector2 max, long estimatedTriangles, int maxDegreeOfParallelism)
    {
        var instances = new List<CellInstance>();
        var items = new BoundsItem[Math.Max(1, estimatedTriangles)];
        var refs = new TriangleRef[items.Length];
        int count = 0;
        foreach (var (path, origin) in sources)
        {
            var localMin = new Vector2(min.X - origin.X, min.Y - origin.Y);
            var localMax = new Vector2(max.X - origin.X, max.Y - origin.Y);
            foreach (var instance in NavTriangleCache.ReadInstances(path, localMin, localMax))
            {
                int index = -1;
                for (int i = 0; i < instance.Shape.Triangles.Length; i++)
                {
                    if (!instance.TryGetWorld(i, out var t) || !NavTriangleCache.Overlaps(t, localMin, localMax))
                    {
                        continue;
                    }

                    if (index < 0)
                    {
                        index = instances.Count;
                        instances.Add(new CellInstance(instance, origin));
                    }

                    if (count == items.Length)
                    {
                        Array.Resize(ref items, items.Length + (items.Length / 2) + 1024);
                        Array.Resize(ref refs, items.Length);
                    }

                    items[count] = Bounds(t, origin, count);
                    refs[count] = new TriangleRef(index, i);
                    count++;
                }
            }
        }

        if (count == 0)
        {
            return null;
        }

        Array.Resize(ref items, count);
        var nodeCounts = new Dictionary<int, int>();
        var nodes = new Node[NodeCount(count, nodeCounts)];
        new TreeBuilder(items, nodes, nodeCounts, maxDegreeOfParallelism).Subdivide(0, count, 0);

        var ordered = new TriangleRef[count];
        for (int i = 0; i < count; i++)
        {
            ordered[i] = refs[items[i].Index];
        }

        return new NavCellGeometry([.. instances], ordered, nodes);
    }

    public RcHeightfield BuildSolidHeightfield(RcContext ctx, RcBuilderConfig builderCfg)
    {
        var cfg = builderCfg.cfg;
        if (!cfg.UseTiles)
        {
            throw new InvalidOperationException("The cell geometry only rasterizes tiles");
        }

        var heightfield = new RcHeightfield(builderCfg.width, builderCfg.height, builderCfg.bmin, builderCfg.bmax, cfg.Cs, cfg.Ch, cfg.BorderSize);
        var bmin = new RcVec2f(builderCfg.bmin.X, builderCfg.bmin.Z);
        var bmax = new RcVec2f(builderCfg.bmax.X, builderCfg.bmax.Z);
        var verts = new float[_trisPerChunk * 9];
        int index = 0;
        while (index < _nodes.Length)
        {
            ref readonly var node = ref _nodes[index];
            bool overlap = !(bmin.X > node.Max.X) && !(bmax.X < node.Min.X) && !(bmin.Y > node.Max.Y) && !(bmax.Y < node.Min.Y);
            bool leaf = node.I >= 0;
            if (leaf && overlap)
            {
                Fill(node, verts);
                var areas = RcRecast.MarkWalkableTriangles(ctx, cfg.WalkableSlopeAngle, verts, _identity, node.Count, cfg.WalkableAreaMod);
                RcRasterizations.RasterizeTriangles(ctx, verts, _identity, areas, node.Count, heightfield, cfg.WalkableClimb);
            }

            index = overlap || leaf ? index + 1 : -node.I;
        }

        return heightfield;
    }

    private static BoundsItem Bounds(in NavTriangle t, Vector3 origin, int index)
    {
        var item = default(BoundsItem);
        item.Index = index;
        item.MinX = item.MaxX = t.A.X + origin.X;
        item.MinY = item.MaxY = t.A.Y + origin.Y;
        Extend(ref item, t.B.X + origin.X, t.B.Y + origin.Y);
        Extend(ref item, t.C.X + origin.X, t.C.Y + origin.Y);
        return item;
    }

    private static void Extend(ref BoundsItem item, float x, float y)
    {
        if (x < item.MinX)
        {
            item.MinX = x;
        }

        if (y < item.MinY)
        {
            item.MinY = y;
        }

        if (x > item.MaxX)
        {
            item.MaxX = x;
        }

        if (y > item.MaxY)
        {
            item.MaxY = y;
        }
    }

    private static int NodeCount(int count, Dictionary<int, int> memo)
    {
        if (count <= _trisPerChunk)
        {
            return 1;
        }

        if (!memo.TryGetValue(count, out var nodeCount))
        {
            nodeCount = 1 + NodeCount(count / 2, memo) + NodeCount(count - (count / 2), memo);
            memo[count] = nodeCount;
        }

        return nodeCount;
    }

    private void Fill(in Node node, float[] verts)
    {
        int v = 0;
        for (int i = node.Start; i < node.Start + node.Count; i++)
        {
            var reference = _refs[i];
            ref readonly var instance = ref _instances[reference.Instance];
            instance.Instance.TryGetWorld(reference.Local, out var t);
            var origin = instance.Origin;
            verts[v++] = t.A.X + origin.X;
            verts[v++] = t.A.Z + origin.Z;
            verts[v++] = t.A.Y + origin.Y;
            verts[v++] = t.B.X + origin.X;
            verts[v++] = t.B.Z + origin.Z;
            verts[v++] = t.B.Y + origin.Y;
            verts[v++] = t.C.X + origin.X;
            verts[v++] = t.C.Z + origin.Z;
            verts[v++] = t.C.Y + origin.Y;
        }
    }

    private readonly record struct CellInstance(NavInstance Instance, Vector3 Origin);

    private readonly record struct TriangleRef(int Instance, int Local);

    private struct BoundsItem
    {
        public float MinX;
        public float MinY;
        public float MaxX;
        public float MaxY;
        public int Index;
    }

    private struct Node
    {
        public RcVec2f Min;
        public RcVec2f Max;
        public int I;
        public int Start;
        public int Count;
    }

    private sealed class XComparer : IComparer<BoundsItem>
    {
        public static readonly XComparer Shared = new();

        public int Compare(BoundsItem a, BoundsItem b)
        {
            return a.MinX.CompareTo(b.MinX);
        }
    }

    private sealed class YComparer : IComparer<BoundsItem>
    {
        public static readonly YComparer Shared = new();

        public int Compare(BoundsItem a, BoundsItem b)
        {
            return a.MinY.CompareTo(b.MinY);
        }
    }

    private sealed class TreeBuilder(BoundsItem[] items, Node[] nodes, Dictionary<int, int> nodeCounts, int maxDegreeOfParallelism)
    {
        private readonly int _parallelDepth = (int)Math.Floor(Math.Log2(Math.Max(1, maxDegreeOfParallelism)));

        public void Subdivide(int imin, int imax, int nodeIndex, int depth = 0)
        {
            int inum = imax - imin;
            ref var node = ref nodes[nodeIndex];
            CalcExtends(imin, imax, ref node);

            if (inum <= _trisPerChunk)
            {
                node.I = nodeIndex + 1;
                node.Start = imin;
                node.Count = inum;
                return;
            }

            if (node.Max.Y - node.Min.Y > node.Max.X - node.Min.X)
            {
                Array.Sort(items, imin, inum, YComparer.Shared);
            }
            else
            {
                Array.Sort(items, imin, inum, XComparer.Shared);
            }

            int isplit = imin + (inum / 2);
            int rightIndex = nodeIndex + 1 + CountNodes(isplit - imin);
            if (depth < _parallelDepth && inum >= _parallelThreshold)
            {
                Parallel.Invoke(
                    () => Subdivide(imin, isplit, nodeIndex + 1, depth + 1),
                    () => Subdivide(isplit, imax, rightIndex, depth + 1));
            }
            else
            {
                Subdivide(imin, isplit, nodeIndex + 1, depth + 1);
                Subdivide(isplit, imax, rightIndex, depth + 1);
            }

            nodes[nodeIndex].I = -(nodeIndex + CountNodes(inum));
        }

        private int CountNodes(int count)
        {
            if (count <= _trisPerChunk)
            {
                return 1;
            }

            return nodeCounts[count];
        }

        private void CalcExtends(int imin, int imax, ref Node node)
        {
            ref var first = ref items[imin];
            float minX = first.MinX;
            float minY = first.MinY;
            float maxX = first.MaxX;
            float maxY = first.MaxY;
            for (int i = imin + 1; i < imax; ++i)
            {
                ref var it = ref items[i];
                if (it.MinX < minX)
                {
                    minX = it.MinX;
                }

                if (it.MinY < minY)
                {
                    minY = it.MinY;
                }

                if (it.MaxX > maxX)
                {
                    maxX = it.MaxX;
                }

                if (it.MaxY > maxY)
                {
                    maxY = it.MaxY;
                }
            }

            node.Min = new RcVec2f(minX, minY);
            node.Max = new RcVec2f(maxX, maxY);
        }
    }
}

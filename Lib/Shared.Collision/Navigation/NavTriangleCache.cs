using System.Numerics;
using System.Runtime.InteropServices;
using BepuPhysics;

namespace Shared.Collision.Navigation;

public static class NavTriangleCache
{
    public const int FormatVersion = 5;
    public const int BlockerShapeType = -1;
    public const float ChunkSize = 512f;
    public const int BytesPerTriangle = 36;

    internal const int HeaderSize = 68 + (MaxAuditEntries * 20) + 12;
    internal const int InstanceBytes = 4 + 4 + 1 + 12 + 12 + 16 + 24;
    internal const int ShapeHeaderBytes = 5;
    internal const int MaxAuditEntries = 16;
    internal static readonly byte[] Magic = "PNTR"u8.ToArray();

    public static string GetCachePath(string cacheDir, string chunkName)
    {
        var dir = Path.Combine(cacheDir, "navmesh", "triangles");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{chunkName}.navtris");
    }

    public static NavTriangleHeader? ReadHeader(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, HeaderSize);
            using var reader = new BinaryReader(fs);
            return ReadHeader(reader, fs.Length);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static int Read(string path, Vector3 origin, Vector2 min, Vector2 max, ref float[] vertices, int vertexFloats)
    {
        var localMin = new Vector2(min.X - origin.X, min.Y - origin.Y);
        var localMax = new Vector2(max.X - origin.X, max.Y - origin.Y);
        var instances = ReadInstances(path, localMin, localMax);
        foreach (var instance in instances)
        {
            for (int i = 0; i < instance.Shape.Triangles.Length; i++)
            {
                if (!instance.TryGetWorld(i, out var t) || !Overlaps(t, localMin, localMax))
                {
                    continue;
                }

                EnsureCapacity(ref vertices, vertexFloats + 9);
                vertices[vertexFloats++] = t.A.X + origin.X;
                vertices[vertexFloats++] = t.A.Z + origin.Z;
                vertices[vertexFloats++] = t.A.Y + origin.Y;
                vertices[vertexFloats++] = t.B.X + origin.X;
                vertices[vertexFloats++] = t.B.Z + origin.Z;
                vertices[vertexFloats++] = t.B.Y + origin.Y;
                vertices[vertexFloats++] = t.C.X + origin.X;
                vertices[vertexFloats++] = t.C.Z + origin.Z;
                vertices[vertexFloats++] = t.C.Y + origin.Y;
            }
        }

        return vertexFloats;
    }

    public static bool Overlaps(in NavTriangle t, Vector2 localMin, Vector2 localMax)
    {
        var triMinX = MathF.Min(t.A.X, MathF.Min(t.B.X, t.C.X));
        var triMaxX = MathF.Max(t.A.X, MathF.Max(t.B.X, t.C.X));
        var triMinY = MathF.Min(t.A.Y, MathF.Min(t.B.Y, t.C.Y));
        var triMaxY = MathF.Max(t.A.Y, MathF.Max(t.B.Y, t.C.Y));
        return !(triMaxX < localMin.X || triMinX > localMax.X || triMaxY < localMin.Y || triMinY > localMax.Y);
    }

    public static List<NavInstance> ReadInstances(string path, Vector2 localMin, Vector2 localMax)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using var reader = new BinaryReader(fs);
        var header = ReadHeader(reader, fs.Length) ?? throw new InvalidDataException($"Invalid triangle cache {path}");

        fs.Position = HeaderSize + header.ShapeBytes;
        var records = new List<(int Shape, int Type, bool Blocker, Vector3 Scale, RigidPose Pose)>();
        var wanted = new SortedSet<int>();
        for (int i = 0; i < header.InstanceCount; i++)
        {
            var shape = reader.ReadInt32();
            var type = reader.ReadInt32();
            var blocker = reader.ReadByte() != 0;
            var scale = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var orientation = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var boundsMin = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var boundsMax = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            if (boundsMax.X < localMin.X || boundsMin.X > localMax.X || boundsMax.Y < localMin.Y || boundsMin.Y > localMax.Y)
            {
                continue;
            }

            records.Add((shape, type, blocker, scale, new RigidPose(position, orientation)));
            wanted.Add(shape);
        }

        var shapes = new Dictionary<int, NavShape>();
        fs.Position = HeaderSize;
        for (int i = 0; i < header.ShapeCount && wanted.Count > 0; i++)
        {
            var count = reader.ReadInt32();
            var flags = reader.ReadByte();
            if (!wanted.Remove(i))
            {
                fs.Position += count * BytesPerTriangle;
                continue;
            }

            var bytes = reader.ReadBytes(count * BytesPerTriangle);
            var triangles = MemoryMarshal.Cast<byte, NavLocalTriangle>(bytes).ToArray();
            shapes[i] = new NavShape(triangles, (flags & 1) != 0, (flags & 2) != 0);
        }

        var instances = new List<NavInstance>(records.Count);
        foreach (var record in records)
        {
            instances.Add(new NavInstance(shapes[record.Shape], record.Scale, record.Pose, record.Type, record.Blocker));
        }

        return instances;
    }

    private static void EnsureCapacity(ref float[] vertices, int needed)
    {
        if (vertices.Length >= needed)
        {
            return;
        }

        Array.Resize(ref vertices, Math.Max(needed, vertices.Length + (vertices.Length / 2) + 9216));
    }

    private static NavTriangleHeader? ReadHeader(BinaryReader reader, long fileLength)
    {
        if (fileLength < HeaderSize)
        {
            return null;
        }

        var magic = reader.ReadBytes(4);
        if (!magic.AsSpan().SequenceEqual(Magic) || reader.ReadInt32() != FormatVersion)
        {
            return null;
        }

        var radialSegments = reader.ReadInt32();
        var movementBlockers = reader.ReadInt32() != 0;
        var sourceLength = reader.ReadInt64();
        var sourceTicks = reader.ReadInt64();
        var triangleCount = reader.ReadInt32();
        var overhangCount = reader.ReadInt32();
        var min = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        var max = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        var auditCount = reader.ReadInt32();
        var audit = new Dictionary<int, NavWindingCounts>();
        for (int i = 0; i < MaxAuditEntries; i++)
        {
            var typeId = reader.ReadInt32();
            var counts = new NavWindingCounts
            {
                Total = reader.ReadInt32(),
                FacingUp = reader.ReadInt32(),
                FacingDown = reader.ReadInt32(),
                Steep = reader.ReadInt32(),
            };
            if (i < auditCount)
            {
                audit[typeId] = counts;
            }
        }

        var shapeCount = reader.ReadInt32();
        var instanceCount = reader.ReadInt32();
        var localTriangleCount = reader.ReadInt32();
        var shapeBytes = ((long)shapeCount * ShapeHeaderBytes) + ((long)localTriangleCount * BytesPerTriangle);
        if (triangleCount < 0 || shapeCount < 0 || instanceCount < 0 || localTriangleCount < 0 || fileLength != HeaderSize + shapeBytes + ((long)instanceCount * InstanceBytes))
        {
            return null;
        }

        return new NavTriangleHeader
        {
            RadialSegments = radialSegments,
            MovementBlockers = movementBlockers,
            SourceLength = sourceLength,
            SourceTicks = sourceTicks,
            TriangleCount = triangleCount,
            OverhangCount = overhangCount,
            Min = min,
            Max = max,
            Audit = audit,
            ShapeCount = shapeCount,
            InstanceCount = instanceCount,
            ShapeBytes = shapeBytes,
        };
    }
}

public sealed class NavTriangleWriter : IDisposable
{
    private const float _halfChunk = NavTriangleCache.ChunkSize / 2f;

    private readonly string _path;
    private readonly int _radialSegments;
    private readonly bool _movementBlockers;
    private readonly long _sourceLength;
    private readonly long _sourceTicks;
    private readonly Dictionary<int, NavWindingCounts> _audit = [];
    private readonly Dictionary<NavShape, int> _shapeIndex = new(ReferenceEqualityComparer.Instance);
    private readonly List<NavShape> _shapes = [];
    private readonly List<(int Shape, NavInstance Instance, Vector3 Min, Vector3 Max)> _instances = [];
    private int _triangleCount;
    private int _overhangCount;
    private Vector3 _min = new(float.MaxValue);
    private Vector3 _max = new(float.MinValue);

    public NavTriangleWriter(string path, int radialSegments, bool movementBlockers, long sourceLength, long sourceTicks)
    {
        _path = path;
        _radialSegments = radialSegments;
        _movementBlockers = movementBlockers;
        _sourceLength = sourceLength;
        _sourceTicks = sourceTicks;
    }

    public void Add(NavInstance instance, List<NavTriangle>? world = null)
    {
        var auditType = instance.Blocker ? NavTriangleCache.BlockerShapeType : instance.ShapeType;
        _audit.TryGetValue(auditType, out var counts);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        int emitted = 0;
        for (int i = 0; i < instance.Shape.Triangles.Length; i++)
        {
            if (!instance.TryGetWorld(i, out var tri))
            {
                continue;
            }

            world?.Add(tri);
            emitted++;
            _triangleCount++;
            min = Vector3.Min(min, tri.Min);
            max = Vector3.Max(max, tri.Max);
            if (tri.Min.X < -_halfChunk || tri.Min.Y < -_halfChunk || tri.Max.X > _halfChunk || tri.Max.Y > _halfChunk)
            {
                _overhangCount++;
            }

            var normal = Vector3.Cross(tri.B - tri.A, tri.C - tri.A);
            var length = normal.Length();
            if (length < 1e-9f)
            {
                continue;
            }

            counts.Total++;
            var upness = normal.Z / length;
            if (MathF.Abs(upness) <= 0.7071f)
            {
                counts.Steep++;
            }
            else if (upness > 0f)
            {
                counts.FacingUp++;
            }
            else
            {
                counts.FacingDown++;
            }
        }

        _audit[auditType] = counts;
        if (emitted == 0)
        {
            return;
        }

        _min = Vector3.Min(_min, min);
        _max = Vector3.Max(_max, max);
        if (!_shapeIndex.TryGetValue(instance.Shape, out var shape))
        {
            shape = _shapes.Count;
            _shapeIndex[instance.Shape] = shape;
            _shapes.Add(instance.Shape);
        }

        _instances.Add((shape, instance, min, max));
    }

    public NavTriangleHeader Finish()
    {
        if (_audit.Count > NavTriangleCache.MaxAuditEntries)
        {
            throw new InvalidOperationException($"More than {NavTriangleCache.MaxAuditEntries} shape types in a chunk");
        }

        if (_triangleCount == 0)
        {
            _min = Vector3.Zero;
            _max = Vector3.Zero;
        }

        var localTriangles = _shapes.Sum(shape => shape.Triangles.Length);
        var tempPath = _path + ".tmp";
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(NavTriangleCache.Magic);
            writer.Write(NavTriangleCache.FormatVersion);
            writer.Write(_radialSegments);
            writer.Write(_movementBlockers ? 1 : 0);
            writer.Write(_sourceLength);
            writer.Write(_sourceTicks);
            writer.Write(_triangleCount);
            writer.Write(_overhangCount);
            writer.Write(_min.X);
            writer.Write(_min.Y);
            writer.Write(_min.Z);
            writer.Write(_max.X);
            writer.Write(_max.Y);
            writer.Write(_max.Z);
            writer.Write(_audit.Count);
            int written = 0;
            foreach (var (typeId, counts) in _audit)
            {
                writer.Write(typeId);
                writer.Write(counts.Total);
                writer.Write(counts.FacingUp);
                writer.Write(counts.FacingDown);
                writer.Write(counts.Steep);
                written++;
            }

            for (; written < NavTriangleCache.MaxAuditEntries; written++)
            {
                writer.Write(new byte[20]);
            }

            writer.Write(_shapes.Count);
            writer.Write(_instances.Count);
            writer.Write(localTriangles);

            foreach (var shape in _shapes)
            {
                writer.Write(shape.Triangles.Length);
                writer.Write((byte)((shape.Flip ? 1 : 0) | (shape.Scaled ? 2 : 0)));
                writer.Write(MemoryMarshal.AsBytes(shape.Triangles.AsSpan()));
            }

            foreach (var (shape, instance, min, max) in _instances)
            {
                writer.Write(shape);
                writer.Write(instance.ShapeType);
                writer.Write((byte)(instance.Blocker ? 1 : 0));
                writer.Write(instance.Scale.X);
                writer.Write(instance.Scale.Y);
                writer.Write(instance.Scale.Z);
                writer.Write(instance.Pose.Position.X);
                writer.Write(instance.Pose.Position.Y);
                writer.Write(instance.Pose.Position.Z);
                writer.Write(instance.Pose.Orientation.X);
                writer.Write(instance.Pose.Orientation.Y);
                writer.Write(instance.Pose.Orientation.Z);
                writer.Write(instance.Pose.Orientation.W);
                writer.Write(min.X);
                writer.Write(min.Y);
                writer.Write(min.Z);
                writer.Write(max.X);
                writer.Write(max.Y);
                writer.Write(max.Z);
            }
        }

        File.Move(tempPath, _path, true);

        return new NavTriangleHeader
        {
            RadialSegments = _radialSegments,
            MovementBlockers = _movementBlockers,
            SourceLength = _sourceLength,
            SourceTicks = _sourceTicks,
            TriangleCount = _triangleCount,
            OverhangCount = _overhangCount,
            Min = _min,
            Max = _max,
            Audit = _audit,
            ShapeCount = _shapes.Count,
            InstanceCount = _instances.Count,
            ShapeBytes = ((long)_shapes.Count * NavTriangleCache.ShapeHeaderBytes) + ((long)localTriangles * NavTriangleCache.BytesPerTriangle),
        };
    }

    public void Dispose()
    {
    }
}

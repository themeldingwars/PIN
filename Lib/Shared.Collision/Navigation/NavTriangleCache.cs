using System.Numerics;
using System.Runtime.InteropServices;

namespace Shared.Collision.Navigation;

public static class NavTriangleCache
{
    public const int FormatVersion = 4;
    public const int BlockerShapeType = -1;
    public const float ChunkSize = 512f;
    public const int BytesPerTriangle = 36;

    internal const int HeaderSize = 68 + (MaxAuditEntries * 20);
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
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        using var reader = new BinaryReader(fs);
        var header = ReadHeader(reader, fs.Length) ?? throw new InvalidDataException($"Invalid triangle cache {path}");

        var localMinX = min.X - origin.X;
        var localMinY = min.Y - origin.Y;
        var localMaxX = max.X - origin.X;
        var localMaxY = max.Y - origin.Y;
        if (header.Min.X >= localMinX && header.Min.Y >= localMinY && header.Max.X <= localMaxX && header.Max.Y <= localMaxY)
        {
            EnsureCapacity(ref vertices, vertexFloats + (header.TriangleCount * 9));
        }

        var buffer = new byte[BytesPerTriangle * 4096];
        int remaining = header.TriangleCount;
        while (remaining > 0)
        {
            int count = Math.Min(remaining, 4096);
            fs.ReadExactly(buffer, 0, count * BytesPerTriangle);
            var floats = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, count * BytesPerTriangle));
            for (int i = 0; i < count; i++)
            {
                var t = floats.Slice(i * 9, 9);
                var triMinX = MathF.Min(t[0], MathF.Min(t[3], t[6]));
                var triMaxX = MathF.Max(t[0], MathF.Max(t[3], t[6]));
                var triMinY = MathF.Min(t[1], MathF.Min(t[4], t[7]));
                var triMaxY = MathF.Max(t[1], MathF.Max(t[4], t[7]));
                if (triMaxX < localMinX || triMinX > localMaxX || triMaxY < localMinY || triMinY > localMaxY)
                {
                    continue;
                }

                EnsureCapacity(ref vertices, vertexFloats + 9);
                for (int c = 0; c < 9; c += 3)
                {
                    vertices[vertexFloats++] = t[c] + origin.X;
                    vertices[vertexFloats++] = t[c + 2] + origin.Z;
                    vertices[vertexFloats++] = t[c + 1] + origin.Y;
                }
            }

            remaining -= count;
        }

        return vertexFloats;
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

        if (triangleCount < 0 || fileLength != HeaderSize + ((long)triangleCount * BytesPerTriangle))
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
        };
    }
}

public sealed class NavTriangleWriter : IDisposable
{
    private const float _halfChunk = NavTriangleCache.ChunkSize / 2f;

    private readonly string _path;
    private readonly string _tempPath;
    private readonly FileStream _stream;
    private readonly int _radialSegments;
    private readonly bool _movementBlockers;
    private readonly long _sourceLength;
    private readonly long _sourceTicks;
    private readonly byte[] _buffer = new byte[NavTriangleCache.BytesPerTriangle * 4096];
    private readonly Dictionary<int, NavWindingCounts> _audit = [];
    private int _buffered;
    private int _triangleCount;
    private int _overhangCount;
    private Vector3 _min = new(float.MaxValue);
    private Vector3 _max = new(float.MinValue);
    private bool _finished;

    public NavTriangleWriter(string path, int radialSegments, bool movementBlockers, long sourceLength, long sourceTicks)
    {
        _path = path;
        _tempPath = path + ".tmp";
        _radialSegments = radialSegments;
        _movementBlockers = movementBlockers;
        _sourceLength = sourceLength;
        _sourceTicks = sourceTicks;
        _stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        _stream.Write(new byte[NavTriangleCache.HeaderSize]);
    }

    public void Add(int shapeTypeId, List<NavTriangle> triangles)
    {
        _audit.TryGetValue(shapeTypeId, out var counts);
        foreach (var tri in triangles)
        {
            if (_buffered == _buffer.Length)
            {
                Flush();
            }

            var floats = MemoryMarshal.Cast<byte, float>(_buffer.AsSpan(_buffered, NavTriangleCache.BytesPerTriangle));
            floats[0] = tri.A.X;
            floats[1] = tri.A.Y;
            floats[2] = tri.A.Z;
            floats[3] = tri.B.X;
            floats[4] = tri.B.Y;
            floats[5] = tri.B.Z;
            floats[6] = tri.C.X;
            floats[7] = tri.C.Y;
            floats[8] = tri.C.Z;
            _buffered += NavTriangleCache.BytesPerTriangle;
            _triangleCount++;

            _min = Vector3.Min(_min, tri.Min);
            _max = Vector3.Max(_max, tri.Max);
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

        _audit[shapeTypeId] = counts;
    }

    public NavTriangleHeader Finish()
    {
        if (_audit.Count > NavTriangleCache.MaxAuditEntries)
        {
            throw new InvalidOperationException($"More than {NavTriangleCache.MaxAuditEntries} shape types in a chunk");
        }

        Flush();
        if (_triangleCount == 0)
        {
            _min = Vector3.Zero;
            _max = Vector3.Zero;
        }

        _stream.Position = 0;
        using (var writer = new BinaryWriter(_stream, System.Text.Encoding.UTF8, true))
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
            foreach (var (typeId, counts) in _audit)
            {
                writer.Write(typeId);
                writer.Write(counts.Total);
                writer.Write(counts.FacingUp);
                writer.Write(counts.FacingDown);
                writer.Write(counts.Steep);
            }
        }

        _stream.Dispose();
        File.Move(_tempPath, _path, true);
        _finished = true;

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
        };
    }

    public void Dispose()
    {
        if (_finished)
        {
            return;
        }

        _stream.Dispose();
        File.Delete(_tempPath);
    }

    private void Flush()
    {
        _stream.Write(_buffer, 0, _buffered);
        _buffered = 0;
    }
}

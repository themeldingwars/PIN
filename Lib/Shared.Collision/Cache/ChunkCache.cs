using System.Diagnostics;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities;
using BepuUtilities.Memory;
using Serilog;
using Shared.Collision.Tagfile;
using Shared.Collision.Utilities;

namespace Shared.Collision.Cache;

public static class ChunkCache
{
    public const int FormatVersion = 4;

    private static readonly byte[] _magic = "PCCK"u8.ToArray();
    private static readonly ILogger _logger = Log.ForContext(typeof(ChunkCache));

    public static string GetCachePath(string cacheDir, string chunkName)
    {
        var dir = Path.Combine(cacheDir, "chunks");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{chunkName}.chunkcache");
    }

    public static bool IsCurrent(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16);
            using var reader = new BinaryReader(fs);
            var magic = reader.ReadBytes(4);
            return magic.AsSpan().SequenceEqual(_magic) && reader.ReadInt32() == FormatVersion && reader.ReadInt32() == Vector<float>.Count;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static void Save(Simulation simulation, BufferPool pool, StaticDescription[] statics, string path)
    {
        var stopwatch = Stopwatch.StartNew();

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        using var writer = new BinaryWriter(fs);

        writer.Write(_magic);
        writer.Write(FormatVersion);

        // Convex hulls are stored as SIMD bundles, so the cache only fits machines with the same vector width
        writer.Write(Vector<float>.Count);
        writer.Write(statics.Length);

        var meshes = new Dictionary<nint, int>();
        for (int i = 0; i < statics.Length; i++)
        {
            var stat = statics[i];

            writer.Write(stat.Shape.Type);

            writer.Write(stat.Pose.Position.X);
            writer.Write(stat.Pose.Position.Y);
            writer.Write(stat.Pose.Position.Z);
            writer.Write(stat.Pose.Orientation.X);
            writer.Write(stat.Pose.Orientation.Y);
            writer.Write(stat.Pose.Orientation.Z);
            writer.Write(stat.Pose.Orientation.W);

            if (stat.Shape.Type == Mesh.Id)
            {
                ref var mesh = ref simulation.Shapes.GetShape<Mesh>(stat.Shape.Index);
                if (meshes.TryGetValue(MeshShare.Address(mesh.Triangles), out var earlier))
                {
                    writer.Write(earlier);
                    writer.Write(mesh.Scale.X);
                    writer.Write(mesh.Scale.Y);
                    writer.Write(mesh.Scale.Z);
                    continue;
                }

                meshes[MeshShare.Address(mesh.Triangles)] = meshes.Count;
                writer.Write(-1);
            }

            ShapeSerializer.WriteShape(simulation, pool, writer, stat.Shape);
        }

        stopwatch.Stop();
        _logger.Information("ChunkCache: Saved {StaticCount} statics to {Path} in {Elapsed}ms", statics.Length, path, stopwatch.ElapsedMilliseconds);
    }

    public static bool TryLoad(Simulation simulation, BufferPool pool, ThreadDispatcher? dispatcher, string path, out StaticDescription[] statics)
    {
        statics = [];

        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var stopwatch = Stopwatch.StartNew();

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var reader = new BinaryReader(fs);

            var magic = reader.ReadBytes(4);
            if (magic.Length < 4 || magic[0] != _magic[0] || magic[1] != _magic[1] || magic[2] != _magic[2] || magic[3] != _magic[3])
            {
                _logger.Error("ChunkCache: Invalid magic header.");
                return false;
            }

            var version = reader.ReadInt32();
            if (version != FormatVersion)
            {
                _logger.Information("ChunkCache: Version mismatch (expected {FormatVersion}, got {version}).", FormatVersion, version);
                return false;
            }

            var lanes = reader.ReadInt32();
            if (lanes != Vector<float>.Count)
            {
                _logger.Information("ChunkCache: Built for {Lanes} SIMD lanes, this machine has {MachineLanes}.", lanes, Vector<float>.Count);
                return false;
            }

            var staticCount = reader.ReadInt32();
            var result = new StaticDescription[staticCount];
            var meshes = new List<Mesh>();

            for (int i = 0; i < staticCount; i++)
            {
                var shapeTypeId = reader.ReadInt32();

                var pose = new RigidPose
                {
                    Position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()),
                    Orientation = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle())
                };

                TypedIndex shapeIndex;
                var earlier = shapeTypeId == Mesh.Id ? reader.ReadInt32() : -1;
                if (earlier >= 0)
                {
                    var scale = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    shapeIndex = simulation.Shapes.Add(new Mesh { Triangles = meshes[earlier].Triangles, Tree = meshes[earlier].Tree, Scale = scale });
                }
                else
                {
                    shapeIndex = ShapeSerializer.ReadShape(simulation, pool, dispatcher, reader, shapeTypeId);
                    if (shapeTypeId == Mesh.Id)
                    {
                        meshes.Add(simulation.Shapes.GetShape<Mesh>(shapeIndex.Index));
                    }
                }

                result[i] = new StaticDescription(pose, shapeIndex);
            }

            statics = result;

            stopwatch.Stop();
            _logger.Information("ChunkCache: Loaded {StaticCount} statics from cache in {Elapsed}ms", staticCount, stopwatch.ElapsedMilliseconds);
            return true;
        }
        catch (Exception e) when (!MemoryExceptions.IsOutOfMemory(e))
        {
            _logger.Error("ChunkCache: Failed to load: {Message} ({Type})", e.Message, e.GetType().Name);
            return false;
        }
    }
}

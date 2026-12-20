using DotRecast.Core;
using DotRecast.Detour;
using DotRecast.Detour.Io;

namespace Shared.Collision.Navigation;

public sealed record NavTileCacheHeader(long Stamp, int TileCount, int PolyCount, int DetailTriCount, int MaxPolys);

public sealed record NavTileBytes(byte[] Data, int PolyCount, int DetailTriCount);

public static class NavTileCache
{
    private const int _formatVersion = 1;
    private static readonly byte[] _magic = "PNTL"u8.ToArray();

    public static string GetCachePath(string cacheDir, string fileStem, int cellX, int cellY)
    {
        var dir = Path.Combine(cacheDir, "navmesh", "tiles", fileStem);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, FormattableString.Invariant($"{cellX}_{cellY}.navtiles"));
    }

    public static NavTileCacheHeader? ReadHeader(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64);
            using var reader = new BinaryReader(fs);
            return ReadHeader(reader);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static NavTileBytes Serialize(DtMeshData tile)
    {
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
        {
            new DtMeshDataWriter().Write(writer, tile, RcByteOrder.LITTLE_ENDIAN, false);
        }

        return new NavTileBytes(ms.ToArray(), tile.header.polyCount, tile.header.detailTriCount);
    }

    public static NavTileCacheHeader Save(string path, long stamp, IReadOnlyList<NavTileBytes> tiles)
    {
        int polys = 0;
        int detailTris = 0;
        int maxPolys = 0;
        foreach (var tile in tiles)
        {
            polys += tile.PolyCount;
            detailTris += tile.DetailTriCount;
            maxPolys = Math.Max(maxPolys, tile.PolyCount);
        }

        var header = new NavTileCacheHeader(stamp, tiles.Count, polys, detailTris, maxPolys);
        var tempPath = path + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var writer = new BinaryWriter(fs))
        {
            writer.Write(_magic);
            writer.Write(_formatVersion);
            writer.Write(header.Stamp);
            writer.Write(header.TileCount);
            writer.Write(header.PolyCount);
            writer.Write(header.DetailTriCount);
            writer.Write(header.MaxPolys);

            foreach (var tile in tiles)
            {
                writer.Write(tile.Data.Length);
                writer.Write(tile.Data);
            }
        }

        File.Move(tempPath, path, true);
        return header;
    }

    public static List<DtMeshData> Load(string path, int maxVertsPerPoly)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        using var reader = new BinaryReader(fs);
        var header = ReadHeader(reader) ?? throw new InvalidDataException($"Invalid tile cache {path}");

        var tiles = new List<DtMeshData>(header.TileCount);
        var tileReader = new DtMeshDataReader();
        for (int i = 0; i < header.TileCount; i++)
        {
            var length = reader.ReadInt32();
            using var ms = new MemoryStream(reader.ReadBytes(length));
            using var tr = new BinaryReader(ms);
            tiles.Add(tileReader.Read(tr, maxVertsPerPoly));
        }

        return tiles;
    }

    private static NavTileCacheHeader? ReadHeader(BinaryReader reader)
    {
        if (reader.BaseStream.Length < 32)
        {
            return null;
        }

        var magic = reader.ReadBytes(4);
        if (!magic.AsSpan().SequenceEqual(_magic) || reader.ReadInt32() != _formatVersion)
        {
            return null;
        }

        return new NavTileCacheHeader(reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
    }
}

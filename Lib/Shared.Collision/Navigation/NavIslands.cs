using DotRecast.Detour;

namespace Shared.Collision.Navigation;

public sealed class NavIslands
{
    public const string Suffix = ".islands";
    public const int FormatVersion = 1;

    private static readonly byte[] _magic = "PNIS"u8.ToArray();

    private readonly Dictionary<int, HashSet<int>> _reach = [];
    private readonly Dictionary<int, List<int>> _dropsFrom = [];

    private NavIslands(long paramsHash, long inputStamp, int[] polyCounts, float[] areas, (int From, int To)[] drops, Dictionary<(int X, int Y), int[]> tiles)
    {
        ParamsHash = paramsHash;
        InputStamp = inputStamp;
        PolyCounts = polyCounts;
        Areas = areas;
        Drops = drops;
        Tiles = tiles;
        foreach (var (from, to) in drops)
        {
            if (!_dropsFrom.TryGetValue(from, out var list))
            {
                list = [];
                _dropsFrom[from] = list;
            }

            list.Add(to);
        }
    }

    public long ParamsHash { get; }

    public long InputStamp { get; }

    public int[] PolyCounts { get; }

    public float[] Areas { get; }

    public (int From, int To)[] Drops { get; }

    public Dictionary<(int X, int Y), int[]> Tiles { get; }

    public int Count => PolyCounts.Length;

    public static string PathFor(string navmeshDirectory, string fileStem)
    {
        return Path.Combine(navmeshDirectory, fileStem + Suffix);
    }

    public static NavIslands Build(DtNavMesh mesh, long paramsHash, long inputStamp)
    {
        int maxTiles = mesh.GetMaxTiles();
        var ids = new int[maxTiles][];
        for (int t = 0; t < maxTiles; t++)
        {
            int count = mesh.GetTile(t)?.data?.header?.polyCount ?? 0;
            ids[t] = new int[count];
            Array.Fill(ids[t], -1);
        }

        var polyCounts = new List<int>();
        var areas = new List<float>();
        var open = new Stack<(int Tile, int Poly)>();
        for (int t = 0; t < maxTiles; t++)
        {
            for (int p = 0; p < ids[t].Length; p++)
            {
                if (ids[t][p] >= 0 || !IsGround(mesh.GetTile(t), p))
                {
                    continue;
                }

                int island = polyCounts.Count;
                int size = 0;
                float area = 0f;
                ids[t][p] = island;
                open.Push((t, p));
                while (open.TryPop(out var current))
                {
                    var tile = mesh.GetTile(current.Tile);
                    size++;
                    area += PolyArea(tile, current.Poly);
                    for (int link = tile.data.polys[current.Poly].firstLink; link != DtDetour.DT_NULL_LINK; link = tile.links[link].next)
                    {
                        DtDetour.DecodePolyId(tile.links[link].refs, out _, out int nt, out int np);
                        if (nt < maxTiles && np < ids[nt].Length && ids[nt][np] < 0 && IsGround(mesh.GetTile(nt), np))
                        {
                            ids[nt][np] = island;
                            open.Push((nt, np));
                        }
                    }
                }

                polyCounts.Add(size);
                areas.Add(area);
            }
        }

        var drops = new HashSet<(int, int)>();
        for (int t = 0; t < maxTiles; t++)
        {
            var tile = mesh.GetTile(t);
            for (int p = 0; p < ids[t].Length; p++)
            {
                if (IsGround(tile, p))
                {
                    continue;
                }

                int from = -1;
                int to = -1;
                for (int link = tile.data.polys[p].firstLink; link != DtDetour.DT_NULL_LINK; link = tile.links[link].next)
                {
                    DtDetour.DecodePolyId(tile.links[link].refs, out _, out int nt, out int np);
                    if (nt >= maxTiles || np >= ids[nt].Length || ids[nt][np] < 0)
                    {
                        continue;
                    }

                    if (tile.links[link].edge == 0)
                    {
                        from = ids[nt][np];
                    }
                    else
                    {
                        to = ids[nt][np];
                    }
                }

                ids[t][p] = from;
                if (from >= 0 && to >= 0 && from != to)
                {
                    drops.Add((from, to));
                }
            }
        }

        var tiles = new Dictionary<(int X, int Y), int[]>();
        for (int t = 0; t < maxTiles; t++)
        {
            var header = mesh.GetTile(t)?.data?.header;
            if (header != null && ids[t].Length > 0)
            {
                tiles[(header.x, header.y)] = ids[t];
            }
        }

        return new NavIslands(paramsHash, inputStamp, polyCounts.ToArray(), areas.ToArray(), drops.ToArray(), tiles);
    }

    public static NavIslands? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var reader = new BinaryReader(fs);
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual(_magic) || reader.ReadInt32() != FormatVersion)
            {
                return null;
            }

            long paramsHash = reader.ReadInt64();
            long inputStamp = reader.ReadInt64();
            var polyCounts = new int[reader.ReadInt32()];
            var areas = new float[polyCounts.Length];
            for (int i = 0; i < polyCounts.Length; i++)
            {
                polyCounts[i] = reader.ReadInt32();
                areas[i] = reader.ReadSingle();
            }

            var drops = new (int, int)[reader.ReadInt32()];
            for (int i = 0; i < drops.Length; i++)
            {
                drops[i] = (reader.ReadInt32(), reader.ReadInt32());
            }

            int tileCount = reader.ReadInt32();
            var tiles = new Dictionary<(int, int), int[]>(tileCount);
            for (int i = 0; i < tileCount; i++)
            {
                int x = reader.ReadInt32();
                int y = reader.ReadInt32();
                var ids = new int[reader.ReadInt32()];
                for (int p = 0; p < ids.Length; p++)
                {
                    ids[p] = reader.ReadInt32();
                }

                tiles[(x, y)] = ids;
            }

            return new NavIslands(paramsHash, inputStamp, polyCounts, areas, drops, tiles);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }
    }

    public static long StampOf(string path)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64);
        using var reader = new BinaryReader(fs);
        if (fs.Length < 24 || !reader.ReadBytes(4).AsSpan().SequenceEqual(_magic) || reader.ReadInt32() != FormatVersion)
        {
            return 0;
        }

        reader.ReadInt64();
        return reader.ReadInt64();
    }

    public void Save(string path)
    {
        var tempPath = path + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var writer = new BinaryWriter(fs))
        {
            writer.Write(_magic);
            writer.Write(FormatVersion);
            writer.Write(ParamsHash);
            writer.Write(InputStamp);
            writer.Write(PolyCounts.Length);
            for (int i = 0; i < PolyCounts.Length; i++)
            {
                writer.Write(PolyCounts[i]);
                writer.Write(Areas[i]);
            }

            writer.Write(Drops.Length);
            foreach (var (from, to) in Drops)
            {
                writer.Write(from);
                writer.Write(to);
            }

            writer.Write(Tiles.Count);
            foreach (var (key, ids) in Tiles)
            {
                writer.Write(key.X);
                writer.Write(key.Y);
                writer.Write(ids.Length);
                foreach (int id in ids)
                {
                    writer.Write(id);
                }
            }
        }

        File.Move(tempPath, path, true);
    }

    public bool CanReach(int from, int to)
    {
        if (from < 0 || to < 0 || from == to)
        {
            return true;
        }

        if (!_dropsFrom.ContainsKey(from))
        {
            return false;
        }

        lock (_reach)
        {
            if (!_reach.TryGetValue(from, out var reachable))
            {
                reachable = [];
                var open = new Stack<int>();
                open.Push(from);
                while (open.TryPop(out int current))
                {
                    if (!_dropsFrom.TryGetValue(current, out var next))
                    {
                        continue;
                    }

                    foreach (int island in next)
                    {
                        if (reachable.Add(island))
                        {
                            open.Push(island);
                        }
                    }
                }

                _reach[from] = reachable;
            }

            return reachable.Contains(to);
        }
    }

    private static bool IsGround(DtMeshTile tile, int poly)
    {
        return tile.data.polys[poly].GetPolyType() != DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION;
    }

    private static float PolyArea(DtMeshTile tile, int poly)
    {
        var p = tile.data.polys[poly];
        var verts = tile.data.verts;
        float area = 0f;
        int a = p.verts[0] * 3;
        for (int i = 2; i < p.vertCount; i++)
        {
            int b = p.verts[i - 1] * 3;
            int c = p.verts[i] * 3;
            area += MathF.Abs(((verts[b] - verts[a]) * (verts[c + 2] - verts[a + 2])) - ((verts[c] - verts[a]) * (verts[b + 2] - verts[a + 2]))) * 0.5f;
        }

        return area;
    }
}

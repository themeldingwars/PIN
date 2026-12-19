#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Shared.Collision.Navigation;

namespace CollisionGenerator;

internal sealed record NavMeshSource(string Name, Vector3 Origin, NavTriangleHeader Header);

internal sealed record NavMeshCell(int X, int Y, Vector2 Min, int[] Sources, long EstimatedTriangles, bool Excluded);

internal sealed class NavMeshZoneLayout
{
    private const float _chunkSize = NavTriangleCache.ChunkSize;
    private const float _heightStep = 64f;

    private NavMeshZoneLayout(NavMeshSource[] sources, NavMeshCell[] cells, Vector2 gridMin, int cellsX, int cellsY, float heightMin, float heightMax)
    {
        Sources = sources;
        Cells = cells;
        GridMin = gridMin;
        CellsX = cellsX;
        CellsY = cellsY;
        HeightMin = heightMin;
        HeightMax = heightMax;
    }

    public NavMeshSource[] Sources { get; }

    public NavMeshCell[] Cells { get; }

    public Vector2 GridMin { get; }

    public int CellsX { get; }

    public int CellsY { get; }

    public float HeightMin { get; }

    public float HeightMax { get; }

    public long TriangleCount => Sources.Sum(source => (long)source.Header.TriangleCount);

    public static NavMeshZoneLayout? Create(IEnumerable<NavMeshSource> allSources, float pad, IReadOnlySet<string> excluded)
    {
        var sources = allSources.Where(source => source.Header.TriangleCount > 0).ToArray();
        if (sources.Length == 0)
        {
            return null;
        }

        var half = _chunkSize / 2f;
        var baseX = sources.Min(source => source.Origin.X) - half;
        var baseY = sources.Min(source => source.Origin.Y) - half;
        var heightMin = float.MaxValue;
        var heightMax = float.MinValue;
        var members = new Dictionary<(int X, int Y), List<int>>();
        var homes = new (int X, int Y)[sources.Length];
        for (int i = 0; i < sources.Length; i++)
        {
            var source = sources[i];
            var homeX = (source.Origin.X - half - baseX) / _chunkSize;
            var homeY = (source.Origin.Y - half - baseY) / _chunkSize;
            if (homeX != MathF.Round(homeX) || homeY != MathF.Round(homeY))
            {
                throw new InvalidOperationException($"Chunk {source.Name} at {source.Origin} is off the zone's chunk grid");
            }

            homes[i] = ((int)homeX, (int)homeY);
            var min = source.Header.Min + source.Origin;
            var max = source.Header.Max + source.Origin;
            heightMin = MathF.Min(heightMin, min.Z);
            heightMax = MathF.Max(heightMax, max.Z);

            int x0 = (int)MathF.Floor((min.X - pad - baseX) / _chunkSize);
            int x1 = (int)MathF.Floor((max.X + pad - baseX) / _chunkSize);
            int y0 = (int)MathF.Floor((min.Y - pad - baseY) / _chunkSize);
            int y1 = (int)MathF.Floor((max.Y + pad - baseY) / _chunkSize);
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    if (!members.TryGetValue((x, y), out var list))
                    {
                        list = [];
                        members[(x, y)] = list;
                    }

                    list.Add(i);
                }
            }
        }

        int minX = members.Keys.Min(key => key.X);
        int minY = members.Keys.Min(key => key.Y);
        int maxX = members.Keys.Max(key => key.X);
        int maxY = members.Keys.Max(key => key.Y);
        var gridMin = new Vector2(baseX + (minX * _chunkSize), baseY + (minY * _chunkSize));

        var cells = members
            .OrderBy(entry => entry.Key.Y)
            .ThenBy(entry => entry.Key.X)
            .Select(entry =>
            {
                long triangles = 0;
                bool isExcluded = false;
                foreach (var index in entry.Value)
                {
                    var header = sources[index].Header;
                    triangles += homes[index] == entry.Key ? header.TriangleCount : header.OverhangCount;
                    isExcluded |= homes[index] == entry.Key && excluded.Contains(sources[index].Name);
                }

                int x = entry.Key.X - minX;
                int y = entry.Key.Y - minY;
                return new NavMeshCell(x, y, gridMin + new Vector2(x * _chunkSize, y * _chunkSize), [.. entry.Value], isExcluded ? 0 : triangles, isExcluded);
            })
            .ToArray();

        return new NavMeshZoneLayout(
            sources,
            cells,
            gridMin,
            maxX - minX + 1,
            maxY - minY + 1,
            MathF.Floor(heightMin / _heightStep) * _heightStep,
            MathF.Ceiling(heightMax / _heightStep) * _heightStep);
    }

    public long CellStamp(NavMeshCell cell, NavMeshBuildParams agent)
    {
        var stamp = NavStamp.Start;
        stamp = NavStamp.Mix(stamp, agent.ComputeHash());
        stamp = NavStamp.Mix(stamp, GridMin.X);
        stamp = NavStamp.Mix(stamp, GridMin.Y);
        stamp = NavStamp.Mix(stamp, HeightMin);
        stamp = NavStamp.Mix(stamp, HeightMax);
        stamp = NavStamp.Mix(stamp, cell.X);
        stamp = NavStamp.Mix(stamp, cell.Y);
        stamp = NavStamp.Mix(stamp, cell.Excluded ? 1 : 0);
        foreach (var index in cell.Sources)
        {
            var source = Sources[index];
            stamp = NavStamp.Mix(stamp, source.Name);
            stamp = NavStamp.Mix(stamp, source.Origin.X);
            stamp = NavStamp.Mix(stamp, source.Origin.Y);
            stamp = NavStamp.Mix(stamp, source.Origin.Z);
            stamp = NavStamp.Mix(stamp, source.Header.Stamp);
        }

        return stamp;
    }
}

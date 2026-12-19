#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using DotRecast.Detour;
using Serilog;
using Shared.Collision.Navigation;

namespace GameServer.Navigation;

public sealed class NavMeshTileStreamer
{
    private const int _maxCellsAddedPerUpdate = 2;

    private readonly ILogger _logger;
    private readonly DtNavMesh _navMesh;
    private readonly string _cachePath;
    private readonly string _stem;
    private readonly int _maxVertsPerPoly;
    private readonly float _originX;
    private readonly float _originY;
    private readonly int _cellsX;
    private readonly int _cellsY;
    private readonly long _unloadAfterTicks;
    private readonly int _tilesPerCell;
    private readonly DtMeshTile[] _tilesAt = new DtMeshTile[32];
    private readonly Dictionary<(int X, int Y), Cell> _cells = [];
    private readonly List<(int X, int Y)> _scratch = [];

    private long _tick;

    public NavMeshTileStreamer(DtNavMesh navMesh, NavMeshMetadata metadata, NavMeshBuildParams parameters, string cachePath, string stem, long unloadAfterTicks, ILogger logger)
    {
        _tilesPerCell = (int)MathF.Round(NavTriangleCache.ChunkSize / metadata.TileSize);
        _navMesh = navMesh;
        _cachePath = cachePath;
        _stem = stem;
        _maxVertsPerPoly = parameters.MaxVertsPerPoly;
        _originX = metadata.OriginX;
        _originY = metadata.OriginZ;
        _cellsX = metadata.CellsX;
        _cellsY = metadata.CellsY;
        _unloadAfterTicks = unloadAfterTicks;
        _logger = logger;
    }

    private enum CellState
    {
        Unloaded,
        Loading,
        Loaded,
        Empty,
    }

    public int LoadedCells { get; private set; }

    public int LoadedTiles { get; private set; }

    public long Revision { get; private set; }

    public void RequireAll()
    {
        Require(_originX, _originY, _originX + (_cellsX * NavTriangleCache.ChunkSize), _originY + (_cellsY * NavTriangleCache.ChunkSize), true, true);
    }

    public void Require(float minX, float minY, float maxX, float maxY, bool now, bool pin = false)
    {
        int x0 = Math.Max(0, (int)MathF.Floor((minX - _originX) / NavTriangleCache.ChunkSize));
        int y0 = Math.Max(0, (int)MathF.Floor((minY - _originY) / NavTriangleCache.ChunkSize));
        int x1 = Math.Min(_cellsX - 1, (int)MathF.Floor((maxX - _originX) / NavTriangleCache.ChunkSize));
        int y1 = Math.Min(_cellsY - 1, (int)MathF.Floor((maxY - _originY) / NavTriangleCache.ChunkSize));
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                if (!_cells.TryGetValue((x, y), out var cell))
                {
                    cell = new Cell();
                    _cells[(x, y)] = cell;
                }

                cell.LastNeeded = _tick;
                cell.Pinned |= pin;
                if (cell.State == CellState.Loaded || cell.State == CellState.Empty)
                {
                    continue;
                }

                if (cell.State == CellState.Unloaded)
                {
                    var path = NavTileCache.GetCachePath(_cachePath, _stem, x, y);
                    if (!File.Exists(path))
                    {
                        cell.State = CellState.Empty;
                        continue;
                    }

                    int maxVertsPerPoly = _maxVertsPerPoly;
                    cell.Pending = Task.Run(() => NavTileCache.Load(path, maxVertsPerPoly));
                    cell.State = CellState.Loading;
                }

                if (now)
                {
                    Finish(x, y, cell);
                }
            }
        }
    }

    public void Update()
    {
        _tick++;
        _scratch.Clear();
        int added = 0;
        foreach (var (key, cell) in _cells)
        {
            if (cell.State == CellState.Loading && cell.Pending is { IsCompleted: true } && added < _maxCellsAddedPerUpdate)
            {
                _scratch.Add(key);
                added++;
            }
            else if (cell.State == CellState.Loaded && !cell.Pinned && _tick - cell.LastNeeded > _unloadAfterTicks)
            {
                _scratch.Add(key);
            }
        }

        foreach (var key in _scratch)
        {
            var cell = _cells[key];
            if (cell.State == CellState.Loading)
            {
                Finish(key.X, key.Y, cell);
            }
            else
            {
                Unload(key.X, key.Y, cell);
            }
        }
    }

    private void Finish(int x, int y, Cell cell)
    {
        List<DtMeshData> tiles;
        try
        {
            tiles = cell.Pending!.GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            _logger.Error(e, "Failed to read the navmesh tiles of cell ({X},{Y}) of {Stem}", x, y, _stem);
            cell.Pending = null;
            cell.State = CellState.Empty;
            return;
        }

        cell.Pending = null;
        cell.TileRefs = new long[tiles.Count];
        int count = 0;
        foreach (var data in tiles)
        {
            if (_navMesh.AddTile(data, 0, 0, out var tileRef).Failed())
            {
                _logger.Error("Failed to add navmesh tile ({Tx},{Ty}) of {Stem}", data.header.x, data.header.y, _stem);
                continue;
            }

            cell.TileRefs[count++] = tileRef;
        }

        Array.Resize(ref cell.TileRefs, count);
        cell.State = CellState.Loaded;
        LoadedCells++;
        LoadedTiles += count;
        Revision++;
        FixBorderLinks(x, y);
    }

    private void FixBorderLinks(int x, int y)
    {
        for (int ty = (y * _tilesPerCell) - 1; ty <= (y + 1) * _tilesPerCell; ty++)
        {
            for (int tx = (x * _tilesPerCell) - 1; tx <= (x + 1) * _tilesPerCell; tx++)
            {
                int found = _navMesh.GetTilesAt(tx, ty, _tilesAt, _tilesAt.Length);
                for (int i = 0; i < found; i++)
                {
                    NavMeshBorderLinks.MakeDisjoint(_tilesAt[i]);
                }
            }
        }
    }

    private void Unload(int x, int y, Cell cell)
    {
        foreach (var tileRef in cell.TileRefs)
        {
            _navMesh.RemoveTile(tileRef);
        }

        LoadedCells--;
        LoadedTiles -= cell.TileRefs.Length;
        Revision++;
        cell.TileRefs = [];
        cell.State = CellState.Unloaded;
        _logger.Debug("Unloaded the navmesh tiles of cell ({X},{Y}) of {Stem}, {Cells} cells stay loaded", x, y, _stem, LoadedCells);
    }

    private sealed class Cell
    {
        public CellState State;
        public bool Pinned;
        public long LastNeeded;
        public long[] TileRefs = [];
        public Task<List<DtMeshData>>? Pending;
    }
}

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using FauFau.Formats;
using Serilog;

namespace CollisionGenerator;

internal static class PathingExclusions
{
    private const string _table = "dbzonemetadata::ChunkRecord";

    private static readonly ILogger _logger = Log.ForContext(typeof(PathingExclusions));

    public static IReadOnlySet<string> Load(string? sdbPath)
    {
        var excluded = new HashSet<string>();
        if (string.IsNullOrEmpty(sdbPath))
        {
            return excluded;
        }

        if (!File.Exists(sdbPath))
        {
            _logger.Warning("SDB not found at {Path}, no chunk is excluded from the navmesh", sdbPath);
            return excluded;
        }

        using var sdb = StaticDBView.Open(sdbPath);
        var table = sdb.GetTableByName(_table);
        int mask = table.GetColumnIndexByName("exclude_from_pathing");
        int face = table.GetColumnIndexByName("cubeface");
        int x = table.GetColumnIndexByName("coord_x");
        int y = table.GetColumnIndexByName("coord_y");
        if (mask < 0 || face < 0 || x < 0 || y < 0)
        {
            _logger.Warning("{Table} has no pathing exclusions", _table);
            return excluded;
        }

        int partial = 0;
        foreach (StaticDBView.Row row in table)
        {
            var bits = Convert.ToUInt64(row.GetValue(mask), CultureInfo.InvariantCulture);
            if (bits == ulong.MaxValue)
            {
                excluded.Add(FormattableString.Invariant($"{Convert.ToUInt32(row.GetValue(face), CultureInfo.InvariantCulture)}_{Convert.ToUInt32(row.GetValue(x), CultureInfo.InvariantCulture):D4}_{Convert.ToUInt32(row.GetValue(y), CultureInfo.InvariantCulture):D4}"));
            }
            else if (bits != 0)
            {
                partial++;
            }
        }

        _logger.Information("{Count} chunks are excluded from pathing, {Partial} partly excluded ones are baked in full", excluded.Count, partial);
        return excluded;
    }
}

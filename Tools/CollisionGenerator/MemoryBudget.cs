#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using Serilog;

namespace CollisionGenerator;

internal static class MemoryBudget
{
    private const long _megabyte = 1024 * 1024;
    private const double _gigabyte = 1024d * 1024d * 1024d;

    private static readonly ILogger _logger = Log.ForContext(typeof(MemoryBudget));

    private static long _highestPrediction;

    public static long ChunkBytes(long gtchunkLength)
    {
        return (64 * _megabyte) + (gtchunkLength * 8);
    }

    public static long TriangulationBytes(long chunkCacheLength)
    {
        return (32 * _megabyte) + (chunkCacheLength * 3 / 2);
    }

    public static long CellBytes(long triangles, long tileColumns)
    {
        return (32 * _megabyte) + (triangles * 76) + (tileColumns * 700);
    }

    public static long AssemblyBytes(long tileCacheLength)
    {
        return (64 * _megabyte) + (tileCacheLength * 5);
    }

    public static void Check(string stage, IReadOnlyCollection<long> itemBytes, int jobs)
    {
        if (itemBytes.Count == 0)
        {
            return;
        }

        var sorted = itemBytes.OrderByDescending(bytes => bytes).ToArray();
        var concurrent = Math.Min(Math.Max(1, jobs), sorted.Length);
        var baseline = GC.GetTotalMemory(true) + ((GCSettings.IsServerGC ? 900 : 250) * _megabyte);
        var predicted = baseline + sorted.Take(concurrent).Sum();
        _highestPrediction = Math.Max(_highestPrediction, predicted);

        using var process = Process.GetCurrentProcess();
        var budget = AvailableBytes() + process.WorkingSet64;

        _logger.Information(
            "Memory: {Stage} of {Count} item(s) with {Jobs} job(s) is predicted to peak at {Predicted:F1} GB, {Budget:F1} GB can be used, peak so far {Peak:F1} GB",
            stage,
            sorted.Length,
            concurrent,
            predicted / _gigabyte,
            budget / _gigabyte,
            process.PeakWorkingSet64 / _gigabyte);

        if (predicted <= budget)
        {
            return;
        }

        var fitting = 0;
        var fittingBytes = baseline;
        while (fitting < concurrent && fittingBytes + sorted[fitting] <= budget)
        {
            fittingBytes += sorted[fitting];
            fitting++;
        }

        if (fitting == 0)
        {
            _logger.Warning(
                "Memory: {Stage} needs about {Single:F1} GB for its largest item alone, more than the {Budget:F1} GB that can be used. Expect swapping or an out of memory kill, free memory before continuing",
                stage,
                (baseline + sorted[0]) / _gigabyte,
                budget / _gigabyte);
            return;
        }

        _logger.Warning(
            "Memory: {Stage} is predicted to need {Predicted:F1} GB but only {Budget:F1} GB can be used. Expect swapping or an out of memory kill, rerun with -j {Fitting} to stay near {FittingBytes:F1} GB",
            stage,
            predicted / _gigabyte,
            budget / _gigabyte,
            fitting,
            fittingBytes / _gigabyte);
    }

    public static void Report()
    {
        if (_highestPrediction == 0)
        {
            return;
        }

        using var process = Process.GetCurrentProcess();
        _logger.Information(
            "Memory: peaked at {Peak:F1} GB, the highest prediction was {Predicted:F1} GB",
            process.PeakWorkingSet64 / _gigabyte,
            _highestPrediction / _gigabyte);
    }

    private static long AvailableBytes()
    {
        try
        {
            if (File.Exists("/proc/meminfo"))
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        return long.Parse(parts[1], CultureInfo.InvariantCulture) * 1024;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
        {
        }

        var info = GC.GetGCMemoryInfo();
        return Math.Max(0, info.TotalAvailableMemoryBytes - info.MemoryLoadBytes);
    }
}

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using Shared.Collision.Utilities;

namespace CollisionGenerator;

internal static partial class MemoryBudget
{
    private const int _mmapThreshold = -3;
    private const double _defaultShare = 0.75;

    private const long _megabyte = 1024 * 1024;
    private const double _gigabyte = 1024d * 1024d * 1024d;

    private static readonly ILogger _logger = Log.ForContext(typeof(MemoryBudget));
    private static readonly List<StageTime> _stages = [];

    private static long _highestPrediction;
    private static long _highestLive;
    private static long _highestPeak;
    private static int _triangulatedChunks;

    [ThreadStatic]
    private static StageScale? _currentScale;

    [ThreadStatic]
    private static long _currentEstimate;

    public static long? MaxBytes { get; set; }

    public static void MapLargeAllocations()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            if (Mallopt(_mmapThreshold, 128 * 1024) == 0)
            {
                _logger.Warning("Memory: glibc refused the mmap threshold, freed native memory may stay resident");
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    public static void TrimNativeHeap()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            MallocTrim(0);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    public static long ChunkBytes(long gtchunkLength)
    {
        return (16 * _megabyte) + (gtchunkLength * 8);
    }

    public static long TriangulationBytes(long chunkCacheLength)
    {
        return (32 * _megabyte) + (chunkCacheLength * 3 / 2);
    }

    public static long CellBytes(long triangles)
    {
        return (16 * _megabyte) + (triangles * 48);
    }

    public static long TileWorkerBytes(long tileColumns)
    {
        return tileColumns * 100;
    }

    public static long AssemblyBytes(long tileCacheLength)
    {
        return (64 * _megabyte) + (tileCacheLength * 5);
    }

    public static int Run<T>(string stage, IReadOnlyList<T> items, Func<T, long> cost, int jobs, TaskScheduler scheduler, Action<T> body, long workerBytes = 0)
    {
        if (items.Count == 0)
        {
            return 0;
        }

        var queue = items.Select(item => (Item: item, Bytes: cost(item), Alone: false)).OrderByDescending(entry => entry.Bytes).ToList();
        var workers = Math.Min(Math.Max(1, jobs), queue.Count);
        var reserved = Baseline() + (Math.Max(1, jobs) * workerBytes);
        var budget = Budget();
        var together = FittingCount(queue.Select(entry => entry.Bytes).ToArray(), workers, reserved, budget);
        var predicted = reserved + queue.Take(Math.Max(1, together)).Sum(entry => entry.Bytes);
        var unlimited = reserved + queue.Take(workers).Sum(entry => entry.Bytes);
        _highestPrediction = Math.Max(_highestPrediction, predicted);

        _logger.Information(
            together < workers
                ? "Memory: {Stage} of {Count} item(s) with {Jobs} job(s) would need at least {Need:F1} GB, the budget is {Budget:F1} GB. Will queue jobs to stay under budget"
                : "Memory: {Stage} of {Count} item(s) with {Jobs} job(s) needs at least {Need:F1} GB, the budget is {Budget:F1} GB",
            stage,
            queue.Count,
            workers,
            unlimited / _gigabyte,
            budget / _gigabyte);

        if (together == 0)
        {
            _logger.Warning(
                "Memory: {Stage} needs about {Single:F1} GB for its largest item alone, more than the {Budget:F1} GB budget. Expect swapping or an out of memory kill, free memory before continuing",
                stage,
                (reserved + queue[0].Bytes) / _gigabyte,
                budget / _gigabyte);
        }

        var scale = new StageScale();
        var gate = new object();
        var finished = new ManualResetEventSlim(false);
        long inFlight = 0;
        int running = 0;
        int mostRunning = 0;
        int failures = 0;
        int retried = 0;
        bool alone = false;

        void Pump()
        {
            lock (gate)
            {
                var used = Math.Max(reserved + inFlight, InUse() + (Math.Max(1, jobs) * workerBytes));
                while (running < workers && queue.Count > 0 && !alone)
                {
                    var factor = scale.Factor;
                    int pick = queue.FindIndex(entry => entry.Alone);
                    if (pick >= 0 && running > 0)
                    {
                        break;
                    }

                    if (pick < 0)
                    {
                        pick = queue.FindIndex(entry => used + (long)(entry.Bytes * factor) <= budget);
                    }

                    if (pick < 0)
                    {
                        if (running > 0)
                        {
                            break;
                        }

                        pick = 0;
                    }

                    var (item, estimate, single) = queue[pick];
                    var bytes = (long)(estimate * factor);
                    queue.RemoveAt(pick);
                    alone = single;
                    running++;
                    mostRunning = Math.Max(mostRunning, running);
                    inFlight += bytes;
                    used += bytes;
                    Task.Factory.StartNew(
                        () =>
                        {
                            _currentScale = scale;
                            _currentEstimate = estimate;
                            try
                            {
                                body(item);
                            }
                            catch (Exception e) when (MemoryExceptions.IsOutOfMemory(e) && !single)
                            {
                                scale.Observe((long)(estimate * scale.Factor * 1.25), estimate);
                                lock (gate)
                                {
                                    queue.Insert(0, (item, estimate, true));
                                    retried++;
                                }

                                _logger.Warning("Memory: {Stage} ran out of memory on an item within the {Budget:F1} GB budget, it will run again on its own", stage, budget / _gigabyte);
                            }
                            catch (Exception e)
                            {
                                Interlocked.Increment(ref failures);
                                if (MemoryExceptions.IsOutOfMemory(e))
                                {
                                    _logger.Error("Memory: {Stage} ran out of memory on an item even on its own, raise --max-memory above {Budget:F1} GB", stage, budget / _gigabyte);
                                }
                                else
                                {
                                    _logger.Error(e, "{Stage} failed for an item", stage);
                                }
                            }
                            finally
                            {
                                _currentScale = null;
                                lock (gate)
                                {
                                    running--;
                                    if (single)
                                    {
                                        alone = false;
                                    }

                                    inFlight -= bytes;
                                    if (running == 0 && queue.Count == 0)
                                    {
                                        finished.Set();
                                    }
                                }

                                Pump();
                            }
                        },
                        CancellationToken.None,
                        TaskCreationOptions.DenyChildAttach,
                        scheduler);
                }
            }
        }

        using (var meter = new Meter(stage, queue.Count))
        {
            Pump();
            finished.Wait();
            meter.Note = (mostRunning < workers ? FormattableString.Invariant($", up to {mostRunning} item(s) at once") : string.Empty)
                + (retried > 0 ? FormattableString.Invariant($", {retried} item(s) ran again on their own after running out of memory") : string.Empty)
                + (scale.Factor >= 1.05 ? FormattableString.Invariant($", items needed up to {scale.Factor:F1}x their estimate") : string.Empty);
        }

        TrimNativeHeap();
        return failures;
    }

    public static IDisposable Single(string stage, long itemBytes)
    {
        var predicted = Baseline() + itemBytes;
        var budget = Budget();
        _highestPrediction = Math.Max(_highestPrediction, predicted);
        _logger.Information(
            "Memory: {Stage} needs at least {Predicted:F1} GB, the budget is {Budget:F1} GB",
            stage,
            predicted / _gigabyte,
            budget / _gigabyte);
        if (predicted > budget)
        {
            _logger.Warning("Memory: {Stage} needs more than the budget. Expect swapping or an out of memory kill, free memory before continuing", stage);
        }

        return new Meter(stage, 1);
    }

    public static void ReportItemBytes(long bytes)
    {
        _currentScale?.Observe(bytes, _currentEstimate);
    }

    public static void AddTriangulatedChunk()
    {
        Interlocked.Increment(ref _triangulatedChunks);
    }

    public static void Record(string stage, TimeSpan elapsed, int items)
    {
        lock (_stages)
        {
            var index = _stages.FindIndex(entry => entry.Stage == stage);
            if (index < 0)
            {
                _stages.Add(new StageTime(stage, elapsed, items));
            }
            else
            {
                var entry = _stages[index];
                _stages[index] = new StageTime(stage, entry.Elapsed + elapsed, entry.Items + items);
            }
        }
    }

    public static void Summarize(TimeSpan total)
    {
        lock (_stages)
        {
            var format = total >= TimeSpan.FromHours(1) ? @"hh\:mm\:ss\.f" : @"mm\:ss\.f";
            var accounted = TimeSpan.Zero;
            foreach (var entry in _stages)
            {
                accounted += entry.Elapsed;
                _logger.Information("{Line}", FormattableString.Invariant($"  {entry.Stage,-16} {entry.Elapsed.ToString(format, CultureInfo.InvariantCulture)}  {Describe(entry)}"));
            }

            var other = total - accounted > TimeSpan.Zero ? total - accounted : TimeSpan.Zero;
            _logger.Information("{Line}", FormattableString.Invariant($"  {"Other",-16} {other.ToString(format, CultureInfo.InvariantCulture)}"));
            _logger.Information("{Line}", FormattableString.Invariant($"  {"Total",-16} {total.ToString(format, CultureInfo.InvariantCulture)}"));
        }
    }

    public static void Report()
    {
        if (_highestPrediction == 0)
        {
            return;
        }

        _logger.Information(
            "Memory: peaked at {Peak:F1} GB ({Live:F1} GB in use), the highest prediction was {Predicted:F1} GB",
            Math.Max(_highestPeak, Environment.WorkingSet) / _gigabyte,
            _highestLive / _gigabyte,
            _highestPrediction / _gigabyte);
    }

    private static string Describe(StageTime entry)
    {
        return entry.Stage switch
        {
            "Chunk collision" when _triangulatedChunks > 0 => FormattableString.Invariant($"{entry.Items} chunks cached, {_triangulatedChunks} chunks triangulated"),
            "Chunk collision" => FormattableString.Invariant($"{entry.Items} chunks cached"),
            "Triangulation" => FormattableString.Invariant($"{entry.Items} chunks triangulated"),
            "Tile build" => FormattableString.Invariant($"{entry.Items} cells"),
            "Assembly" => FormattableString.Invariant($"{entry.Items} navmeshes"),
            "Assets" => FormattableString.Invariant($"{entry.Items} assets"),
            _ => FormattableString.Invariant($"{entry.Items} items"),
        };
    }

    private static int FittingCount(long[] sorted, int workers, long reserved, long budget)
    {
        var count = 0;
        var bytes = reserved;
        while (count < workers && bytes + sorted[count] <= budget)
        {
            bytes += sorted[count];
            count++;
        }

        return count;
    }

    private static long Baseline()
    {
        var live = GC.GetTotalMemory(true);
        var native = Math.Max(0, Environment.WorkingSet - GC.GetGCMemoryInfo().TotalCommittedBytes);
        return live + native;
    }

    private static long Budget()
    {
        if (MaxBytes is long max)
        {
            return max;
        }

        return (long)((AvailableBytes() + Environment.WorkingSet) * _defaultShare);
    }

    private static long InUse()
    {
        var info = GC.GetGCMemoryInfo();
        var native = Math.Max(0, Environment.WorkingSet - info.TotalCommittedBytes);
        return info.HeapSizeBytes - info.FragmentedBytes + native;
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

    [LibraryImport("libc", EntryPoint = "mallopt")]
    private static partial int Mallopt(int param, int value);

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int MallocTrim(nuint pad);

    private readonly record struct StageTime(string Stage, TimeSpan Elapsed, int Items);

    private sealed class StageScale
    {
        private long _factorBits = BitConverter.DoubleToInt64Bits(1.0);

        public double Factor => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _factorBits));

        public void Observe(long bytes, long estimate)
        {
            if (estimate <= 0)
            {
                return;
            }

            var ratio = Math.Min(4.0, (double)bytes / estimate);
            while (true)
            {
                var current = Interlocked.Read(ref _factorBits);
                if (ratio <= BitConverter.Int64BitsToDouble(current) || Interlocked.CompareExchange(ref _factorBits, BitConverter.DoubleToInt64Bits(ratio), current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class Meter : IDisposable
    {
        private readonly object _gate = new();
        private readonly string _stage;
        private readonly Timer _timer;
        private readonly System.Diagnostics.Stopwatch _stopwatch = System.Diagnostics.Stopwatch.StartNew();
        private readonly int _items;
        private long _peak;
        private long _live;

        public Meter(string stage, int items)
        {
            _stage = stage;
            _items = items;
            Sample();
            _timer = new Timer(_ => Sample(), null, 100, 100);
        }

        public string Note { get; set; } = string.Empty;

        public void Dispose()
        {
            _timer.Dispose();
            Record(_stage, _stopwatch.Elapsed, _items);
            Sample();
            lock (_gate)
            {
                _highestPeak = Math.Max(_highestPeak, _peak);
                _highestLive = Math.Max(_highestLive, _live);
                _logger.Information(
                    "Memory: {Stage} peaked at {Peak:F1} GB ({Live:F1} GB in use){Note}",
                    _stage,
                    _peak / _gigabyte,
                    _live / _gigabyte,
                    Note);
            }
        }

        private void Sample()
        {
            var workingSet = Environment.WorkingSet;
            var inUse = InUse();
            lock (_gate)
            {
                _peak = Math.Max(_peak, workingSet);
                _live = Math.Max(_live, Math.Min(inUse, workingSet));
            }
        }
    }
}

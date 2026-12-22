#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BepuPhysics;
using BepuUtilities;
using BepuUtilities.Memory;
using CommandLine;
using FauFau.Formats;
using Serilog;
using Shared.Collision;
using Shared.Collision.Cache;
using Shared.Collision.Navigation;
using Shared.Collision.Utilities;
using Shared.Collision.ZoneLoading;

namespace CollisionGenerator;

public class Options
{
    [Option('c', "cache-path", Required = true, HelpText = "Output directory for cache files")]
    public string CachePath { get; set; } = null!;

    [Option('m', "maps-path", Required = false, HelpText = "Path to .zone and .gtchunk files")]
    public string? MapsPath { get; set; }

    [Option("chunk-name", Required = false, HelpText = "Process single .gtchunk file by name (without extension)")]
    public string? ChunkName { get; set; }

    [Option("all-chunks", Required = false, HelpText = "Process ALL .gtchunk files in maps/chunks/")]
    public bool AllChunks { get; set; }

    [Option('z', "zone-id", Required = false, Separator = ',', HelpText = "Zone IDs to load, comma separated")]
    public IEnumerable<uint> ZoneIds { get; set; } = [];

    [Option("all-zones", Required = false, HelpText = "Process all chunks for all zones (alias for --all-chunks)")]
    public bool AllZones { get; set; }

    [Option('a', "asset-db-path", Required = false, HelpText = "Path to system/assetdb")]
    public string? AssetDbPath { get; set; }

    [Option("asset-id", Required = false, HelpText = "Process single asset by ID")]
    public string? AssetId { get; set; }

    [Option("all-assets", Required = false, HelpText = "Process ALL .hkx files in assetdb")]
    public bool AllAssets { get; set; }

    [Option("sdb", Required = false, HelpText = "Path to clientdb.sd2, the navmesh bake leaves out the chunks it excludes from pathing")]
    public string? SdbPath { get; set; }

    [Option("movement-blockers", Required = false, HelpText = "Bake the movement blocker collision of the chunks into the navmesh as obstacles")]
    public bool MovementBlockers { get; set; }

    [Option("flyers", Required = false, HelpText = "Also bake the flyer navmesh, for the server's NavMeshFlyers setting")]
    public bool Flyers { get; set; }

    [Option("climbers", Required = false, HelpText = "Also bake the climber navmesh, for the server's NavMeshClimbers setting")]
    public bool Climbers { get; set; }

    [Option("no-split-new-eden", Required = false, HelpText = "Set this if you want the server collision and navmesh for Coral Forest and Sertao to cover both zones simultaneously")]
    public bool NoSplitNewEden { get; set; }

    [Option('j', "jobs", Required = false, Default = 0, HelpText = "Number of parallel jobs (default: CPU count - 2)")]
    public int Jobs { get; set; }

    [Option("max-memory", Required = false, HelpText = "Memory budget in GB, the bake runs fewer items at once to stay within it (default: 75% of the free memory)")]
    public double MaxMemory { get; set; }

    [Option('f', "force", Required = false, HelpText = "Regenerate the cache even if it was already generated with the same options and source files")]
    public bool Force { get; set; }

    [Option("navmesh", Required = false, HelpText = "Bake navmesh for a zone (requires --zone-id)")]
    public bool NavMesh { get; set; }

    [Option("selfTest", Required = false, HelpText = "Run navmesh self-test (requires --zone-id)")]
    public bool SelfTest { get; set; }

    [Option("obj", Required = false, HelpText = "Also export each baked navmesh as OBJ, for viewing in other tools")]
    public bool Obj { get; set; }

    [Option("objYUp", Required = false, HelpText = "Export OBJ in Y-up (Recast space) instead of Z-up (world space)")]
    public bool ObjYUp { get; set; }

    [Option("inputObj", Required = false, HelpText = "Export the raw input geometry as OBJ (large file, for debugging)")]
    public bool InputObj { get; set; }
}

internal static class Program
{
    private static readonly ILogger Logger = Log.ForContext(typeof(Program));

    private static int _failures;

    private static int Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        var parser = new Parser(c =>
        {
            c.CaseInsensitiveEnumValues = true;
            c.IgnoreUnknownArguments = false;
        });

        var result = parser.ParseArguments<Options>(args);

        Options? opts = null;
        bool success = false;

        result.WithParsed(o =>
        {
            opts = o;
            success = true;
        })
        .WithNotParsed(errs =>
         {
            foreach (var e in errs)
            {
                Console.Error.WriteLine($"Error: {e.Tag} - {e.ToString()}");
            }

            PrintUsage();
        });

        if (!success || opts is null)
        {
            return 1;
        }

        return Run(opts);
    }

    private static int Run(Options opts)
    {
        var jobs = opts.Jobs > 0 ? opts.Jobs : Math.Max(1, Environment.ProcessorCount - 2);
        MemoryBudget.MapLargeAllocations();
        if (opts.MaxMemory > 0)
        {
            MemoryBudget.MaxBytes = (long)(opts.MaxMemory * 1024 * 1024 * 1024);
            AppContext.SetData("GCHeapHardLimit", (ulong)MemoryBudget.MaxBytes.Value);
            GC.RefreshMemoryLimit();
        }

        var stopwatch = Stopwatch.StartNew();

        var hasChunkMode = !string.IsNullOrEmpty(opts.ChunkName) || opts.AllChunks;
        var zones = opts.ZoneIds.Distinct().ToArray();
        var hasZoneMode = (zones.Length > 0 || opts.AllZones) && !opts.SelfTest;
        var hasAssetMode = !string.IsNullOrEmpty(opts.AssetId) || opts.AllAssets;
        var hasNavMeshBake = opts.NavMesh;

        if (!hasChunkMode && !hasZoneMode && !hasAssetMode && !opts.NavMesh && !opts.SelfTest)
        {
            Console.Error.WriteLine("Error: No mode selected. Specify at least one: chunk, zone, or asset mode.");
            PrintUsage();
            return 1;
        }

        if (!string.IsNullOrEmpty(opts.ChunkName) && opts.AllChunks)
        {
            Console.Error.WriteLine("Error: --chunk-name and --all-chunks are mutually exclusive.");
            PrintUsage();
            return 1;
        }

        if (zones.Length > 0 && opts.AllZones)
        {
            Console.Error.WriteLine("Error: --zone-id and --all-zones are mutually exclusive.");
            PrintUsage();
            return 1;
        }

        if (!string.IsNullOrEmpty(opts.AssetId) && opts.AllAssets)
        {
            Console.Error.WriteLine("Error: --asset-id and --all-assets are mutually exclusive.");
            PrintUsage();
            return 1;
        }

        if ((hasChunkMode || hasZoneMode || hasNavMeshBake) && string.IsNullOrEmpty(opts.MapsPath))
        {
            Console.Error.WriteLine("Error: --maps-path is required for chunk and zone modes.");
            PrintUsage();
            return 1;
        }

        if (hasAssetMode && string.IsNullOrEmpty(opts.AssetDbPath))
        {
            Console.Error.WriteLine("Error: --asset-db-path is required for asset mode.");
            PrintUsage();
            return 1;
        }

        try
        {
            Directory.CreateDirectory(opts.CachePath);
        }
        catch (Exception e)
        {
            Logger.Error("Cannot create cache path: {Error}", e.Message);
            return 1;
        }

        Logger.Information("Checking the cache in {CachePath}", opts.CachePath);

        var manifest = CacheManifest.FromOptions(opts);
        var previous = CacheManifest.Load(opts.CachePath);
        var reuseChunks = !opts.Force && (previous == null || previous.MapsFingerprint == manifest.MapsFingerprint);
        if (!opts.Force && previous == manifest)
        {
            Logger.Information("Cache in {CachePath} is current, nothing to do", opts.CachePath);
            return 0;
        }

        // Leave no manifest behind, when the cache is incomplete or failed
        CacheManifest.Delete(opts.CachePath);

        // Phase 1: Chunk phase (if --all-chunks or --all-zones)
        if (opts.AllChunks || opts.AllZones)
        {
            Logger.Information("=== CHUNK PHASE: Processing all chunks ===");
            var chunkNames = DiscoverChunks(opts.MapsPath!);
            if (chunkNames.Length == 0)
            {
                Logger.Warning("No .gtchunk files found in {Path}", Path.Combine(opts.MapsPath!, "chunks"));
            }
            else
            {
                Logger.Information("Found {Count} chunk files", chunkNames.Length);
                ProcessChunks(chunkNames, opts.MapsPath!, opts.CachePath, reuseChunks, jobs);
            }
        }
        else if (!string.IsNullOrEmpty(opts.ChunkName))
        {
            Logger.Information("=== CHUNK PHASE: Processing single chunk '{Name}' ===", opts.ChunkName);
            ProcessChunks([opts.ChunkName], opts.MapsPath!, opts.CachePath, reuseChunks, jobs);
        }

        // Phase 2: Zone phase
        if (zones.Length > 0 && !opts.SelfTest)
        {
            Logger.Information("=== ZONE PHASE: Loading zone(s) {ZoneIds} ===", string.Join(", ", zones));
            ProcessZones(zones, opts.MapsPath!, opts.CachePath, reuseChunks, jobs, !opts.NoSplitNewEden, opts.NavMesh && !opts.InputObj, opts.MovementBlockers);
        }

        // Phase 3: Asset phase
        var assetStarted = Stopwatch.GetTimestamp();
        if (!string.IsNullOrEmpty(opts.AssetId))
        {
            Logger.Information("=== ASSET PHASE: Loading asset '{AssetId}' ===", opts.AssetId);
            ProcessSingleAsset(opts.AssetId, opts.AssetDbPath!, opts.CachePath);
            MemoryBudget.Record("Assets", Stopwatch.GetElapsedTime(assetStarted), 1);
        }
        else if (opts.AllAssets)
        {
            Logger.Information("=== ASSET PHASE: Loading all assets ===");
            var assetIds = DiscoverAssets(opts.AssetDbPath!);
            if (assetIds.Length == 0)
            {
                Logger.Warning("No asset files found in {Path}", opts.AssetDbPath!);
            }
            else
            {
                Logger.Information("Found {Count} asset files", assetIds.Length);
                ParallelForEach(assetIds, jobs, (assetId, ct) =>
                {
                    ProcessSingleAsset(assetId, opts.AssetDbPath!, opts.CachePath);
                });
                MemoryBudget.Record("Assets", Stopwatch.GetElapsedTime(assetStarted), assetIds.Length);
            }
        }

        // Phase 4: Navmesh phase
        if (opts.NavMesh || opts.SelfTest)
        {
            if (zones.Length == 0)
            {
                Console.Error.WriteLine("Error: --navmesh and --selfTest require --zone-id.");
                return 1;
            }

            var excluded = opts.NavMesh ? PathingExclusions.Load(opts.SdbPath) : new HashSet<string>();
            foreach (var zoneId in zones)
            {
                if (opts.NavMesh)
                {
                    Logger.Information("=== NAVMESH PHASE: Baking zone {ZoneId} ===", zoneId);
                    NavMeshBaker.Bake(zoneId, opts.MapsPath!, opts.CachePath, opts.Force, jobs, excluded, opts.MovementBlockers, !opts.NoSplitNewEden, NavMeshBuildParams.Enabled(opts.Flyers, opts.Climbers), opts.Obj || opts.ObjYUp, opts.ObjYUp, opts.InputObj);
                }

                if (opts.SelfTest)
                {
                    Logger.Information("=== NAVMESH PHASE: Self-test zone {ZoneId} ===", zoneId);
                    NavMeshBaker.SelfTest(zoneId, opts.CachePath, NavMeshBuildParams.Enabled(opts.Flyers, opts.Climbers));
                }
            }
        }

        Logger.Information("=== Summary ===");
        _failures += NavMeshBaker.Failures;
        MemoryBudget.Summarize(stopwatch.Elapsed);
        MemoryBudget.Report();

        if (_failures > 0)
        {
            Logger.Error("{Failures} item(s) failed, the cache is incomplete", _failures);
            return 1;
        }

        manifest.Save(opts.CachePath);
        Logger.Information("Done.");
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(@"
Usage: CollisionGenerator [options]

Required:
  --cache-path, -c       Output directory for cache files (REQUIRED)

Chunk mode (requires --maps-path):
  --maps-path, -m        Path to .zone and .gtchunk files
  --chunk-name           Process a single .gtchunk file by name (without extension)
  --all-chunks           Process ALL .gtchunk files in maps/chunks/
  Note: --chunk-name and --all-chunks are mutually exclusive

Zone mode (requires --maps-path):
  --maps-path, -m        Path to .zone and .gtchunk files
  --zone-id, -z          Load zones by ID, comma separated (-z 448,1030); chunks the zones share are built once
  --all-zones            Process all chunks for all zones (alias for --all-chunks)
  Note: --zone-id and --all-zones are mutually exclusive

Asset mode (requires --asset-db-path):
  --asset-db-path, -a    Path to system/assetdb
  --asset-id             Process a single asset by ID
  --all-assets           Process ALL .hkx files in assetdb
  Note: --asset-id and --all-assets are mutually exclusive

Navmesh mode (requires --zone-id):
  --navmesh           Bake navmesh for the zone
  --selfTest          Run navmesh self-test (pathfinding sanity check)
  --obj               Also export each navmesh as OBJ (debugging, NavView reads the .nav files)
  --objYUp            Export OBJ in Y-up (Recast space) for use in Recast Demo, implies --obj
  --inputObj          Also export raw input geometry OBJ (large, for debugging)

Other:
  --jobs, -j             Number of parallel jobs (default: CPU count - 2), the peak memory grows with it
  --max-memory           Memory budget in GB (default: 75% of the free memory), fewer items run at once to stay within it
  --force, -f            Regenerate the cache even if it was already generated with the same options and source files

Examples:
  # Process a single chunk
  CollisionGenerator -c ./cache -m ./maps --chunk-name chunk_001

  # Process all chunks
  CollisionGenerator -c ./cache -m ./maps --all-chunks

  # Load a single zone
  CollisionGenerator -c ./cache -m ./maps -z 1

  # Process all zones (alias for --all-chunks)
  CollisionGenerator -c ./cache -m ./maps --all-zones

  # Process a single asset
  CollisionGenerator -c ./cache -a ./assetdb --asset-id 12345

  # Process all assets
  CollisionGenerator -c ./cache -a ./assetdb --all-assets

  # Process all zones AND all assets
  CollisionGenerator -c ./cache -m ./maps --all-zones -a ./assetdb --all-assets

  # Bake navmesh for a zone
  CollisionGenerator -c ./cache -m ./maps -z 1 --navmesh

  # Bake navmeshes for several zones in one run
  CollisionGenerator -c ./cache -m ./maps -z 448,1030,162 --navmesh

  # Run navmesh self-test
  CollisionGenerator -c ./cache -z 1 --selfTest
");
    }

    private static string[] DiscoverChunks(string mapsPath)
    {
        var chunksDir = Path.Combine(mapsPath, "chunks");
        if (!Directory.Exists(chunksDir))
        {
            return [];
        }

        return Directory.GetFiles(chunksDir, "*.gtchunk")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(n => n)
            .ToArray();
    }

    private static string[] DiscoverAssets(string assetDbPath)
    {
        if (!Directory.Exists(assetDbPath))
        {
            return [];
        }

        var result = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(assetDbPath))
        {
            var dirName = Path.GetFileName(dir);
            if (dirName.All(char.IsDigit))
            {
                var hkxFiles = Directory.GetFiles(dir, "*.hkx", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive });
                foreach (var file in hkxFiles)
                {
                    var assetId = Path.GetFileNameWithoutExtension(file);
                    result.Add(assetId);
                }
            }
        }

        return result.OrderBy(a => a).ToArray();
    }

    private static void ProcessChunks(string[] chunkNames, string mapsPath, string cachePath, bool reuse, int jobs, bool triangulate = false, bool movementBlockers = false)
    {
        var pending = reuse
            ? chunkNames.Where(name => !ChunkCache.IsCurrent(ChunkCache.GetCachePath(cachePath, name))).ToArray()
            : chunkNames;
        Logger.Information("Chunks: {Current} current, {Pending} to generate", chunkNames.Length - pending.Length, pending.Length);

        var failed = MemoryBudget.Run(
            "Chunk collision",
            pending,
            name =>
            {
                var file = new FileInfo(Path.Combine(mapsPath, "chunks", $"{name}.gtchunk"));
                return MemoryBudget.ChunkBytes(file.Exists ? file.Length : 0);
            },
            jobs,
            TaskScheduler.Default,
            name => ProcessSingleChunk(name, mapsPath, cachePath, triangulate, movementBlockers));
        _failures += failed;
    }

    private static void ProcessSingleChunk(string label, string mapsPath, string cachePath, bool triangulate, bool movementBlockers)
    {
        var pool = new BufferPool();
        var sim = Simulation.Create(pool, new NarrowPhaseCallbacks(), new PoseIntegratorCallbacks(new Vector3(0, 0, -8)), new SolveDescription(8, 1));

        try
        {
            var gtchunkPath = Path.Combine(mapsPath, "chunks", $"{label}.gtchunk");
            Logger.Information("Processing chunk: {Label} ({Path})", label, gtchunkPath);

            var statics = ChunkProcessor.ProcessChunk(gtchunkPath, cachePath, sim, pool, null, true);
            Logger.Information("Chunk {Label}: Processed {Count} static descriptions", label, statics.Length);
            if (triangulate)
            {
                NavMeshBaker.TriangulateChunk(label, gtchunkPath, cachePath, sim, pool, statics, movementBlockers);
                MemoryBudget.AddTriangulatedChunk();
            }

            MemoryBudget.ReportItemBytes((long)pool.GetTotalAllocatedByteCount());
        }
        catch (Exception e) when (!MemoryExceptions.IsOutOfMemory(e))
        {
            Interlocked.Increment(ref _failures);
            Logger.Error("Failed to process chunk {Label}: {Error}", label, e.Message);
        }
        finally
        {
            sim.Dispose();
            pool.Clear();
        }
    }

    private static void ProcessZones(uint[] zoneIds, string mapsPath, string cachePath, bool reuse, int jobs, bool splitNewEden, bool triangulate, bool movementBlockers)
    {
        var chunkNames = new List<string>();
        foreach (var zoneId in zoneIds)
        {
            var names = ZoneChunkNames(zoneId, mapsPath, splitNewEden);
            var shared = names.Count(chunkNames.Contains);
            Logger.Information("Zone {ZoneId}: found {Count} chunks, {Shared} of them already listed for an earlier zone", zoneId, names.Length, shared);
            chunkNames.AddRange(names.Where(name => !chunkNames.Contains(name)));
        }

        if (chunkNames.Count > 0)
        {
            ProcessChunks([.. chunkNames], mapsPath, cachePath, reuse, jobs, triangulate, movementBlockers);
        }
    }

    private static string[] ZoneChunkNames(uint zoneId, string mapsPath, bool splitNewEden)
    {
        var zoneFilePath = Path.Combine(mapsPath, $"{zoneId}.zone");
        if (!File.Exists(zoneFilePath))
        {
            Interlocked.Increment(ref _failures);
            Logger.Error("Zone file not found: {Path}", zoneFilePath);
            return [];
        }

        try
        {
            var zone = new Zone();
            zone.Read(zoneFilePath);
            if (zone.Magic != "ZONE" || zone.Root?.Id != WorldLayerIds.ZoneRoot)
            {
                Interlocked.Increment(ref _failures);
                Logger.Error("Invalid zone root layer for zone {ZoneId}", zoneId);
                return [];
            }

            return ChunkOriginCalculator.ExtractChunks(zone, zoneId, splitNewEden).Select(chunkRef => chunkRef.Name).Distinct().ToArray();
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failures);
            Logger.Error("Failed to load zone {ZoneId}: {Error}", zoneId, e.Message);
            return [];
        }
    }

    private static void ProcessSingleAsset(string assetId, string assetDbPath, string cachePath)
    {
        var pool = new BufferPool();
        var disp = new ThreadDispatcher(1);
        var sim = Simulation.Create(pool, new NarrowPhaseCallbacks(), new PoseIntegratorCallbacks(new Vector3(0, 0, -8)), new SolveDescription(8, 1));

        try
        {
            Logger.Information("Loading asset: {AssetId}", assetId);
            var loader = new RigidBodyLoader(sim, pool, disp, assetDbPath, cachePath);
            var statics = loader.Load(assetId);
            Logger.Information("Asset {AssetId}: Loaded {Count} static descriptions", assetId, statics.Length);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failures);
            Logger.Error("Failed to load asset {AssetId}: {Error}", assetId, e.Message);
        }
        finally
        {
            sim.Dispose();
            pool.Clear();
            disp.Dispose();
        }
    }

    private static void ParallelForEach<T>(T[] items, int maxDegree, Action<T, CancellationToken> action)
    {
        var cts = new CancellationTokenSource();
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegree,
            CancellationToken = cts.Token
        };

        try
        {
            Parallel.ForEach(items, options, item =>
            {
                action(item, cts.Token);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failures);
            Logger.Error("Parallel processing failed: {Error}", e.Message);
            cts.Cancel();
        }
    }
}

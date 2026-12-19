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

    [Option('z', "zone-id", Required = false, HelpText = "Load single zone by ID")]
    public uint? ZoneId { get; set; }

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

    [Option('f', "force", Required = false, HelpText = "Regenerate the cache even if it was already generated with the same options and source files")]
    public bool Force { get; set; }

    [Option("navmesh", Required = false, HelpText = "Bake navmesh for a zone (requires --zone-id)")]
    public bool NavMesh { get; set; }

    [Option("selfTest", Required = false, HelpText = "Run navmesh self-test (requires --zone-id)")]
    public bool SelfTest { get; set; }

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

        var stopwatch = Stopwatch.StartNew();
        var chunkTime = TimeSpan.Zero;
        var zoneTime = TimeSpan.Zero;
        var assetTime = TimeSpan.Zero;

        var hasChunkMode = !string.IsNullOrEmpty(opts.ChunkName) || opts.AllChunks;
        var hasZoneMode = (opts.ZoneId.HasValue || opts.AllZones) && !opts.SelfTest;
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

        if (opts.ZoneId.HasValue && opts.AllZones)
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

        chunkTime = stopwatch.Elapsed;
        stopwatch.Restart();

        // Phase 2: Zone phase
        if (opts.ZoneId.HasValue && !opts.SelfTest)
        {
            Logger.Information("=== ZONE PHASE: Loading zone {ZoneId} ===", opts.ZoneId.Value);
            ProcessSingleZone(opts.ZoneId.Value, opts.MapsPath!, opts.CachePath, reuseChunks, jobs, !opts.NoSplitNewEden);
        }

        zoneTime = stopwatch.Elapsed;
        stopwatch.Restart();

        // Phase 3: Asset phase
        if (!string.IsNullOrEmpty(opts.AssetId))
        {
            Logger.Information("=== ASSET PHASE: Loading asset '{AssetId}' ===", opts.AssetId);
            ProcessSingleAsset(opts.AssetId, opts.AssetDbPath!, opts.CachePath);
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
            }
        }

        assetTime = stopwatch.Elapsed;
        stopwatch.Restart();

        // Phase 4: Navmesh phase
        if (opts.NavMesh || opts.SelfTest)
        {
            if (!opts.ZoneId.HasValue)
            {
                Console.Error.WriteLine("Error: --navmesh and --selfTest require --zone-id.");
                return 1;
            }

            if (opts.NavMesh)
            {
                Logger.Information("=== NAVMESH PHASE: Baking zone {ZoneId} ===", opts.ZoneId.Value);
                NavMeshBaker.Bake(opts.ZoneId.Value, opts.MapsPath!, opts.CachePath, opts.Force, jobs, PathingExclusions.Load(opts.SdbPath), opts.MovementBlockers, !opts.NoSplitNewEden, NavMeshBuildParams.Enabled(opts.Flyers, opts.Climbers), opts.ObjYUp, opts.InputObj);
            }

            if (opts.SelfTest)
            {
                Logger.Information("=== NAVMESH PHASE: Self-test zone {ZoneId} ===", opts.ZoneId.Value);
                NavMeshBaker.SelfTest(opts.ZoneId.Value, opts.CachePath, NavMeshBuildParams.Enabled(opts.Flyers, opts.Climbers));
            }
        }

        var navmeshTime = stopwatch.Elapsed;
        stopwatch.Stop();

        Logger.Information("=== Summary ===");
        Logger.Information("  Chunk phase: {Elapsed}", chunkTime);
        Logger.Information("  Zone phase:  {Elapsed}", zoneTime);
        Logger.Information("  Asset phase: {Elapsed}", assetTime);
        Logger.Information("  Navmesh phase: {Elapsed}", navmeshTime);
        Logger.Information("  Total:         {Elapsed}", chunkTime + zoneTime + assetTime + navmeshTime);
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
  --zone-id, -z          Load a single zone by ID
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
  --objYUp            Export OBJ in Y-up (Recast space) for use in Recast Demo
  --inputObj          Also export raw input geometry OBJ (large, for debugging)

Other:
  --jobs, -j             Number of parallel jobs (default: CPU count - 2), the peak memory grows with it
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
                var hkxFiles = Directory.GetFiles(dir, "*.hkx");
                foreach (var file in hkxFiles)
                {
                    var assetId = Path.GetFileNameWithoutExtension(file);
                    result.Add(assetId);
                }
            }
        }

        return result.OrderBy(a => a).ToArray();
    }

    private static void ProcessChunks(string[] chunkNames, string mapsPath, string cachePath, bool reuse, int jobs)
    {
        var pending = reuse
            ? chunkNames.Where(name => !ChunkCache.IsCurrent(ChunkCache.GetCachePath(cachePath, name))).ToArray()
            : chunkNames;
        Logger.Information("Chunks: {Current} current, {Pending} to generate", chunkNames.Length - pending.Length, pending.Length);

        var costs = pending
            .Select(name => new FileInfo(Path.Combine(mapsPath, "chunks", $"{name}.gtchunk")))
            .Select(file => MemoryBudget.ChunkBytes(file.Exists ? file.Length : 0))
            .ToArray();
        MemoryBudget.Check("Chunk collision", costs, jobs);

        ParallelForEach(pending, jobs, (name, ct) => ProcessSingleChunk(name, mapsPath, cachePath));
    }

    private static void ProcessSingleChunk(string label, string mapsPath, string cachePath)
    {
        var pool = new BufferPool();
        var disp = new ThreadDispatcher(1);
        var sim = Simulation.Create(pool, new NarrowPhaseCallbacks(), new PoseIntegratorCallbacks(new Vector3(0, 0, -8)), new SolveDescription(8, 1));

        try
        {
            var gtchunkPath = Path.Combine(mapsPath, "chunks", $"{label}.gtchunk");
            Logger.Information("Processing chunk: {Label} ({Path})", label, gtchunkPath);

            var statics = ChunkProcessor.ProcessChunk(gtchunkPath, cachePath, sim, pool, disp, true);
            Logger.Information("Chunk {Label}: Processed {Count} static descriptions", label, statics.Length);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failures);
            Logger.Error("Failed to process chunk {Label}: {Error}", label, e.Message);
        }
        finally
        {
            sim.Dispose();
            pool.Clear();
            disp.Dispose();
        }
    }

    private static void ProcessSingleZone(uint zoneId, string mapsPath, string cachePath, bool reuse, int jobs, bool splitNewEden)
    {
        Logger.Information("Loading zone: {ZoneId}", zoneId);

        var zoneFilePath = Path.Combine(mapsPath, $"{zoneId}.zone");
        if (!File.Exists(zoneFilePath))
        {
            Interlocked.Increment(ref _failures);
            Logger.Error("Zone file not found: {Path}", zoneFilePath);
            return;
        }

        try
        {
            var zone = new Zone();
            zone.Read(zoneFilePath);
            if (zone.Magic != "ZONE" || zone.Root?.Id != WorldLayerIds.ZoneRoot)
            {
                Interlocked.Increment(ref _failures);
                Logger.Error("Invalid zone root layer for zone {ZoneId}", zoneId);
                return;
            }

            var chunkRefs = ChunkOriginCalculator.ExtractChunks(zone, zoneId, splitNewEden);
            Logger.Information("Zone {ZoneId}: found {Count} chunks to process", zoneId, chunkRefs.Length);

            var chunkNames = chunkRefs.Select(ref_ => ref_.Name).Distinct().ToArray();
            ProcessChunks(chunkNames, mapsPath, cachePath, reuse, jobs);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failures);
            Logger.Error("Failed to load zone {ZoneId}: {Error}", zoneId, e.Message);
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

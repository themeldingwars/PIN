#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Shared.Collision.Cache;
using Shared.Collision.Navigation;
using Shared.Collision.ZoneLoading;

namespace CollisionGenerator;

public sealed record CacheManifest(
    int FormatVersion,
    string? ChunkName,
    bool AllChunks,
    string? ZoneIds,
    string? AssetId,
    bool AllAssets,
    string? MapsFingerprint,
    string? AssetDbFingerprint,
    string? NavMeshParamsHash,
    string? CacheFormats,
    bool NavMesh)
{
    private const string _fileName = "manifest.json";
    private const int _currentFormatVersion = 2;

    private static readonly JsonSerializerOptions _serializerOptions = new() { WriteIndented = true };

    public static CacheManifest FromOptions(Options opts)
    {
        // Baking settings live in code, not on the command line, so they have to be part of the
        // manifest or a parameter change would leave a cached navmesh looking up to date.
        var navMeshParamsHash = NavMeshMetadata.CurrentFormatVersion.ToString(CultureInfo.InvariantCulture) + ':' + string.Join(',', NavMeshBuildParams.Enabled(opts.Flyers, opts.Climbers).Select(p => p.ComputeHash().ToString(CultureInfo.InvariantCulture)));
        navMeshParamsHash += FormattableString.Invariant($":islands{NavIslands.FormatVersion}");

        if (!string.IsNullOrEmpty(opts.SdbPath) && File.Exists(opts.SdbPath))
        {
            var sdb = new FileInfo(opts.SdbPath);
            navMeshParamsHash += FormattableString.Invariant($":{sdb.Length}:{sdb.LastWriteTimeUtc.Ticks}");
        }

        if (opts.MovementBlockers)
        {
            navMeshParamsHash += ":blockers";
        }

        if (opts.ZoneIds.Any(NewEdenSplit.Applies) && !opts.NoSplitNewEden)
        {
            navMeshParamsHash += ":splitneweden1";
        }

        return new CacheManifest(
            _currentFormatVersion,
            opts.ChunkName,
            opts.AllChunks || opts.AllZones,
            opts.ZoneIds.Any() ? string.Join(',', opts.ZoneIds.Distinct().Order()) : null,
            opts.AssetId,
            opts.AllAssets,
            Fingerprint(opts.MapsPath),
            Fingerprint(opts.AssetDbPath),
            navMeshParamsHash,
            FormattableString.Invariant($"chunks {ChunkCache.FormatVersion}, rigid bodies {RigidBodyCache.FormatVersion}, navmesh {NavMeshMetadata.CurrentFormatVersion}"),
            opts.NavMesh);
    }

    public static CacheManifest? Load(string cachePath)
    {
        var path = Path.Combine(cachePath, _fileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<CacheManifest>(File.ReadAllText(path));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void Delete(string cachePath)
    {
        File.Delete(Path.Combine(cachePath, _fileName));
    }

    public void Save(string cachePath)
    {
        File.WriteAllText(Path.Combine(cachePath, _fileName), JsonSerializer.Serialize(this, _serializerOptions));
    }

    private static string? Fingerprint(string? directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        // Cheap fingerprint of a directory tree: file count, total size and newest write time.
        var count = 0;
        var totalSize = 0L;
        var newest = 0L;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            count++;
            totalSize += file.Length;
            newest = Math.Max(newest, file.LastWriteTimeUtc.Ticks);
        }

        return FormattableString.Invariant($"{count}:{totalSize}:{newest}");
    }
}

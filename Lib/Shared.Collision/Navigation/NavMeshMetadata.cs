using System.IO;
using System.Text.Json;

namespace Shared.Collision.Navigation;

/// <summary>
///     Sidecar written next to a baked navmesh recording the settings it was baked with. The game
///     server compares <see cref="ParamsHash" /> against the current <see cref="NavMeshBuildParams" />
///     and refuses to load a navmesh that no longer matches, so changing a bake parameter can never
///     silently leave a stale <c>.nav</c> in the cache.
/// </summary>
public sealed record NavMeshMetadata
{
    /// <summary>File name suffix appended to the file stem, e.g. <c>1003.nav.meta</c> or <c>1003.large.nav.meta</c>.</summary>
    public const string Suffix = ".nav.meta";

    /// <summary>Bumped when the layout of the <c>.nav</c> itself changes, so older files are rejected.</summary>
    public const int CurrentFormatVersion = 4;

    private static readonly JsonSerializerOptions _serializerOptions = new() { WriteIndented = true };

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    /// <summary>The <see cref="NavMeshBuildParams.ComputeHash" /> the mesh was baked with.</summary>
    public long ParamsHash { get; init; }

    public long InputStamp { get; init; }

    public uint ZoneId { get; init; }

    public int TileCount { get; init; }

    public int PolyCount { get; init; }

    public int DetailTriCount { get; init; }

    public float OriginX { get; init; }

    public float OriginY { get; init; }

    public float OriginZ { get; init; }

    public float TileSize { get; init; }

    public int MaxTiles { get; init; }

    public int MaxPolys { get; init; }

    public int CellsX { get; init; }

    public int CellsY { get; init; }

    public DateTime BuiltUtc { get; init; }

    public static string PathFor(string navmeshDirectory, string fileStem)
    {
        return Path.Combine(navmeshDirectory, $"{fileStem}{Suffix}");
    }

    public void Save(string navmeshDirectory, string fileStem)
    {
        File.WriteAllText(PathFor(navmeshDirectory, fileStem), JsonSerializer.Serialize(this, _serializerOptions));
    }

    /// <summary>Reads the sidecar, or null when it is missing or unreadable (an untracked bake).</summary>
    public static NavMeshMetadata? Load(string navmeshDirectory, string fileStem)
    {
        var path = PathFor(navmeshDirectory, fileStem);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<NavMeshMetadata>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>True when this sidecar describes a mesh baked with exactly these parameters.</summary>
    public bool IsCurrentFor(NavMeshBuildParams parameters)
    {
        return FormatVersion == CurrentFormatVersion && ParamsHash == parameters.ComputeHash();
    }
}

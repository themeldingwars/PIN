using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.dbzonemetadata;
using Shared.Content.Zones;

namespace GameServer.Systems.Thumping;

/// <summary>
///     A resource area (a vein): a circle with a node type, what <c>FoundResourceAreas</c> sends and what a scan or a
///     thumper inside it gets. The seed fixes its composition, so a spot always reports and pays the same.
/// </summary>
public sealed record ResourceArea(Vector2 Center, float Radius, uint Seed, uint NodeType)
{
    /// <summary>0 at the center, 1 at the edge, beyond 1 outside.</summary>
    public float EdgeFraction(Vector3 position) => Vector2.Distance(Center, new Vector2(position.X, position.Y)) / Radius;

    public bool Contains(Vector3 position) => EdgeFraction(position) <= 1;
}

/// <summary>One resource of a spot: its share of a thumper's capacity in percent and its quality.</summary>
public readonly record struct DepositShare(uint ItemId, float Percent, ushort Quality);

/// <summary>
///     The resource areas of a zone. Which areas the zones had was live server data and is lost (no client table, no
///     recording has a <c>FoundResourceAreas</c>), so they're made up the same way every run, as in Arcfield. Every number
///     is a guess unless it says otherwise:
///     <list type="bullet">
///         <item>Circles of 225 m: "veins are 225 m in radius" (forums, 1.x).</item>
///         <item>
///             Sparse, about every other cell of a jittered 600 m grid: in 1.6 most thumps hit no vein (every recorded
///             Sertao thump had node type 20), 1.7's veins were "in a few fixed spots".
///         </item>
///         <item>
///             Crystite only, 1.6 switched minerals off for good: the SDB's "Crystite Only" node types by the nearest
///             outpost's level band (242 below level 20, 243 below 30, 244 above), every sixth the rare 241.
///         </item>
///         <item>None inside an outpost's radius.</item>
///     </list>
///     A thumped area runs dry (forums): a full thumper takes a fifth of its richness, which comes back at a quarter an
///     hour.
/// </summary>
public sealed class ResourceAreas
{
    /// <summary>Crystite, the only thing 1.7 thumpers paid.</summary>
    public const uint Crystite = 10;

    /// <summary>"Default, Thumper Sifted Earth", 1 % Useless Dirt, recorded for every 1.6 Sertao thump.</summary>
    public const uint DefaultNodeType = 20;

    private const float AreaRadius = 225;
    private const float GridSpacing = 600;
    private const float Jitter = 200;
    private const double Density = 0.5;
    private const float Margin = 400;
    private const int RareEvery = 6;
    private const float DepletionPerThump = 0.2f;
    private const float RecoveryPerHour = 0.25f;
    private const float MinRichness = 0.2f;

    private readonly Dictionary<ResourceArea, (float Richness, ulong At)> _depletion = [];
    private readonly Dictionary<uint, (ulong Owner, Vector3 Position)> _scans = [];
    private uint _lastScanId;

    private ResourceAreas(IReadOnlyList<ResourceArea> areas) => Areas = areas;

    public IReadOnlyList<ResourceArea> Areas { get; }

    /// <summary>The areas of a zone, laid out from its outposts and their level bands.</summary>
    public static ResourceAreas For(uint zoneId, IReadOnlyList<ZoneOutpost> outposts)
    {
        if (outposts.Count == 0)
        {
            return new ResourceAreas([]);
        }

        var min = new Vector2(outposts.Min(o => o.Position.X), outposts.Min(o => o.Position.Y)) - new Vector2(Margin);
        var max = new Vector2(outposts.Max(o => o.Position.X), outposts.Max(o => o.Position.Y)) + new Vector2(Margin);
        var random = new Random(unchecked((int)(zoneId * 2654435761u)));
        var areas = new List<ResourceArea>();
        for (var y = min.Y; y <= max.Y; y += GridSpacing)
        {
            for (var x = min.X; x <= max.X; x += GridSpacing)
            {
                // Every grid point rolls the same numbers whether it gets an area or not, so the layout stays put
                var take = random.NextDouble() < Density;
                var center = new Vector2(x + (((random.NextSingle() * 2) - 1) * Jitter), y + (((random.NextSingle() * 2) - 1) * Jitter));
                var seed = (uint)random.Next() ^ ((uint)random.Next() << 1);
                if (!take || outposts.Any(o => Vector2.Distance(center, new Vector2(o.Position.X, o.Position.Y)) < o.Radius))
                {
                    continue;
                }

                var rare = (areas.Count + 1) % RareEvery == 0;
                areas.Add(new ResourceArea(center, AreaRadius, seed, rare ? 241u : NodeTypeFor(BandMin(outposts, center))));
            }
        }

        return new ResourceAreas(areas);
    }

    /// <summary>The area a spot is in, the one whose center is nearest when several overlap, null outside every area.</summary>
    public ResourceArea At(Vector3 position) => Areas.Where(a => a.Contains(position)).MinBy(a => a.EdgeFraction(position));

    /// <summary>The areas whose edge comes within <paramref name="range" /> of a spot.</summary>
    public IEnumerable<ResourceArea> Near(Vector3 position, float range) =>
        Areas.Where(a => Vector2.Distance(a.Center, new Vector2(position.X, position.Y)) <= a.Radius + range);

    /// <summary>
    ///     What a spot holds of value: the Crystite share of its area's node type, rolled within the center and edge ranges
    ///     from the area's seed and times what the area has left. Outside every area node type 20 and nothing.
    /// </summary>
    public (uint NodeType, IReadOnlyList<DepositShare> Shares) Deposit(Vector3 position, ulong now)
    {
        if (At(position) is not { } area)
        {
            return (DefaultNodeType, []);
        }

        var richness = Richness(area, now);
        var shares = Sample(SDBInterface.GetResourceNodeTypeResources(area.NodeType), area.EdgeFraction(position), new Random(unchecked((int)area.Seed)));
        return (area.NodeType, [.. shares.Where(s => s.ItemId == Crystite).Select(s => s with { Percent = s.Percent * richness })]);
    }

    /// <summary>Keeps a scan the client was told about, its id counts up from 1 (ours, no recording has one).</summary>
    public uint AddScan(ulong owner, Vector3 position)
    {
        _scans[++_lastScanId] = (owner, position);
        return _lastScanId;
    }

    /// <summary>
    ///     The owner's scan a thumper uses, 0 for none: the client hides the scan reports within 8 m of a thumper when its
    ///     status changes (ResourceScans.lua), so a thumper on a scanned spot is taken to use that scan (Arcfield's reading).
    /// </summary>
    public uint TakeScan(ulong owner, Vector3 position)
    {
        var scan = _scans.Where(s => s.Value.Owner == owner && Vector2.Distance(new Vector2(s.Value.Position.X, s.Value.Position.Y), new Vector2(position.X, position.Y)) <= 8)
                         .Select(s => s.Key)
                         .FirstOrDefault();
        _scans.Remove(scan);
        return scan;
    }

    /// <summary>A thumper left the area with <paramref name="progress" /> of its capacity, it has less left.</summary>
    public void Deplete(ResourceArea area, ulong now, float progress) =>
        _depletion[area] = (Math.Max(MinRichness, Richness(area, now) - (DepletionPerThump * Math.Clamp(progress, 0, 1))), now);

    private float Richness(ResourceArea area, ulong now)
    {
        if (!_depletion.TryGetValue(area, out var depleted))
        {
            return 1;
        }

        var hours = (now - depleted.At) / 3_600_000f;
        return Math.Min(1, depleted.Richness + (hours * RecoveryPerHour));
    }

    // Each share between the low and high of its center range at the center and of its edge range at the edge, the quality
    // within its range. That the live server rolled evenly within them is a guess.
    private static List<DepositShare> Sample(IReadOnlyList<ResourceNodeTypeResource> resources, float edgeFraction, Random random)
    {
        var t = Math.Clamp(edgeFraction, 0, 1);
        var shares = new List<DepositShare>(resources.Count);
        foreach (var resource in resources)
        {
            var low = resource.CenterLow + ((resource.EdgeLow - (float)resource.CenterLow) * t);
            var high = resource.CenterHigh + ((resource.EdgeHigh - (float)resource.CenterHigh) * t);
            if (high < low)
            {
                (low, high) = (high, low);
            }

            var percent = low + (random.NextSingle() * (high - low));
            var quality = random.Next((int)Math.Min(resource.ItemQualityLow, resource.ItemQualityHigh), (int)Math.Max(resource.ItemQualityLow, resource.ItemQualityHigh) + 1);
            if (percent > 0)
            {
                shares.Add(new DepositShare(resource.ItemId, percent, (ushort)Math.Clamp(quality, 0, ushort.MaxValue)));
            }
        }

        return shares;
    }

    private static uint NodeTypeFor(byte level) => level switch
    {
        < 20 => 242,
        < 30 => 243,
        _ => 244,
    };

    private static byte BandMin(IReadOnlyList<ZoneOutpost> outposts, Vector2 center)
    {
        var nearest = outposts.Where(o => o.LevelBandId != 0)
                              .MinBy(o => Vector2.DistanceSquared(new Vector2(o.Position.X, o.Position.Y), center));
        return nearest == null ? (byte)1 : SDBInterface.GetLevelBand(nearest.LevelBandId)?.Min ?? 1;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GameServer.StaticDB;
using Shared.Content.Zones;

namespace GameServer.Systems.Thumping;

/// <summary>
///     What the live servers derived from the beacon and the spot: the level of the area and the thumper's health. Checked
///     against the thumpers of the 1.6 and 1.7 replays and the one in the 1962 replays, see GAMEPLAY-PLAN.md "Thumping".
/// </summary>
public static class ThumperRules
{
    // The SDB has no personal/squad flag, only the names, "Squad Thumper" and its Tiki copies
    private static readonly HashSet<uint> _squadBeacons = [33950, 33951, 33955, 33960, 33961, 33971, 33972, 33973];

    public static bool IsSquad(uint beaconId) => _squadBeacons.Contains(beaconId);

    /// <summary>
    ///     How much a full thumper brings up: 250 (personal) or 300 (squad), 25 more each tier above the Stock one. Every
    ///     thumper item's description in the SDB says so, Personal III 325, Squad III 375.
    /// </summary>
    public static uint Capacity(uint beaconId)
    {
        var tier = SDBInterface.GetResourceNodeBeacon(beaconId)?.Tier ?? 1;
        return (IsSquad(beaconId) ? 300u : 250u) + (25u * (uint)Math.Max(0, tier - 1));
    }

    /// <summary>The level band of the nearest outpost, null in a zone without outposts.</summary>
    public static (byte Min, byte Max)? AreaLevels(IEnumerable<ZoneOutpost> outposts, Vector3 position)
    {
        var nearest = outposts
                      .Where(o => o.LevelBandId != 0)
                      .MinBy(o => Vector2.DistanceSquared(new Vector2(o.Position.X, o.Position.Y), new Vector2(position.X, position.Y)));
        var band = nearest == null ? null : SDBInterface.GetLevelBand(nearest.LevelBandId);
        return band == null ? null : (band.Min, band.Max);
    }

    /// <summary>
    ///     50 times (personal) or 70 times (squad) the monster health of the level, whatever the tier. E.g. 379'950 for a
    ///     Personal III at Stonewall (level 27 to 28) in 1962, 1.6 matches with its own MonsterScaling.
    /// </summary>
    public static uint MaxHealth(uint beaconId, byte level)
    {
        var scaling = SDBInterface.GetMonsterScaling(Math.Max(level, (byte)1));
        var unit = scaling?.Health ?? 100u;
        return (IsSquad(beaconId) ? 70u : 50u) * unit;
    }
}

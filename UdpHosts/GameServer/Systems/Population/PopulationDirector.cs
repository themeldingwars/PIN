using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Systems.Ai;
using GameServer.Systems.Thumping;
using Serilog;
using Shared.Content;
using Shared.Content.Spawns;
using Shared.Content.Zones;

namespace GameServer.Systems.Population;

/// <summary>
///     Keeps the zone's spawn regions at their population. A region only has NPCs while a player is near, so the number of
///     NPCs follows the players and not the size of the map. Killed groups respawn after their table's delay, also while
///     nobody is near.
/// </summary>
public sealed class PopulationDirector
{
    private const ulong _tickIntervalMs = 1000;

    // Room left between two bodies. Bodies that start inside each other get thrown into the air by the physics.
    private const float _memberGap = 1f;
    private const int _placementAttempts = 10;

    // How far a wave's spot may move to land on the navmesh
    private const float _spotSearch = 7f;

    // How far below and above a polygon's points the navmesh search reaches, hills inside the polygon included
    private const float _polygonNavMeshSearch = 50f;

    // A group this big gets no more help, a Herdmaster calling every minute would grow its herd forever
    private const int _maxGroupSize = 12;

    // Room a lair takes up, it still stands for a moment while its creatures come out
    private const float _lairRadius = 3f;

    private readonly Shard _shard;
    private readonly ILogger _logger;
    private readonly Random _random = new();
    private readonly Dictionary<string, RegionState> _regions = new();
    private readonly List<LairGroup> _lairGroups = [];
    private ulong _lastTick;
    private bool _started;

    public PopulationDirector(Shard shard)
    {
        _shard = shard;
        _logger = shard.Logger.ForContext<PopulationDirector>();
    }

    public IReadOnlyCollection<RegionState> Regions => _regions.Values;

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        // Starts with the first real tick, like the zone entities
        if (currentTime == 0 || currentTime < _lastTick + _tickIntervalMs)
        {
            return;
        }

        _lastTick = currentTime;
        if (!_started)
        {
            if (!_shard.Settings.LoadZoneEntities)
            {
                return;
            }

            _started = true;
            foreach (var region in _shard.Content.Regions)
            {
                Add(region);
            }
        }

        var players = _shard.Clients.Values
            .Where(client => client.CanReceiveGSS && client.CharacterEntity != null)
            .Select(client => client.CharacterEntity.Position)
            .ToList();

        foreach (var state in _regions.Values)
        {
            Update(state, players, currentTime);
        }

        UpdateLairGroups(players, currentTime);
    }

    public bool Respawn(string regionId)
    {
        if (!_regions.TryGetValue(regionId, out var state))
        {
            return false;
        }

        Despawn(state);
        state.Respawns.Clear();
        return true;
    }

    public void ApplyContentChanges(ZoneContent before, ZoneContent after)
    {
        if (!_started)
        {
            return;
        }

        // The zone's defaults apply to every region that doesn't override them
        if (before.Settings != after.Settings)
        {
            foreach (var id in _regions.Keys.ToList())
            {
                Remove(id);
            }

            foreach (var region in after.Regions)
            {
                Add(region);
            }

            _logger.Information("Population settings of zone {ZoneId} changed, respawned its {Count} regions", _shard.ZoneId, after.Regions.Count);
            return;
        }

        var regions = ContentChanges<SpawnRegion>.Between(before.Regions, after.Regions);
        foreach (var gone in regions.Removed.Concat(regions.Changed.Select(c => c.Before)))
        {
            Remove(gone.Id);
        }

        foreach (var region in regions.Added.Concat(regions.Changed.Select(c => c.After)))
        {
            Add(region);
        }

        if (!regions.IsEmpty)
        {
            _logger.Information(
                "Regions of zone {ZoneId}: {Added} added, {Removed} removed, {Changed} changed",
                _shard.ZoneId,
                regions.Added.Count,
                regions.Removed.Count,
                regions.Changed.Count);
        }
    }

    public void ApplySpawnTableChanges(IReadOnlyDictionary<string, SpawnTable> before, IReadOnlyDictionary<string, SpawnTable> after)
    {
        if (!_started)
        {
            return;
        }

        var changed = ContentChanges<SpawnTable>.Between([.. before.Values], [.. after.Values]).Changed.Select(c => c.After.Id).ToHashSet();
        foreach (var state in _regions.Values.Where(s => changed.Contains(s.Region.Table)).ToList())
        {
            Remove(state.Region.Id);
            Add(state.Region);
        }
    }

    /// <summary>
    ///     Spawns one of the table's groups next to the caster, for ActivateSpawnTable. The NPCs join the caster's group
    ///     and whoever it's fighting. Nothing spawns once the group has <see cref="_maxGroupSize" /> living members.
    /// </summary>
    public IReadOnlyList<CharacterEntity> SpawnFor(SpawnTable table, CharacterEntity caster)
    {
        if (caster.NpcMovement is not { } casterMovement)
        {
            return [];
        }

        // Called NPCs follow the caster's group, a caster without one starts a group of the style the table spawns
        var picked = PickGroup(table);
        var group = casterMovement.Group;
        if (group == null)
        {
            group = new NpcGroup(caster.Position, GroupRules.For(picked));
            group.Add(caster, caster.Position);
            casterMovement.Group = group;

            // Wandering is what walks a member home after its leash, one that only stands would stay on the way home
            if (!casterMovement.HasWander && !casterMovement.HasPatrol)
            {
                _shard.AI.Wander(caster, group.Home, group.Rules.Spread);
            }
        }

        if (group.Members.Count(npc => !IsGone(npc)) >= _maxGroupSize)
        {
            return [];
        }

        // A hostility hack's target comes before whoever provoked the caster, as it does for the caster itself
        var enemy = casterMovement.ForcedTargetId != 0 && _shard.CurrentTimeLong < casterMovement.ForcedTargetUntil
            ? casterMovement.ForcedTargetId
            : casterMovement.ProvokedBy;

        var spawned = new List<CharacterEntity>();
        var placed = new List<(Vector3 Position, float Radius)> { (caster.Position, caster.BodySize.Radius) };
        foreach (var member in picked.Members)
        {
            for (var count = member.Count.Pick(_random); count > 0; count--)
            {
                var level = table.Level is { } levels ? (byte)levels.Pick(_random) : caster.Level;
                var position = PlaceMember(caster.Position, group.Rules.Spread, BodySize.ForMonster(member.Monster).Radius, placed);
                var npc = _shard.EntityMan.SpawnCharacter(member.Monster, position, level: level);
                var home = group.Rules.SharesHome ? group.Home : position;
                _shard.AI.Wander(npc, home, group.Rules.Spread);
                if (npc.NpcMovement is { } movement)
                {
                    movement.Group = group;
                    movement.Provoke(enemy, _shard.CurrentTimeLong);

                    // They join the caster's fight, or a caster chasing past its leash would send them home right away
                    movement.LastDamagedAt = casterMovement.LastDamagedAt;
                }

                group.Add(npc, home);
                spawned.Add(npc);
            }
        }

        _logger.Debug("{Caster} called {Count} NPCs of {TableId}", caster, spawned.Count, table.Id);
        return spawned;
    }

    /// <summary>
    ///     Spawns one of the table's groups around a lair that bursts open, for ActivateSpawnTable. They go for whoever hit
    ///     the lair. Nothing spawns while creatures of the same lair are alive.
    /// </summary>
    public IReadOnlyList<CharacterEntity> SpawnFrom(SpawnTable table, DeployableEntity lair)
    {
        if (_lairGroups.Any(opened => opened.LairId == lair.EntityId))
        {
            return [];
        }

        var area = ThumperRules.AreaLevels(_shard.Content.Outposts, lair.Position) ?? (CharacterEntity.DefaultLevel, CharacterEntity.DefaultLevel);
        var npcs = SpawnAt(PickGroup(table), lair.Position, lair.Position, table.Level ?? new NumberRange(area.Min, area.Max), clearance: _lairRadius);
        _lairGroups.Add(new LairGroup(lair.EntityId, npcs) { LastPlayerNear = _lastTick });
        if (lair.FirstAttacker is { } attacker)
        {
            foreach (var npc in npcs)
            {
                npc.NpcMovement?.Provoke(attacker.EntityId, _shard.CurrentTimeLong);
            }
        }

        _logger.Debug("{Lair} spawned {Count} NPCs of {TableId}", lair, npcs.Count, table.Id);
        return npcs;
    }

    /// <summary>
    ///     Spawns a group around a spot, e.g. a thumper's wave. The group shares aggro and is leashed to
    ///     <paramref name="home" />. Each NPC gets a level out of <paramref name="levels" />.
    ///     <paramref name="countScale" /> scales the first member's count, the group's batch, and
    ///     <paramref name="extraScale" /> the others', a fraction rounds up by chance. Nobody spawns within
    ///     <paramref name="clearance" /> of the spot if there's room elsewhere.
    /// </summary>
    public IReadOnlyList<CharacterEntity> SpawnAt(SpawnGroup picked, Vector3 spot, Vector3 home, NumberRange levels, float countScale = 1f, float extraScale = 1f, float clearance = 0f)
    {
        // A wave comes to fight, a herd's rules would have it only fight back
        var rules = picked.AttacksOnSight == null ? GroupRules.For(picked) with { AttacksOnSight = true } : GroupRules.For(picked);
        var center = PointNear(spot, _spotSearch, out _);
        var group = new NpcGroup(home, rules);
        var placed = new List<(Vector3 Position, float Radius)>();
        if (clearance > 0f)
        {
            placed.Add((spot, clearance));
        }

        foreach (var member in picked.Members)
        {
            var scaled = member.Count.Pick(_random) * (ReferenceEquals(member, picked.Members[0]) ? countScale : extraScale);
            var count = (int)scaled + (_random.NextSingle() < scaled - (int)scaled ? 1 : 0);
            for (; count > 0; count--)
            {
                var level = (byte)levels.Pick(_random);
                var position = PlaceMember(center, rules.Spread, BodySize.ForMonster(member.Monster).Radius, placed);
                var npc = _shard.EntityMan.SpawnCharacter(member.Monster, position, level: level);

                // Without a wander center one that gave up a chase stands where it stopped, and only walking home clears it
                _shard.AI.Wander(npc, home, rules.Spread);
                if (npc.NpcMovement is { } movement)
                {
                    movement.Group = group;
                }

                group.Add(npc, home);
            }
        }

        _logger.Debug("Spawned {Count} NPCs at {Spot}", group.Members.Count, center);
        return group.Members;
    }

    private void Add(SpawnRegion region)
    {
        // The content store doesn't let a table go while a region uses it
        if (!_shard.SpawnTables.TryGetValue(region.Table, out var table))
        {
            _logger.Warning("Region {RegionId} of zone {ZoneId} has no spawn table {TableId}", region.Id, _shard.ZoneId, region.Table);
            return;
        }

        _regions[region.Id] = new RegionState(region, table, _shard.Content.Settings.Population);
    }

    private void Remove(string regionId)
    {
        if (_regions.Remove(regionId, out var state))
        {
            Despawn(state);
        }
    }

    private void Update(RegionState state, List<Vector3> players, ulong now)
    {
        var region = state.Region;
        var reach = state.ActivationRadius + region.Shape.BoundingRadius;
        if (players.Any(position => Vector3.DistanceSquared(position, region.Shape.Middle) <= reach * reach))
        {
            state.LastPlayerNear = now;
            state.IsActive = true;
        }
        else if (state.IsActive && now - state.LastPlayerNear >= state.DespawnAfterMs)
        {
            Despawn(state);
            state.IsActive = false;
        }

        // Dead once every member is, the corpses go away on their own
        for (var i = state.Groups.Count - 1; i >= 0; i--)
        {
            if (state.Groups[i].Members.All(IsGone))
            {
                state.Groups.RemoveAt(i);
                state.Respawns.Add(now + (state.Table.RespawnSeconds.Pick(_random) * 1000UL));
            }
        }

        state.Respawns.RemoveAll(at => at <= now);

        while (state.IsActive && state.Groups.Count + state.Respawns.Count < region.Population)
        {
            state.Groups.Add(SpawnGroup(state));
        }
    }

    // Creatures of a lair aren't replaced, the lair comes back. Without a player near they go like a region's.
    private void UpdateLairGroups(List<Vector3> players, ulong now)
    {
        var population = _shard.Content.Settings.Population;
        for (var i = _lairGroups.Count - 1; i >= 0; i--)
        {
            var opened = _lairGroups[i];
            var alive = opened.Members.Where(npc => !IsGone(npc)).ToList();
            if (alive.Any(npc => players.Any(position => Vector3.Distance(position, npc.Position) <= population.ActivationRadius)))
            {
                opened.LastPlayerNear = now;
                continue;
            }

            if (alive.Count == 0 || now - opened.LastPlayerNear >= population.DespawnAfterSeconds * 1000UL)
            {
                alive.ForEach(npc => _shard.EntityMan.Remove(npc));
                _lairGroups.RemoveAt(i);
            }
        }
    }

    private bool IsGone(CharacterEntity npc) => !npc.IsAlive || !_shard.Entities.ContainsKey(npc.EntityId);

    // A despawned group doesn't wait for a respawn, it comes back as soon as a player is near again
    private void Despawn(RegionState state)
    {
        foreach (var npc in state.Groups.SelectMany(group => group.Members).Where(npc => !IsGone(npc)))
        {
            _shard.EntityMan.Remove(npc);
        }

        state.Groups.Clear();
    }

    private NpcGroup SpawnGroup(RegionState state)
    {
        var table = state.Table;
        var group = PickGroup(table);
        var rules = GroupRules.For(group);
        var spot = GroupSpot(state.Region.Shape, rules.Spread);

        var spawned = new NpcGroup(spot, rules);
        var placed = new List<(Vector3 Position, float Radius)>();
        foreach (var member in group.Members)
        {
            for (var count = member.Count.Pick(_random); count > 0; count--)
            {
                var level = table.Level is { } levels ? (byte)levels.Pick(_random) : CharacterEntity.DefaultLevel;
                var position = PlaceMember(spot, rules.Spread, BodySize.ForMonster(member.Monster).Radius, placed);
                var npc = _shard.EntityMan.SpawnCharacter(member.Monster, position, level: level);

                // A behavior that wanders on its own keeps this center, the AI only sets one when there's none yet
                var home = rules.SharesHome ? spot : position;
                _shard.AI.Wander(npc, home, rules.Spread);
                if (npc.NpcMovement is { } movement)
                {
                    movement.Group = spawned;
                }

                spawned.Add(npc, home);
            }
        }

        _logger.Debug("Region {RegionId} spawned {Count} NPCs of {TableId} at {Spot}", state.Region.Id, spawned.Members.Count, table.Id, spot);
        return spawned;
    }

    // The members of a group wander up to its spread from its home, so two homes keep both spreads apart, also across
    // regions. A region too small for that gets the candidate with the most room.
    private Vector3 GroupSpot(RegionShape shape, float spread)
    {
        var others = _regions.Values.SelectMany(state => state.Groups).ToList();
        float Room(Vector3 spot) => others.Count == 0 ? float.MaxValue : others.Min(other => Vector3.Distance(other.Home, spot) - other.Rules.Spread - spread);

        var best = PointIn(shape);
        var bestRoom = Room(best);
        for (var attempt = 1; attempt < _placementAttempts && bestRoom < 0; attempt++)
        {
            var candidate = PointIn(shape);
            var room = Room(candidate);
            if (room > bestRoom)
            {
                best = candidate;
                bestRoom = room;
            }
        }

        return best;
    }

    private SpawnGroup PickGroup(SpawnTable table)
    {
        var roll = _random.NextInt64(table.Groups.Sum(group => (long)group.Weight));
        foreach (var group in table.Groups)
        {
            roll -= group.Weight;
            if (roll < 0)
            {
                return group;
            }
        }

        return table.Groups[^1];
    }

    // Takes the candidate with the most room to the members placed so far, if none leaves the gap
    private Vector3 PlaceMember(Vector3 spot, float spread, float radius, List<(Vector3 Position, float Radius)> placed)
    {
        var best = spot;
        var bestOnNavMesh = false;
        var bestGap = float.MinValue;
        for (var attempt = 0; attempt < _placementAttempts && bestGap < _memberGap; attempt++)
        {
            var candidate = PointNear(spot, spread, out var onNavMesh);
            var gap = placed.Count == 0 ? float.MaxValue : placed.Min(other => Vector3.Distance(other.Position, candidate) - other.Radius - radius);
            if (gap > bestGap)
            {
                best = candidate;
                bestOnNavMesh = onNavMesh;
                bestGap = gap;
            }
        }

        placed.Add((best, radius));
        return Ground(best, bestOnNavMesh);
    }

    private Vector3 PointIn(RegionShape shape)
    {
        return shape switch
        {
            CircleShape circle => PointNear(circle.Center, circle.Radius, out _),
            PolygonShape polygon => PointIn(polygon),
            _ => shape.Middle,
        };
    }

    // A random spot inside, moved onto the navmesh where there is one. A concave polygon can miss a few times, the
    // middle is the fallback, which may lie outside such a polygon.
    private Vector3 PointIn(PolygonShape polygon)
    {
        var (min, max) = polygon.Bounds();
        var height = polygon.Middle.Z;
        for (var attempt = 0; attempt < _placementAttempts; attempt++)
        {
            var point = new Vector2(min.X + (_random.NextSingle() * (max.X - min.X)), min.Y + (_random.NextSingle() * (max.Y - min.Y)));
            if (!polygon.Contains(point))
            {
                continue;
            }

            var candidate = new Vector3(point, height);
            return _shard.Navigation.Default.Mesh.FindNearestPoly(candidate, _polygonNavMeshSearch, out _, out var onMesh) ? onMesh : candidate;
        }

        return polygon.Middle;
    }

    private Vector3 PointNear(Vector3 center, float radius, out bool onNavMesh)
    {
        onNavMesh = false;
        if (radius <= 0)
        {
            return center;
        }

        if (_shard.Navigation.Default.Mesh.TryFindRandomPointWithinCircle(center, radius, out var point))
        {
            onNavMesh = true;
            return point;
        }

        // No navmesh around, the ground check still finds the terrain
        var angle = _random.NextSingle() * MathF.Tau;
        var distance = radius * MathF.Sqrt(_random.NextSingle());
        return center + new Vector3(MathF.Cos(angle) * distance, MathF.Sin(angle) * distance, 0);
    }

    // Lifted off the surface like the npc command does, a body that starts inside the ground gets pushed around. A navmesh
    // point is on the ground already, a long cast from above it would land on rocks and trees. Without a navmesh the
    // point has the region's height, the terrain can be well above or below it.
    private Vector3 Ground(Vector3 point, bool onNavMesh)
    {
        var lift = onNavMesh ? 1.5f : 30f;
        return _shard.Physics.TryFindSurfaceSpawn(point + (Vector3.UnitZ * lift), -Vector3.UnitZ, lift * 2, 0.5f, 0.5f, 0, out var grounded)
            ? grounded
            : point + (Vector3.UnitZ * 0.5f);
    }
}

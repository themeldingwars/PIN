using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GameServer.Entities.Character;
using GameServer.Entities.Thumper;
using Shared.Content;
using Shared.Content.Spawns;
using Shared.Content.Waves;

namespace GameServer.Systems.Thumping;

/// <summary>
///     Sends waves at a thumper while it thumps: the wave plan <c>thumper</c> with the creatures of the region it stands
///     in, or the zone's. In the 1.6 and 1.7 replays a group came 6 s into the thumping and then every 30 s, 70 to 100 m
///     out, at the levels of the area's band.
/// </summary>
public sealed class ThumperWaveRunner
{
    private const string _planId = "thumper";

    // The smallest thumper scale the replays have waves for, a Personal I and a Stock Squad
    private const float RecordedScale = 0.8f;

    private const int _siteTries = 8;
    private const float _siteSearch = 6f;

    // How close to the thumper a path has to end, its body may keep the navmesh's nearest point off its center (a guess)
    private const float _siteReach = 8f;

    private readonly IShard _shard;
    private readonly ThumperEntity _thumper;
    private readonly WavePlan _waves;
    private readonly CreaturePool _pool;
    private readonly NumberRange _levels;
    private readonly NumberRange _distance;
    private readonly List<CharacterEntity> _spawned = [];
    private readonly Random _random = new();
    private readonly float? _bossAt;
    private bool _bossCame;
    private bool _heavyCame;
    private int _next;
    private float _nextAt;

    private ThumperWaveRunner(IShard shard, ThumperEntity thumper, WavePlan waves, CreaturePool pool)
    {
        _shard = shard;
        _thumper = thumper;
        _waves = waves;
        _pool = pool;
        _distance = pool.Distance ?? waves.Distance;

        var area = ThumperRules.AreaLevels(shard.Content.Outposts, thumper.Position);
        _levels = area is var (min, max) ? new NumberRange(min, max) : new NumberRange(thumper.Level, thumper.Level);

        _bossAt = waves.Boss?.AtSeconds.Pick(_random);
        _nextAt = waves.FirstSeconds;
    }

    /// <summary>Null without the thumper's wave plan, or where neither a region nor the zone names a creature pool.</summary>
    public static ThumperWaveRunner Create(IShard shard, ThumperEntity thumper)
    {
        var position = new Vector2(thumper.Position.X, thumper.Position.Y);
        var poolId = shard.Content.Regions.FirstOrDefault(r => r.Creatures != null && r.Shape.Contains(position))?.Creatures
                     ?? shard.Content.Settings.Creatures;
        return poolId != null && shard.CreaturePools.TryGetValue(poolId, out var pool) && shard.WavePlans.TryGetValue(_planId, out var plan)
                   ? new ThumperWaveRunner(shard, thumper, plan, pool)
                   : null;
    }

    /// <param name="thumpingSeconds">Seconds since the thumping started.</param>
    public void Update(float thumpingSeconds)
    {
        while (_nextAt <= thumpingSeconds)
        {
            Spawn(_next, _nextAt);
            _next++;
            _nextAt += _waves.IntervalSeconds + (((_random.NextSingle() * 2) - 1) * _waves.IntervalJitterSeconds);
        }

        // Only a pool with a boss sends one, Devil's Tusk's: its attackers peaked 180 s in, in the 1.7 replays
        if (!_bossCame && _bossAt is { } bossAt && thumpingSeconds >= bossAt)
        {
            _bossCame = true;
            if (_waves.Boss!.Roles.All(_pool.Roles.ContainsKey))
            {
                SpawnGroup(_waves.Boss.Roles);
            }
        }
    }

    /// <summary>
    ///     The waves' time is up: takes its monsters away, all of them after the thumper blew up ("If the thumper is
    ///     destroyed, the mobs vanish", forums 2016-06-13), else all but those still fighting a player, which go once that
    ///     fight is over. Call it until it returns false.
    /// </summary>
    /// <returns>Whether monsters are left that still fight a player.</returns>
    public bool End(bool keepFighters)
    {
        _spawned.RemoveAll(npc =>
        {
            if (!npc.IsAlive || !_shard.Entities.ContainsKey(npc.EntityId))
            {
                return true;
            }

            if (keepFighters && npc.NpcMovement is { HasCombat: true } movement && movement.CombatTargetId != _thumper.EntityId
                && _shard.Entities.TryGetValue(movement.CombatTargetId, out var target) && target is CharacterEntity { IsPlayerControlled: true })
            {
                return false;
            }

            _shard.EntityMan.Remove(npc);
            return true;
        });

        return _spawned.Count > 0;
    }

    private void Spawn(int index, float atSeconds)
    {
        // A server guard and a guess, not 1962 data: the one undefended thumper in the replays drew 22 attackers
        if (_waves.MaxAlive > 0 && AliveAttackers() >= _waves.MaxAlive * Math.Max(1f, _thumper.Scale))
        {
            return;
        }

        // The heavy groups are the ones that come every n-th time. Below the recorded scales one comes once at 60 %
        if (_thumper.Scale < RecordedScale)
        {
            var heavy = _waves.Stages.LastOrDefault(s => s.Every > 1);
            if (heavy != null && !_heavyCame && _thumper.Progress >= 0.6f)
            {
                _heavyCame = true;
                SpawnStage(heavy);
                return;
            }

            var light = _waves.Stages.LastOrDefault(s => s.FromSeconds <= atSeconds && s.Every == 1);
            if (light != null)
            {
                SpawnStage(light);
            }

            return;
        }

        var stage = _waves.Stages.LastOrDefault(s => s.FromSeconds <= atSeconds && index % s.Every == 0);
        if (stage != null)
        {
            SpawnStage(stage);
        }
    }

    // Only the groups the pool has every role for
    private void SpawnStage(WaveStage stage)
    {
        if (Pick(stage.Groups.Where(g => g.Roles.All(_pool.Roles.ContainsKey)).ToList(), g => g.Weight) is { } group)
        {
            SpawnGroup(group.Roles);
        }
    }

    private T Pick<T>(IReadOnlyList<T> items, Func<T, uint> weight)
        where T : class
    {
        var roll = _random.NextInt64(items.Sum(item => (long)weight(item)));
        foreach (var item in items)
        {
            roll -= weight(item);
            if (roll < 0)
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>
    ///     How much bigger than the pool's counts a group is, its batch and its extras. Recorded: 4 to 6 Ticks and an extra
    ///     for thumpers of scale 0.8 and 1.0, the pool's own counts, 6 to 8 and the extras doubled for a Squad II (1.2).
    ///     The Stock Personal (0.5) wasn't recorded, the wiki has its waves "in increasing difficulty", so below 0.8 they
    ///     grow with the progress: 2 to 3 without extras in the first third, 3 to 4 then 4 to 5 with them (a guess, as in
    ///     Arcfield).
    /// </summary>
    private (float Batch, float Extras) GroupScale() =>
        _thumper.Scale > 1f ? (1.4f, 2f)
        : _thumper.Scale >= RecordedScale ? (1f, 1f)
        : _thumper.Progress < 1 / 3f ? (0.5f, 0f)
        : _thumper.Progress < 2 / 3f ? (0.7f, 1f)
        : (0.9f, 1f);

    /// <summary>
    ///     Where a group comes from: on the ring, at a walkable spot with a way to the thumper. A group that came out
    ///     behind a rock stood there for a whole thump in an Arcfield client test. Tries 8 directions, then halves the ring
    ///     down to a quarter for a thumper in a pocket.
    /// </summary>
    private Vector3 WaveSite()
    {
        var angle = _random.NextSingle() * MathF.Tau;
        var distance = _distance.Pick(_random);
        var mesh = _shard.Navigation.Default.Mesh;
        if (mesh.IsLoaded)
        {
            for (var scale = 1f; scale >= 0.25f; scale /= 2)
            {
                for (var i = 0; i < _siteTries; i++)
                {
                    var turned = angle + (i * MathF.Tau / _siteTries);
                    var candidate = _thumper.Position + (new Vector3(MathF.Cos(turned), MathF.Sin(turned), 0) * distance * scale);
                    if (mesh.TryFindRandomPointWithinCircle(candidate, _siteSearch, out var site) && Reaches(site))
                    {
                        return site;
                    }
                }
            }
        }

        return _thumper.Position + new Vector3(MathF.Cos(angle) * distance, MathF.Sin(angle) * distance, 0);
    }

    // A path that ends short of the thumper means it's cut off
    private bool Reaches(Vector3 site)
    {
        var path = _shard.Navigation.Default.Mesh.FindPath(site, _thumper.Position);
        if (path is not { Count: > 0 })
        {
            return false;
        }

        var end = path[^1];
        return Vector2.Distance(new Vector2(end.X, end.Y), new Vector2(_thumper.Position.X, _thumper.Position.Y)) <= _siteReach;
    }

    private int AliveAttackers()
    {
        _spawned.RemoveAll(npc => !npc.IsAlive || !_shard.Entities.ContainsKey(npc.EntityId));
        return _spawned.Count;
    }

    // One creature of each role, picked by weight
    private void SpawnGroup(IReadOnlyList<string> roles)
    {
        var members = roles.Select(role => Pick(_pool.Roles[role], c => c.Weight)).Select(c => new SpawnMember { Monster = c.Monster, Count = c.Count });
        var group = new SpawnGroup { Members = [.. members] };
        var spot = WaveSite();

        // Leashed to the thumper. Half of them go for the players near it, the rest for the thumper until a player's
        // threat reaches 15 to 45 % of their health; they give up on one that left them alone for 5 to 12 s (guesses, as
        // in Arcfield)
        var (batch, extras) = GroupScale();
        var npcs = _shard.Population.SpawnAt(group, spot, _thumper.Position, _levels, batch, extras);
        foreach (var npc in npcs)
        {
            if (npc.NpcMovement is { } movement)
            {
                movement.ObjectiveId = _thumper.EntityId;
                movement.HuntsNearObjective = _random.Next(2) == 0;
                movement.ObjectiveDamageShare = 0.15f + (_random.NextSingle() * 0.3f);
                movement.ObjectivePatienceMs = (uint)_random.Next(5000, 12001);
                movement.ThreatDecayedAt = _shard.CurrentTimeLong;
            }
        }

        _spawned.AddRange(npcs);
    }
}

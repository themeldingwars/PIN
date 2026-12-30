#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using AeroMessages.GSS.Character;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Vehicle;
using GameServer.Physics;
using GameServer.Systems.Ai.Behavior;
using GameServer.Systems.Aptitude;
using GameServer.Systems.Combat;
using GameServer.Systems.SystemEvents;
using GameServer.Systems.WeaponSim;
using Serilog;

namespace GameServer.Systems.Ai;

/// <summary>
///     Outer behavior system: decides each NPC's high-level state (which behavior is active, aggro) and sets movement
///     goals. Runs before <see cref="NpcMovementSystem" /> (steering) and the WeaponSim (which reads the aim the
///     movement system leaves on the NPC).
///     - Aggro: a combat-capable NPC acquires the nearest live player or player's deployable it is hostile to within its
///       perception/aggro radius, or the target an encounter gave it, and enters the Offensive behavior (or Base if it has none), setting a combat standoff goal
///       (combatDist / minDist) on the component.
    ///     - Ranged fire: while in combat, within weapon range, and with line of sight, drives the WeaponSim fire state
    ///       machine with single-shot 1ms trigger presses spaced by the behavior/weapon cadence. Projectile abilities
    ///       (am1/am2 and weapon BurstAbility) queue pending projectiles that WeaponSim fires for NPCs.
///     - Idle: wanderer behaviors drive the Wander mode; idle/stand behaviors hold in place.
/// </summary>
public sealed class NpcBehaviorSystem
{
    // Aggro radius when a behavior declares no perceptionDist/aggroDistance (world units, horizontal).
    private const float _defaultAggroRadius = 30f;

    private const ulong _provokedDurationMs = 15000;

    private const float _provokedLeashDistance = 250f;

    // Burst/rest fallbacks when the behavior declares no triggerPullTime (burst length) / fireRestDuration (rest).
    private const uint _defaultBurstMs = 1000;
    private const float _defaultRestSeconds = 1f;
    private const float _defaultAbilityCooldownSeconds = 5f;

    // Fallback gap between discrete shots for bolt-action/semi weapons when the weapon profile declares no MsPerBurst.
    private const float _defaultShotIntervalSeconds = 0.5f;
    private const float _escortLeash = 2.5f;
    private const float _escortSearchRadius = 40f;

    // A weapon reads as ranged (worth firing via the projectile sim) at/above this reach; below it is melee (future).
    private const float _rangedWeaponMinRange = 10f;

    // Muzzle/chest heights (Z-up) for the line-of-sight ray, matching NpcMovementSystem's combat aim.
    private const float _losMuzzleHeight = 1.2f;
    private const float _losChestHeight = 1.0f;

    // Not in the replays, how far in front of an objective's aim point a hit still counts as seeing it
    private const float _deployableLosSlack = 3f;

    // Not in the replays, how close an NPC walking to an encounter's spot has to be to its objective to engage it early
    private const float _objectiveEngageDistance = 15f;

    // Not in the replays, on live the waves went for the wreck but turned on a player who came close, until they got
    // away again
    private const float _objectivePlayerReach = 15f;
    private const float _objectivePlayerLeash = 25f;

    // Not in the replays, close enough to the approach spot to count as there
    private const float _approachReached = 3f;

    // triggerPullTime / fireRestDuration / am1Cooldown are stored in milliseconds in the SDB.
    private const float _msToSeconds = 0.001f;
    private const uint _chargedShotReleaseMs = 400;
    private const uint _scopeInLeadMs = 1330;

    private readonly IShard _shard;
    private readonly ILogger _logger;
    private readonly HostilityResolver _hostility;
    private readonly HashSet<ulong> _logged = [];

    // Per-NPC ranged fire state: countdown to the next single-shot trigger press. NPC attacks are modelled as 1ms
    // press/release bursts, matching the original monster attack shadowfields (WeaponBurstEnded = Fired + 1ms).
    private readonly Dictionary<ulong, float> _fireRest = [];
    private readonly Dictionary<ulong, BurstFireState> _burstFire = [];
    private readonly Dictionary<ulong, float[]> _abilityTimers = [];

    // Drives the am1/am2 "chance" roll (probability the NPC actually uses a ready ability this cycle).
    private readonly Random _rng = new();

    // The shard run-loop can spin faster than the physics timestep, so gate the per-tick logic to the physics rate (20 Hz)
    // and advance the combat timers at real time. Mirrors NpcMovementSystem.Tick.
    private double _accumulator;

    public NpcBehaviorSystem(IShard shard)
    {
        _shard = shard;
        _logger = Log.Logger.ForContext<NpcBehaviorSystem>();
        _hostility = shard.Hostility;
        shard.EventBus.Subscribe<EntityDamagedEvent>(OnEntityDamaged);
    }

    public void Tick(double deltaTimeMs, ulong currentTime, CancellationToken ct)
    {
        _accumulator += deltaTimeMs;
        if (_accumulator < PhysicsEngine.TimeStepMs)
        {
            return;
        }

        _accumulator = Math.Min(_accumulator - PhysicsEngine.TimeStepMs, PhysicsEngine.TimeStepMs);
        const float dt = PhysicsEngine.TimeStepSeconds;

        foreach (var entity in _shard.Entities.Values)
        {
            if (entity is not CharacterEntity { IsNpc: true } npc || npc.NpcMovement is not { } comp)
            {
                continue;
            }

            // Cleanup dead npcs
            if (!npc.IsAlive)
            {
                if (comp.HasCombat)
                {
                    comp.ClearCombat();
                    npc.SetNpcTarget(null);
                }

                StopFiring(npc);
                _abilityTimers.Remove(npc.EntityId);
                continue;
            }

            if (_logged.Add(npc.EntityId))
            {
                LogBehavior(npc.EntityId, comp.Behavior);
            }

            var config = comp.Behavior;
            var aggro = !comp.Passive && IsCombatCapable(config) ? FindAggroTarget(npc, comp, ResolveAggroRadius(config) * comp.AggroRangeMultiplier) : null;

            if (aggro != null)
            {
                config.ActiveMode = config.OffensiveResolved != null ? NpcBehaviorMode.Offensive : NpcBehaviorMode.Base;
                var combat = config.CurrentResolved;
                var combatDist = combat.Spacing.CombatDist ?? DefaultCombatDist(combat.Style);
                var minDist = combat.Spacing.MinDist ?? 0f;

                var engaging = !comp.HasCombat;
                var targetChanged = comp.CombatTargetId != aggro.EntityId;
                comp.SetCombat(aggro.EntityId, combatDist, minDist);

                // Publish the AI's current target on the CombatView (NPCTargetObjIdProp) so clients know who the monster
                // is attacking. Only write it when the target actually changes, to avoid dirtying the shadowfield each tick.
                if (targetChanged)
                {
                    npc.SetNpcTarget(aggro);
                }

                if (engaging)
                {
                    // Force an immediate repath to the target this tick (otherwise the NPC finishes its current wander/patrol
                    // leg first, since the periodic repath only re-reads the destination once per second).
                    comp.ResetRepathTimer(0f);
                }

                // One line-of-sight raycast per engaged NPC per tick: gates firing here, and drives strafe-vs-reposition in
                // the movement system (which runs after this one) through the component.
                var los = HasLineOfSight(npc, aggro, aggro.EntityId == comp.ObjectiveTargetId);
                comp.SetCombatLos(los);

                RunCombatFire(npc, combat, aggro, combatDist, dt, los);
            }
            else
            {
                if (comp.HasCombat)
                {
                    comp.ClearCombat();
                    npc.SetNpcTarget(null);
                }

                StopFiring(npc);
                config.ActiveMode = NpcBehaviorMode.Base;
                ApplyIdleBehavior(npc, comp, config.BaseResolved);
            }
        }

        UpdateAggroCounts();
    }

    private static string Fmt(float? value) => value?.ToString("0.##") ?? "-";

    private static string DescribeAbilities(ResolvedBehavior behavior)
    {
        if (behavior.Abilities.Count == 0)
        {
            return "none";
        }

        var parts = new List<string>(behavior.Abilities.Count);
        foreach (var a in behavior.Abilities)
        {
            parts.Add($"am{a.Slot}(id={a.Id}, cd={Fmt(a.Cooldown)}, maxDist={Fmt(a.MaxDist)}, chance={Fmt(a.Chance)})");
        }

        return string.Join("; ", parts);
    }

    private static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    private static float ResolveAggroRadius(NpcBehaviorConfig config)
    {
        var b = config.BaseResolved.Perception;
        var o = config.OffensiveResolved?.Perception;
        return b.AggroDistance ?? b.PerceptionDist ?? o?.AggroDistance ?? o?.PerceptionDist ?? _defaultAggroRadius;
    }

    private static float DefaultCombatDist(BehaviorStyle style)
    {
        return style switch
        {
            BehaviorStyle.Melee or BehaviorStyle.MeleeAdditive or BehaviorStyle.MeleeFullbody or BehaviorStyle.Charger or BehaviorStyle.Kamikaze => 2f,
            BehaviorStyle.Ranged => 20f,
            _ => 10f,
        };
    }

    private static bool IsCombatCapable(NpcBehaviorConfig config)
    {
        if (config.OffensiveResolved != null)
        {
            return true;
        }

        return config.BaseResolved.Style switch
        {
            BehaviorStyle.Ranged or BehaviorStyle.Melee or BehaviorStyle.MeleeAdditive or BehaviorStyle.MeleeFullbody or BehaviorStyle.Charger or BehaviorStyle.Kamikaze or BehaviorStyle.Wanderer => true,
            _ => false,
        };
    }

    private static float WeaponRange(CharacterEntity npc)
    {
        var details = npc.GetActiveWeaponDetails();
        if (details?.Weapon == null)
        {
            return 0f;
        }

        return MathF.Max(details.Weapon.Range, details.Weapon.TargetingRange);
    }

    private static uint BurstMs(ResolvedBehavior combat)
    {
        var ms = combat.Cadence.TriggerPullTime ?? _defaultBurstMs;
        return ms < 100f ? 100u : (uint)ms;
    }

    private static float RestSeconds(ResolvedBehavior combat)
    {
        return combat.Cadence.FireRestDuration is float frd ? frd * _msToSeconds : _defaultRestSeconds;
    }

    private static float AttackIntervalSeconds(ResolvedBehavior combat, CharacterEntity.ActiveWeaponDetails? details)
    {
        float behaviorBurst = BurstMs(combat) * _msToSeconds;
        float behaviorRest = RestSeconds(combat);
        float weaponShot = details?.WeaponProfile != null && details.WeaponProfile.MsPerBurst > 0
            ? details.WeaponProfile.MsPerBurst * _msToSeconds
            : _defaultShotIntervalSeconds;

        return Math.Max(Math.Max(behaviorBurst, behaviorRest), weaponShot);
    }

    private static float ShotSpacingSeconds(ResolvedBehavior combat, CharacterEntity.ActiveWeaponDetails? details)
    {
        var weaponMs = details?.WeaponProfile.MsPerBurst ?? 0u;
        var spacingMs = MathF.Max(combat.Cadence.ShotInterval ?? 0f, weaponMs);
        return spacingMs > 0f ? spacingMs * _msToSeconds : _defaultShotIntervalSeconds;
    }

    private static bool IsHiddenFromNpcs(CharacterEntity character)
    {
        return character.GetCurrentStatModifierValue(Enums.AptitudeStat.SinVulnerability) <= 0f;
    }

    private static uint HoldMs(ResolvedBehavior combat, CharacterEntity.ActiveWeaponDetails details)
    {
        var profile = details.WeaponProfile;
        var charge = Math.Max(profile.MsChargeUpMin, profile.MsChargeUp);
        return WeaponSim.WeaponSim.IsContinuousFireMode(details.Weapon) ? charge + BurstMs(combat) : charge + _chargedShotReleaseMs;
    }

    private void UpdateAggroCounts()
    {
        var counts = new Dictionary<ulong, int>();
        foreach (var entity in _shard.Entities.Values)
        {
            if (entity is CharacterEntity { IsNpc: true, IsAlive: true, NpcMovement: { HasCombat: true } comp })
            {
                counts[comp.CombatTargetId] = counts.GetValueOrDefault(comp.CombatTargetId) + 1;
            }
        }

        foreach (var entity in _shard.Entities.Values)
        {
            if (entity is CharacterEntity { IsPlayerControlled: true } player)
            {
                player.SetAggroCount(counts.GetValueOrDefault(player.EntityId));
            }
        }
    }

    // A NPC can fight if it has an offensive behavior, or its calm behavior is a combat/wander archetype. Civilians
    // (idle / interaction styles) never aggro.
    // The NPC's effective weapon reach (0 when it has no usable weapon). Used to gate ranged firing.
    // Single-shot NPC attacks use the behavior cadence as the gap between trigger presses. For monster ranged behaviors
    // this is normally triggerPullTime; the weapon's MsPerBurst is kept as a lower bound so the server never asks the
    // WeaponSim to press faster than the weapon can cycle.
    private void LogBehavior(ulong entityId, NpcBehaviorConfig config)
    {
        var b = config.BaseResolved;
        _logger.Debug(
            "[Behavior] npc={EntityId} base={Base}[{Style}] inst={BaseInst}/{OffInst}/{DefInst} combatDist={CombatDist} triggerPullTime={TriggerPullTime} fireRestDuration={FireRestDuration} abilities=[{Abilities}] perception={Perception} aggro={Aggro} wanderDist={WanderDist} | offensive={Offensive} defensive={Defensive}",
            entityId,
            b.Name,
            b.Style,
            config.BaseInstanceId,
            config.OffensiveInstanceId,
            config.DefensiveInstanceId,
            Fmt(b.Spacing.CombatDist),
            Fmt(b.Cadence.TriggerPullTime),
            Fmt(b.Cadence.FireRestDuration),
            DescribeAbilities(b),
            Fmt(b.Perception.PerceptionDist),
            Fmt(b.Perception.AggroDistance),
            Fmt(b.Wander.Distance),
            config.OffensiveResolved?.Name ?? "-",
            config.DefensiveResolved?.Name ?? "-");
    }

    // Turrets provoke like players: the replay's creatures turn on a player's turret from 30 m and more
    private void OnEntityDamaged(EntityDamagedEvent evt)
    {
        if (evt.Target is CharacterEntity { IsNpc: true, NpcMovement: { } comp } && evt.Source is CharacterEntity { IsNpc: false } or DeployableEntity { Owner.IsPlayerControlled: true })
        {
            comp.Provoke(evt.Source.EntityId, _shard.CurrentTimeLong + _provokedDurationMs);
        }
    }

    // With a target from an encounter: who provoked the NPC, then a player close by, then that target. Otherwise the
    // nearest player or player's deployable in the aggro radius, then whoever provoked it.
    private BaseAptitudeEntity? FindAggroTarget(CharacterEntity npc, NpcMovementComponent comp, float radius)
    {
        if (comp.ForcedTargetId != 0 && comp.ForcedTargetId != npc.EntityId && _shard.CurrentTimeLong < comp.ForcedTargetUntil
            && _shard.Entities.TryGetValue(comp.ForcedTargetId, out var forced)
            && forced is CharacterEntity { IsAlive: true, NotTargetable: false } forcedTarget
            && HorizontalDistance(npc.Position, forcedTarget.Position) <= _provokedLeashDistance)
        {
            return forcedTarget;
        }

        var provoker = FindProvoker(npc, comp);
        if (CombatTarget.Find(_shard, comp.ObjectiveTargetId) is { } objective && (objective is not CharacterEntity || CanAggroOn(npc, objective)))
        {
            if (provoker != null)
            {
                return provoker;
            }

            // One that already hits its target only turns on a player who hits it
            var onObjective = comp.CombatTargetId == objective.EntityId && HorizontalDistance(npc.Position, objective.Position) <= _objectiveEngageDistance;
            if (!onObjective && PlayerInReach(npc, comp) is { } player)
            {
                return player;
            }

            // Combat paths straight at the target, so the encounter's walk to its approach spot comes first, again after
            // a fight with a provoker
            if (comp.ObjectiveApproach is { } spot && HorizontalDistance(npc.Position, objective.Position) > _objectiveEngageDistance)
            {
                if (HorizontalDistance(npc.Position, comp.ObjectiveVia ?? spot) <= _approachReached)
                {
                    if (comp.ReachedApproach())
                    {
                        return null;
                    }
                }
                else if ((comp.Commanded && comp.IsMoving) || comp.RetryApproach())
                {
                    return null;
                }
            }

            return objective;
        }

        BaseAptitudeEntity? best = null;
        var bestDist = float.MaxValue;
        foreach (var entity in _shard.Entities.Values)
        {
            if (entity is not BaseAptitudeEntity candidate || !CanAggroOn(npc, candidate))
            {
                continue;
            }

            var d = HorizontalDistance(npc.Position, candidate.Position);
            if (d <= radius && d < bestDist)
            {
                bestDist = d;
                best = candidate;
            }
        }

        return best ?? provoker;
    }

    // The player the NPC already fights keeps it a bit longer, so it doesn't flip between them and its target
    private CharacterEntity? PlayerInReach(CharacterEntity npc, NpcMovementComponent comp)
    {
        CharacterEntity? best = null;
        var bestDist = float.MaxValue;
        foreach (var entity in _shard.Entities.Values)
        {
            if (entity is not CharacterEntity { IsNpc: false } player || !CanAggroOn(npc, player))
            {
                continue;
            }

            var d = HorizontalDistance(npc.Position, player.Position);
            if (d <= (player.EntityId == comp.CombatTargetId ? _objectivePlayerLeash : _objectivePlayerReach) && d < bestDist)
            {
                bestDist = d;
                best = player;
            }
        }

        return best;
    }

    private BaseAptitudeEntity? FindProvoker(CharacterEntity npc, NpcMovementComponent comp)
    {
        if (comp.ProvokedBy == 0 || _shard.CurrentTimeLong >= comp.ProvokedUntil || CombatTarget.Find(_shard, comp.ProvokedBy) is not { } provoker)
        {
            return null;
        }

        return CanAggroOn(npc, provoker) && HorizontalDistance(npc.Position, provoker.Position) <= _provokedLeashDistance ? provoker : null;
    }

    // Players, and deployables players own. In the replay the creatures go for a player's turret and Teleportal on their
    // own, but for the wreck, its vulnerable spots and the powerups the encounter owns only when it sends them.
    private bool CanAggroOn(CharacterEntity npc, BaseAptitudeEntity candidate) => candidate switch
    {
        CharacterEntity { IsNpc: false } => IsAttackable(npc, candidate),
        DeployableEntity { Owner.IsPlayerControlled: true } => IsAttackable(npc, candidate) && _hostility.GetStance(npc, candidate) == HostilityStance.Hostile,
        _ => false,
    };

    // Nobody owns a vehicle an encounter flies, e.g. the dropship that brings the squad in
    private static bool RidesEncounterVehicle(CharacterEntity character) => character.AttachedToEntity is VehicleEntity { Owner: null };

    private bool IsAttackable(CharacterEntity npc, BaseAptitudeEntity target)
    {
        if (target is CharacterEntity character && (character.NotTargetable || IsHiddenFromNpcs(character) || RidesEncounterVehicle(character)))
        {
            return false;
        }

        return CombatTarget.IsAlive(target) && _hostility.CanDamage(npc, target);
    }

    // Ranged fire control: drives the WeaponSim fire state machine while the target is in weapon range AND visible.
    // NPC attacks are 1ms trigger presses: FireBurst at T, FireEnd at T+1. By default they repeat every shot spacing
    // for triggerPullTime and then rest for fireRestDuration; singlePress behaviors press once per attack interval.
    private void RunCombatFire(CharacterEntity npc, ResolvedBehavior combat, BaseAptitudeEntity target, float combatDist, float dt, bool los)
    {
        var dist = HorizontalDistance(npc.Position, CombatTarget.ReachPoint(target, npc.Position));
        var range = WeaponRange(npc);

        // The LOS raycast is done once per tick by the caller and passed in (also consumed by the movement system).
        var inRange = (range >= _rangedWeaponMinRange || (combat.Style == BehaviorStyle.Ranged && range > 0f)) && dist <= range && los
            && !npc.HasCombatFlag(CombatFlag.RestrictWeapon);
        var details = npc.GetActiveWeaponDetails();
        if (details?.Weapon is { } weapon && (weapon.MsChargeUp > 0 || (!combat.Cadence.SinglePress && WeaponSim.WeaponSim.IsHeldNpcFireMode(weapon))))
        {
            RunHeldTrigger(npc, combat, details, inRange, dt);
            RunAbilityTimers(npc, combat, target, combatDist, dist, dt, los);
            return;
        }

        if (!combat.Cadence.SinglePress)
        {
            RunBurstFire(npc, combat, details, inRange, dt);
            RunAbilityTimers(npc, combat, target, combatDist, dist, dt, los);
            return;
        }

        var interval = AttackIntervalSeconds(combat, details);

        var restLeft = _fireRest.TryGetValue(npc.EntityId, out var s) ? s : interval;
        if (!inRange)
        {
            _fireRest[npc.EntityId] = interval;
            RunAbilityTimers(npc, combat, target, combatDist, dist, dt, los);
            return;
        }

        restLeft -= dt;
        if (restLeft <= 0f)
        {
            var time = _shard.CurrentTime;
            EnqueueFire(npc, WeaponFireEventType.FireBurst, time);
            EnqueueFire(npc, WeaponFireEventType.FireEnd, time + 1);
            restLeft = interval;
        }

        _fireRest[npc.EntityId] = restLeft;

        RunAbilityTimers(npc, combat, target, combatDist, dist, dt, los);
    }

    private void RunHeldTrigger(CharacterEntity npc, ResolvedBehavior combat, CharacterEntity.ActiveWeaponDetails details, bool inRange, float dt)
    {
        var rest = RestSeconds(combat);
        if (!_burstFire.TryGetValue(npc.EntityId, out var state))
        {
            state = new BurstFireState { RestLeft = rest };
            _burstFire[npc.EntityId] = state;
        }

        var now = _shard.CurrentTime;
        if (state.Firing)
        {
            state.Elapsed += dt;
            if (inRange && state.Elapsed < state.NextShot)
            {
                return;
            }

            EnqueueFire(npc, WeaponFireEventType.FireEnd, now);
            SetScoped(npc, state, false, now);
            state.Firing = false;
            state.RestLeft = rest;
            return;
        }

        if (!inRange)
        {
            SetScoped(npc, state, false, now);
            state.RestLeft = rest;
            return;
        }

        state.RestLeft -= dt;
        if (combat.ScopesIn && state.RestLeft * 1000f <= _scopeInLeadMs)
        {
            SetScoped(npc, state, true, now);
        }

        if (state.RestLeft > 0f || (state.Scoped && ShardTime.Since(now, state.ScopeTime) < _scopeInLeadMs))
        {
            return;
        }

        state.Firing = true;
        state.Elapsed = 0f;
        state.NextShot = HoldMs(combat, details) * _msToSeconds;
        npc.NpcShotIntervalMs = combat.Cadence.ShotInterval is float interval and > 0f ? (uint)interval : 0u;
        EnqueueFire(npc, WeaponFireEventType.FireBurst, now);
    }

    private void SetScoped(CharacterEntity npc, BurstFireState state, bool scoped, uint time)
    {
        if (state.Scoped == scoped)
        {
            return;
        }

        var slot = npc.WeaponIndex.Index;
        if (slot is not (1 or 2) || npc.GetAltSelectingScope(slot) is not { } scope)
        {
            return;
        }

        state.Scoped = scoped;
        state.ScopeTime = time;
        npc.SetFireMode((byte)(slot - 1), new FireModeData { Mode = (byte)(scoped ? 1 : 0), Time = time });
        if (scope.Statusfx == 0)
        {
            return;
        }

        if (scoped)
        {
            _shard.Abilities.DoApplyEffect(scope.Statusfx, npc, new Context(_shard, npc) { InitTime = time });
        }
        else
        {
            _shard.Abilities.DoRemoveEffect(npc, scope.Statusfx, time);
        }
    }

    private void RunBurstFire(CharacterEntity npc, ResolvedBehavior combat, CharacterEntity.ActiveWeaponDetails? details, bool inRange, float dt)
    {
        var rest = RestSeconds(combat);
        if (!_burstFire.TryGetValue(npc.EntityId, out var state))
        {
            state = new BurstFireState { RestLeft = rest };
            _burstFire[npc.EntityId] = state;
        }

        if (!inRange)
        {
            state.Firing = false;
            state.RestLeft = rest;
            return;
        }

        if (!state.Firing)
        {
            state.RestLeft -= dt;
            if (state.RestLeft > 0f)
            {
                return;
            }

            state.Firing = true;
            state.Elapsed = 0f;
            state.NextShot = 0f;
        }

        if (state.Elapsed >= state.NextShot)
        {
            var time = _shard.CurrentTime;
            EnqueueFire(npc, WeaponFireEventType.FireBurst, time);
            EnqueueFire(npc, WeaponFireEventType.FireEnd, time + 1);

            state.NextShot += ShotSpacingSeconds(combat, details);
            if (state.NextShot > BurstMs(combat) * _msToSeconds)
            {
                state.Firing = false;
                state.RestLeft = rest;
                return;
            }
        }

        state.Elapsed += dt;
    }

    // Clears the NPC's fire countdown when it leaves combat.
    private void StopFiring(CharacterEntity npc)
    {
        _burstFire.TryGetValue(npc.EntityId, out var state);
        if (!npc.IsAlive)
        {
            _shard.WeaponSim.StopNpcFire(npc);
        }
        else if (state is { Firing: true })
        {
            EnqueueFire(npc, WeaponFireEventType.FireEnd, _shard.CurrentTime);
        }

        if (state != null)
        {
            SetScoped(npc, state, false, _shard.CurrentTime);
        }

        _burstFire.Remove(npc.EntityId);
        _fireRest.Remove(npc.EntityId);
    }

    // Drives the WeaponSim fire state machine with a timestamped input. The CombatView burst shadowfields are stamped by
    // WeaponSim at the authoritative shot/ability-fire time, not here, so delayed BurstAbility attacks animate at the
    // time the projectile is actually fired.
    private void EnqueueFire(CharacterEntity npc, WeaponFireEventType type, uint time)
    {
        _shard.WeaponSim.EnqueueFireEvent(npc, new WeaponFireEvent { Time = time, Type = type });
    }

    // True when nothing but the target itself blocks the muzzle->chest ray. Static terrain and other entities (deployables,
    // vehicles) occlude; other NPCs are ignored so a crowd never blinds the shooter. A hit on the target counts as clear.
    // An encounter's objective can sit inside or behind the hull it is part of (the wreck's vulnerable spots), so a hit
    // close to it counts as clear too.
    private bool HasLineOfSight(CharacterEntity npc, BaseAptitudeEntity target, bool objective)
    {
        var from = new Vector3(npc.Position.X, npc.Position.Y, npc.Position.Z + _losMuzzleHeight);
        var to = target is CharacterEntity ? new Vector3(target.Position.X, target.Position.Y, target.Position.Z + _losChestHeight) : CombatTarget.AimPoint(target);
        var hit = _shard.Physics.SegmentRayCast(from, to, npc.EntityId, ignoreNpcs: true, lineOfSight: true);
        return !hit.Hit || hit.HitEntityId == target.EntityId
            || (objective && Vector3.DistanceSquared(hit.HitPosition, to) <= _deployableLosSlack * _deployableLosSlack);
    }

    // Ability (am1/am2) cadence: when a slot's cooldown has elapsed, the target is within the ability's max distance,
    // the NPC can see the target, and the behavior's chance roll passes, activate the ability (see CastAbility). The
    // cooldown is spent whether or not the chance roll succeeds, so a failed roll just skips this cycle.
    private void RunAbilityTimers(CharacterEntity npc, ResolvedBehavior combat, BaseAptitudeEntity target, float combatDist, float dist, float dt, bool los)
    {
        if (combat.Abilities.Count == 0 || npc.HasCombatFlag(CombatFlag.RestrictAbilities))
        {
            return;
        }

        if (!_abilityTimers.TryGetValue(npc.EntityId, out var timers))
        {
            timers = new float[3];
            _abilityTimers[npc.EntityId] = timers;
        }

        foreach (var a in combat.Abilities)
        {
            if (a.Slot < 1 || a.Slot > 2)
            {
                continue;
            }

            var cooldown = a.Cooldown is float c ? c * _msToSeconds : _defaultAbilityCooldownSeconds;
            var maxDist = a.MaxDist ?? combatDist;
            timers[a.Slot] -= dt;
            if (timers[a.Slot] > 0f || dist > maxDist || !los)
            {
                continue;
            }

            timers[a.Slot] = cooldown;

            if (a.Id == 0)
            {
                _logger.Debug("[Behavior] npc={EntityId} ability am{Slot} ready but has no ability id", npc.EntityId, a.Slot);
                continue;
            }

            // am*Chance is a 0..1 probability (null = always). Values >= 1 always fire; a failed roll skips this cycle.
            var chance = a.Chance ?? 1f;
            if (chance < 1f && _rng.NextSingle() > Math.Clamp(chance, 0f, 1f))
            {
                continue;
            }

            CastAbility(npc, target, (uint)a.Id, a.Slot);
        }
    }

    // Activates an NPC ability. Projectile abilities queue a PendingAbilityProjectile on the NPC (possibly after a
    // delayed UpdateWaitAndFireOnce chain); WeaponSim then fires it for NPCs, since they have no client
    // FireWeaponProjectile to consume it. Non-projectile abilities run entirely inside the chain.
    private void CastAbility(CharacterEntity npc, BaseAptitudeEntity target, uint abilityId, int slot)
    {
        var time = _shard.CurrentTime;
        _shard.Abilities.HandleActivateAbility(_shard, npc, abilityId, time, new AptitudeTargets(target));

        _logger.Debug(
            "[Behavior] npc={EntityId} cast am{Slot}Id={AbilityId} -> target={TargetId}",
            npc.EntityId,
            slot,
            abilityId,
            target.EntityId);
    }

    // Calm/idle behavior when not in combat: wanderers roam, idle/stand behaviors hold in place.
    private void ApplyIdleBehavior(CharacterEntity npc, NpcMovementComponent comp, ResolvedBehavior baseBehavior)
    {
        switch (baseBehavior.Style)
        {
            case BehaviorStyle.Wanderer:
                if (!comp.HasWander && !comp.HoldsPosition)
                {
                    var radius = baseBehavior.Wander.Distance ?? NpcMovementSystem.WanderDefaultRadius;
                    comp.SetWander(npc.Position, radius);
                }

                break;

            case BehaviorStyle.Follower:
                if (!HasLivingTarget(comp) && FindEscortTarget(npc) is { } leader)
                {
                    _shard.AI.Follow(npc, leader.EntityId, _escortLeash);
                }

                break;

            case BehaviorStyle.Idle:
                if (comp.IsMoving && !comp.Commanded && !comp.HasPatrol && !comp.HasWander)
                {
                    comp.Stop();
                }

                break;
        }
    }

    private bool HasLivingTarget(NpcMovementComponent comp)
    {
        return comp.HasTarget && _shard.Entities.TryGetValue(comp.TargetId, out var entity) && entity is CharacterEntity { IsAlive: true };
    }

    private CharacterEntity? FindEscortTarget(CharacterEntity npc)
    {
        CharacterEntity? best = null;
        var bestDistance = _escortSearchRadius * _escortSearchRadius;
        foreach (var entity in _shard.Entities.Values)
        {
            if (entity is not CharacterEntity { IsNpc: true, IsAlive: true, IsHidden: false } candidate
                || candidate.EntityId == npc.EntityId
                || candidate.HoverHeight > 0f
                || candidate.HostilityInfo.FactionId != npc.HostilityInfo.FactionId)
            {
                continue;
            }

            var distance = Vector3.DistanceSquared(candidate.Position, npc.Position);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    private sealed class BurstFireState
    {
        public bool Firing;
        public float Elapsed;
        public float NextShot;
        public float RestLeft;
        public bool Scoped;
        public uint ScopeTime;
    }
}
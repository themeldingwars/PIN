#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using AeroMessages.GSS.Character;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Thumper;
using GameServer.Entities.Vehicle;
using GameServer.Physics;
using GameServer.StaticDB;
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
///     - Aggro: a combat-capable NPC acquires the nearest live player it is hostile to within its perception/aggro
///       radius and enters the Offensive behavior (or Base if it has none), setting a combat standoff goal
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

    // A provoked NPC fights until its attacker dies or gets this far away: "until either itself or the target are dead, or
    // until the target flees the area" (wiki, Brontodon). A replay Brontodon stayed in combat through 55 s without damage
    private const float _provokedLeashDistance = 250f;

    // An NPC without a group has no leash to walk it home, so it forgets its attacker this long after the last hit (a guess)
    private const ulong _provokedWithoutGroupMs = 15000;

    // A provoked NPC sticks with its attacker this long before another attacker can take it over, the 1962 replays show
    // Brontodons holding a target for 6.8 to 7.5 s at the median, most NPCs about 7 s
    private const ulong _targetHoldMs = 7000;

    // A monster that was hit within this long keeps chasing past its leash, so it can't be shot at from just outside of it
    private const ulong _chaseAfterHitMs = 8000;

    // Health regenerates once the NPC has been left alone this long, the SDB's health_regen is read as percent per second
    private const ulong _regenDelayMs = 5000;

    // Group members near one that gets hit join after a moment, the closest first. In the 1962 replays a Brontodon next to
    // the one that was hit turned within a second, one 15 m away after several.
    private const ulong _assistDelayMinMs = 500;
    private const ulong _assistDelayPerAssistDistanceMs = 2500;
    private const ulong _assistDelayJitterMs = 500;

    // Burst/rest fallbacks when the behavior declares no triggerPullTime (burst length) / fireRestDuration (rest).
    private const uint _defaultBurstMs = 1000;
    private const float _defaultRestSeconds = 1f;
    private const float _defaultAbilityCooldownSeconds = 5f;

    // Fallback gap between discrete shots for bolt-action/semi weapons when the weapon profile declares no MsPerBurst.
    private const float _defaultShotIntervalSeconds = 0.5f;
    private const float _escortLeash = 2.5f;
    private const float _escortSearchRadius = 40f;

    // A weapon reads as ranged (worth firing via the projectile sim) at/above this reach. A melee behavior swings a shorter one.
    private const float _rangedWeaponMinRange = 10f;

    // Muzzle/chest heights (Z-up) for the line-of-sight ray, matching NpcMovementSystem's combat aim.
    private const float _losMuzzleHeight = 1.2f;
    private const float _losChestHeight = 1.0f;

    // triggerPullTime / fireRestDuration / am1Cooldown are stored in milliseconds in the SDB.
    private const float _msToSeconds = 0.001f;
    private const uint _chargedShotReleaseMs = 400;
    private const uint _scopeInLeadMs = 1330;

    // A charge slower than this after its first half second ran into something
    private const float _chargeStuckSpeed = 2f;
    private const float _chargeStuckGraceSeconds = 0.5f;

    // Abilities whose chain only applies an effect that animates and hits whatever is in front, while the live AI ran the
    // NPC, by ability id: the effect, the marker it puts on everyone it hit, and the speed. Charge (34924) is a Brontodon's,
    // its effect 2800 runs for 6 s. The replays never show a Brontodon faster than about 13 m/s, the speed is a guess.
    private static readonly Dictionary<uint, (uint Effect, uint HitMarker, float Speed)> _charges = new()
    {
        [34924] = (2800, 1387, 12f),
    };

    private readonly IShard _shard;
    private readonly ILogger _logger;
    private readonly HostilityResolver _hostility;
    private readonly HashSet<ulong> _logged = [];

    // Per-NPC ranged fire state: countdown to the next single-shot trigger press. NPC attacks are modelled as 1ms
    // press/release bursts, matching the original monster attack shadowfields (WeaponBurstEnded = Fired + 1ms).
    private readonly Dictionary<ulong, float> _fireRest = [];
    private readonly Dictionary<ulong, BurstFireState> _burstFire = [];
    private readonly Dictionary<ulong, float[]> _abilityTimers = [];
    private readonly List<(ulong Npc, ulong Attacker, ulong At)> _assists = [];
    private readonly Dictionary<ulong, Charge> _activeCharges = [];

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

        RunAssists();
        RunCharges(dt);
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
            UpdateLeash(npc, comp);
            var aggro = !comp.Passive && IsCombatCapable(config) && !comp.IsReturning ? SelectTarget(npc, comp, ResolveAggroRadius(config) * comp.AggroRangeMultiplier) : null;

            if (aggro != null)
            {
                config.ActiveMode = config.OffensiveResolved != null ? NpcBehaviorMode.Offensive : NpcBehaviorMode.Base;
                var combat = config.CurrentResolved;

                // Melee distances count from the body's edge, a large creature's center never gets close to anyone
                var reach = IsMelee(combat.Style) ? npc.BodySize.Radius : 0f;

                // A thumper is a building, hit it from its wall rather than walking into its center
                if (aggro is ThumperEntity thumper)
                {
                    reach += _shard.Physics.GetBodyRadius(thumper);
                }

                // A ranged one stays inside its weapon's reach, counted from its body: Centauri Ticks with their 20 m spit stood
                // 21 to 23 m from the thumper they spat at in a 1.6 replay (RebeccaBlack_replay26, Arcfield's reading)
                var combatDist = combat.Spacing.CombatDist ?? DefaultCombatDist(combat.Style);
                if (!IsMelee(combat.Style) && npc.GetActiveWeaponDetails()?.Weapon is { Range: > 0f } weapon)
                {
                    combatDist = MathF.Min(combatDist, weapon.Range * 0.9f) + npc.BodySize.Radius;
                }

                combatDist += reach;
                var minDist = combat.Spacing.MinDist ?? 0f;

                // A melee one stands where it can swing and closes in as soon as the target steps out of its reach, its
                // abilities keep the authored distance
                var standoff = combatDist;
                var swingReach = float.MaxValue;
                if (IsMelee(combat.Style) && WeaponRange(npc) is > 0f and var swing)
                {
                    swingReach = reach + swing;
                    standoff = MathF.Min(combatDist, MathF.Max(reach, swingReach - NpcMovementSystem.CombatApproachHysteresis));
                }

                var engaging = !comp.HasCombat;
                var targetChanged = comp.CombatTargetId != aggro.EntityId;
                comp.SetCombat(aggro.EntityId, standoff, minDist, swingReach);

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
                var los = HasLineOfSight(npc, aggro);
                comp.SetCombatLos(los);

                RunCombatFire(npc, combat, aggro, combatDist, reach, dt, los);
            }
            else
            {
                if (comp.HasCombat)
                {
                    // Without the stop it keeps walking to where the fight was, and wandering or patrolling never resumes
                    comp.ClearCombat();
                    comp.Stop();
                    npc.SetNpcTarget(null);
                }

                StopFiring(npc);
                config.ActiveMode = NpcBehaviorMode.Base;
                ApplyIdleBehavior(npc, comp, config);
                Regenerate(npc, comp, dt);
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

    private static bool IsMelee(BehaviorStyle style)
    {
        return style is BehaviorStyle.Melee or BehaviorStyle.MeleeAdditive or BehaviorStyle.MeleeFullbody or BehaviorStyle.Charger or BehaviorStyle.Kamikaze;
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

    private static CharacterEntity? Attacker(IEntity? source)
    {
        return source switch
        {
            CharacterEntity character => character,
            VehicleEntity vehicle => vehicle.ControllingPlayer?.CharacterEntity,
            BaseAptitudeEntity entity => entity.Owner,
            _ => null,
        };
    }

    private static bool HasEffect(IAptitudeTarget target, uint effectId) => target.GetActiveEffects().Exists(state => state?.Effect.Id == effectId);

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

    private void UpdateLeash(CharacterEntity npc, NpcMovementComponent comp)
    {
        if (comp.Group is not { } group)
        {
            return;
        }

        var fromHome = HorizontalDistance(npc.Position, group.HomeOf(npc));
        if (!comp.IsReturning && fromHome > group.Rules.LeashDistance && !WasHitRecently(comp))
        {
            _logger.Debug("{Npc} gives up the chase {Distance:F0} m from its home and walks back", npc, fromHome);
            comp.Calm();
            comp.IsReturning = true;
        }
        else if (comp.IsReturning && fromHome <= group.Rules.Spread)
        {
            comp.IsReturning = false;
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

    private void OnEntityDamaged(EntityDamagedEvent evt)
    {
        // Whoever is behind the damage, the driver of a vehicle or the owner of a deployable too. Splash from an ally doesn't
        // turn the NPC on it and away from whoever attacked it.
        if (evt.Target is CharacterEntity { IsNpc: true, NpcMovement: { } comp } npc && Attacker(evt.Source) is { } attacker && attacker.EntityId != npc.EntityId
            && _hostility.CanDamage(npc, attacker))
        {
            if (comp.Group?.Contains(attacker) == true)
            {
                return;
            }

            var now = _shard.CurrentTimeLong;
            comp.LastDamagedAt = now;
            Aggro(npc, comp, attacker, now);
            if (comp.ObjectiveId != 0)
            {
                DecayThreat(comp);
                comp.Threat[attacker.EntityId] = comp.Threat.GetValueOrDefault(attacker.EntityId) + evt.DamageAmount;
            }

            CallAssists(npc, comp, attacker, now);
        }
    }

    private void CallAssists(CharacterEntity npc, NpcMovementComponent comp, CharacterEntity attacker, ulong now)
    {
        if (comp.Group is not { Rules.AssistDistance: > 0f } group)
        {
            return;
        }

        foreach (var member in group.Members)
        {
            if (member == npc || !member.IsAlive || member.NpcMovement is not { } other || other.IsProvokedBy(attacker.EntityId)
                || _assists.Exists(assist => assist.Npc == member.EntityId && assist.Attacker == attacker.EntityId))
            {
                continue;
            }

            var distance = HorizontalDistance(npc.Position, member.Position);
            if (distance <= group.Rules.AssistDistance)
            {
                var delay = _assistDelayMinMs + (ulong)(_assistDelayPerAssistDistanceMs * distance / group.Rules.AssistDistance) + (ulong)_rng.NextInt64((long)_assistDelayJitterMs);
                _assists.Add((member.EntityId, attacker.EntityId, now + delay));
            }
        }
    }

    // A charge runs straight on until it hits its target, passes it or gets stuck, then its effect goes too, or it would keep
    // hitting whatever the NPC walks into. Otherwise it ends with its effect.
    private void RunCharges(float dt)
    {
        foreach (var (npcId, charge) in _activeCharges.ToList())
        {
            charge.Seconds += dt;
            if (!_shard.Entities.TryGetValue(npcId, out var entity) || entity is not CharacterEntity { IsAlive: true } npc)
            {
                _activeCharges.Remove(npcId);
                continue;
            }

            var running = HasEffect(npc, charge.Effect);
            if (running && !ChargeIsOver(npc, charge))
            {
                _shard.Physics.ApplyPushVelocity(npc, charge.Velocity, PhysicsEngine.TimeStepSeconds * 2f);
                continue;
            }

            _activeCharges.Remove(npcId);
            if (running)
            {
                _shard.Abilities.DoRemoveEffect(npc, charge.Effect, _shard.CurrentTime);
            }
        }
    }

    private bool ChargeIsOver(CharacterEntity npc, Charge charge)
    {
        if (!_shard.Entities.TryGetValue(charge.TargetId, out var entity) || entity is not CharacterEntity { IsAlive: true } target)
        {
            return true;
        }

        var marked = HasEffect(target, charge.HitMarker);
        if (charge.TargetWasMarked)
        {
            charge.TargetWasMarked = marked;
        }
        else if (marked)
        {
            return true;
        }

        var toTarget = new Vector3(target.Position.X - npc.Position.X, target.Position.Y - npc.Position.Y, 0f);
        var velocity = _shard.Physics.GetNpcVelocity(npc);
        return Vector3.Dot(toTarget, charge.Velocity) <= 0f
            || (charge.Seconds > _chargeStuckGraceSeconds && new Vector2(velocity.X, velocity.Y).Length() < _chargeStuckSpeed);
    }

    private void RunAssists()
    {
        var now = _shard.CurrentTimeLong;
        for (var i = _assists.Count - 1; i >= 0; i--)
        {
            var (npcId, attackerId, at) = _assists[i];
            if (now < at)
            {
                continue;
            }

            _assists.RemoveAt(i);
            if (_shard.Entities.TryGetValue(npcId, out var entity) && entity is CharacterEntity { IsAlive: true, NpcMovement: { } comp } npc
                && _shard.Entities.TryGetValue(attackerId, out var other) && other is CharacterEntity { IsAlive: true } attacker)
            {
                Aggro(npc, comp, attacker, now);
            }
        }
    }

    // Damage turns one that is walking home around right away
    private void Aggro(CharacterEntity npc, NpcMovementComponent comp, CharacterEntity attacker, ulong now)
    {
        if (comp.IsReturning)
        {
            _logger.Debug("{Npc} turns around for {Attacker}", npc, attacker);
            comp.IsReturning = false;
        }

        if (comp.ProvokedBy != 0 && comp.ProvokedBy != attacker.EntityId && now < comp.ProvokedAt + _targetHoldMs)
        {
            return;
        }

        comp.Provoke(attacker.EntityId, now);
    }

    private bool WasHitRecently(NpcMovementComponent comp) => comp.LastDamagedAt != 0 && _shard.CurrentTimeLong < comp.LastDamagedAt + _chaseAfterHitMs;

    private void Regenerate(CharacterEntity npc, NpcMovementComponent comp, float dt)
    {
        var health = npc.CurrentHealth;
        var max = npc.MaxHealth.Value;
        if (health >= max || _shard.CurrentTimeLong < comp.LastDamagedAt + _regenDelayMs
            || SDBInterface.GetMonster(npc.StaticInfo.CharacterTypeId) is not { HealthRegen: > 0f } monster)
        {
            return;
        }

        npc.SetCurrentHealth(Math.Min(max, health + Math.Max(1, (int)(max * monster.HealthRegen / 100f * dt))));
    }

    // An NPC with an objective, e.g. the thumper of a wave, turns on an attacker whose threat reached its share of its
    // health, and a hunter goes for the players near it first. Otherwise the nearest hostile player in the aggro radius or
    // whoever provoked it.
    private IAptitudeTarget? SelectTarget(CharacterEntity npc, NpcMovementComponent comp, float aggroRadius)
    {
        if (Objective(npc, comp) is { } objective)
        {
            return Attacker(npc, comp) ?? (comp.HuntsNearObjective && FindAggroTarget(npc, comp, aggroRadius) is { } player ? player : objective);
        }

        return FindAggroTarget(npc, comp, aggroRadius);
    }

    // The attacker an NPC with an objective fights, null to go back to the objective. It keeps at one until its threat
    // fell below half the share or it went its patience without being hit, and only switches to one with 1.5 times the
    // threat. Arcfield's model, the numbers are guesses there too.
    private CharacterEntity? Attacker(CharacterEntity npc, NpcMovementComponent comp)
    {
        DecayThreat(comp);
        CharacterEntity? best = null;
        var bestThreat = 0f;
        CharacterEntity? current = null;
        foreach (var (id, threat) in comp.Threat.ToList())
        {
            if (Foe(npc, id) is not { } foe)
            {
                comp.Threat.Remove(id);
                continue;
            }

            if (id == comp.CombatTargetId)
            {
                current = foe;
            }

            if (threat > bestThreat)
            {
                best = foe;
                bestThreat = threat;
            }
        }

        var threshold = npc.MaxHealth.Value * comp.ObjectiveDamageShare;
        if (current != null && _shard.CurrentTimeLong > comp.LastDamagedAt + comp.ObjectivePatienceMs)
        {
            comp.Threat.Clear();
            return null;
        }

        if (current != null && comp.Threat[current.EntityId] >= threshold * 0.5f)
        {
            return best != null && bestThreat > comp.Threat[current.EntityId] * 1.5f ? best : current;
        }

        return best != null && bestThreat >= threshold ? best : null;
    }

    private static readonly ulong _threatHalfLifeMs = 8000;

    private void DecayThreat(NpcMovementComponent comp)
    {
        var now = _shard.CurrentTimeLong;
        var elapsed = now - comp.ThreatDecayedAt;
        comp.ThreatDecayedAt = now;
        if (elapsed == 0 || elapsed > now || comp.Threat.Count == 0)
        {
            return;
        }

        var factor = MathF.Pow(0.5f, elapsed / (float)_threatHalfLifeMs);
        foreach (var id in comp.Threat.Keys.ToList())
        {
            comp.Threat[id] *= factor;
        }
    }

    // One it may still fight: alive, targetable, hostile and not too far
    private CharacterEntity? Foe(CharacterEntity npc, ulong entityId)
    {
        return _shard.Entities.TryGetValue(entityId, out var entity)
               && entity is CharacterEntity { IsAlive: true, NotTargetable: false } foe
               && !IsHiddenFromNpcs(foe)
               && _hostility.CanDamage(npc, foe)
               && HorizontalDistance(npc.Position, foe.Position) <= _provokedLeashDistance
                   ? foe
                   : null;
    }

    private IAptitudeTarget? Objective(CharacterEntity npc, NpcMovementComponent comp)
    {
        if (comp.ObjectiveId == 0)
        {
            return null;
        }

        if (_shard.Entities.TryGetValue(comp.ObjectiveId, out var entity) && NpcTargets.IsValid(entity, out var objective)
            && _hostility.CanDamage(npc, entity))
        {
            return objective;
        }

        comp.ObjectiveId = 0;
        return null;
    }

    // Nearest hostile player in the aggro radius, unless its group only fights back, otherwise whoever provoked it. Neutral
    // monsters only fight whoever provoked them.
    private CharacterEntity? FindAggroTarget(CharacterEntity npc, NpcMovementComponent comp, float radius)
    {
        if (comp.ForcedTargetId != 0 && comp.ForcedTargetId != npc.EntityId && _shard.CurrentTimeLong < comp.ForcedTargetUntil
            && _shard.Entities.TryGetValue(comp.ForcedTargetId, out var forced)
            && forced is CharacterEntity { IsAlive: true, NotTargetable: false } forcedTarget
            && HorizontalDistance(npc.Position, forcedTarget.Position) <= _provokedLeashDistance)
        {
            return forcedTarget;
        }

        CharacterEntity? best = null;
        var bestDist = float.MaxValue;
        if (comp.Group is not { Rules.AttacksOnSight: false })
        {
            foreach (var entity in _shard.Entities.Values)
            {
                if (entity is not CharacterEntity { IsNpc: false, IsAlive: true } player)
                {
                    continue;
                }

                if (_hostility.GetStance(npc, player) != HostilityStance.Hostile)
                {
                    continue;
                }

                if (player.NotTargetable || IsHiddenFromNpcs(player))
                {
                    continue;
                }

                var d = HorizontalDistance(npc.Position, player.Position);
                if (d <= radius && d < bestDist)
                {
                    bestDist = d;
                    best = player;
                }
            }
        }

        return best ?? Provoker(npc, comp);
    }

    private CharacterEntity? Provoker(CharacterEntity npc, NpcMovementComponent comp)
    {
        if (comp.ProvokedBy == 0)
        {
            return null;
        }

        if (_shard.Entities.TryGetValue(comp.ProvokedBy, out var provoker)
            && provoker is CharacterEntity { IsAlive: true, NotTargetable: false } attacker
            && !IsHiddenFromNpcs(attacker)
            && _hostility.CanDamage(npc, attacker)
            && HorizontalDistance(npc.Position, attacker.Position) <= _provokedLeashDistance
            && (comp.Group != null || _shard.CurrentTimeLong < comp.LastDamagedAt + _provokedWithoutGroupMs))
        {
            return attacker;
        }

        comp.Calm();
        return null;
    }

    // Ranged fire control: drives the WeaponSim fire state machine while the target is in weapon range AND visible.
    // NPC attacks are 1ms trigger presses: FireBurst at T, FireEnd at T+1. By default they repeat every shot spacing
    // for triggerPullTime and then rest for fireRestDuration; singlePress behaviors press once per attack interval.
    private void RunCombatFire(CharacterEntity npc, ResolvedBehavior combat, IAptitudeTarget target, float combatDist, float reach, float dt, bool los)
    {
        var dist = HorizontalDistance(npc.Position, target.Position);
        var range = WeaponRange(npc);

        // The LOS raycast is done once per tick by the caller and passed in (also consumed by the movement system).
        var inRange = (range >= _rangedWeaponMinRange || ((combat.Style == BehaviorStyle.Ranged || IsMelee(combat.Style)) && range > 0f)) && dist - reach <= range && los
            && !npc.HasCombatFlag(CombatFlag.RestrictWeapon);
        var details = npc.GetActiveWeaponDetails();
        if (details?.Weapon is { } weapon && (weapon.MsChargeUp > 0 || (!combat.Cadence.SinglePress && WeaponSim.WeaponSim.IsHeldNpcFireMode(weapon))))
        {
            RunHeldTrigger(npc, combat, details, inRange, dt);
            RunAbilityTimers(npc, combat, target, combatDist - reach, dist - reach, dt, los);
            return;
        }

        if (!combat.Cadence.SinglePress)
        {
            RunBurstFire(npc, combat, details, inRange, dt);
            RunAbilityTimers(npc, combat, target, combatDist - reach, dist - reach, dt, los);
            return;
        }

        var interval = AttackIntervalSeconds(combat, details);

        var restLeft = _fireRest.TryGetValue(npc.EntityId, out var s) ? s : interval;
        if (!inRange)
        {
            _fireRest[npc.EntityId] = interval;
            RunAbilityTimers(npc, combat, target, combatDist - reach, dist - reach, dt, los);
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

        RunAbilityTimers(npc, combat, target, combatDist - reach, dist - reach, dt, los);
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
    private bool HasLineOfSight(CharacterEntity npc, IAptitudeTarget target)
    {
        var from = new Vector3(npc.Position.X, npc.Position.Y, npc.Position.Z + _losMuzzleHeight);
        var to = new Vector3(target.Position.X, target.Position.Y, target.Position.Z + _losChestHeight);
        var hit = _shard.Physics.SegmentRayCast(from, to, npc.EntityId, ignoreNpcs: true, lineOfSight: true);
        return !hit.Hit || hit.HitEntityId == target.EntityId;
    }

    // Ability (am1/am2) cadence: when a slot's cooldown has elapsed, the target is between the ability's min and max distance,
    // the NPC can see the target, and the behavior's chance roll passes, activate the ability (see CastAbility). The
    // cooldown is spent whether or not the chance roll succeeds, so a failed roll just skips this cycle.
    private void RunAbilityTimers(CharacterEntity npc, ResolvedBehavior combat, IAptitudeTarget target, float combatDist, float dist, float dt, bool los)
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
            if (timers[a.Slot] > 0f || dist > maxDist || dist < (a.MinDist ?? 0f) || !los)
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
    private void CastAbility(CharacterEntity npc, IAptitudeTarget target, uint abilityId, int slot)
    {
        var time = _shard.CurrentTime;

        _shard.Abilities.HandleActivateAbility(_shard, npc, abilityId, time, new AptitudeTargets(target), initiate: context => context.DamagePoints = npc.GetActiveWeaponDetails()?.WeaponProfile.DamagePerRound ?? 0);

        if (_charges.TryGetValue(abilityId, out var charge))
        {
            var toTarget = new Vector3(target.Position.X - npc.Position.X, target.Position.Y - npc.Position.Y, 0f);
            if (toTarget.LengthSquared() > 0.01f)
            {
                _activeCharges[npc.EntityId] = new Charge(target.EntityId, charge.Effect, charge.HitMarker, Vector3.Normalize(toTarget) * charge.Speed)
                {
                    TargetWasMarked = HasEffect(target, charge.HitMarker),
                };
            }
        }

        _logger.Debug(
            "[Behavior] npc={EntityId} cast am{Slot}Id={AbilityId} -> target={TargetId}",
            npc.EntityId,
            slot,
            abilityId,
            target.EntityId);
    }

    // Calm/idle behavior when not in combat: wanderers roam, idle/stand behaviors hold in place, pets trail their owner.
    private void ApplyIdleBehavior(CharacterEntity npc, NpcMovementComponent comp, NpcBehaviorConfig config)
    {
        var baseBehavior = config.BaseResolved;
        switch (baseBehavior.Style)
        {
            case BehaviorStyle.Pet:
                // Pets summoned by a pet item are set up by PetService; this covers pets spawned with an owner any other way.
                if (!comp.HasPetFollow && npc.Owner is { } owner)
                {
                    _shard.AI.PetFollow(npc, owner.EntityId, PetFollowSettings.For(config), passive: !IsCombatCapable(config));
                }

                break;

            case BehaviorStyle.Wanderer:
                if (!comp.HasWander)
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

    private sealed class Charge(ulong targetId, uint effect, uint hitMarker, Vector3 velocity)
    {
        public ulong TargetId { get; } = targetId;
        public uint Effect { get; } = effect;
        public uint HitMarker { get; } = hitMarker;
        public Vector3 Velocity { get; } = velocity;

        // The marker is shared with other charges and lasts 2 s, one already on the target isn't this charge's hit
        public bool TargetWasMarked { get; set; }
        public float Seconds { get; set; }
    }
}
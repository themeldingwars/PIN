using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Generic;
using BepuUtilities;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.Protocol;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.dbitems;
using GameServer.Systems.Aptitude;
using Serilog;

namespace GameServer.Systems.WeaponSim;

public class WeaponSim
{
    // Charge kept when switching between linked fire modes, unverified.
    private const float _chargeSwitchKeepFraction = 1.0f;
    private const uint _shotFireWaitMs = 500;
    private const uint _heldBurstRestampMs = 200;
    private const uint _heldBurstWindowMs = 1600;
    private const uint _npcProjectileMessageMs = 500;
    private const int _staleRoundMs = 1000;
    private const uint _reloadFireDelayMs = 50;
    private const uint _abilityFireLeadMs = 50;
    private const uint _spinRampStartBursts = 5;

    private readonly Dictionary<ulong, WeaponPlayerSim> _weaponSimState;
    private readonly HashSet<ulong> _npcChargeAttacks = [];
    private readonly Shard _shard;
    private readonly ILogger _logger;
    private readonly ulong _updateIntervalMs = 50;
    private bool _firingAttackAbility;
    private ulong _lastUpdate;

    public WeaponSim(Shard shard)
    {
        _shard = shard;
        _weaponSimState = [];
        _logger = shard.Logger.ForContext<WeaponSim>();
    }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        if (currentTime > _lastUpdate + _updateIntervalMs)
        {
            _lastUpdate = currentTime;
            var entities = GetWeaponSimPlayersEntities();
            foreach (var entity in entities)
            {
                ProcessEntity(entity as CharacterEntity);
            }
        }
    }

    /// <summary>
    ///     Enqueues a timestamped fire event into the per-weapon fire state machine.
    ///     Called from the GSS handlers and, for NPC-driven firing, from the AI behavior system.
    /// </summary>
    /// <param name="entity">Character that owns the weapon</param>
    /// <param name="evt">The event with its client time</param>
    public void EnqueueFireEvent(CharacterEntity entity, WeaponFireEvent evt)
    {
        var sim = GetOrCreatePlayerSim(entity.EntityId);
        InsertEventSorted(sim.Events, evt);
        if (ShardTime.After(evt.Time, sim.Fire.LatestClientTime))
        {
            sim.Fire.LatestClientTime = evt.Time;
        }
    }

    public void QueueAbilityProjectile(CharacterEntity entity, PendingAbilityProjectile pending)
    {
        if (entity.IsPlayerControlled && !_firingAttackAbility && entity.TryGetHeldFire(pending.FireTime, _shard.CurrentTime, out var heldTime, out var aim, out var velocity))
        {
            OnFireAbilityProjectile(entity, pending, heldTime, aim, velocity);
            return;
        }

        entity.EnqueueAbilityProjectile(pending);
    }

    public void OnAcquireWeaponTarget(CharacterEntity entity, uint time, ulong targetId)
    {
        EnqueueFireEvent(entity, new WeaponFireEvent { Time = time, Type = WeaponFireEventType.AcquireTarget, TargetId = targetId });
    }

    public void OnLoseWeaponTarget(CharacterEntity entity, uint time, ulong targetId)
    {
        EnqueueFireEvent(entity, new WeaponFireEvent { Time = time, Type = WeaponFireEventType.LoseTarget, TargetId = targetId });
    }

    public void OnFireWeaponProjectile(CharacterEntity entity, uint time, Vector3 localAimDir, Vector3? shooterVelocity = null)
    {
        EnqueueFireEvent(entity, new WeaponFireEvent
        {
            Time = time,
            Type = WeaponFireEventType.FireAimSample,
            Aim = localAimDir,
            Velocity = shooterVelocity
        });
    }

    /// <summary>
    ///     Fires an ability projectile using the aim vector from the client's FireWeaponProjectile.
    ///     Homing runs in the projectile simulation and a ballistic solution is applied for arcing
    ///     ammo unless the ability resolved its own origin and aim.
    /// </summary>
    /// <param name="entity">Character that fires</param>
    /// <param name="pending">Ability projectile info</param>
    /// <param name="time">Time of firing</param>
    /// <param name="localAimDir">The aim direction at the time of firing</param>
    /// <param name="shooterVelocity">The shooter velocity at the time of firing</param>
    public void OnFireAbilityProjectile(CharacterEntity entity, PendingAbilityProjectile pending, uint time, Vector3 localAimDir, Vector3? shooterVelocity = null)
    {
        var ammo = SDBInterface.GetAmmo(pending.AmmoType);
        if (ammo == null)
        {
            _logger.Warning("Will not fire ability projectile because failed to get ammo {AmmoType} (exec {ExecId})", pending.AmmoType, pending.ExecutionId);
            return;
        }

        float projectileSpeed = AbilityAmmoStat(entity, ammo.ProjectileSpeedStat, ammo.ProjectileSpeed);
        float impactRadius = AbilityAmmoStat(entity, ammo.ImpactRadiusStat, ammo.ImpactRadius);
        float maxRadius = AbilityAmmoStat(entity, ammo.MaxRadiusStat, ammo.MaxRadius);

        Vector3 origin;
        var originTime = entity.IsPlayerControlled ? time - _abilityFireLeadMs : time;
        if (pending.Aim is { } fixedAim)
        {
            localAimDir = fixedAim;
            origin = pending.Origin ?? entity.GetProjectileOrigin(originTime, localAimDir, shooterVelocity);
        }
        else
        {
            // Parabolic monster ammo needs a ballistic firing solution; a flat muzzle-to-chest aim drops into the ground.
            var preliminaryOrigin = pending.Origin ?? entity.GetProjectileOrigin(originTime, localAimDir, shooterVelocity);
            localAimDir = ResolveBallisticAim(entity, preliminaryOrigin, localAimDir, ammo, projectileSpeed);
            origin = pending.Origin ?? entity.GetProjectileOrigin(originTime, localAimDir, shooterVelocity);
        }

        var activeWeaponDetails = entity.GetActiveWeaponDetails();
        float damage = pending.UseWeaponDamage && activeWeaponDetails != null && activeWeaponDetails.Weapon != null
            ? activeWeaponDetails.WeaponProfile.DamagePerRound
            : pending.Damage;

        byte roundsToFire = pending.BurstCount > 0 ? pending.BurstCount : (byte)1;
        Vector3 aimForward = Vector3.Normalize(localAimDir);
        AbilityAimBasis(aimForward, out var aimRight, out var aimUp);

        // For an NPC the CombatView burst pair is the client's only "this attack started" signal. Stamp it at the
        // ability's logical fire time (which may be delayed by UpdateWaitAndFireOnce), with the single-shot +1ms end
        // used by original-server monster attacks.
        if (!entity.IsPlayerControlled)
        {
            entity.SetFireBurst(time);
            entity.SetFireEnd(time + 1);
        }

        // The original server writes the aim sample before the ability payload (WeaponProjectileFired then
        // AbilityProjectileFired). Players already predicted the shot, so only NPCs need the aim sample.
        if (!entity.IsPlayerControlled)
        {
            BroadcastWeaponProjectileFired(entity, time, localAimDir, shooterVelocity);
        }

        ulong homingTargetId = 0;
        Vector3? homingPoint = null;
        if (pending.UseHomingTarget && entity.TryGetProjectileTarget(pending.AmmoType, time, out var targetId, out var targetPoint))
        {
            if (targetId != 0)
            {
                homingTargetId = targetId;
            }
            else
            {
                homingPoint = targetPoint;
            }
        }

        BroadcastAbilityProjectileFired(entity, time, localAimDir, pending, shooterVelocity, roundsToFire, pending.Origin.HasValue ? origin - entity.Position : Vector3.Zero, homingTargetId);

        var sim = GetOrCreatePlayerSim(entity.EntityId);
        for (byte round = 0; round < roundsToFire; round++)
        {
            PRNG.PRNG.Spread(time, 0, (byte)(pending.SpreadSeed + round), aimForward, aimRight, aimUp, pending.Spread, sim.LastSpreadDirection, sim.LastSpreadTime, out Vector3 direction);
            sim.LastSpreadDirection = direction;
            sim.LastSpreadTime = time;
            uint trace = PRNG.PRNG.Trace(time, round);
            _shard.ProjectileSim.FireProjectile(entity, trace, origin, direction, ammo, pending.Range, projectileSpeed, impactRadius, maxRadius, damage, isAbilityProjectile: true, sourceExecutionId: pending.ExecutionId, fireTime: time, sourceAbilityId: pending.SourceAbilityId, homingTargetId: homingTargetId, homingPoint: homingPoint);
        }

        _logger.Debug("Fired ability projectile ammo={AmmoType} range={Range} burst={Burst} entity={Entity} exec={ExecId}", pending.AmmoType, pending.Range, roundsToFire, entity.EntityId, pending.ExecutionId);
    }

    public void RestockAmmo(CharacterEntity entity)
    {
        // A weapon without a state was never drawn and still has the full ammo of the last reset
        if (!_weaponSimState.TryGetValue(entity.EntityId, out var sim))
        {
            return;
        }

        foreach (var state in sim.AmmoStates)
        {
            if (state is not { HasAmmo: true })
            {
                continue;
            }

            int reserve = Math.Max(0, state.ClipMax + state.ReserveMax - state.Clip);
            if (reserve > state.Reserve)
            {
                state.Reserve = reserve;
                SyncAmmoView(entity, state, reserveOnly: true);
            }
        }
    }

    public bool NeedsAmmo(CharacterEntity entity, byte weaponSlot)
    {
        if (!_weaponSimState.TryGetValue(entity.EntityId, out var sim) || weaponSlot >= sim.AmmoStates.GetLength(0))
        {
            return false;
        }

        for (var mode = 0; mode < sim.AmmoStates.GetLength(1); mode++)
        {
            if (sim.AmmoStates[weaponSlot, mode] is { HasAmmo: true } state && NeedsAmmo(state.Clip + state.Reserve, state.ClipMax + state.ReserveMax))
            {
                return true;
            }
        }

        return false;
    }

    public void Forget(ulong entityId)
    {
        _weaponSimState.Remove(entityId);
    }

    public void ResetAmmoState(CharacterEntity entity)
    {
        _weaponSimState.Remove(entity.EntityId);

        // Weapon slot 1 (primary) maps to ammo slot 0, weapon slot 2 (secondary) to ammo slot 1.
        RestockAmmoSlot(entity, 1, 0);
        RestockAmmoSlot(entity, 2, 1);
    }

    public void StopNpcFire(CharacterEntity entity)
    {
        _npcChargeAttacks.Remove(entity.EntityId);
        if (!_weaponSimState.TryGetValue(entity.EntityId, out var sim))
        {
            return;
        }

        if (sim.HeldStamped)
        {
            EndHeldBurst(entity, sim, entity.GetActiveWeaponDetails()?.Weapon);
        }

        sim.Events.Clear();
        sim.NpcChargePending = false;
        sim.Fire.TriggerHeld = false;
        sim.Fire.ShotsRemainingInBurst = 0;
        if (sim.Fire.State == WeaponFireStateEnum.Firing)
        {
            sim.Fire.State = WeaponFireStateEnum.Idle;
        }
    }

    internal static bool IsContinuousFireMode(WeaponTemplateResult weapon)
    {
        var flags = (WeaponFlags)weapon.WeaponFlags;
        return !flags.BoltAction && flags.Chargeup is not (WeaponFlags.ChargeupMode.ScaledCharge or WeaponFlags.ChargeupMode.AutoCharge);
    }

    /// <summary>
    ///     True when the active mode is a FullCharge chargeup weapon: the first shot of a press is
    ///     gated on the weapon charge reaching the armed threshold.
    /// </summary>
    /// <param name="weapon">The active weapon template.</param>
    /// <returns>True when the mode is a FullCharge chargeup weapon.</returns>
    internal static bool IsFullCharge(WeaponTemplateResult weapon)
    {
        return ((WeaponFlags)weapon.WeaponFlags).Chargeup == WeaponFlags.ChargeupMode.FullCharge && weapon.MsChargeUp > 0;
    }

    internal static bool IsHeldNpcFireMode(WeaponTemplateResult weapon)
    {
        return IsFullCharge(weapon) || IsContinuousFireMode(weapon) || weapon.MsChargeUp > 0;
    }

    private static bool NeedsAmmo(int ammo, int max) => ammo < max && (max < 10000 || ammo <= max / 2);

    private static void AbilityAimBasis(Vector3 forward, out Vector3 right, out Vector3 up)
    {
        var reference = MathF.Abs(forward.Z) > 0.99f ? Vector3.UnitY : Vector3.UnitZ;
        right = Vector3.Normalize(Vector3.Cross(forward, reference));
        up = Vector3.Cross(right, forward);
    }

    private static void WeaponAimBasis(CharacterEntity entity, uint time, Vector3 forward, out Vector3 right, out Vector3 up)
    {
        entity.TryGetInterpolatedPose(time, null, out _, out var orientation, out _);
        var inverse = QuaternionEx.Inverse(orientation);
        var hint = Vector3.Cross(QuaternionEx.Transform(Vector3.UnitX, inverse), forward);
        hint = hint.LengthSquared() > 0.001f ? Vector3.Normalize(hint) : QuaternionEx.Transform(Vector3.UnitZ, inverse);
        right = Vector3.Normalize(Vector3.Cross(forward, hint));
        up = Vector3.Normalize(Vector3.Cross(right, forward));
    }

    /// <summary>
    ///     True when the active mode can never fire (the "spin-up" alt fire): it fires no
    ///     rounds and has no attack ability, so holding it only charges the weapon. The chargeup
    ///     stats are not required on this template — the charge is weapon-wide (main mode's).
    /// </summary>
    /// <param name="weapon">The active weapon template.</param>
    /// <param name="profile">The active weapon profile (clip/ammo capacities).</param>
    /// <returns>True when the mode can never fire and only charges the weapon.</returns>
    private static bool IsChargeOnlyMode(WeaponTemplateResult weapon, WeaponProfile profile)
    {
        bool canFire = profile.RoundsPerBurst > 0 || weapon.AttackAbility != 0;
        return !canFire;
    }

    /// <summary>
    ///     Captures the weapon-wide chargeup caps from the main (mode 0) template, falling back
    ///     to the active mode when the main template has no chargeup (e.g. spin-up-only layouts).
    /// </summary>
    /// <param name="player">The player's weapon simulation to store the caps on.</param>
    /// <param name="entity">The character whose weapon details provide the templates.</param>
    /// <param name="activeDetails">The currently active weapon's details (fallback source).</param>
    private static void CaptureChargeupCaps(WeaponPlayerSim player, CharacterEntity entity, CharacterEntity.ActiveWeaponDetails activeDetails)
    {
        WeaponProfile source;
        var mainDetails = entity.GetWeaponDetails(0);
        if (mainDetails != null && mainDetails.Weapon != null && mainDetails.WeaponProfile.MsChargeUp > 0)
        {
            source = mainDetails.WeaponProfile;
        }
        else if (activeDetails.WeaponProfile.MsChargeUp > 0)
        {
            source = activeDetails.WeaponProfile;
        }
        else
        {
            source = mainDetails != null && mainDetails.Weapon != null ? mainDetails.WeaponProfile : activeDetails.WeaponProfile;
        }

        player.ChargeCap = source.MsChargeUp;
        player.ChargeMin = source.MsChargeUpMin;
    }

    /// <summary>
    ///     The client aim/velocity sample for exactly the shot time; none when nothing matches.
    ///     Exact-time matching is deliberate: the shot time also seeds the spread PRNG, so a sample
    ///     from another time would desync both the aim and the spread.
    /// </summary>
    /// <param name="fire">Fire state holding the aim samples</param>
    /// <param name="shotTime">Shot time to find a sample for</param>
    /// <param name="sample">The sample for the shot time, when one exists</param>
    /// <returns>True when a sample for the exact shot time exists</returns>
    private static bool TryGetAimSample(WeaponFireState fire, uint shotTime, out FireAimSample sample)
    {
        foreach (var s in fire.AimSamples)
        {
            if (s.Time == shotTime)
            {
                sample = s;
                return true;
            }
        }

        sample = default;
        return false;
    }

    private static void TrimAimSamples(WeaponFireState fire, uint time)
    {
        while (fire.AimSamples.Count > 0 && ShardTime.Diff(time, fire.AimSamples[0].Time) > 1000)
        {
            fire.AimSamples.RemoveAt(0);
        }

        if (fire.AimSamples.Count > 32)
        {
            fire.AimSamples.RemoveRange(0, fire.AimSamples.Count - 32);
        }
    }

    private static void InsertEventSorted(List<WeaponFireEvent> events, WeaponFireEvent evt)
    {
        int lo = 0;
        int hi = events.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (ShardTime.AtOrBefore(events[mid].Time, evt.Time))
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        events.Insert(lo, evt);
    }

    private static void RestockAmmoSlot(CharacterEntity entity, byte weaponSlot, int ammoSlot)
    {
        var details = entity.GetWeaponDetails(weaponSlot, 0);
        if (details?.Weapon == null)
        {
            return;
        }

        var clip = details.WeaponProfile.BaseClipSize;
        var reserve = FullReserve(details.WeaponProfile);
        WriteAmmo(entity, ammoSlot, false, clip, reserve);
        if (entity.GetWeaponDetails(weaponSlot, 1) is not { Weapon: not null } alt)
        {
            return;
        }

        // Linked modes share the main's clip, the live servers sent it in the alt fields too
        if (IsLinked(details.Weapon) || IsLinked(alt.Weapon))
        {
            WriteAmmo(entity, ammoSlot, true, clip, reserve);
            return;
        }

        WriteAmmo(entity, ammoSlot, true, alt.WeaponProfile.BaseClipSize, FullReserve(alt.WeaponProfile));
    }

    // MaxAmmo includes the clip, the live servers sent 316 + 1'084 for a capacity of 1'400
    private static ushort FullReserve(WeaponProfile profile) => (ushort)Math.Max(0, profile.MaxAmmo - profile.BaseClipSize);

    private static bool IsLinked(WeaponTemplateResult weapon) => ((WeaponFlags)weapon.WeaponFlags).LinkedModes;

    private static bool HasZoomScope(CharacterEntity entity) => entity.GetWeaponDetails(0)?.Weapon is { ScopeId: not 0 } main
        && SDBInterface.GetWeaponScope(main.ScopeId) is { Minzoom: not 0f, Maxzoom: not 0f };

    private static bool FiresNoProjectile(CharacterEntity entity, CharacterEntity.ActiveWeaponDetails details) => details.Weapon.AttackAbility == 0
        && (SDBInterface.GetAmmo(entity.AmmoIdFor(details)) == null || (details.WeaponProfile.RoundsPerBurst == 0 && details.Weapon.AmmoPerBurst == 0));

    // An AmmoPerBurst of 0 fires for free, e.g. the Bio Rifle's heal beam (client 0x7AE300)
    private static bool HasRoundsFor(AmmoState ammo, WeaponTemplateResult weapon) => !ammo.HasAmmo || weapon.AmmoPerBurst <= 0 || ammo.Clip > 0;

    private static bool IsTap(WeaponTemplateResult weapon) => ((WeaponFlags)weapon.WeaponFlags).BoltAction && ((WeaponFlags)weapon.WeaponFlags).Chargeup != WeaponFlags.ChargeupMode.ScaledCharge;

    private static bool IsHeat(WeaponTemplateResult weapon) => ((WeaponFlags)weapon.WeaponFlags).Chargeup == WeaponFlags.ChargeupMode.Heat;

    private static uint HeatAt(CharacterEntity entity, WeaponFireState fire, WeaponProfile profile, uint time)
    {
        var elapsed = ShardTime.Diff(time, fire.HeatTime);
        var delay = WeaponSpreadMath.ScaleMs(profile.MsSpreadReturnDelay, profile.ModeFraction) + WeaponSpreadMath.ScaleMs(profile.MsPerBurst, profile.ModeFraction);
        if (fire.HeatMs == 0 || elapsed <= (int)delay)
        {
            return fire.HeatMs;
        }

        var cap = WeaponSpreadMath.ScaleMs(profile.MsChargeUpMax != 0 ? profile.MsChargeUpMax : profile.MsChargeUp, profile.ModeFraction);
        var rate = (uint)(WeaponSpreadMath.ScaleMs(profile.MsSpreadReturn, profile.ModeFraction) / MathF.Max(0.01f, entity.FireRateAt(time)));
        if (rate == 0)
        {
            return fire.HeatMs;
        }

        var cooled = (ulong)(uint)(elapsed - (int)delay) * cap / rate;
        return cooled >= fire.HeatMs ? 0 : fire.HeatMs - (uint)cooled;
    }

    private static void AddHeat(CharacterEntity entity, CharacterEntity.ActiveWeaponDetails details, WeaponFireState fire, uint shotTime)
    {
        var profile = details.WeaponProfile;
        var heat = HeatAt(entity, fire, profile, shotTime) + WeaponSpreadMath.ScaleMs(BurstSpacing(entity, details, shotTime), profile.ModeFraction);
        if (profile.MsChargeUpMax == 0)
        {
            heat = Math.Min(heat, WeaponSpreadMath.ScaleMs(profile.MsChargeUp, profile.ModeFraction));
        }

        fire.HeatMs = heat;
        fire.HeatTime = shotTime;
    }

    private static bool IsScaledCharge(WeaponTemplateResult weapon) => ((WeaponFlags)weapon.WeaponFlags).Chargeup == WeaponFlags.ChargeupMode.ScaledCharge;

    private static bool IsChargeScaledAmmo(WeaponTemplateResult weapon, WeaponProfile profile) => ((WeaponFlags)weapon.WeaponFlags).ChargeScaledAmmo && profile.MsChargeUp > 0;

    private static int RoundAway(float value) => (int)(value < 0f ? value - 0.5f : value + 0.5f);

    private static bool IsStandardFireMode(WeaponTemplateResult weapon) => ((WeaponFlags)weapon.WeaponFlags).Chargeup is WeaponFlags.ChargeupMode.None or WeaponFlags.ChargeupMode.DecayingCharge or WeaponFlags.ChargeupMode.ClipCharge;

    private static bool HasStandardFireModes(CharacterEntity entity)
    {
        var main = entity.GetWeaponDetails(0);
        var alt = entity.GetWeaponDetails(1);
        return main?.Weapon != null && IsStandardFireMode(main.Weapon) && (alt?.Weapon == null || IsStandardFireMode(alt.Weapon));
    }

    private static ClientWeaponModel ModelFor(CharacterEntity entity, WeaponPlayerSim sim)
    {
        var main = entity.GetWeaponDetails(0);
        var alt = entity.GetWeaponDetails(1);
        var slot = entity.WeaponIndex.Index;
        var model = sim.Models[slot];
        if (model == null || model.WeaponId != main.WeaponId)
        {
            model = new ClientWeaponModel { WeaponId = main.WeaponId };
            sim.Models[slot] = model;
        }

        model.HasAlt = alt?.Weapon != null;
        model.Linked = IsLinked(main.Weapon) || (model.HasAlt && IsLinked(alt.Weapon));
        model.Configure(0, main.Weapon.ReloadPenalty, main.WeaponProfile.MsBurstDuration, main.WeaponProfile.ReloadTime, IsTap(main.Weapon));
        if (model.HasAlt)
        {
            model.Configure(1, alt.Weapon.ReloadPenalty, alt.WeaponProfile.MsBurstDuration, alt.WeaponProfile.ReloadTime, IsTap(alt.Weapon));
        }

        return model;
    }

    private static float Accuracy(CharacterEntity entity) => MathF.Max(0f, entity.GetCurrentStatModifierValue(AptitudeStat.AccuracyModifier));

    private static uint ChargeMs(CharacterEntity entity, uint ms)
    {
        if (ms == 0)
        {
            return 0;
        }

        var chargeup = MathF.Max(0.01f, entity.GetCurrentStatModifierValue(AptitudeStat.WeaponChargeupMod));
        return Math.Max(1u, (uint)MathF.Round(ms * chargeup));
    }

    private static uint ClipChargeMs(WeaponTemplateResult weapon, AmmoState ammo, uint ms)
    {
        if (!((WeaponFlags)weapon.WeaponFlags).ChargeScaledAmmo || !ammo.HasAmmo || weapon.AmmoPerBurst <= 0 || ammo.Clip >= weapon.AmmoPerBurst)
        {
            return ms;
        }

        return Math.Min(ms, (uint)Math.Max(0, ammo.Clip) * ms / (uint)weapon.AmmoPerBurst);
    }

    private static uint HeldCharge(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, uint time)
    {
        var held = ShardTime.Since(time, sim.Fire.ChargeStartTime);
        return Math.Min(held, ClipChargeMs(details.Weapon, sim.Ammo, ChargeMs(entity, details.WeaponProfile.MsChargeUp)));
    }

    private static float ChargeFraction(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, uint time)
    {
        var full = ChargeMs(entity, details.WeaponProfile.MsChargeUp);
        if (!sim.Fire.ChargeRelease || full == 0)
        {
            return 1f;
        }

        return Math.Clamp(HeldCharge(entity, sim, details, time) / (float)full, 0f, 1f);
    }

    private static bool WaitsForRelease(WeaponFireState fire) => fire.ChargeRelease && fire.ChargeWaitsForRelease;

    private static bool ShotDueBy(WeaponFireState fire, uint time) => !WaitsForRelease(fire) && ShardTime.AtOrBefore(fire.NextShotTime, time);

    private static byte SimMode(CharacterEntity entity, WeaponPlayerSim player)
    {
        var mode = entity.GetActiveFireModeIndex();
        if (player.ActiveMode > 1 || player.WeaponId != (entity.GetActiveWeaponDetails()?.WeaponId ?? 0) || !player.Events.Exists(e => e.Type == WeaponFireEventType.SelectFireMode))
        {
            return mode;
        }

        return player.ActiveMode;
    }

    private static void DropReleaseCharge(WeaponFireState fire)
    {
        fire.NextShotTime = fire.ChargeStartTime;
        fire.ChargeRelease = false;
        fire.ChargeWaitsForRelease = false;
        fire.ShotsRemainingInBurst = 0;
        if (fire.State == WeaponFireStateEnum.Firing)
        {
            fire.State = WeaponFireStateEnum.Idle;
        }
    }

    private static int BurstAmmo(WeaponTemplateResult weapon, WeaponProfile profile, float chargeFraction, float consumption)
    {
        if (!IsChargeScaledAmmo(weapon, profile))
        {
            return Math.Max(0, (int)MathF.Round(weapon.AmmoPerBurst * consumption));
        }

        var ammo = RoundAway((weapon.MinAmmoPerBurst * (1f - chargeFraction)) + (weapon.AmmoPerBurst * chargeFraction));
        if (MathF.Abs(consumption - 1f) > 0.001f)
        {
            ammo = (int)(ammo * consumption);
        }

        return Math.Max(0, ammo);
    }

    private static int ChargeRounds(WeaponTemplateResult weapon, WeaponProfile profile, int ammo, float chargeFraction)
    {
        int rounds = profile.RoundsPerBurst;
        if (weapon.AmmoPerBurst == 0 || !((WeaponFlags)weapon.WeaponFlags).ChargeScaledAmmo || chargeFraction < 0.001f)
        {
            return rounds;
        }

        if (weapon.MinAmmoPerBurst == weapon.AmmoPerBurst)
        {
            return (int)MathF.Ceiling((weapon.MinRoundsPerBurst * (1f - chargeFraction)) + (rounds * chargeFraction));
        }

        return RoundAway(weapon.MinRoundsPerBurst + ((rounds - weapon.MinRoundsPerBurst) * (float)(ammo - weapon.MinAmmoPerBurst) / (weapon.AmmoPerBurst - weapon.MinAmmoPerBurst)));
    }

    private static bool CanPayBurst(CharacterEntity entity, AmmoState ammo, WeaponTemplateResult weapon, WeaponProfile profile, float chargeFraction)
    {
        if (!ammo.HasAmmo)
        {
            return true;
        }

        var consumption = MathF.Max(0f, entity.GetCurrentStatModifierValue(AptitudeStat.AmmoConsumption));
        var burstAmmo = BurstAmmo(weapon, profile, chargeFraction, consumption);
        var perShot = IsChargeScaledAmmo(weapon, profile) ? Math.Min(burstAmmo, ammo.Clip) : burstAmmo;
        return ammo.Clip >= perShot;
    }

    private static bool TryPayRound(AmmoState ammo, ref QueuedRound round)
    {
        if (!ammo.HasAmmo || round.Ammo <= 0)
        {
            return true;
        }

        if (ammo.Clip <= 0)
        {
            return false;
        }

        int paid = Math.Min(ammo.Clip, round.Ammo);
        round.Bullets = (byte)(paid * round.Bullets / round.Ammo);
        ammo.Clip -= paid;
        ammo.LastShotTime = round.Time;
        return true;
    }

    private static void WriteAmmo(CharacterEntity entity, int ammoSlot, bool alt, ushort? clip, ushort reserve)
    {
        var view = entity.Character_CombatView;
        var controller = entity.Character_CombatController;
        switch ((ammoSlot, alt))
        {
            case (0, false):
                if (view != null)
                {
                    view.Ammo_0Prop = reserve;
                }

                if (controller != null)
                {
                    if (clip.HasValue)
                    {
                        controller.Clip_0Prop = clip.Value;
                    }

                    controller.Ammo_0Prop = reserve;
                }

                break;
            case (1, false):
                if (view != null)
                {
                    view.Ammo_1Prop = reserve;
                }

                if (controller != null)
                {
                    if (clip.HasValue)
                    {
                        controller.Clip_1Prop = clip.Value;
                    }

                    controller.Ammo_1Prop = reserve;
                }

                break;
            case (0, true):
                if (view != null)
                {
                    view.AltAmmo_0Prop = reserve;
                }

                if (controller != null)
                {
                    if (clip.HasValue)
                    {
                        controller.AltClip_0Prop = clip.Value;
                    }

                    controller.AltAmmo_0Prop = reserve;
                }

                break;
            case (1, true):
                if (view != null)
                {
                    view.AltAmmo_1Prop = reserve;
                }

                if (controller != null)
                {
                    if (clip.HasValue)
                    {
                        controller.AltClip_1Prop = clip.Value;
                    }

                    controller.AltAmmo_1Prop = reserve;
                }

                break;
        }
    }

    // Starts 500 ms after the last shot or reload and adds every due round at once, as in the client (0x7ACE70)
    private static void RegenClip(CharacterEntity entity, AmmoState state, uint time)
    {
        if (!state.HasAmmo || state.RegenMs == 0 || state.Clip >= state.ClipMax || state.Reserve <= 0)
        {
            return;
        }

        var last = ShardTime.Max(state.LastShotTime, state.ReloadTime);
        uint start = last == 0 ? state.LastClipRegenTime : ShardTime.Max(last + 500, state.LastClipRegenTime);
        if (ShardTime.Before(time, start + state.RegenMs))
        {
            return;
        }

        uint due = (time - start) / state.RegenMs;
        state.LastClipRegenTime = start + (due * state.RegenMs);
        int rounds = (int)Math.Min(due, (uint)Math.Min(state.ClipMax - state.Clip, state.Reserve));
        state.Clip += rounds;
        state.Reserve -= rounds;
        SyncAmmoView(entity, state);
    }

    private static void SyncAmmoView(CharacterEntity entity, WeaponPlayerSim sim) => SyncAmmoView(entity, sim.Ammo);

    // A reserve change alone leaves the clip out, a sent clip would replace the client's prediction mid burst
    private static void SyncAmmoView(CharacterEntity entity, AmmoState ammo, bool reserveOnly = false)
    {
        if (!ammo.HasAmmo)
        {
            return;
        }

        ushort? clip = reserveOnly ? null : (ushort)Math.Max(0, ammo.Clip);
        var reserve = (ushort)Math.Max(0, ammo.Reserve);
        WriteAmmo(entity, ammo.Slot >= 2 ? 1 : 0, ammo.Mode == 1, clip, reserve);
        if (ammo.Shared)
        {
            WriteAmmo(entity, ammo.Slot >= 2 ? 1 : 0, true, clip, reserve);
        }
    }

    private static float AbilityAmmoStat(CharacterEntity entity, uint stat, float baseValue)
    {
        if (stat == 0)
        {
            return baseValue;
        }

        var value = entity.GetItemStat((ushort)stat);
        return value > 0f ? value : baseValue;
    }

    private static bool IsNpcChargedShot(WeaponTemplateResult weapon)
    {
        return weapon.MsChargeUp > 0 && !IsFullCharge(weapon) && !IsContinuousFireMode(weapon);
    }

    private static bool ShouldSendProjectileFired(CharacterEntity entity, WeaponPlayerSim sim, WeaponTemplateResult weapon, uint time)
    {
        if (entity.IsPlayerControlled || ((WeaponFlags)weapon.WeaponFlags).Chargeup is not (WeaponFlags.ChargeupMode.FullCharge or WeaponFlags.ChargeupMode.DecayingCharge))
        {
            return true;
        }

        if (sim.ProjectileMessageSent && ShardTime.Since(time, sim.LastProjectileMessageTime) <= _npcProjectileMessageMs)
        {
            return false;
        }

        sim.ProjectileMessageSent = true;
        sim.LastProjectileMessageTime = time;
        return true;
    }

    private static void StampHeldBurst(CharacterEntity entity, WeaponPlayerSim sim, uint time)
    {
        sim.ProjectileMessageSent = false;
        entity.SetFireBurst(time);
        sim.HeldStamped = true;
        sim.HeldWindowClosed = false;
        sim.HeldPressTime = time;
        sim.HeldStampTime = time;
    }

    private static void EndHeldBurst(CharacterEntity entity, WeaponPlayerSim sim, WeaponTemplateResult weapon)
    {
        if (weapon == null || !IsNpcChargedShot(weapon))
        {
            entity.SetFireEnd(sim.HeldStampTime + 1);
        }

        sim.HeldStamped = false;
        sim.HeldWindowClosed = true;
    }

    private static Action<Context> WithWeaponDamage(CharacterEntity entity)
    {
        var damage = entity.GetActiveWeaponDetails()?.WeaponProfile.DamagePerRound ?? 0;
        return context => context.DamagePoints = damage;
    }

    private static uint BurstSpacing(CharacterEntity entity, CharacterEntity.ActiveWeaponDetails details, uint time)
    {
        var fireRate = MathF.Max(0.01f, entity.FireRateAt(time));
        var spacing = (uint)((ulong)details.WeaponProfile.MsPerBurst * (uint)MathF.Round(fireRate * 1000f) / 1000);
        return Math.Max(Math.Max(1u, spacing), entity.IsPlayerControlled ? 0u : entity.NpcShotIntervalMs);
    }

    private static bool EventBeforeShot(WeaponFireEvent evt, WeaponFireState fire) => ShardTime.Before(evt.Time, fire.NextShotTime)
        || (evt.Time == fire.NextShotTime && (evt.Type is WeaponFireEventType.FireAimSample or WeaponFireEventType.AcquireTarget or WeaponFireEventType.LoseTarget
            || (evt.Type is WeaponFireEventType.FireEnd or WeaponFireEventType.FireCancel or WeaponFireEventType.SelectFireMode && fire.TriggerHeldTime != fire.NextShotTime)));

    private static bool SpinBurstFires(WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details)
    {
        return !IsChargeOnlyMode(details.Weapon, details.WeaponProfile) && sim.ChargeAt(sim.Fire.NextShotTime) >= sim.ChargeMin;
    }

    private static uint NextSpinBurst(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, uint time)
    {
        uint spacing = BurstSpacing(entity, details, time);
        uint charge = sim.ChargeAt(time);
        if (!sim.ChargeRising)
        {
            return charge < sim.ChargeMin ? time + (sim.ChargeMin - charge) : time + spacing;
        }

        uint origin = sim.ChargeTime - sim.Charge;
        uint next = origin;
        while (ShardTime.AtOrBefore(next, time))
        {
            charge = next - origin;
            if (charge < sim.ChargeMin)
            {
                next += sim.ChargeMin - charge;
            }
            else if (charge < sim.ChargeCap)
            {
                next += (uint)((ulong)(sim.ChargeCap - charge) * (spacing * (_spinRampStartBursts - 1)) / sim.ChargeCap) + spacing;
            }
            else
            {
                next = time - ((time - next) % spacing) + spacing;
            }
        }

        return next;
    }

    /// <summary>
    ///     Spawns a single weapon projectile directly from the weapon/ammo templates.
    /// </summary>
    /// <param name="entity">Character that fires</param>
    /// <param name="sim">Per-player weapon sim state</param>
    /// <param name="details">Active weapon details (mode template + attributes)</param>
    /// <param name="modeState">Spread state of the active fire mode</param>
    /// <param name="time">Client time of the shot</param>
    /// <param name="aim">Aim direction at shot time</param>
    /// <param name="velocity">Shooter velocity at shot time</param>
    /// <param name="origin">Projectile origin at shot time</param>
    /// <param name="spreadPct">Spread percent at shot time</param>
    /// <param name="aimSource">How the aim was resolved (sample/interpolated/pose)</param>
    private void FireWeaponDirect(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, WeaponModeState modeState, uint time, Vector3 aim, Vector3? velocity, Vector3 origin, float spreadPct, string aimSource, byte numBullets, byte totalBullets, ulong targetId, bool stampBurst)
    {
        var weapon = details.Weapon;
        var spreadProfile = details.WeaponProfile;

        // Resolve weapon attributes: stats from weapon override template defaults
        var attrsDict = details.Attributes;
        float range = spreadProfile.Range;

        // Ammo
        var ammoOverride = entity.GetAmmoOverride(details);
        var ammo = SDBInterface.GetAmmo(ammoOverride?.AmmoId ?? weapon.AmmoId);
        if (ammo == null)
        {
            _logger.Debug("[FireSim] {Weapon} has no ammo {AmmoId}, the shot of {Entity} is skipped", weapon.DebugName, weapon.AmmoId, entity);
            return;
        }

        // Ammo stat properties: stat ID from ammo points to weapon attribute to use
        float projectileSpeed = ammo.ProjectileSpeed;
        if (ammo.ProjectileSpeedStat != 0 && attrsDict.TryGetValue(ammo.ProjectileSpeedStat, out var speedAttr))
        {
            projectileSpeed = speedAttr;
        }

        float impactRadius = ammo.ImpactRadius;
        if (ammo.ImpactRadiusStat != 0 && attrsDict.TryGetValue(ammo.ImpactRadiusStat, out var impactAttr))
        {
            impactRadius = impactAttr;
        }

        float maxRadius = ammo.MaxRadius;
        if (ammo.MaxRadiusStat != 0 && attrsDict.TryGetValue(ammo.MaxRadiusStat, out var maxRadiusAttr))
        {
            maxRadius = maxRadiusAttr;
        }

        float damage = spreadProfile.DamagePerRound;
        if (ammoOverride != null)
        {
            damage = (damage * (ammoOverride.DamageMult == 0f ? 1f : ammoOverride.DamageMult)) + ammoOverride.DamageAdd;
        }

        // Parabolic monster ammo needs a ballistic firing solution; a flat muzzle-to-chest aim drops into the ground.
        aim = ResolveBallisticAim(entity, origin, aim, ammo, projectileSpeed);
        origin = entity.GetProjectileOrigin(time, aim, velocity);

        // NPCs have no FireBurst/FireEnd commands; the CombatView burst pair is the client-side attack signal. Stamp a
        // single-shot burst at the authoritative shot time (the AI now presses/releases in 1ms).
        var held = !entity.IsPlayerControlled && sim.Fire.TriggerHeld && IsHeldNpcFireMode(weapon);
        if (held)
        {
            if (!sim.HeldStamped && !sim.HeldWindowClosed)
            {
                StampHeldBurst(entity, sim, time);
            }
        }
        else if (!entity.IsPlayerControlled && stampBurst)
        {
            entity.SetFireBurst(time);
            entity.SetFireEnd(time + 1);
        }

        Vector3 aimForward = aim;
        WeaponAimBasis(entity, time, aimForward, out var aimRight, out var aimUp);
        var spreadSlot = entity.IsPlayerControlled ? entity.WeaponIndex.Index : weapon.SlotIndex;
        for (byte numBulletsFired = 0; numBulletsFired < numBullets; numBulletsFired++)
        {
            PRNG.PRNG.Spread(time, spreadSlot, numBulletsFired, aimForward, aimRight, aimUp, spreadPct, sim.LastSpreadDirection, sim.LastSpreadTime, out Vector3 direction);
            uint trace = PRNG.PRNG.Trace(time, numBulletsFired);
            _logger.Debug("FireWeaponDirect time={Time} trace={Trace} aimSource={AimSource}", time, trace, aimSource);
            var shotDamage = damage;
            byte shotDamageType = 0;
            if (entity.TryGetWeaponDamageConversion(out var convertedType, out var conversion))
            {
                shotDamage *= conversion;
                shotDamageType = convertedType;
            }

            _shard.ProjectileSim.FireProjectile(entity, trace, origin, direction, ammo, range, projectileSpeed, impactRadius, maxRadius, shotDamage, fireTime: time, headshotMult: details.WeaponProfile.HeadshotMult, carriesRiders: true, damageTypeOverride: shotDamageType, homingTargetId: targetId);
            sim.LastSpreadDirection = direction;
            sim.LastSpreadTime = time;
        }

        // Broadcast the aim sample to everyone who can see the shooter so clients spawn the projectile visual on the
        // server's aim. This is the single WeaponProjectileFired path for both players and NPCs (which have no
        // client). Fire *timing* (the client animation) is stamped separately on the CombatView via
        // SetFireBurst/SetFireEnd.
        if ((!sim.RoundFired || sim.LastRoundTime != time) && ShouldSendProjectileFired(entity, sim, weapon, time))
        {
            BroadcastWeaponProjectileFired(entity, time, aim, velocity);
        }

        sim.RoundFired = true;
        sim.LastRoundTime = time;

        WeaponSpreadMath.ApplyBurstSpreadUpdate(spreadProfile, modeState, numBullets, totalBullets, Accuracy(entity));

        modeState.LastBurstTime = time;
    }

    // Sends WeaponProjectileFired (the aim sample) to every player that has the shooter scoped in, so clients spawn the
    // projectile visual on the server's aim. Sent on the reliable channel to the entity's scoped players, which includes
    // the firing player (preserving the echo a client expects) plus everyone else who can see the shot.
    private void BroadcastWeaponProjectileFired(CharacterEntity entity, uint time, Vector3 aim, Vector3? velocity)
    {
        var message = new WeaponProjectileFired
        {
            ShortTime = (ushort)time,
            Aim = aim,
            HaveShooterVelocity = (byte)(velocity.HasValue ? 1 : 0),
        };

        if (velocity.HasValue)
        {
            message.ShooterVelocity = velocity.Value;
        }

        _shard.EntityMan.SendToScopedReliable(entity, message);
    }

    // Sends AbilityProjectileFired to every player that has the shooter scoped in, so clients render the ability
    // projectile on the server's aim/ammo. Mirrors BroadcastWeaponProjectileFired for weapon shots.
    private void BroadcastAbilityProjectileFired(CharacterEntity entity, uint time, Vector3 aim, PendingAbilityProjectile pending, Vector3? velocity, byte burstCount, Vector3 originOffset, ulong homingTargetId = 0)
    {
        var message = new AbilityProjectileFired
        {
            ShortTime = (ushort)time,
            OriginOffset = originOffset,
            Aim = aim,
            AmmoType = (ushort)pending.AmmoType,
            Range = pending.Range,
            Damage = (int)Math.Round(pending.Damage),
            BurstCount = burstCount,
            Spread = pending.Spread,
            SpreadSeed = 0,
            Unk5 = 0,
            Hardpoint = pending.Hardpoint,
            HaveHomingTarget = (byte)(pending.UseHomingTarget ? 1 : 0),
            HomingTarget = homingTargetId != 0 && _shard.Entities.TryGetValue(homingTargetId, out var homingTarget) ? homingTarget.AeroEntityId : default,
        };

        _shard.EntityMan.SendToScopedReliable(entity, message);
    }

    // Keeps one spread state per fire mode
    private WeaponPlayerSim GetOrCreatePlayerSim(ulong entityId)
    {
        if (!_weaponSimState.TryGetValue(entityId, out var player))
        {
            player = new WeaponPlayerSim();
            _weaponSimState[entityId] = player;
        }

        return player;
    }

    private CharacterEntity.ActiveWeaponDetails SimWeaponDetails(CharacterEntity entity)
    {
        var details = entity.GetActiveWeaponDetails();
        if (details?.Weapon == null || !_weaponSimState.TryGetValue(entity.EntityId, out var player))
        {
            return details;
        }

        var mode = SimMode(entity, player);
        return mode == entity.GetActiveFireModeIndex() ? details : entity.GetWeaponDetails(mode) ?? details;
    }

    private WeaponModeState GetOrCreateState(CharacterEntity entity, CharacterEntity.ActiveWeaponDetails activeWeaponDetails, uint time, byte? mode = null)
    {
        var player = GetOrCreatePlayerSim(entity.EntityId);

        uint weaponId = activeWeaponDetails.WeaponId;
        byte activeMode = mode ?? SimMode(entity, player);

        bool weaponChanged = player.WeaponId != weaponId;
        if (weaponChanged)
        {
            player.WeaponId = weaponId;
            player.Modes[0] = new WeaponModeState { WeaponId = weaponId, Movement = player.Movement };
            player.Modes[1] = new WeaponModeState { WeaponId = weaponId, Movement = player.Movement };
            player.Movement.AgilityProfile = entity.GetWeaponDetails(0)?.WeaponProfile ?? activeWeaponDetails.WeaponProfile;
            WeaponSpreadMath.UpdateMovementState(activeWeaponDetails.WeaponProfile, player.Modes[activeMode], player.Movement.CurrentMovementFlags, time);
            CaptureChargeupCaps(player, entity, activeWeaponDetails);
            player.Charge = 0;
            player.ChargeTime = time;
            player.ChargeRising = false;
            player.ForgetReleases();
        }

        bool modeChanged = player.ActiveMode != activeMode;
        if (weaponChanged || modeChanged)
        {
            byte otherMode = (byte)(1 - activeMode);
            var otherDetails = entity.GetWeaponDetails(otherMode);
            bool otherHasWeapon = otherDetails != null && otherDetails.Weapon != null;

            bool newHasScope = HasZoomScope(entity);
            bool newLinked = ((WeaponFlags)activeWeaponDetails.Weapon.WeaponFlags).LinkedModes;
            bool otherLinked = otherHasWeapon && ((WeaponFlags)otherDetails.Weapon!.WeaponFlags).LinkedModes;

            WeaponSpreadMath.SeedModeStateOnSwitch(
                activeWeaponDetails.WeaponProfile,
                player.Modes[activeMode],
                otherHasWeapon ? otherDetails.WeaponProfile : default,
                otherHasWeapon ? player.Modes[otherMode] : null,
                newHasScope,
                newLinked,
                otherLinked,
                time);

            var linkedSwitch = modeChanged && !weaponChanged && (newLinked || otherLinked);
            var keepReload = modeChanged && !weaponChanged && player.Fire.State == WeaponFireStateEnum.Reloading && (!entity.IsPlayerControlled || linkedSwitch);
            var reloadCompleteTime = player.Fire.ReloadCompleteTime;
            var nextShotTime = player.Fire.ChargeRelease ? player.Fire.ChargeStartTime : player.Fire.NextShotTime;
            player.Fire.Reset(modeChanged && !weaponChanged);
            if (keepReload)
            {
                player.Fire.State = WeaponFireStateEnum.Reloading;
                player.Fire.ReloadCompleteTime = reloadCompleteTime;
            }

            if (linkedSwitch)
            {
                player.Fire.NextShotTime = nextShotTime;
            }

            if (modeChanged && !weaponChanged)
            {
                // Chargeup: the charge is weapon-wide. Linked modes keep it across the
                // switch (with the switch loss); non-linked modes are a different weapon
                // template, so their charge does not carry over.
                uint charge = player.ChargeAt(time);
                player.SetCharge(
                    time,
                    (newLinked || otherLinked) ? (uint)(charge * _chargeSwitchKeepFraction) : 0,
                    false);
                if (!newLinked && !otherLinked)
                {
                    player.ForgetReleases();
                }
            }

            player.ActiveMode = activeMode;
        }

        player.Ammo = AmmoFor(entity, player, activeWeaponDetails, activeMode);
        return player.Modes[activeMode];
    }

    // Each weapon slot keeps the ammo of each fire mode, so switching weapons or modes doesn't carry a clip over. Linked
    // modes share the main mode's, the client syncs the clip between them. A different weapon in the slot starts full.
    private AmmoState AmmoFor(CharacterEntity entity, WeaponPlayerSim player, CharacterEntity.ActiveWeaponDetails active, byte mode)
    {
        var other = entity.GetWeaponDetails((byte)(1 - mode));
        var linked = IsLinked(active.Weapon) || (other?.Weapon != null && IsLinked(other.Weapon));
        var stateMode = linked ? (byte)0 : mode;
        var details = linked && mode != 0 && entity.GetWeaponDetails(0) is { Weapon: not null } main ? main : active;
        var slot = entity.WeaponIndex.Index;
        if (player.AmmoStates[slot, stateMode] is { } state && state.WeaponId == details.WeaponId)
        {
            RefreshAmmoLimits(state, details);
            return state;
        }

        state = new AmmoState
        {
            WeaponId = details.WeaponId,
            Slot = slot,
            Mode = stateMode,
            Shared = linked,
            HasAmmo = details.WeaponProfile.BaseClipSize > 0 && details.WeaponProfile.MaxAmmo > 0,
            ClipMax = details.WeaponProfile.BaseClipSize,
            ReserveMax = FullReserve(details.WeaponProfile),
            Clip = details.WeaponProfile.BaseClipSize,
            Reserve = FullReserve(details.WeaponProfile),
            LastClipRegenTime = _shard.CurrentTime,
            RegenMs = details.WeaponProfile.ClipRegenMs,
        };
        player.AmmoStates[slot, stateMode] = state;
        _logger.Debug("[FireSim] Ammo initialized weapon={Weapon} slot={Slot} mode={Mode} clip={Clip} reserve={Reserve}", details.Weapon.DebugName, slot, stateMode, state.Clip, state.Reserve);
        if (!state.HasAmmo && slot is 1 or 2)
        {
            WriteAmmo(entity, slot >= 2 ? 1 : 0, stateMode == 1, (ushort)Math.Max(0, state.Clip), (ushort)Math.Max(0, state.Reserve));
        }

        return state;
    }

    private void RefreshAmmoLimits(AmmoState state, CharacterEntity.ActiveWeaponDetails details)
    {
        var profile = details.WeaponProfile;
        var reserveMax = FullReserve(profile);
        if (state.ClipMax == profile.BaseClipSize && state.ReserveMax == reserveMax && state.RegenMs == profile.ClipRegenMs)
        {
            return;
        }

        _logger.Debug("[FireSim] Ammo limits changed weapon={Weapon} slot={Slot} mode={Mode} clip max {OldClip}->{Clip} reserve max {OldReserve}->{Reserve}", details.Weapon.DebugName, state.Slot, state.Mode, state.ClipMax, profile.BaseClipSize, state.ReserveMax, reserveMax);
        state.ClipMax = profile.BaseClipSize;
        state.ReserveMax = reserveMax;
        state.RegenMs = profile.ClipRegenMs;
        state.Clip = Math.Min(state.Clip, state.ClipMax);
        state.Reserve = Math.Min(state.Reserve, state.ReserveMax);
    }

    private void ProcessEntity(CharacterEntity entity)
    {
        RestampHeldBurst(entity);
        ProcessFire(entity);
        ProcessWeaponSpread(entity);
        DebugWeaponSpread(entity);
        RegenClips(entity);
        ProcessPendingAbilityProjectiles(entity);
    }

    private void RestampHeldBurst(CharacterEntity entity)
    {
        if (entity == null || entity.IsPlayerControlled || !_weaponSimState.TryGetValue(entity.EntityId, out var sim) || !sim.HeldStamped || !sim.Fire.TriggerHeld)
        {
            return;
        }

        var elapsed = ShardTime.Since(_shard.CurrentTime, sim.HeldStampTime);
        if (elapsed < _heldBurstRestampMs || elapsed >= int.MaxValue)
        {
            return;
        }

        if (sim.HeldWindowClosed)
        {
            return;
        }

        var next = sim.HeldStampTime + (elapsed / _heldBurstRestampMs * _heldBurstRestampMs);
        if (ShardTime.Since(next, sim.HeldPressTime) > _heldBurstWindowMs)
        {
            sim.HeldWindowClosed = true;
            return;
        }

        sim.HeldStampTime = next;
        entity.SetFireBurst(next);
        if (entity.GetActiveWeaponDetails()?.Weapon is { } weapon)
        {
            ActivateChargeAttackAbility(entity, weapon, next);
        }
    }

    private void ActivateChargeAttackAbility(CharacterEntity entity, WeaponTemplateResult weapon, uint time)
    {
        if (entity.IsPlayerControlled || weapon.AttackAbility == 0 || weapon.MsChargeUp == 0)
        {
            return;
        }

        var executionId = Guid.NewGuid();
        _firingAttackAbility = true;
        try
        {
            _shard.Abilities.HandleActivateAbility(_shard, entity, weapon.AttackAbility, time, new AptitudeTargets(), executionId: executionId, initiate: WithWeaponDamage(entity));
        }
        finally
        {
            _firingAttackAbility = false;
        }

        if (entity.TryConsumeAbilityProjectileByExecId(executionId).HasValue || !IsNpcChargedShot(weapon))
        {
            _npcChargeAttacks.Remove(entity.EntityId);
        }
        else
        {
            _npcChargeAttacks.Add(entity.EntityId);
        }
    }

    private void ApplyMovementStates(CharacterEntity entity, WeaponPlayerSim sim, WeaponProfile profile, WeaponModeState modeState, uint upTo)
    {
        if (!entity.IsPlayerControlled)
        {
            var current = entity.MovementStateContainer.MovementStateValue;
            if (current != modeState.CurrentMovementFlags)
            {
                WeaponSpreadMath.UpdateMovementState(profile, modeState, current, upTo);
            }

            return;
        }

        var model = sim.Models[entity.WeaponIndex.Index];
        foreach (var (time, movementState) in entity.GetMovementStates(sim.MovementAppliedTime, upTo))
        {
            if (movementState != modeState.CurrentMovementFlags)
            {
                var changeProfile = model != null && model.WeaponId == modeState.WeaponId && entity.GetWeaponDetails(model.ModeAt(time)) is { Weapon: not null } changeDetails ? changeDetails.WeaponProfile : profile;
                WeaponSpreadMath.UpdateMovementState(changeProfile, modeState, movementState, time);
            }

            sim.MovementAppliedTime = time;
        }
    }

    private void ProcessWeaponSpread(CharacterEntity entity)
    {
        var activeWeaponDetails = SimWeaponDetails(entity);
        if (activeWeaponDetails == null || activeWeaponDetails.Weapon == null)
        {
            return;
        }

        uint currentTime = _shard.CurrentTime;
        var weaponSimState = GetOrCreateState(entity, activeWeaponDetails, currentTime);

        ApplyMovementStates(entity, _weaponSimState[entity.EntityId], activeWeaponDetails.WeaponProfile, weaponSimState, currentTime);
        WeaponSpreadMath.RecoilInterpUpdate(activeWeaponDetails.WeaponProfile, weaponSimState, currentTime, snapshot: false);
    }

    /// <summary>
    ///     Drives the per-weapon fire state machine: drains queued fire events in client-time
    ///     order, fires scheduled shots, completes reloads and regens the clip.
    /// </summary>
    /// <param name="entity">Character with a weapon sim state</param>
    private void ProcessFire(CharacterEntity entity)
    {
        var passes = 0;
        bool modeSwitched;
        do
        {
            modeSwitched = ProcessFirePass(entity);
        }
        while (modeSwitched && ++passes < 8);
    }

    private bool ProcessFirePass(CharacterEntity entity)
    {
        var activeWeaponDetails = SimWeaponDetails(entity);
        if (activeWeaponDetails == null || activeWeaponDetails.Weapon == null)
        {
            return false;
        }

        if (entity.IsPlayerControlled && HasStandardFireModes(entity))
        {
            return ProcessModelPass(entity, activeWeaponDetails);
        }

        var weapon = activeWeaponDetails.Weapon;
        var weaponProfile = activeWeaponDetails.WeaponProfile;
        uint time = _shard.CurrentTime;
        var modeState = GetOrCreateState(entity, activeWeaponDetails, time);
        var sim = _weaponSimState[entity.EntityId];
        var fire = sim.Fire;

        if (sim.ReloadSyncTime != 0 && ShardTime.AtOrAfter(time, sim.ReloadSyncTime))
        {
            sim.ReloadSyncTime = 0;
            SyncAmmoView(entity, sim);
        }

        // Reload completion (before the shot/event loop so a resumed press can fire this tick)
        if (fire.State == WeaponFireStateEnum.Reloading && ShardTime.AtOrAfter(time, fire.ReloadCompleteTime))
        {
            CompleteReload(sim);
            fire.State = WeaponFireStateEnum.Idle;
            if (ShardTime.After(fire.ReloadCompleteTime + _reloadFireDelayMs, fire.NextShotTime))
            {
                fire.NextShotTime = fire.ReloadCompleteTime + _reloadFireDelayMs;
            }

            sim.SetChargeDirection(fire.ReloadCompleteTime, fire.TriggerHeld);
            sim.ReloadSyncTime = fire.ReloadCompleteTime + _reloadFireDelayMs;

            if (fire.TriggerHeld && IsContinuousFireMode(weapon))
            {
                uint readyTime = ShardTime.Max(fire.NextShotTime, fire.TriggerHeldTime);
                readyTime = ShardTime.Max(readyTime, fire.ReloadCompleteTime + _reloadFireDelayMs);
                uint readyCharge = sim.ChargeAt(readyTime);
                if (IsFullCharge(weapon) && readyCharge < sim.ChargeMin)
                {
                    fire.NextShotTime = readyTime + (sim.ChargeMin - readyCharge);
                    _logger.Debug(
                        "[FireSim] Reload ended uncharged (server={ServerTime} clientFireBurst={FireTime} charge={Charge}/{Cap} min={Min} ready={ReadyTime})",
                        _shard.CurrentTime,
                        fire.TriggerHeldTime,
                        readyCharge,
                        sim.ChargeCap,
                        sim.ChargeMin,
                        fire.NextShotTime);
                }
                else
                {
                    _logger.Debug("[FireSim] Resuming fire after reload (server={ServerTime} clientFireBurst={FireTime} ready={ReadyTime})", _shard.CurrentTime, fire.TriggerHeldTime, readyTime);
                    StartFiring(entity, sim, weapon, readyTime);
                }
            }

            if (fire.TriggerHeld && entity.IsPlayerControlled && IsScaledCharge(weapon) && !fire.ChargeRelease)
            {
                BeginReleaseCharge(entity, sim, activeWeaponDetails, ShardTime.Max(fire.ReloadCompleteTime, fire.TriggerHeldTime));
            }
        }

        if (fire.State == WeaponFireStateEnum.Idle
            && fire.TriggerHeld
            && (IsContinuousFireMode(weapon) || sim.NpcChargePending)
            && ShardTime.Before(fire.TriggerHeldTime, fire.NextShotTime)
            && HasRoundsFor(sim.Ammo, weapon)
            && ShardTime.AtOrBefore(fire.NextShotTime, time))
        {
            while (sim.Events.Count > 0 && ShardTime.AtOrBefore(sim.Events[0].Time, time) && EventBeforeShot(sim.Events[0], fire))
            {
                var earlier = sim.Events[0];
                sim.Events.RemoveAt(0);
                if (HandleFireEventSwitchesMode(entity, sim, activeWeaponDetails, earlier))
                {
                    return true;
                }
            }

            if (fire.State == WeaponFireStateEnum.Idle && fire.TriggerHeld && ShardTime.Before(fire.TriggerHeldTime, fire.NextShotTime))
            {
                _logger.Debug("[FireSim] Resuming fire at ready time (server={ServerTime} ready={ReadyTime} press={PressTime})", _shard.CurrentTime, fire.NextShotTime, fire.TriggerHeldTime);
                sim.NpcChargePending = false;
                StartFiring(entity, sim, weapon, ShardTime.Max(fire.NextShotTime, fire.TriggerHeldTime));
            }
        }

        while (true)
        {
            if (fire.QueuedRounds.Count > 0 && ShardTime.Diff(time, fire.QueuedRounds[0].Time) > _staleRoundMs)
            {
                fire.QueuedRounds.RemoveAt(0);
                continue;
            }

            if (fire.QueuedRounds.Count > 0
                && ShardTime.AtOrBefore(fire.QueuedRounds[0].Time, time)
                && (fire.State != WeaponFireStateEnum.Firing || WaitsForRelease(fire) || ShardTime.AtOrBefore(fire.QueuedRounds[0].Time, fire.NextShotTime)))
            {
                var round = fire.QueuedRounds[0];
                if (sim.Events.Count > 0 && ShardTime.Before(sim.Events[0].Time, round.Time))
                {
                    var earlier = sim.Events[0];
                    sim.Events.RemoveAt(0);
                    if (HandleFireEventSwitchesMode(entity, sim, activeWeaponDetails, earlier))
                    {
                        return true;
                    }

                    continue;
                }

                var roundDetails = round.Mode == sim.ActiveMode ? activeWeaponDetails : entity.GetWeaponDetails(round.Mode);
                if (roundDetails?.Weapon == null)
                {
                    fire.QueuedRounds.RemoveAt(0);
                    continue;
                }

                if (!IsShotReady(entity, sim, roundDetails, round.Time, time))
                {
                    TakeAimSamples(entity, sim, activeWeaponDetails, time);
                    if (!IsShotReady(entity, sim, roundDetails, round.Time, time))
                    {
                        break;
                    }
                }

                fire.QueuedRounds.RemoveAt(0);
                FireQueuedRound(entity, sim, roundDetails, round);
                SyncAmmoView(entity, sim);
                if (!HasRoundsFor(sim.Ammo, weapon) && !sim.Ammo.ClipEmptyTriggered)
                {
                    OnClipEmpty(entity, sim, weapon, round.Time);
                }

                continue;
            }

            bool shotDue = fire.State == WeaponFireStateEnum.Firing && ShotDueBy(fire, time);
            if (shotDue && entity.IsPlayerControlled && IsFullCharge(weapon) && !SpinBurstFires(sim, activeWeaponDetails))
            {
                if (sim.Events.Count > 0 && ShardTime.AtOrBefore(sim.Events[0].Time, time) && EventBeforeShot(sim.Events[0], fire))
                {
                    var earlier = sim.Events[0];
                    sim.Events.RemoveAt(0);
                    if (HandleFireEventSwitchesMode(entity, sim, activeWeaponDetails, earlier))
                    {
                        return true;
                    }

                    continue;
                }

                if (ShardTime.Before(fire.LatestClientTime, fire.NextShotTime) && ShardTime.Diff(time, fire.NextShotTime) < (int)_shotFireWaitMs)
                {
                    break;
                }

                SkipSpinBurst(entity, sim, activeWeaponDetails);
                continue;
            }

            if (shotDue && !IsShotReady(entity, sim, activeWeaponDetails, fire.NextShotTime, time))
            {
                TakeAimSamples(entity, sim, activeWeaponDetails, time);
                if (!IsShotReady(entity, sim, activeWeaponDetails, fire.NextShotTime, time))
                {
                    if (sim.Events.Count > 0 && EventBeforeShot(sim.Events[0], fire))
                    {
                        var earlier = sim.Events[0];
                        sim.Events.RemoveAt(0);
                        if (HandleFireEventSwitchesMode(entity, sim, activeWeaponDetails, earlier))
                        {
                            return true;
                        }

                        continue;
                    }

                    break;
                }
            }

            bool evtDue = sim.Events.Count > 0 && ShardTime.AtOrBefore(sim.Events[0].Time, time);
            if (!shotDue && !evtDue)
            {
                break;
            }

            var evt = evtDue ? sim.Events[0] : default;
            if (evtDue
                && fire.State == WeaponFireStateEnum.Idle
                && fire.TriggerHeld
                && (IsContinuousFireMode(weapon) || sim.NpcChargePending)
                && ShardTime.Before(fire.TriggerHeldTime, fire.NextShotTime)
                && ShardTime.AtOrBefore(fire.NextShotTime, evt.Time)
                && HasRoundsFor(sim.Ammo, weapon))
            {
                _logger.Debug("[FireSim] Resuming fire before a later event (server={ServerTime} ready={ReadyTime} event={EventTime})", _shard.CurrentTime, fire.NextShotTime, evt.Time);
                sim.NpcChargePending = false;
                StartFiring(entity, sim, weapon, fire.NextShotTime);
                continue;
            }

            bool eventFirst = evtDue && (!shotDue || EventBeforeShot(evt, fire));

            if (eventFirst)
            {
                sim.Events.RemoveAt(0);
                if (HandleFireEventSwitchesMode(entity, sim, activeWeaponDetails, evt))
                {
                    return true;
                }
            }
            else if (!TryFireScheduledShot(entity, sim, activeWeaponDetails, modeState, fire))
            {
                OnClipEmpty(entity, sim, weapon, fire.NextShotTime);
                break;
            }
        }

        return false;
    }

    private bool ProcessModelPass(CharacterEntity entity, CharacterEntity.ActiveWeaponDetails activeWeaponDetails)
    {
        uint now = _shard.CurrentTime;
        var modeState = GetOrCreateState(entity, activeWeaponDetails, now);
        var sim = _weaponSimState[entity.EntityId];
        var fire = sim.Fire;
        var model = ModelFor(entity, sim);

        if (sim.ReloadSyncTime != 0 && ShardTime.AtOrAfter(now, sim.ReloadSyncTime))
        {
            sim.ReloadSyncTime = 0;
            SyncAmmoView(entity, sim);
        }

        while (true)
        {
            var limit = now;
            var evtDue = sim.Events.Count > 0 && ShardTime.AtOrBefore(sim.Events[0].Time, now);
            if (evtDue)
            {
                limit = sim.Events[0].Time;
            }

            if (model.TryCompleteReload(limit, out var reloadEnd))
            {
                fire.ReloadCompleteTime = reloadEnd;
                CompleteReload(sim);
                fire.State = WeaponFireStateEnum.Idle;
                sim.ReloadSyncTime = reloadEnd + _reloadFireDelayMs;
                continue;
            }

            var horizon = evtDue ? limit - 1 : limit;
            var burstDue = model.TryGetDueBurst(horizon, out var burstMode, out var burstTime);
            var roundDue = fire.QueuedRounds.Count > 0 && ShardTime.AtOrBefore(fire.QueuedRounds[0].Time, horizon);
            if (burstDue && roundDue && ShardTime.Before(fire.QueuedRounds[0].Time, burstTime))
            {
                burstDue = false;
            }

            if (burstDue)
            {
                var burstDetails = burstMode == sim.ActiveMode ? activeWeaponDetails : entity.GetWeaponDetails(burstMode);
                if (burstDetails?.Weapon == null || !HasRoundsFor(sim.Ammo, burstDetails.Weapon))
                {
                    model.SkipBurst(burstMode, horizon);
                    if (burstDetails?.Weapon != null && !sim.Ammo.ClipEmptyTriggered)
                    {
                        OnClipEmpty(entity, sim, burstDetails.Weapon, burstTime);
                    }

                    continue;
                }

                if (!IsShotReady(entity, sim, burstDetails, burstTime, now))
                {
                    TakeAimSamples(entity, sim, burstDetails, now);
                    if (!IsShotReady(entity, sim, burstDetails, burstTime, now))
                    {
                        break;
                    }
                }

                var burstState = sim.Modes[burstMode] ?? modeState;
                if (sim.Ammo.HasAmmo && !IsChargeScaledAmmo(burstDetails.Weapon, burstDetails.WeaponProfile)
                    && sim.Ammo.Clip < BurstAmmo(burstDetails.Weapon, burstDetails.WeaponProfile, 0f, MathF.Max(0f, entity.GetCurrentStatModifierValue(AptitudeStat.AmmoConsumption))))
                {
                    _logger.Debug("[FireSim] Burst needs more ammo than the clip holds (server={ServerTime} client={ClientTime} clip={Clip} weapon={Weapon})", _shard.CurrentTime, burstTime, sim.Ammo.Clip, burstDetails.Weapon.DebugName);
                    model.MissBurst(burstMode, burstTime, BurstSpacing(entity, burstDetails, burstTime));
                    continue;
                }

                if (burstDetails.Weapon.BurstAbility != 0)
                {
                    ActivateBurstAbility(entity, burstDetails.Weapon, burstTime);
                }

                if (!FireShot(entity, sim, burstDetails, burstState, burstTime))
                {
                    model.SkipBurst(burstMode, horizon);
                    continue;
                }

                model.CommitBurst(burstMode, burstTime, BurstSpacing(entity, burstDetails, burstTime));
                continue;
            }

            if (roundDue)
            {
                var round = fire.QueuedRounds[0];
                var roundDetails = round.Mode == sim.ActiveMode ? activeWeaponDetails : entity.GetWeaponDetails(round.Mode);
                if (roundDetails?.Weapon == null)
                {
                    fire.QueuedRounds.RemoveAt(0);
                    continue;
                }

                if (!IsShotReady(entity, sim, roundDetails, round.Time, now))
                {
                    TakeAimSamples(entity, sim, roundDetails, now);
                    if (!IsShotReady(entity, sim, roundDetails, round.Time, now))
                    {
                        break;
                    }
                }

                fire.QueuedRounds.RemoveAt(0);
                FireQueuedRound(entity, sim, roundDetails, round);
                SyncAmmoView(entity, sim);
                continue;
            }

            if (!evtDue)
            {
                break;
            }

            var evt = sim.Events[0];
            sim.Events.RemoveAt(0);
            switch (evt.Type)
            {
                case WeaponFireEventType.FireBurst:
                    fire.TriggerHeld = true;
                    fire.TriggerHeldTime = evt.Time;
                    model.Press(evt.Time);
                    break;
                case WeaponFireEventType.FireEnd:
                case WeaponFireEventType.FireCancel:
                    fire.TriggerHeld = false;
                    model.Release(evt.Time);
                    break;
                case WeaponFireEventType.FireInputIgnored:
                    if (evt.Value != 0)
                    {
                        fire.TriggerHeld = false;
                        model.Release(evt.Time);
                    }

                    break;
                case WeaponFireEventType.ReloadWeapon:
                    if (sim.Ammo.HasAmmo && sim.Ammo.Reserve > 0 && model.TryStartReload(evt.Time, out var reloadStart, out var reloadDone))
                    {
                        fire.State = WeaponFireStateEnum.Reloading;
                        fire.ReloadCompleteTime = reloadDone;
                        fire.TriggerHeld = false;
                        ActivateWeaponAbility(entity, activeWeaponDetails.Weapon.ReloadAbility, reloadStart);
                    }

                    break;
                case WeaponFireEventType.CancelReload:
                    model.CancelReload(evt.Time);
                    break;
                case WeaponFireEventType.SelectFireMode:
                    model.SelectMode(evt.Value, evt.Time);
                    HandleFireEvent(entity, sim, activeWeaponDetails, evt);
                    return true;
                case WeaponFireEventType.SelectWeapon:
                    model.SelectMode(0, evt.Time);
                    model.Release(evt.Time);
                    HandleFireEvent(entity, sim, activeWeaponDetails, evt);
                    return true;
                default:
                    HandleFireEvent(entity, sim, activeWeaponDetails, evt);
                    break;
            }
        }

        return false;
    }

    private bool HandleFireEventSwitchesMode(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, WeaponFireEvent evt)
    {
        HandleFireEvent(entity, sim, details, evt);
        return evt.Type == WeaponFireEventType.SelectFireMode;
    }

    /// <summary>
    ///     Holstered weapons and the inactive fire mode regenerate too, as in the client (0x7B16D0).
    /// </summary>
    private void RegenClips(CharacterEntity entity)
    {
        if (!_weaponSimState.TryGetValue(entity.EntityId, out var sim))
        {
            return;
        }

        foreach (var state in sim.AmmoStates)
        {
            // No regen during a reload, the delay restarts at its end
            if (state != null && !(state == sim.Ammo && sim.Fire.State == WeaponFireStateEnum.Reloading))
            {
                RegenClip(entity, state, _shard.CurrentTime);
            }
        }
    }

    private void HandleFireEvent(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, WeaponFireEvent evt)
    {
        var weapon = details.Weapon;
        var fire = sim.Fire;

        switch (evt.Type)
        {
            case WeaponFireEventType.FireAimSample:
                fire.AimSamples.Add(new FireAimSample { Time = evt.Time, Aim = evt.Aim, Velocity = evt.Velocity });
                TrimAimSamples(fire, evt.Time);
                break;

            case WeaponFireEventType.AcquireTarget:
                if (evt.TargetId != 0 && !fire.Targets.Contains(evt.TargetId))
                {
                    fire.Targets.Add(evt.TargetId);
                }

                break;

            case WeaponFireEventType.LoseTarget:
                fire.Targets.Remove(evt.TargetId);
                break;

            case WeaponFireEventType.FireBurst:
                // Remember the press and its client time; a reload in progress resumes from it.
                fire.TriggerHeld = true;
                fire.TriggerHeldTime = evt.Time;

                if (!entity.IsPlayerControlled && IsHeldNpcFireMode(weapon))
                {
                    if (IsFullCharge(weapon))
                    {
                        sim.SetCharge(evt.Time, 0, true);
                    }

                    StampHeldBurst(entity, sim, evt.Time);
                    ActivateChargeAttackAbility(entity, weapon, evt.Time);
                }

                if (fire.State == WeaponFireStateEnum.Reloading)
                {
                    _logger.Debug("[FireSim] FireBurst held during reload (server={ServerTime} client={ClientTime}); will resume if continuous", _shard.CurrentTime, evt.Time);
                    break; // resume at reload completion
                }

                if (entity.IsPlayerControlled && IsFullCharge(weapon))
                {
                    PressSpinUp(entity, sim, details, evt.Time);
                    break;
                }

                sim.SetChargeDirection(evt.Time, true);

                if (IsChargeOnlyMode(weapon, details.WeaponProfile))
                {
                    _logger.Debug("[FireSim] FireBurst in spin-up mode (server={ServerTime} client={ClientTime} charge={Charge}/{Cap})", _shard.CurrentTime, evt.Time, sim.Charge, sim.ChargeCap);
                    break;
                }

                if (!HasRoundsFor(sim.Ammo, weapon))
                {
                    if (!sim.Ammo.ClipEmptyTriggered)
                    {
                        OnClipEmpty(entity, sim, weapon, evt.Time);
                    }

                    break;
                }

                if (!entity.IsPlayerControlled && IsNpcChargedShot(weapon))
                {
                    sim.NpcChargePending = true;
                    fire.NextShotTime = evt.Time + weapon.MsChargeUp;
                    break;
                }

                if (IsFullCharge(weapon))
                {
                    // Rotary Cannon, HMG
                    uint slot = ShardTime.Max(fire.NextShotTime, evt.Time);
                    uint lost = slot - evt.Time;
                    uint pressCharge = sim.ChargeAt(evt.Time);
                    uint slotCharge = pressCharge > lost ? pressCharge - lost : 0;
                    if (slot != evt.Time)
                    {
                        sim.SetCharge(slot, slotCharge, true);
                    }

                    if (slotCharge < sim.ChargeMin)
                    {
                        fire.NextShotTime = slot + (sim.ChargeMin - slotCharge);
                        _logger.Debug("[FireSim] FireBurst while charging (server={ServerTime} client={ClientTime} charge={Charge}/{Cap} min={Min} ready={ReadyTime})", _shard.CurrentTime, evt.Time, slotCharge, sim.ChargeCap, sim.ChargeMin, fire.NextShotTime);
                        break;
                    }
                }

                if (entity.IsPlayerControlled && IsScaledCharge(weapon))
                {
                    if (!fire.ChargeRelease)
                    {
                        BeginReleaseCharge(entity, sim, details, evt.Time);
                    }

                    break;
                }

                if (ShardTime.After(fire.NextShotTime, evt.Time))
                {
                    _logger.Debug("[FireSim] FireBurst during down period (server={ServerTime} client={ClientTime} ready={ReadyTime})", _shard.CurrentTime, evt.Time, fire.NextShotTime);
                    break;
                }

                StartFiring(entity, sim, weapon, evt.Time);
                break;

            case WeaponFireEventType.FireEnd:
            case WeaponFireEventType.FireCancel:
                if (evt.Type == WeaponFireEventType.FireEnd && fire.ChargeRelease && fire.State == WeaponFireStateEnum.Firing && (WaitsForRelease(fire) || ShardTime.Before(evt.Time, fire.NextShotTime)))
                {
                    fire.TriggerHeld = false;
                    sim.SetChargeDirection(evt.Time, false);
                    if (ShardTime.After(evt.Time, fire.ChargeStartTime))
                    {
                        fire.NextShotTime = evt.Time;
                        fire.ChargeWaitsForRelease = false;
                        break;
                    }

                    _logger.Debug("[FireSim] Released before the charge started (server={ServerTime} client={ClientTime} start={StartTime})", _shard.CurrentTime, evt.Time, fire.ChargeStartTime);
                    DropReleaseCharge(fire);
                    break;
                }

                if (fire.ChargeRelease)
                {
                    DropReleaseCharge(fire);
                }

                if (fire.State != WeaponFireStateEnum.Reloading)
                {
                    sim.SetChargeDirection(evt.Time, false);
                }

                if (sim.HeldStamped && !entity.IsPlayerControlled)
                {
                    EndHeldBurst(entity, sim, weapon);
                }

                sim.NpcChargePending = false;

                fire.TriggerHeld = false;
                fire.ShotsRemainingInBurst = 0;
                if (fire.State == WeaponFireStateEnum.Firing)
                {
                    fire.State = WeaponFireStateEnum.Idle; // leave Reloading untouched
                }

                break;

            case WeaponFireEventType.FireInputIgnored:
                if (evt.Value != 0)
                {
                    if (fire.State != WeaponFireStateEnum.Reloading)
                    {
                        sim.SetChargeDirection(evt.Time, false);
                    }

                    if (fire.ChargeRelease)
                    {
                        DropReleaseCharge(fire);
                    }

                    fire.TriggerHeld = false;
                    fire.ShotsRemainingInBurst = 0;
                    if (fire.State == WeaponFireStateEnum.Firing)
                    {
                        fire.State = WeaponFireStateEnum.Idle; // leave Reloading untouched
                    }
                }

                _logger.Debug("[FireSim] FireInputIgnored (server={ServerTime} client={ClientTime} ignored={Ignored})", _shard.CurrentTime, evt.Time, evt.Value);
                break;

            case WeaponFireEventType.UseScope:
                break;

            case WeaponFireEventType.SelectWeapon:
                sim.SetChargeDirection(evt.Time, false);
                fire.Reset();
                break;

            case WeaponFireEventType.SelectFireMode:
                if (evt.Value == sim.ActiveMode)
                {
                    HandleFireEvent(entity, sim, details, evt with { Type = WeaponFireEventType.FireEnd });
                    break;
                }

                sim.SetChargeDirection(evt.Time, false);
                if (evt.Value <= 1 && entity.GetWeaponDetails(evt.Value) is { Weapon: not null } next)
                {
                    GetOrCreateState(entity, next, evt.Time, evt.Value);
                }

                break;

            case WeaponFireEventType.ReloadWeapon:
                if (fire.State != WeaponFireStateEnum.Reloading)
                {
                    StartReload(entity, sim, weapon, evt.Time);
                }

                break;

            case WeaponFireEventType.CancelReload:
                if (fire.State == WeaponFireStateEnum.Reloading)
                {
                    fire.State = WeaponFireStateEnum.Idle;
                }

                break;
        }
    }

    private bool TryGetShotAimSample(WeaponFireState fire, WeaponTemplateResult weapon, uint shotTime, bool preferAbilityTime, out FireAimSample sample, out string source)
    {
        bool hasAbilityTime = weapon.AttackAbility != 0;
        uint abilityTime = shotTime + PendingAbilityProjectile.ClientFireDelayMs;
        if (preferAbilityTime && hasAbilityTime && TryGetAimSample(fire, abilityTime, out sample))
        {
            source = "sample+50";
            return true;
        }

        if (TryGetAimSample(fire, shotTime, out sample))
        {
            source = "sample";
            return true;
        }

        if (!preferAbilityTime && hasAbilityTime && TryGetAimSample(fire, abilityTime, out sample))
        {
            source = "sample+50";
            return true;
        }

        source = "pose";
        return false;
    }

    private bool IsShotReady(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, uint shotTime, uint currentTime)
    {
        if (!entity.IsPlayerControlled || FiresNoProjectile(entity, details))
        {
            return true;
        }

        return TryGetShotAimSample(sim.Fire, details.Weapon, shotTime, true, out _, out _)
            || ShardTime.Diff(currentTime, shotTime) >= (int)_shotFireWaitMs;
    }

    private void TakeAimSamples(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, uint currentTime)
    {
        for (var i = 0; i < sim.Events.Count;)
        {
            var evt = sim.Events[i];
            if (evt.Type == WeaponFireEventType.FireAimSample && ShardTime.AtOrBefore(evt.Time, currentTime))
            {
                sim.Events.RemoveAt(i);
                HandleFireEvent(entity, sim, details, evt);
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>
    ///     Fires the next scheduled shot at its client time and advances the press schedule.
    ///     Returns false when there is not enough ammo for a full shot.
    /// </summary>
    /// <param name="entity">The character firing.</param>
    /// <param name="sim">The character's weapon simulation.</param>
    /// <param name="details">The active weapon's details.</param>
    /// <param name="modeState">The active fire-mode state (press schedule).</param>
    /// <param name="fire">The fire state (ammo and shot bookkeeping).</param>
    /// <returns>True when the shot was fired; false when there is not enough ammo for a full shot.</returns>
    private bool TryFireScheduledShot(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, WeaponModeState modeState, WeaponFireState fire)
    {
        var shotTime = fire.NextShotTime;
        var releaseShot = fire.ChargeRelease;
        if (fire.ChargeRelease)
        {
            var autoFire = fire.TriggerHeld;
            fire.TriggerHeld = false;
            if (autoFire && details.Weapon.MsOverchargeDelay > 0)
            {
                _logger.Debug("[FireSim] Overcharged (server={ServerTime} client={ClientTime} delay={Delay})", _shard.CurrentTime, shotTime, details.Weapon.MsOverchargeDelay);
                DropReleaseCharge(fire);
                fire.NextShotTime = shotTime + details.Weapon.MsOverchargeDelay;
                return true;
            }

            var held = HeldCharge(entity, sim, details, shotTime);
            var min = ChargeMs(entity, details.WeaponProfile.MsChargeUpMin);
            if (held < min)
            {
                _logger.Debug("[FireSim] Released below the minimum charge (server={ServerTime} client={ClientTime} held={Held} min={Min})", _shard.CurrentTime, shotTime, held, min);
                DropReleaseCharge(fire);
                return true;
            }

            if (details.Weapon.BurstAbility != 0 && CanPayBurst(entity, sim.Ammo, details.Weapon, details.WeaponProfile, ChargeFraction(entity, sim, details, shotTime)))
            {
                ActivateBurstAbility(entity, details.Weapon, shotTime);
            }
        }

        if (entity.IsPlayerControlled && IsHeat(details.Weapon) && TryHoldForHeat(entity, details, fire, shotTime))
        {
            return true;
        }

        var fired = FireShot(entity, sim, details, modeState, shotTime);
        fire.ChargeRelease = false;
        fire.ChargeWaitsForRelease = false;
        if (!fired)
        {
            return false;
        }

        if (fire.ShotsRemainingInBurst == -1 && (fire.ShotIndexInPress > 0 || fire.BurstAbilityOnFirstShot) && details.Weapon.BurstAbility != 0)
        {
            ActivateBurstAbility(entity, details.Weapon, shotTime);
        }

        fire.ShotIndexInPress++;
        if (entity.IsPlayerControlled && IsHeat(details.Weapon))
        {
            AddHeat(entity, details, fire, shotTime);
        }

        // Advance the schedule before any exit so NextShotTime always ends up holding the
        // weapon's ready time (shot time + spacing) — even after the last shot of a press or
        // the shot that emptied the clip. A press made during that down period must not
        // masquerade as an immediate shot. Clamp to >= 1 so a zero MsPerBurst cannot stall
        // the loop (client does the same).
        if (entity.IsPlayerControlled && IsFullCharge(details.Weapon))
        {
            fire.NextShotTime = NextSpinBurst(entity, sim, details, shotTime);
        }
        else
        {
            var spacing = BurstSpacing(entity, details, shotTime);
            var sincePress = shotTime - fire.FireStartTime;
            fire.NextShotTime = entity.IsPlayerControlled && !releaseShot && ShardTime.AtOrAfter(shotTime, fire.FireStartTime) ? shotTime + spacing - (sincePress % spacing) : fire.NextShotTime + spacing;
        }

        if (fire.ShotsRemainingInBurst >= 0)
        {
            fire.State = WeaponFireStateEnum.Idle; // press complete (semi/burst)
        }

        if (!HasRoundsFor(sim.Ammo, details.Weapon))
        {
            return false; // caller runs OnClipEmpty
        }

        return true;
    }

    private bool TryHoldForHeat(CharacterEntity entity, CharacterEntity.ActiveWeaponDetails details, WeaponFireState fire, uint shotTime)
    {
        if (ShardTime.After(fire.OverheatUntil, shotTime))
        {
            fire.NextShotTime = fire.OverheatUntil;
            return true;
        }

        var profile = details.WeaponProfile;
        var cap = ChargeMs(entity, WeaponSpreadMath.ScaleMs(profile.MsChargeUpMax, profile.ModeFraction));
        var heat = HeatAt(entity, fire, profile, shotTime);
        if (cap == 0 || heat < cap)
        {
            return false;
        }

        var lockStart = fire.HeatTime;
        fire.OverheatUntil = lockStart + WeaponSpreadMath.ScaleMs(details.Weapon.MsOverchargeDelay, profile.ModeFraction);
        if (ShardTime.After(fire.OverheatUntil, fire.NextShotTime))
        {
            fire.NextShotTime = fire.OverheatUntil;
        }

        fire.TriggerHeld = false;
        fire.State = WeaponFireStateEnum.Idle;
        _logger.Debug("[FireSim] Overheated (server={ServerTime} client={ClientTime} heat={Heat}/{Cap} until={Until})", _shard.CurrentTime, shotTime, heat, cap, fire.OverheatUntil);
        if (details.Weapon.OverchargeAbility != 0)
        {
            ActivateWeaponAbility(entity, details.Weapon.OverchargeAbility, lockStart);
        }

        return true;
    }

    private void BeginReleaseCharge(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, uint pressTime)
    {
        var fire = sim.Fire;
        var profile = details.WeaponProfile;
        var start = ShardTime.Max(pressTime, fire.NextShotTime);
        var max = ClipChargeMs(details.Weapon, sim.Ammo, ChargeMs(entity, profile.MsChargeUpMax));
        if (profile.MsChargeUpMax > 0 && ChargeMs(entity, profile.MsChargeUpMin) > max)
        {
            _logger.Debug("[FireSim] Charge press refused (server={ServerTime} client={ClientTime} clip={Clip} max={Max})", _shard.CurrentTime, pressTime, sim.Ammo.Clip, max);
            return;
        }

        fire.State = WeaponFireStateEnum.Firing;
        fire.FireStartTime = start;
        fire.ShotIndexInPress = 0;
        fire.ShotsRemainingInBurst = 1;
        fire.ChargeRelease = true;
        fire.ChargeStartTime = start;
        fire.ChargeWaitsForRelease = profile.MsChargeUpMax == 0;
        fire.NextShotTime = start + max;
        if (start != pressTime)
        {
            _logger.Debug("[FireSim] Charge starts at the ready time (server={ServerTime} client={ClientTime} start={StartTime})", _shard.CurrentTime, pressTime, start);
        }
    }

    private void PressSpinUp(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, uint time)
    {
        var weapon = details.Weapon;
        var fire = sim.Fire;
        if (!IsChargeOnlyMode(weapon, details.WeaponProfile) && !HasRoundsFor(sim.Ammo, weapon))
        {
            sim.SetChargeDirection(time, true);
            if (!sim.Ammo.ClipEmptyTriggered)
            {
                OnClipEmpty(entity, sim, weapon, time);
            }

            return;
        }

        if (fire.State == WeaponFireStateEnum.Firing && sim.ChargeRising)
        {
            return;
        }

        uint slot = ShardTime.Max(fire.NextShotTime, time);
        sim.SetCharge(slot, sim.PressCharge(slot), true);
        fire.State = WeaponFireStateEnum.Firing;
        fire.FireStartTime = slot;
        fire.NextShotTime = slot;
        fire.ShotIndexInPress = 0;
        fire.ShotsRemainingInBurst = -1;
        fire.BurstAbilityOnFirstShot = true;
        _logger.Debug("[FireSim] Spin up press (server={ServerTime} client={ClientTime} burst={BurstTime} charge={Charge}/{Min})", _shard.CurrentTime, time, slot, sim.Charge, sim.ChargeMin);
    }

    private void SkipSpinBurst(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details)
    {
        var fire = sim.Fire;
        uint time = fire.NextShotTime;
        uint charge = sim.ChargeAt(time);
        if (charge >= sim.ChargeMin && details.Weapon.BurstAbility != 0 && IsChargeOnlyMode(details.Weapon, details.WeaponProfile))
        {
            ActivateBurstAbility(entity, details.Weapon, time);
        }

        fire.NextShotTime = NextSpinBurst(entity, sim, details, time);
        _logger.Debug("[FireSim] Spin up burst without a round (server={ServerTime} client={ClientTime} charge={Charge}/{Min} next={NextTime})", _shard.CurrentTime, time, charge, sim.ChargeMin, fire.NextShotTime);
    }

    private void StartFiring(CharacterEntity entity, WeaponPlayerSim sim, WeaponTemplateResult weapon, uint time)
    {
        var fire = sim.Fire;
        if (sim.ChargeCap > 0)
        {
            sim.SetCharge(time, sim.ChargeCap, true);
        }

        fire.State = WeaponFireStateEnum.Firing;
        fire.FireStartTime = time;
        fire.NextShotTime = time;
        fire.ShotIndexInPress = 0;
        fire.BurstAbilityOnFirstShot = false;

        WeaponFlags weaponFlags = weapon.WeaponFlags;
        bool oneShotPerPress = weaponFlags.BoltAction || weaponFlags.Chargeup is WeaponFlags.ChargeupMode.ScaledCharge or WeaponFlags.ChargeupMode.AutoCharge;
        int roundsInPress;
        if (oneShotPerPress)
        {
            fire.ShotsRemainingInBurst = 1;
            roundsInPress = 1;
        }
        else
        {
            // RoundsPerBurst doesn't count presses, the client fires all of them inside one burst (WeaponMode_FireBurst, 0x7AACB0)
            fire.ShotsRemainingInBurst = -1; // full auto: unlimited while held
            roundsInPress = sim.Ammo.HasAmmo ? Math.Max(1, sim.Ammo.Clip) : 1;
        }

        if (weapon.BurstAbility != 0 && roundsInPress >= Math.Max(1, (int)weapon.MinRoundsPerBurst)
            && (GetActiveProfile(entity, weapon) is not { } profile || CanPayBurst(entity, sim.Ammo, weapon, profile, 0f)))
        {
            ActivateBurstAbility(entity, weapon, time);
        }
    }

    private WeaponProfile? GetActiveProfile(CharacterEntity entity, WeaponTemplateResult weapon)
    {
        var details = SimWeaponDetails(entity);
        return details != null && ReferenceEquals(details.Weapon, weapon) ? details.WeaponProfile : null;
    }

    private void StartReload(CharacterEntity entity, WeaponPlayerSim sim, WeaponTemplateResult weapon, uint time)
    {
        if (!sim.Ammo.HasAmmo || sim.Ammo.Reserve <= 0 || sim.Ammo.Clip >= sim.Ammo.ClipMax)
        {
            return;
        }

        if (sim.Fire.ChargeRelease)
        {
            DropReleaseCharge(sim.Fire);
        }

        var profile = GetActiveProfile(entity, weapon);
        if (sim.Ammo.Shared && sim.ActiveMode == 1 && entity.GetWeaponDetails(0) is { Weapon: not null } main)
        {
            weapon = main.Weapon;
            profile = main.WeaponProfile;
        }

        if (sim.Ammo.LastBurstTime != 0 && sim.Ammo.ReloadPenaltyArmed)
        {
            var burstEnd = sim.Ammo.LastBurstTime + weapon.ReloadPenalty + (profile?.MsBurstDuration ?? weapon.MsBurstDuration);
            if (ShardTime.After(burstEnd, time))
            {
                time = burstEnd;
            }
        }

        sim.Fire.State = WeaponFireStateEnum.Reloading;
        sim.Fire.ReloadCompleteTime = time + (profile?.ReloadTime ?? weapon.ReloadTime);
        sim.Fire.ShotsRemainingInBurst = 0;
        sim.Fire.TriggerHeld = false;
        sim.SetCharge(time, 0, false);

        ActivateWeaponAbility(entity, weapon.ReloadAbility, time);
    }

    private void CompleteReload(WeaponPlayerSim sim)
    {
        int rounds = Math.Min(sim.Ammo.ClipMax - sim.Ammo.Clip, sim.Ammo.Reserve);
        sim.Ammo.Clip += rounds;
        sim.Ammo.Reserve -= rounds;
        sim.Ammo.ReloadTime = sim.Fire.ReloadCompleteTime;
        if (sim.Ammo.Clip > 0)
        {
            sim.Ammo.ClipEmptyTriggered = false;
        }
    }

    private void OnClipEmpty(CharacterEntity entity, WeaponPlayerSim sim, WeaponTemplateResult weapon, uint time)
    {
        sim.Ammo.ClipEmptyTriggered = true;
        sim.Fire.State = WeaponFireStateEnum.Idle;
        sim.Fire.ShotsRemainingInBurst = 0;

        sim.Fire.TriggerHeld = false;

        _logger.Debug("[FireSim] Clip empty (server={ServerTime} client={ClientTime} reserve={Reserve} weapon={Weapon})", _shard.CurrentTime, time, sim.Ammo.Reserve, weapon.DebugName);

        ActivateWeaponAbility(entity, weapon.EmptyAbility, time);

        if (!entity.IsPlayerControlled)
        {
            StartReload(entity, sim, weapon, time);
        }
    }

    private void ProcessPendingAbilityProjectiles(CharacterEntity entity)
    {
        if (entity.IsPlayerControlled)
        {
            foreach (var pending in entity.TakeOverdueAbilityProjectiles(_shard.CurrentTime))
            {
                var aim = entity.TryGetAimSample(pending.FireTime, out var sampled) ? sampled : entity.AimDirection;
                OnFireAbilityProjectile(entity, pending, pending.FireTime, aim, null);
            }

            return;
        }

        foreach (var pending in entity.TakeDueAbilityProjectiles(_shard.CurrentTime))
        {
            OnFireAbilityProjectile(entity, pending, pending.FireTime, entity.AimDirection, null);
        }
    }

    private void ActivateBurstAbility(CharacterEntity entity, WeaponTemplateResult weapon, uint time)
    {
        var context = ActivateWeaponAbility(entity, weapon.BurstAbility, time);
        if (context == null || entity.IsPlayerControlled || ((WeaponFlags)weapon.WeaponFlags).TargetSource != WeaponFlags.BurstTargetSource.BurstAbility)
        {
            return;
        }

        var targets = GetOrCreatePlayerSim(entity.EntityId).Fire.Targets;
        foreach (var target in context.Targets)
        {
            if (target is CharacterEntity character && character.EntityId != entity.EntityId && !targets.Contains(character.EntityId))
            {
                targets.Add(character.EntityId);
            }
        }
    }

    private Context ActivateWeaponAbility(CharacterEntity entity, uint abilityId, uint time)
    {
        if (abilityId == 0 || entity is not IAptitudeTarget initiator)
        {
            return null;
        }

        return _shard.Abilities.HandleActivateAbility(_shard, initiator, abilityId, time, new AptitudeTargets(), initiate: WithWeaponDamage(entity));
    }

    /// <summary>
    ///     For server-driven NPCs firing gravity-affected ammo, replaces the flat pose aim with the low-arc ballistic
    ///     solution to the NPC's current combat target. Players keep their own aim because their client predicts the shot.
    /// </summary>
    /// <param name="entity">The NPC firing the shot.</param>
    /// <param name="origin">The muzzle world position.</param>
    /// <param name="aim">The flat pose aim direction (fallback).</param>
    /// <param name="ammo">The ammo template (whether it is gravity-affected).</param>
    /// <param name="projectileSpeed">The projectile muzzle speed.</param>
    /// <returns>The low-arc ballistic aim toward the combat target, or the original aim when no solution applies.</returns>
    private Vector3 ResolveBallisticAim(CharacterEntity entity, Vector3 origin, Vector3 aim, Ammo ammo, float projectileSpeed)
    {
        if (entity.IsPlayerControlled)
        {
            return aim;
        }

        AmmoFlags flags = ammo.Flags;
        if (flags.Simulation != AmmoFlags.SimulationMode.Parabolic || ammo.Gravity <= 0f || projectileSpeed <= 0f)
        {
            return aim;
        }

        if (!TryGetNpcBallisticTarget(entity, out var target))
        {
            return aim;
        }

        return BallisticAim.TrySolve(origin, target, projectileSpeed, ammo.Gravity, out var solved) ? solved : aim;
    }

    private bool TryGetNpcBallisticTarget(CharacterEntity entity, out Vector3 target)
    {
        target = Vector3.Zero;
        var targetId = entity.NpcMovement?.CombatTargetId ?? 0;
        if (targetId == 0 || !_shard.Entities.TryGetValue(targetId, out var entity2) || entity2 is not CharacterEntity { IsAlive: true } targetChar)
        {
            return false;
        }

        target = new Vector3(targetChar.Position.X, targetChar.Position.Y, targetChar.Position.Z + targetChar.AimHeights.Torso);
        return true;
    }

    /// <summary>
    ///     Fires one simulated shot at the given client time: consumes ammo, resolves aim/origin activates the per-shot attack ability
    /// </summary>
    /// <param name="entity">Character that fires</param>
    /// <param name="sim">Per-player weapon sim state</param>
    /// <param name="details">Active weapon details</param>
    /// <param name="modeState">Spread state of the active fire mode</param>
    /// <param name="time">Client time of the shot</param>
    /// <returns>True when the shot was fired, false when there is not enough ammo for a full shot</returns>
    private bool FireShot(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, WeaponModeState modeState, uint time)
    {
        var weapon = details.Weapon;
        var chargeFraction = ChargeFraction(entity, sim, details, time);
        var consumption = MathF.Max(0f, entity.GetCurrentStatModifierValue(AptitudeStat.AmmoConsumption));
        var burstAmmo = BurstAmmo(weapon, details.WeaponProfile, chargeFraction, consumption);

        int perShot = 0;
        if (sim.Ammo.HasAmmo)
        {
            perShot = IsChargeScaledAmmo(weapon, details.WeaponProfile) ? Math.Min(burstAmmo, sim.Ammo.Clip) : burstAmmo;
            if (sim.Ammo.Clip < perShot)
            {
                return false;
            }

            sim.Ammo.Clip -= perShot;
            sim.Ammo.LastShotTime = time;
        }

        // Aim resolution: 1) the client sample for this exact shot time, 2) the aim interpolated
        // from the movement sample buffer at the shot time, 3) the last known pose.
        Vector3 aim = entity.AimDirection;
        Vector3? velocity = null;
        if (TryGetShotAimSample(sim.Fire, weapon, time, true, out var sample, out _))
        {
            aim = sample.Aim;
            velocity = sample.Velocity;
        }

        Vector3 origin = entity.GetProjectileOrigin(time, aim, velocity);

        ApplyMovementStates(entity, sim, details.WeaponProfile, modeState, time - 1);
        WeaponSpreadMath.RecoilInterpUpdate(details.WeaponProfile, modeState, time, snapshot: true);
        float spreadPct = WeaponSpreadMath.GetCurrentSpreadPct(details.WeaponProfile, modeState, time, Accuracy(entity));

        bool firedViaAbility = false;
        if (weapon.AttackAbility != 0 && entity is IAptitudeTarget initiator && !_npcChargeAttacks.Remove(entity.EntityId))
        {
            Guid executionId = Guid.NewGuid();
            _firingAttackAbility = true;
            try
            {
                _shard.Abilities.HandleActivateAbility(_shard, initiator, weapon.AttackAbility, time, new AptitudeTargets(), executionId: executionId, initPosition: origin, initiate: WithWeaponDamage(entity));
            }
            finally
            {
                _firingAttackAbility = false;
            }

            var pending = entity.TryConsumeAbilityProjectileByExecId(executionId);
            if (pending.HasValue)
            {
                OnFireAbilityProjectile(entity, pending.Value, pending.Value.FireTime, aim, velocity);
                firedViaAbility = true;
            }
        }

        // Monster attack weapons
        if (!firedViaAbility && !entity.IsPlayerControlled && SDBInterface.GetAmmo(entity.AmmoIdFor(details)) == null)
        {
            firedViaAbility = true;
        }

        if (!firedViaAbility)
        {
            if (TryGetShotAimSample(sim.Fire, weapon, time, false, out var directSample, out var directSource))
            {
                aim = directSample.Aim;
                velocity = directSample.Velocity;
                origin = entity.GetProjectileOrigin(time, aim, velocity);
            }

            sim.Ammo.Clip += perShot;
            var rounds = PlanRounds(entity, sim, details, time, sim.Ammo.HasAmmo ? perShot : burstAmmo, chargeFraction);
            if (rounds.Count > 0)
            {
                sim.Ammo.LastBurstTime = time;
                sim.Ammo.ReloadPenaltyArmed |= !sim.Ammo.Shared || sim.ActiveMode == 0;
            }

            if (rounds.Count > 0 && rounds[0].Time == time && sim.Fire.QueuedRounds.Count == 0)
            {
                var first = rounds[0];
                rounds.RemoveAt(0);
                if (TryPayRound(sim.Ammo, ref first))
                {
                    FireWeaponDirect(entity, sim, details, modeState, time, aim, velocity, origin, spreadPct, directSource, first.Bullets, first.Count, first.TargetId, true);
                }
            }

            sim.Fire.QueuedRounds.AddRange(rounds);
        }
        else
        {
            sim.Ammo.LastBurstTime = time;
            sim.Ammo.ReloadPenaltyArmed |= !sim.Ammo.Shared || sim.ActiveMode == 0;
            TakeBurstTargets(entity, sim, weapon);
        }

        SyncAmmoView(entity, sim);
        return true;
    }

    private List<ulong> TakeBurstTargets(CharacterEntity entity, WeaponPlayerSim sim, WeaponTemplateResult weapon)
    {
        var targets = new List<ulong>();
        var flags = (WeaponFlags)weapon.WeaponFlags;
        var source = flags.TargetSource;
        if (source != WeaponFlags.BurstTargetSource.None && weapon.MaxTargets > 0)
        {
            if (entity.IsPlayerControlled || source == WeaponFlags.BurstTargetSource.BurstAbility)
            {
                foreach (var id in sim.Fire.Targets)
                {
                    if (targets.Count < weapon.MaxTargets && !targets.Contains(id) && _shard.Entities.ContainsKey(id))
                    {
                        targets.Add(id);
                    }
                }
            }
            else if (source == WeaponFlags.BurstTargetSource.AimOnFire)
            {
                if (AcquireTargetOnFire(entity, weapon) is { } id)
                {
                    targets.Add(id);
                }
            }
            else if (flags.Chargeup == WeaponFlags.ChargeupMode.ScaledCharge
                     && _shard.Entities.TryGetValue(entity.NpcMovement?.CombatTargetId ?? 0, out var target) && target is CharacterEntity { IsAlive: true })
            {
                targets.Add(target.EntityId);
            }
        }

        sim.Fire.Targets.Clear();
        return targets;
    }

    private ulong? AcquireTargetOnFire(CharacterEntity entity, WeaponTemplateResult weapon)
    {
        var aim = entity.AimDirection;
        if (aim.LengthSquared() < 1e-6f || weapon.TargetingRange <= 0f)
        {
            return null;
        }

        aim = Vector3.Normalize(aim);
        var origin = entity.GetProjectileOrigin(aim);
        var hit = _shard.Physics.SegmentRayCast(origin, origin + (aim * weapon.TargetingRange), entity.EntityId, projectile: true);
        return hit.Hit && _shard.Entities.TryGetValue(hit.HitEntityId, out var target) && target is CharacterEntity { IsAlive: true } character && _shard.Hostility.CanDamage(entity, character)
            ? character.EntityId
            : null;
    }

    private List<QueuedRound> PlanRounds(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, uint time, int burstAmmo, float chargeFraction)
    {
        var weapon = details.Weapon;
        var profile = details.WeaponProfile;
        int baseRounds = Math.Max(1, (int)profile.RoundsPerBurst);
        int rounds = Math.Max(1, ChargeRounds(weapon, profile, burstAmmo, chargeFraction));
        int ammo = burstAmmo;
        uint duration = profile.MsBurstDuration;
        var targets = TakeBurstTargets(entity, sim, weapon);

        if (profile.RoundsPerBurst == 0 && burstAmmo == 0 && targets.Count == 0)
        {
            return [];
        }

        if (targets.Count > 0)
        {
            int bonusRounds = Math.Min(255, rounds + (weapon.BurstBonusPerTarget * (targets.Count - 1)));
            ammo = ammo * bonusRounds / rounds;
            rounds = bonusRounds;
        }

        duration = (uint)((long)rounds * duration / baseRounds);

        var result = new List<QueuedRound>(rounds);
        if (rounds < 2 || (duration == 0 && targets.Count < 2))
        {
            result.Add(new QueuedRound { Time = time, Ammo = ammo, Index = 0, Count = (byte)rounds, Bullets = (byte)rounds, Mode = sim.ActiveMode, TargetId = targets.Count > 0 ? targets[0] : 0 });
            return result;
        }

        int share = ammo / rounds;
        int remainder = ammo % rounds;
        for (int i = 0; i < rounds; i++)
        {
            result.Add(new QueuedRound
            {
                Time = time + (uint)((long)i * duration / (rounds - 1)),
                Ammo = share + (i < remainder ? 1 : 0),
                Index = (byte)i,
                Count = (byte)rounds,
                Bullets = 1,
                Mode = sim.ActiveMode,
                TargetId = targets.Count > 0 ? targets[i % targets.Count] : 0,
            });
        }

        return result;
    }

    private void FireQueuedRound(CharacterEntity entity, WeaponPlayerSim sim, CharacterEntity.ActiveWeaponDetails details, QueuedRound round)
    {
        var ammo = round.Mode == sim.ActiveMode ? sim.Ammo : AmmoFor(entity, sim, details, round.Mode);
        if (!TryPayRound(ammo, ref round))
        {
            return;
        }

        var modeState = sim.Modes[round.Mode];

        var profile = details.WeaponProfile;
        Vector3 aim = entity.AimDirection;
        Vector3? velocity = null;
        if (TryGetShotAimSample(sim.Fire, details.Weapon, round.Time, false, out var sample, out var source))
        {
            aim = sample.Aim;
            velocity = sample.Velocity;
        }

        Vector3 origin = entity.GetProjectileOrigin(round.Time, aim, velocity);
        ApplyMovementStates(entity, sim, profile, modeState, round.Time - 1);
        WeaponSpreadMath.RecoilInterpUpdate(profile, modeState, round.Time, snapshot: true);
        float spreadPct = WeaponSpreadMath.GetCurrentSpreadPct(profile, modeState, round.Time, Accuracy(entity));
        FireWeaponDirect(entity, sim, details, modeState, round.Time, aim, velocity, origin, spreadPct, source, round.Bullets, round.Count, round.TargetId, false);
    }

    private void DebugWeaponSpread(CharacterEntity entity)
    {
        var client = entity.Player;

        // NPCs have no player/client to send debug spread to.
        if (client == null)
        {
            return;
        }

        if (client.Preferences.DebugWeapon == 0)
        {
            return;
        }

        if (!client.CanReceiveGSS)
        {
            return;
        }

        var activeWeaponDetails = SimWeaponDetails(entity);
        if (activeWeaponDetails == null || activeWeaponDetails.Weapon == null)
        {
            return;
        }

        var weapon = activeWeaponDetails.Weapon;
        var weaponId = activeWeaponDetails.WeaponId;
        uint time = _shard.CurrentTime;
        var weaponSimState = GetOrCreateState(entity, activeWeaponDetails, time);

        float spreadPct = WeaponSpreadMath.GetCurrentSpreadPct(activeWeaponDetails.WeaponProfile, weaponSimState, time, Accuracy(entity));

        var ammo = SDBInterface.GetAmmo(entity.AmmoIdFor(activeWeaponDetails));
        var eventData = new DebugWeaponSimEventData()
        {
            WeaponName = weapon.DebugName,
            SpreadPct = spreadPct,
            WeaponId = weaponId,
            AccumulatedSpread = weaponSimState.AccumulatedSpread,
            SpreadHeat = weaponSimState.SpreadHeat,
            MovementStateValue = entity.MovementStateContainer.MovementStateValue,
            SpreadMovementState = weaponSimState.SpreadMovementState,
            AgilityFactor = weaponSimState.AgilityCurrent,
            BaseSpreadPct = activeWeaponDetails.WeaponProfile.BaseSpreadPct,
            OtherSpreadPct = activeWeaponDetails.WeaponProfile.OtherSpreadPct,
            Heat = weaponSimState.SpreadHeat,
            SpreadHeatAfterExponent = WeaponSpreadMath.ApplyRampExponent(weaponSimState.SpreadHeat, activeWeaponDetails.WeaponProfile.SpreadRampExponent),
            SpreadFactor = (WeaponSpreadMath.ApplyRampExponent(weaponSimState.SpreadHeat, activeWeaponDetails.WeaponProfile.SpreadRampExponent) * (1f - activeWeaponDetails.WeaponProfile.MinSpreadFrac)) + activeWeaponDetails.WeaponProfile.MinSpreadFrac,
            LastRecoilUpdate = weaponSimState.LastRecoilUpdate,
            AccumulatedWhenReturnStarted = weaponSimState.AccumulatedSpreadWhenReturnStarted,
            StartingSpread = activeWeaponDetails.WeaponProfile.StartingSpread,
            MinSpreadFrac = activeWeaponDetails.WeaponProfile.MinSpreadFrac,
            MsPerBurst = activeWeaponDetails.WeaponProfile.MsPerBurst,
            SpreadRampTime = activeWeaponDetails.WeaponProfile.SpreadRampTime,
            MsSpreadReturn = activeWeaponDetails.WeaponProfile.MsSpreadReturn,
            MsSpreadReturnDelay = activeWeaponDetails.WeaponProfile.MsSpreadReturnDelay,
            WeaponFlags = ((WeaponFlags)weapon.WeaponFlags).ToString(),
            AmmoFlags = ammo != null ? new AmmoFlags(ammo.Flags).ToString() : "[N/A]",
            AmmoName = ammo?.Name ?? "[N/A]",
            AmmoId = ammo?.Id ?? 0
        };

        try
        {
            var json = JsonSerializer.Serialize(eventData);

            var message = new TempConsoleMessage()
            {
                ConsoleNoticeMessage = string.Empty,
                ConsoleCommand = string.Empty,
                ChatNotification = string.Empty,
                DebugReportArgType = "WeaponSim.Spread",
                DebugReportArgData = json,
            };

            client.NetChannels[ChannelType.ReliableGss].SendMessage(message);
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed DebugWeaponSpread");
        }
    }

    private IEnumerable<IEntity> GetWeaponSimPlayersEntities()
    {
        return _shard.Entities.Values.Where((entity) =>
            entity is CharacterEntity character &&
            (character.IsPlayerControlled ||
                (character.IsAlive &&
                    (_weaponSimState.ContainsKey(character.EntityId) || character.HasPendingAbilityProjectiles))));
    }

    private sealed class AmmoState
    {
        public uint WeaponId;
        public byte Slot;
        public byte Mode;
        public bool Shared;
        public bool HasAmmo;
        public bool ClipEmptyTriggered;
        public int Clip;
        public int Reserve;
        public int ClipMax;
        public int ReserveMax;
        public uint LastClipRegenTime;
        public uint LastShotTime;
        public uint LastBurstTime;
        public bool ReloadPenaltyArmed;
        public uint ReloadTime;
        public uint RegenMs;
    }

    // Per-player weapon sim state
    private sealed class WeaponPlayerSim
    {
        public uint WeaponId;
        public byte ActiveMode = 255;
        public WeaponModeState[] Modes = new WeaponModeState[2];
        public List<WeaponFireEvent> Events = [];
        public WeaponFireState Fire = new();
        public ClientWeaponModel[] Models = new ClientWeaponModel[3];
        public MovementSpreadState Movement = new();
        public uint ReloadSyncTime;
        public AmmoState[,] AmmoStates = new AmmoState[3, 2];
        public Vector3 LastSpreadDirection;
        public uint LastSpreadTime;
        public bool HeldStamped;
        public bool HeldWindowClosed;
        public bool NpcChargePending;
        public bool ProjectileMessageSent;
        public uint LastProjectileMessageTime;
        public uint HeldPressTime;
        public uint HeldStampTime;
        public bool RoundFired;
        public uint LastRoundTime;

        // The active weapon and mode's, an empty one until it fires
        public AmmoState Ammo = new();

        // Chargeup: weapon-wide (shared across the fire modes of this weapon), in ms
        public uint Charge;
        public uint ChargeTime;
        public bool ChargeRising;
        public uint ReleaseTime;
        public uint ReleaseChargeTime;
        public uint ReleaseCharge;
        public uint PreviousReleaseChargeTime;
        public uint PreviousReleaseCharge;
        public uint MovementAppliedTime;
        public uint ChargeCap;
        public uint ChargeMin;

        public uint ChargeAt(uint time)
        {
            if (ShardTime.AtOrBefore(time, ChargeTime))
            {
                return Charge;
            }

            uint elapsed = time - ChargeTime;
            if (ChargeRising)
            {
                return Charge + elapsed > ChargeCap ? ChargeCap : Charge + elapsed;
            }

            return Charge > elapsed ? Charge - elapsed : 0;
        }

        public uint PressCharge(uint time)
        {
            if (ChargeRising || time != ReleaseTime)
            {
                return ChargeAt(time);
            }

            uint elapsed = ShardTime.Since(time, PreviousReleaseChargeTime);
            return PreviousReleaseCharge > elapsed ? PreviousReleaseCharge - elapsed : 0;
        }

        public void ForgetReleases()
        {
            ReleaseCharge = 0;
            PreviousReleaseCharge = 0;
        }

        public void SetChargeDirection(uint time, bool rising)
        {
            SetCharge(time, ChargeAt(time), rising);
        }

        public void SetCharge(uint time, uint charge, bool rising)
        {
            bool released = ChargeRising && !rising;
            Charge = Math.Min(charge, ChargeCap);
            ChargeTime = ShardTime.Max(time, ChargeTime);
            ChargeRising = rising;
            if (released)
            {
                PreviousReleaseChargeTime = ReleaseChargeTime;
                PreviousReleaseCharge = ReleaseCharge;
                ReleaseTime = time;
                ReleaseChargeTime = ChargeTime;
                ReleaseCharge = Charge;
            }
        }
    }

    private record class DebugWeaponSimEventData
    {
        public string WeaponName { get; set; }
        public float SpreadPct { get; set; }
        public uint WeaponId { get; set; }
        public float AccumulatedSpread { get; set; }
        public float SpreadHeat { get; set; }
        public ushort MovementStateValue { get; set; }
        public byte SpreadMovementState { get; set; }
        public float AgilityFactor { get; set; }
        public float BaseSpreadPct { get; set; }
        public float OtherSpreadPct { get; set; }
        public float Heat { get; set; }
        public float SpreadHeatAfterExponent { get; set; }
        public float SpreadFactor { get; set; }
        public uint LastRecoilUpdate { get; set; }
        public float AccumulatedWhenReturnStarted { get; set; }
        public float StartingSpread { get; set; }
        public float MinSpreadFrac { get; set; }
        public uint MsPerBurst { get; set; }
        public uint SpreadRampTime { get; set; }
        public uint MsSpreadReturn { get; set; }
        public uint MsSpreadReturnDelay { get; set; }
        public string WeaponFlags { get; set; }
        public string AmmoFlags { get; set; }
        public string AmmoName { get; set; }
        public uint AmmoId { get; set; }
    }
}
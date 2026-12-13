using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using AeroMessages.GSS.Character.Event;
using BepuPhysics;
using BepuPhysics.Collidables;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.TinyObject;
using GameServer.Enums;
using GameServer.Physics;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.dbitems;
using GameServer.Systems.Aptitude;
using GameServer.Systems.Combat;

namespace GameServer.Systems.ProjectileSim;

public class ProjectileSim
{
    private const float ThinRadius = 0.1f;
    private const uint _reportedHitRetentionMs = 3000;
    private const uint _maxCatchUpMs = 1000;
    private const int _maxLaunchDelayMs = 250;
    private const uint _clientProjectileStepMs = 50;
    private const uint _missedSegmentRetentionMs = 500;
    private const int _reportWaitMs = 200;
    private const float _reportTimeToleranceMs = 3f;
    private const float _catchAllCrossingMeters = 1.5f;

    private const float _pathedHomingScale = 8f;

    private static readonly Vector3[] _pathedHomingTemplate = [Vector3.Zero, Vector3.UnitZ];

    private static MissileHomingTuning _homingTuning;

    private readonly Shard _shard;
    private readonly Serilog.ILogger _logger;
    private readonly DebugProjectileHitCallbacks? _debugCallbacks;
    private readonly ConcurrentDictionary<(ulong EntityId, uint TraceId), ActiveProjectile> _activeProjectiles;
    private readonly ConcurrentDictionary<(ulong ShooterId, ushort TraceRef), (uint Material, ushort HitShort, float HitOffsetMs, uint ReceivedAt)> _reportedHits = new();

    public ProjectileSim(Shard shard, DebugProjectileHitCallbacks? debugCallbacks = null)
    {
        _shard = shard;
        _debugCallbacks = debugCallbacks;
        _logger = shard.Logger.ForContext<ProjectileSim>();
        _activeProjectiles = new ConcurrentDictionary<(ulong EntityId, uint TraceId), ActiveProjectile>();
    }

    public void FireProjectile(CharacterEntity entity, uint trace, Vector3 origin, Vector3 direction, Ammo ammo, float range, float projectileSpeed, float impactRadius, float maxRadius, float damage, bool isAbilityProjectile = false, Guid? sourceExecutionId = null, uint? fireTime = null, float headshotMult = 1f, ulong ignoreEntityId = 0, bool carriesRiders = false, uint sourceAbilityId = 0, byte damageTypeOverride = 0, ulong homingTargetId = 0, Vector3? homingPoint = null)
    {
        uint startTime = GetStartTime(fireTime);
        var ammoFlags = new AmmoFlags(ammo.Flags);
        bool isDrunk = DrunkMissile.IsActive(ammo);

        var velocity = projectileSpeed * direction;
        float actualSpeed = velocity.Length();
        var lifetimeMs = ammo.ConstLifetime > 0
            ? ammo.ConstLifetime
            : ComputeDefaultLifetimeMs(range, actualSpeed);
        if (ammo.ConstLifetime == 0 && actualSpeed > 0f && range * 1000f / actualSpeed < 0.5f)
        {
            projectileSpeed = range * 1000f / lifetimeMs;
            velocity = velocity / actualSpeed * projectileSpeed;
            actualSpeed = projectileSpeed;
        }

        var endPosition = origin + (velocity * (lifetimeMs / 1000f));

        var projectile = new ActiveProjectile
        {
            EntityId = entity.EntityId,
            IgnoreEntityId = ignoreEntityId,
            TraceId = trace,
            Type = ammoFlags.Simulation,
            Ammo = ammo,
            Origin = origin,
            Direction = direction,
            Velocity = velocity,
            InitialVelocity = velocity,
            StartPosition = origin,
            EndPosition = endPosition,
            CurrentPosition = origin,
            PreviousPosition = origin,
            StartTime = startTime,
            StepTime = startTime,
            FireTime = fireTime ?? startTime,
            LifetimeMs = lifetimeMs,
            Range = range,
            BouncesRemaining = ammo.MaxBounces,
            HitsRemaining = (byte)ammo.MaxHits,
            IsAlive = true,
            HasHit = false,
            TargetEntityId = homingTargetId,
            HomingPoint = homingPoint ?? Vector3.Zero,
            HasHomingPoint = homingPoint.HasValue,
            HomingStartTime = startTime,
            HitEntityId = 0,
            HitPosition = Vector3.Zero,
            HitNormal = Vector3.Zero,
            AccumulatedDt = 0f,
            ImpactRadius = impactRadius,
            MaxRadius = maxRadius,
            Damage = damage,
            HeadshotMult = headshotMult,
            DamageType = damageTypeOverride != 0 ? damageTypeOverride : ammo.Damagetype,
            DamageResponse = ammo.DamageResponse,
            IsDrunk = isDrunk,
            IsAbilityProjectile = isAbilityProjectile,
            NextPeriodAbilityTime = ammo.PeriodAbilityMs > 0 ? startTime + ammo.PeriodAbilityMs : 0,
            SourceExecutionId = sourceExecutionId,
            Riders = carriesRiders && entity.AmmoRiders.Count > 0 ? [.. entity.AmmoRiders] : null,
            SourceAbilityId = sourceAbilityId,
        };

        _activeProjectiles.TryAdd((entity.EntityId, trace), projectile);
        _logger.Debug("Spawned {Type} projectile trace={Trace}, speed={Speed}, range={Range}, lifetime={Lifetime}ms, impactRadius={ImpactRadius}, maxRadius={MaxRadius}, damage={Damage}, catchUp={CatchUp}ms", ammoFlags.Simulation, trace, projectileSpeed, range, lifetimeMs, impactRadius, maxRadius, damage, unchecked((int)(_shard.CurrentTime - startTime)));
        SendDebugSpawn(entity, trace, origin, direction, projectileSpeed, startTime);
    }

    public void RetargetProjectiles(ulong entityId, uint ammoId, ulong targetEntityId, Vector3 point)
    {
        foreach (var key in _activeProjectiles.Keys.ToArray())
        {
            if (key.EntityId != entityId || !_activeProjectiles.TryGetValue(key, out var projectile))
            {
                continue;
            }

            if (!projectile.IsAlive || projectile.Ammo?.Id != ammoId || projectile.Type != AmmoFlags.SimulationMode.Homing)
            {
                continue;
            }

            projectile.TargetEntityId = targetEntityId;
            projectile.HomingPoint = point;
            projectile.HasHomingPoint = targetEntityId == 0;
            _activeProjectiles[key] = projectile;
        }
    }

    public int DetonateProjectiles(ulong entityId, uint ammoId, uint time)
    {
        var count = 0;
        foreach (var key in _activeProjectiles.Keys.ToArray())
        {
            if (key.EntityId != entityId || !_activeProjectiles.TryGetValue(key, out var projectile))
            {
                continue;
            }

            if (!projectile.IsAlive || projectile.Ammo?.Id != ammoId || projectile.DetonateReason != ProjectileHitReason.None)
            {
                continue;
            }

            projectile.DetonateReason = ProjectileHitReason.Airburst;
            projectile.DetonateTime = time;
            _activeProjectiles[key] = projectile;
            count++;
        }

        return count;
    }

    public void OnReportedHit(ulong shooterId, ushort traceRef, ushort hitShort, uint material, float hitOffsetMs = 0f)
    {
        _reportedHits[(shooterId, traceRef)] = (material, hitShort, hitOffsetMs, _shard.CurrentTime);
        _logger.Debug("Reported hit from {Shooter} trace={TraceRef} step={HitShort}+{Offset:0.0}ms material={Material} at {Now}", shooterId, traceRef, hitShort, hitOffsetMs, material, (ushort)_shard.CurrentTime);
    }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        var now = unchecked((uint)currentTime);
        PruneReportedHits(now);
        var keys = _activeProjectiles.Keys.ToArray();

        foreach (var key in keys)
        {
            if (!_activeProjectiles.TryGetValue(key, out var projectile))
            {
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (unchecked((int)(now - projectile.StartTime)) < 0)
            {
                continue;
            }

            uint elapsedMs = (uint)(currentTime - projectile.StartTime);

            projectile.PreviousPosition = projectile.CurrentPosition;

            Vector3 basePosition;
            switch (projectile.Type)
            {
                case AmmoFlags.SimulationMode.Basic:
                    basePosition = ComputeLinearPosition(projectile, elapsedMs);
                    break;

                case AmmoFlags.SimulationMode.Linear:
                    basePosition = ComputeLinearPosition(projectile, elapsedMs);
                    break;

                case AmmoFlags.SimulationMode.Parabolic:
                    basePosition = ComputeParabolicPosition(ref projectile, elapsedMs);
                    break;

                case AmmoFlags.SimulationMode.Homing:
                    basePosition = UpdateHoming(ref projectile, elapsedMs, projectile.CurrentPosition - projectile.DrunkOffset);
                    break;

                default:
                    basePosition = projectile.CurrentPosition;
                    break;
            }

            if (projectile.IsDrunk)
            {
                float elapsedSec = elapsedMs / 1000.0f;
                float progress = projectile.LifetimeMs == 0 ? 0f : elapsedMs / (float)projectile.LifetimeMs;
                projectile.DrunkOffset = DrunkMissile.ComputeOffset(projectile.InitialVelocity, projectile.Ammo, elapsedSec, progress, projectile.TraceId);
            }
            else
            {
                projectile.DrunkOffset = Vector3.Zero;
            }

            projectile.CurrentPosition = basePosition + projectile.DrunkOffset;

            if (projectile.Ammo.PeriodAbilityId != 0 && projectile.Ammo.PeriodAbilityMs > 0 && unchecked((int)(now - projectile.NextPeriodAbilityTime)) >= 0)
            {
                var periodSource = GetSourceEntity(projectile);
                var stepStart = projectile.StepTime;
                var stepSpan = (float)unchecked(now - stepStart);
                while (periodSource != null && unchecked((int)(now - projectile.NextPeriodAbilityTime)) >= 0)
                {
                    var periodTime = projectile.NextPeriodAbilityTime;
                    var fraction = stepSpan <= 0f ? 1f : Math.Clamp((int)(periodTime - stepStart) / stepSpan, 0f, 1f);
                    var periodPosition = Vector3.Lerp(projectile.PreviousPosition, projectile.CurrentPosition, fraction);
                    ActivateProjectileAbility(periodSource, projectile, ProjectileHitReason.Period, projectile.Ammo.PeriodAbilityId, periodTime, new AptitudeTargets(), periodPosition);
                    projectile.NextPeriodAbilityTime += projectile.Ammo.PeriodAbilityMs;
                }
            }

            if (projectile.DetonateReason != ProjectileHitReason.None && unchecked((int)(now - projectile.DetonateTime)) >= 0)
            {
                Detonate(projectile, projectile.DetonateReason, (uint)currentTime);
                _activeProjectiles.TryRemove(key, out _);
                _logger.Debug("Projectile trace={Trace} detonated ({Reason}) at {Elapsed}ms", projectile.TraceId, projectile.DetonateReason, elapsedMs);
                SendDebugTimeout(projectile, projectile.CurrentPosition);
                continue;
            }

            var segmentTime = projectile.StepTime;
            projectile.StepTime = (uint)currentTime;
            var playerShooter = PlayerShooter(projectile);
            var hit = CastSegment(projectile, segmentTime, (uint)currentTime, playerShooter);
            var hold = false;
            while (playerShooter != null && hit.Hit && IsRagdollTested(hit.HitEntityId) && !ReportedHitMatches(projectile, hit, segmentTime, (uint)currentTime))
            {
                if (ReportMayBeInFlight(projectile, hit, segmentTime, (uint)currentTime))
                {
                    hold = true;
                    break;
                }

                (projectile.PassedEntityIds ??= []).Add(hit.HitEntityId);
                _logger.Debug("Projectile trace={Trace} passes {Entity}, no reported hit on it", projectile.TraceId, hit.HitEntityId);
                hit = CastSegment(projectile, segmentTime, (uint)currentTime, playerShooter);
            }

            if (hold)
            {
                projectile.CurrentPosition = projectile.PreviousPosition;
                projectile.StepTime = segmentTime;
                _activeProjectiles[key] = projectile;
                continue;
            }

            if (playerShooter != null && (!hit.Hit || hit.HitEntityId == 0))
            {
                var reported = TryPeekReport(projectile, out var reportedMaterial, out var reportedStep);
                var reportedPoseTime = reportedStep - playerShooter.ProcessDelay.DelayMs;
                if (reported && _shard.Physics.TryReportedPoseHit(projectile.PreviousPosition, projectile.CurrentPosition, projectile.EntityId, reportedPoseTime, reportedMaterial, projectile.Ammo.RagdollCastRadius, hit.Hit ? hit.T : float.MaxValue, out var reportedHit, reportedStep, projectile.PassedEntityIds))
                {
                    hit = reportedHit;
                }
                else if (reported && TryLateReportedHit(ref projectile, reportedPoseTime, reportedMaterial, out var lateHit))
                {
                    hit = lateHit;
                }
                else if (!hit.Hit)
                {
                    RememberMissedSegment(ref projectile, segmentTime);
                }
            }

            if (hit.Hit)
            {
                projectile.HasHit = true;
                projectile.HitEntityId = hit.HitEntityId;
                projectile.HitPosition = hit.HitPosition;
                projectile.HitNormal = hit.Normal;

                if (TryBounce(ref projectile, hit))
                {
                    projectile.PreviousPosition = hit.HitPosition;
                    _logger.Debug("Projectile trace={Trace} bounced off entity={Entity} at {Pos}", projectile.TraceId, hit.HitEntityId, hit.HitPosition);
                    SendDebugBounce(projectile, hit.HitPosition, hit.Normal);
                }
                else
                {
                    projectile.IsAlive = false;
                    projectile.HitsRemaining = 0;
                    _logger.Debug("Projectile trace={Trace} impact entity={Entity} at {Pos}", projectile.TraceId, hit.HitEntityId, hit.HitPosition);
                    var source = GetSourceEntity(projectile);
                    if (source != null)
                    {
                        if (source is CharacterEntity shooter)
                        {
                            SendProjectileHitReported(shooter, projectile.TraceId, (uint)currentTime);
                        }

                        var reportedMaterial = TakeReportedMaterial(projectile);
                        _shard.Physics.HandleProjectileImpact(source, projectile.TraceId, hit, projectile.ImpactRadius, projectile.Damage, projectile.DamageType, projectile.IsAbilityProjectile, dealDamage: projectile.Ammo.AbilityId == 0, headshotMult: projectile.HeadshotMult, reportedMaterial: reportedMaterial);

                        if (projectile.Ammo.AbilityId != 0)
                        {
                            if (_shard.Entities.TryGetValue(hit.HitEntityId, out var hitTiny) && hitTiny is TinyObjectEntity)
                            {
                                _shard.EventBus.Enqueue(new ProjectileHitEvent("body", hit.HitEntityId, 0, source.EntityId, false, false, projectile.DamageType, -1f, projectile.IsAbilityProjectile));
                            }

                            var (hitMaterial, critical) = _shard.Physics.ResolveHitShape(hit, reportedMaterial);
                            if (_shard.Entities.TryGetValue(hit.HitEntityId, out var hitEntity) && hitEntity is CharacterEntity armored && armored.HasIntactArmor(hitMaterial))
                            {
                                critical = false;
                            }

                            ActivateProjectileAbility(source, projectile, ProjectileHitReason.Impact, projectile.Ammo.AbilityId, (uint)currentTime, TargetsFor(hit.HitEntityId), hit.HitPosition, critical, hitMaterial, hit.HitEntityId);
                        }

                        ActivateRiders(source, projectile, ProjectileHitReason.Impact, (uint)currentTime, hit.HitEntityId, hit.HitPosition);
                    }
                }
            }

            float radius = CurrentRadius(projectile, elapsedMs);
            if (radius >= ThinRadius && !new AmmoFlags(projectile.Ammo.Flags).Thin && projectile.DetonateReason == ProjectileHitReason.None)
            {
                ProcessOverlaps(ref projectile, radius, (uint)currentTime, elapsedMs);
            }

            if (elapsedMs >= projectile.LifetimeMs && projectile.DetonateReason == ProjectileHitReason.None)
            {
                if (projectile.IsAlive && new AmmoFlags(projectile.Ammo.Flags).Airburst)
                {
                    Detonate(projectile, ProjectileHitReason.Airburst, (uint)currentTime);
                }

                _activeProjectiles.TryRemove(key, out _);
                if (projectile.IsAlive)
                {
                    _logger.Debug("Projectile trace={Trace} expired at {Elapsed}/{Lifetime}ms", projectile.TraceId, elapsedMs, projectile.LifetimeMs);
                    SendDebugTimeout(projectile, projectile.CurrentPosition);
                }

                continue;
            }

            if (!projectile.IsAlive)
            {
                _activeProjectiles.TryRemove(key, out _);
            }
            else
            {
                _activeProjectiles[key] = projectile;
            }
        }
    }

    private static Vector3 PathedHomingPosition(Vector3 start, Vector3 launch, Vector3 target, float weight)
    {
        if (weight <= 0f)
        {
            return start;
        }

        if (weight >= 1f)
        {
            return target;
        }

        Span<Vector3> points =
        [
            start,
            start + (launch * _pathedHomingScale),
            start + (_pathedHomingTemplate[0] * _pathedHomingScale),
            start + (_pathedHomingTemplate[1] * _pathedHomingScale),
            target,
        ];

        for (var count = points.Length - 1; count > 0; count--)
        {
            for (var i = 0; i < count; i++)
            {
                points[i] = Vector3.Lerp(points[i], points[i + 1], weight);
            }
        }

        return points[0];
    }

    private static float HomingWeight(float s, int exponent, float scaleY)
    {
        if (s <= 0f)
        {
            return 0f;
        }

        var n = Math.Max(1, exponent);
        if (s <= 1f)
        {
            return MathF.Pow(s, n) * scaleY;
        }

        return (n * MathF.Pow(s, n - 1) * scaleY * (s - 1f)) + scaleY;
    }

    private static uint ComputeDefaultLifetimeMs(float range, float speed)
    {
        float computedMs = ((range / Math.Max(speed, 0.001f)) * 1000f) + 0.5f;
        uint ms = (uint)Math.Max(0f, computedMs);
        return ms == 0 ? 1u : Math.Min(ms, 5000u);
    }

    private static Vector3 ComputeLinearPosition(ActiveProjectile proj, uint elapsedMs)
    {
        float t = Math.Min(1f, (float)elapsedMs / proj.LifetimeMs);
        return Vector3.Lerp(proj.StartPosition, proj.EndPosition, t);
    }

    private static Vector3 ComputeParabolicPosition(ref ActiveProjectile proj, uint elapsedMs)
    {
        uint clampedElapsedMs = Math.Min(elapsedMs, proj.LifetimeMs);
        float t = clampedElapsedMs / 1000.0f;
        var gravityAccel = new Vector3(0f, 0f, -proj.Ammo.Gravity);
        proj.Velocity = proj.InitialVelocity + (gravityAccel * t);
        return proj.StartPosition + (proj.InitialVelocity * t) + (gravityAccel * (0.5f * t * t));
    }

    private static float CurrentRadius(ActiveProjectile proj, uint elapsedMs)
    {
        float radius = proj.Ammo.InitialRadius + (proj.Ammo.RadiusDt * (elapsedMs / 1000f));
        if (proj.MaxRadius > 0.001f && proj.MaxRadius <= radius)
        {
            radius = proj.MaxRadius;
        }

        return radius;
    }

    private static uint AbilityFor(Ammo ammo, ProjectileHitReason reason)
    {
        return reason switch
        {
            ProjectileHitReason.Impact => ammo.AbilityId,
            ProjectileHitReason.Touch => ammo.TouchAbilityId,
            ProjectileHitReason.Airburst => ammo.AirburstAbilityId,
            ProjectileHitReason.Period => ammo.PeriodAbilityId,
            _ => 0,
        };
    }

    private static Vector3 SegmentDirection(ActiveProjectile proj)
    {
        Vector3 segment = proj.CurrentPosition - proj.PreviousPosition;
        if (segment.LengthSquared() > 1e-8f)
        {
            return Vector3.Normalize(segment);
        }

        return proj.Direction.LengthSquared() > 1e-8f ? Vector3.Normalize(proj.Direction) : -Vector3.UnitZ;
    }

    private static float CrossingAfterFireMs(ActiveProjectile projectile, SegmentRaycastHit hit, uint segmentTime, uint currentTime, out float msPerMeter)
    {
        var length = Vector3.Distance(projectile.PreviousPosition, projectile.CurrentPosition);
        var end = currentTime;
        if (projectile.Type != AmmoFlags.SimulationMode.Homing && unchecked((int)(projectile.StartTime + projectile.LifetimeMs - end)) < 0)
        {
            end = projectile.StartTime + projectile.LifetimeMs;
        }

        var span = (float)Math.Max(0, unchecked((int)(end - segmentTime)));
        msPerMeter = length > 0.001f ? span / length : 0f;
        var start = MathF.Max(0f, unchecked((int)(segmentTime - projectile.FireTime)));
        return start + (length > 0.001f ? span * (hit.T / length) : 0f);
    }

    private static uint ClientStepPoseTime(ActiveProjectile projectile, uint segmentTime, CharacterEntity shooter)
    {
        var elapsed = (uint)Math.Max(0, unchecked((int)(segmentTime - projectile.FireTime)));
        return projectile.FireTime + (elapsed / _clientProjectileStepMs * _clientProjectileStepMs) - shooter.ProcessDelay.DelayMs;
    }

    private bool TryLateReportedHit(ref ActiveProjectile projectile, uint poseTime, uint reported, out SegmentRaycastHit hit)
    {
        hit = default;
        var segments = projectile.MissedSegments;
        if (segments == null || segments.Count == 0)
        {
            return false;
        }

        projectile.MissedSegments = null;
        foreach (var (from, to, time) in segments)
        {
            if (_shard.Physics.TryReportedPoseHit(from, to, projectile.EntityId, poseTime, reported, projectile.Ammo.RagdollCastRadius, float.MaxValue, out hit, time))
            {
                _logger.Debug("Projectile trace={Trace} late reported hit on {Entity} at {Position}, segment from {Age}ms", projectile.TraceId, hit.HitEntityId, hit.HitPosition, unchecked(time - projectile.StartTime));
                return true;
            }
        }

        _logger.Debug("Projectile trace={Trace} reported material {Material} matched none of its {Count} missed segments", projectile.TraceId, reported, segments.Count);
        return false;
    }

    private void RememberMissedSegment(ref ActiveProjectile projectile, uint segmentTime)
    {
        var segments = projectile.MissedSegments ??= [];
        segments.RemoveAll(segment => unchecked(segmentTime - segment.Time) > _missedSegmentRetentionMs);
        segments.Add((projectile.PreviousPosition, projectile.CurrentPosition, segmentTime));
    }

    private bool TryPeekReport(ActiveProjectile projectile, out uint material, out uint step)
    {
        return TryPeekReport(projectile, out material, out step, out _);
    }

    private bool TryPeekReport(ActiveProjectile projectile, out uint material, out uint step, out float hitAfterFireMs)
    {
        material = 0;
        step = 0;
        hitAfterFireMs = 0f;
        if (!_reportedHits.TryGetValue((projectile.EntityId, (ushort)projectile.TraceId), out var report))
        {
            return false;
        }

        var offset = unchecked((ushort)(report.HitShort - (ushort)projectile.FireTime));
        if (offset > projectile.LifetimeMs)
        {
            return false;
        }

        material = report.Material;
        step = projectile.FireTime + offset;
        hitAfterFireMs = offset + report.HitOffsetMs;
        return material != 0;
    }

    private uint TakeReportedMaterial(ActiveProjectile projectile)
    {
        if (!TryPeekReport(projectile, out var material, out _))
        {
            return 0;
        }

        _reportedHits.TryRemove((projectile.EntityId, (ushort)projectile.TraceId), out _);
        return material;
    }

    private void PruneReportedHits(uint now)
    {
        foreach (var (key, report) in _reportedHits)
        {
            if (unchecked(now - report.ReceivedAt) > _reportedHitRetentionMs)
            {
                _reportedHits.TryRemove(key, out _);
            }
        }
    }

    private SegmentRaycastHit CastSegment(ActiveProjectile projectile, uint segmentTime, uint currentTime, CharacterEntity playerShooter)
    {
        return segmentTime < currentTime && playerShooter != null
            ? _shard.Physics.SegmentRayCastAt(projectile.PreviousPosition, projectile.CurrentPosition, projectile.EntityId, ClientStepPoseTime(projectile, segmentTime, playerShooter), projectile.IgnoreEntityId, segmentTime, projectile.PassedEntityIds, projectile: true)
            : _shard.Physics.SegmentRayCast(projectile.PreviousPosition, projectile.CurrentPosition, projectile.EntityId, ignoreSecondEntityId: projectile.IgnoreEntityId, shotTime: segmentTime, passThrough: projectile.PassedEntityIds, projectile: true);
    }

    private bool IsRagdollTested(ulong entityId)
    {
        return entityId != 0
            && _shard.Entities.TryGetValue(entityId, out var entity)
            && entity is CharacterEntity { Collision: CharacterCollisionComponent { RequiresRagdoll: true, RagdollCollisionId: not 0 } };
    }

    private bool ReportedHitMatches(ActiveProjectile projectile, SegmentRaycastHit hit, uint segmentTime, uint currentTime)
    {
        if (!TryPeekReport(projectile, out _, out _, out var reportedAfterFireMs))
        {
            return false;
        }

        var crossing = CrossingAfterFireMs(projectile, hit, segmentTime, currentTime, out var msPerMeter);
        var tolerance = MathF.Max(_reportTimeToleranceMs, _catchAllCrossingMeters * msPerMeter);
        return MathF.Abs(reportedAfterFireMs - crossing) <= tolerance;
    }

    private bool ReportMayBeInFlight(ActiveProjectile projectile, SegmentRaycastHit hit, uint segmentTime, uint currentTime)
    {
        if (TryPeekReport(projectile, out _, out _))
        {
            return false;
        }

        var crossing = CrossingAfterFireMs(projectile, hit, segmentTime, currentTime, out _);
        if (crossing < _clientProjectileStepMs && !projectile.IsAbilityProjectile)
        {
            return false;
        }

        var stepStart = projectile.FireTime + ((uint)crossing / _clientProjectileStepMs * _clientProjectileStepMs);
        return unchecked((int)(_shard.CurrentTime - stepStart)) < _reportWaitMs;
    }

    private CharacterEntity PlayerShooter(ActiveProjectile projectile)
    {
        return _shard.Entities.TryGetValue(projectile.EntityId, out var entity) && entity is CharacterEntity { IsPlayerControlled: true } shooter ? shooter : null;
    }

    private uint GetStartTime(uint? fireTime)
    {
        uint now = _shard.CurrentTime;
        if (fireTime is not { } time)
        {
            return now;
        }

        int behind = (int)(now - time);
        if (behind <= 0)
        {
            return -behind <= _maxLaunchDelayMs ? time : now;
        }

        return behind > _maxCatchUpMs ? now - _maxCatchUpMs : time;
    }

    private Vector3 UpdateHoming(ref ActiveProjectile proj, uint elapsedMs, Vector3 basePosition)
    {
        var lifetime = Math.Max(1u, proj.LifetimeMs);
        var f = Math.Min(1f, (float)elapsedMs / lifetime);
        var straight = Vector3.Lerp(proj.StartPosition, proj.EndPosition, f);

        var tuning = _homingTuning ??= MissileHomingTuning.FromStaticDb();
        Vector3 target;
        if (proj.TargetEntityId != 0 && _shard.Entities.TryGetValue(proj.TargetEntityId, out var targetEntity))
        {
            target = targetEntity.Position + new Vector3(0f, 0f, tuning.TargetOffsetZ);
        }
        else if (proj.HasHomingPoint)
        {
            target = proj.HomingPoint;
        }
        else
        {
            return straight;
        }

        var toTarget = target - proj.StartPosition;
        var distance = toTarget.Length();
        var length = Vector3.Distance(proj.StartPosition, proj.EndPosition);
        if (distance < 0.001f || length < 0.001f)
        {
            return straight;
        }

        var reach = length * f;
        var strength = proj.Ammo.HomingStrength;
        var homingSpan = (float)Math.Max(1, unchecked((int)(proj.StartTime + lifetime - proj.HomingStartTime)));
        var t = unchecked((int)(proj.StartTime + elapsedMs - proj.HomingStartTime)) / homingSpan;
        var k = Math.Min((length / distance) + tuning.ConstOffset, MathF.Abs(strength) * tuning.ScaleX);
        var s = (k * t) - tuning.ConstOffset;
        var weight = HomingWeight(s, tuning.Exponent, tuning.ScaleY);

        Vector3 position;
        if (new AmmoFlags(proj.Ammo.Flags).PathedHoming)
        {
            var launch = (proj.EndPosition - proj.StartPosition) / length;
            position = PathedHomingPosition(proj.StartPosition, launch, target, weight);
            var fromStart = position - proj.StartPosition;
            var fromStartLength = fromStart.Length();
            if (weight > 1f && fromStartLength > 0f)
            {
                position = proj.StartPosition + (fromStart * (reach / fromStartLength));
            }
        }
        else
        {
            var steered = strength >= 0f ? proj.StartPosition + (toTarget / distance * reach) : target;
            position = (steered * weight) + (straight * (1f - weight));
            var offset = position - proj.StartPosition;
            var offsetLength = offset.Length();
            if (offsetLength > reach && offsetLength > 0f)
            {
                position = proj.StartPosition + (offset * (reach / offsetLength));
            }
        }

        if (proj.HasHomingPoint && proj.TargetEntityId == 0 && reach >= distance)
        {
            proj.LifetimeMs = elapsedMs;
        }

        return position;
    }

    private bool TryBounce(ref ActiveProjectile proj, SegmentRaycastHit hit)
    {
        if (proj.BouncesRemaining <= 0)
        {
            return false;
        }

        var velocityDir = Vector3.Normalize(proj.Velocity);
        var bounceAngle = Vector3.Dot(-velocityDir, hit.Normal);

        float threshold = proj.Ammo.BounceCos;
        if (hit.Normal.Z < 1f)
        {
            threshold = proj.Ammo.SlopeBounceCos;
        }

        if (bounceAngle < threshold)
        {
            return false;
        }

        var reflected = Vector3.Reflect(velocityDir, hit.Normal);

        // BounceFriction=1 means no friction (full speed preserved)
        // TODO: If bounces feel wrong, try: elasticity * friction (treats as direct multiplier)
        var speedScale = proj.Ammo.BounceElasticity * (2f - proj.Ammo.BounceFriction);
        proj.Velocity = reflected * proj.Ammo.ProjectileSpeed * Math.Max(speedScale, 0f);
        proj.CurrentPosition = hit.HitPosition;
        proj.BouncesRemaining--;

        return true;
    }

    private AptitudeTargets TargetsFor(ulong entityId)
    {
        var targets = new AptitudeTargets();
        if (entityId != 0 && _shard.Entities.TryGetValue(entityId, out var entity) && entity is IAptitudeTarget target)
        {
            targets.Push(target);
        }

        return targets;
    }

    private void ProcessOverlaps(ref ActiveProjectile proj, float radius, uint time, uint elapsedMs)
    {
        var overlaps = _shard.Physics.QueryEntityIdsInSphere(proj.CurrentPosition, radius, proj.EntityId);
        if (overlaps.Count == 0)
        {
            return;
        }

        if (proj.Ammo.FlakDurationMax >= 0)
        {
            if (proj.IsAlive && elapsedMs >= proj.Ammo.FlakDurationArming)
            {
                int min = proj.Ammo.FlakDurationMin;
                int max = proj.Ammo.FlakDurationMax;
                int delay = min < max ? min + Random.Shared.Next(max - min) : min;
                proj.DetonateTime = time + (uint)Math.Max(0, delay);
                proj.DetonateReason = ProjectileHitReason.Airburst;
                _logger.Debug("Projectile trace={Trace} flak armed by {Count} overlaps, detonating in {Delay}ms", proj.TraceId, overlaps.Count, delay);
            }

            return;
        }

        var source = GetSourceEntity(proj);
        if (source == null)
        {
            return;
        }

        proj.LastTouchTimes ??= new Dictionary<ulong, uint>();
        uint bucket = proj.Ammo.PeriodDamageMs != 0 ? time - ((time - proj.StartTime) % proj.Ammo.PeriodDamageMs) : time;
        bool stop = false;
        foreach (ulong entityId in overlaps)
        {
            if (proj.LastTouchTimes.TryGetValue(entityId, out uint last) && (int)(last - bucket) >= 0)
            {
                continue;
            }

            if (!_shard.Entities.TryGetValue(entityId, out var entity) || entity is not IAptitudeTarget)
            {
                continue;
            }

            proj.HitCount++;
            if (proj.Ammo.MaxHits != 0 && proj.HitCount >= proj.Ammo.MaxHits)
            {
                stop = true;
            }

            proj.LastTouchTimes[entityId] = bucket;
            ApplyHit(source, proj, ProjectileHitReason.Touch, time, entityId, proj.CurrentPosition);
        }

        if (stop)
        {
            proj.IsAlive = false;
            proj.HitsRemaining = 0;
            _logger.Debug("Projectile trace={Trace} spent after {Hits} touches", proj.TraceId, proj.HitCount);
        }
    }

    private void Detonate(ActiveProjectile proj, ProjectileHitReason reason, uint time)
    {
        var source = GetSourceEntity(proj);
        if (source != null)
        {
            ApplyHit(source, proj, reason, time, 0, proj.CurrentPosition);
        }
    }

    private void ApplyHit(CharacterEntity source, ActiveProjectile proj, ProjectileHitReason reason, uint time, ulong entityId, Vector3 position)
    {
        ApplyOwnHit(source, proj, reason, time, entityId, position);
        ActivateRiders(source, proj, reason, time, entityId, position);
    }

    private void ActivateRiders(CharacterEntity source, ActiveProjectile proj, ProjectileHitReason reason, uint time, ulong entityId, Vector3 position)
    {
        if (proj.Riders == null)
        {
            return;
        }

        foreach (var riderId in proj.Riders)
        {
            var abilityId = SDBInterface.GetAmmo(riderId) is { } rider ? AbilityFor(rider, reason) : 0;
            if (abilityId == 0)
            {
                continue;
            }

            _logger.Debug("Projectile trace={Trace} {Reason} rider ammo {RiderId} activating ability {AbilityId}", proj.TraceId, reason, riderId, abilityId);
            ActivateProjectileAbility(source, proj, reason, abilityId, time, TargetsFor(entityId), position, hitEntityId: entityId);
        }
    }

    private void ApplyOwnHit(CharacterEntity source, ActiveProjectile proj, ProjectileHitReason reason, uint time, ulong entityId, Vector3 position)
    {
        uint abilityId = AbilityFor(proj.Ammo, reason);
        if (abilityId != 0)
        {
            ActivateProjectileAbility(source, proj, reason, abilityId, time, TargetsFor(entityId), position, hitEntityId: entityId);
            return;
        }

        var hit = new SegmentRaycastHit
        {
            Hit = true,
            HitPosition = position,
            Normal = -SegmentDirection(proj),
            HitEntityId = entityId,
            Collidable = new CollidableReference(new StaticHandle(0)),
        };

        float splashRadius = reason == ProjectileHitReason.Touch ? 0f : proj.ImpactRadius;
        _logger.Debug("Projectile trace={Trace} {Reason} has no ability, applying {Damage} damage to entity={Entity} splash={Splash}", proj.TraceId, reason, proj.Damage, entityId, splashRadius);
        _shard.Physics.HandleProjectileImpact(source, proj.TraceId, hit, splashRadius, proj.Damage, proj.DamageType, proj.IsAbilityProjectile, headshotMult: proj.HeadshotMult);
    }

    private void ActivateProjectileAbility(CharacterEntity source, ActiveProjectile proj, ProjectileHitReason reason, uint abilityId, uint time, AptitudeTargets targets, Vector3 position, bool critical = false, uint hitMaterial = 0, ulong hitEntityId = 0)
    {
        _logger.Debug("Projectile trace={Trace} {Reason} activating ability {AbilityId} for {Source} at {Position} with {TargetCount} targets, critical={Critical}", proj.TraceId, reason, abilityId, source, position, targets.Count, critical);

        int damagePoints = (int)MathF.Round(critical && proj.HeadshotMult > 0 ? proj.Damage * proj.HeadshotMult : proj.Damage, MidpointRounding.AwayFromZero);
        byte damageType = proj.DamageType;
        float scaleMultiplier = proj.ImpactRadius;
        Vector3 direction = SegmentDirection(proj);

        _shard.Abilities.HandleActivateAbility(
            _shard,
            source,
            abilityId,
            time,
            targets,
            proj.SourceExecutionId,
            position,
            initiate: context =>
            {
                context.InitTime = time;
                if (proj.SourceAbilityId != 0)
                {
                    context.SourceAbilityId = proj.SourceAbilityId;
                }

                context.DamagePoints = damagePoints;
                context.DamageType = damageType;
                context.ScaleMultiplier = scaleMultiplier;
                context.Critical = critical;
                context.HitMaterial = hitMaterial;
                context.HitEntityId = hitEntityId;
                context.InitBodyPosition = position;
                context.InitAimOrigin = position;
                context.InitAimDirection = direction;
            });
    }

    private CharacterEntity GetSourceEntity(ActiveProjectile proj)
    {
        if (_shard.Entities.TryGetValue(proj.EntityId, out var entity))
        {
            return entity as CharacterEntity;
        }

        return null;
    }

    // Original-server monster attacks write a ProjectileHitReported message on the shooter's CombatView for each shot.
    // The two trailing bytes are still unknown; zero is the observed default for ordinary single hits.
    private void SendProjectileHitReported(CharacterEntity shooter, uint traceId, uint time)
    {
        var message = new ProjectileHitReported
        {
            TraceRef = (ushort)traceId,
            ShortTime = (ushort)time,
            SegmentFraction = 0,
            Unk3 = 0,
        };

        _shard.EntityMan.SendToScopedReliable(shooter, message);
    }

    private void SendDebugSpawn(CharacterEntity entity, uint traceId, Vector3 origin, Vector3 direction, float speed, uint time)
    {
        _debugCallbacks?.SendDebugProjectileSpawn(entity, traceId, origin, direction, speed, time);
    }

    private void SendDebugBounce(ActiveProjectile proj, Vector3 position, Vector3 normal)
    {
        var source = GetSourceEntity(proj);
        if (source != null)
        {
            _debugCallbacks?.SendDebugProjectileBounce(source, proj.TraceId, position, normal);
        }
    }

    private void SendDebugTimeout(ActiveProjectile proj, Vector3 position)
    {
        var source = GetSourceEntity(proj);
        if (source != null)
        {
            var timeoutDirection = Vector3.Normalize(proj.Direction);
            _debugCallbacks?.SendDebugProjectileTimeout(source, proj.TraceId, position, timeoutDirection);
        }
    }
}

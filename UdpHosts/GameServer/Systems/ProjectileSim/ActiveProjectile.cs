using System;
using System.Collections.Generic;
using System.Numerics;
using GameServer.Enums;
using GameServer.StaticDB.Records.dbitems;

namespace GameServer.Systems.ProjectileSim;

public struct ActiveProjectile
{
    public ulong EntityId;
    public ulong IgnoreEntityId;
    public uint TraceId;
    public AmmoFlags.SimulationMode Type;
    public Ammo Ammo;

    public Vector3 Origin;
    public Vector3 Direction;
    public Vector3 Velocity;
    public Vector3 InitialVelocity;

    public Vector3 StartPosition;
    public Vector3 EndPosition;
    public Vector3 CurrentPosition;
    public Vector3 PreviousPosition;
    public Vector3 DrunkOffset;

    public Vector3 SegmentPosition;
    public Vector3 SegmentEnd;
    public Vector3 SegmentVelocity;
    public Vector3 Down;
    public uint SegmentTime;

    public uint StartTime;
    public uint StepTime;
    public uint FireTime;
    public uint LifetimeMs;

    public float Range;
    public uint BounceCount;
    public byte HitsRemaining;
    public bool IsAlive;
    public bool HasHit;

    public ulong TargetEntityId;
    public Vector3 HomingPoint;
    public bool HasHomingPoint;
    public uint HomingStartTime;

    public ulong HitEntityId;
    public Vector3 HitPosition;
    public Vector3 HitNormal;

    public float AccumulatedDt;
    public float ImpactRadius;
    public float MaxRadius;
    public float Damage;
    public float HeadshotMult;
    public byte DamageType;
    public byte DamageResponse;

    public bool IsDrunk;
    public bool IsAbilityProjectile;

    public uint NextPeriodAbilityTime;
    public Guid? SourceExecutionId;
    public uint[] Riders;
    public List<(Vector3 From, Vector3 To, uint Time)> MissedSegments;
    public List<ulong> PassedEntityIds;
    public uint SourceAbilityId;

    public uint HitCount;
    public Dictionary<ulong, uint> LastTouchTimes;
    public uint DetonateTime;
    public ProjectileHitReason DetonateReason;
}

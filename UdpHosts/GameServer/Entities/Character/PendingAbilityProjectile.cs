using System;
using System.Numerics;

namespace GameServer.Entities.Character;

/// <summary>
/// A projectile that an ability (apt <c>FireProjectileCommand</c>) has queued to fire.
/// The client emits <c>FireWeaponProjectile</c>, so we correlate and consume it to fire the ability projectile (instead of the equipped weapon).
/// </summary>
public struct PendingAbilityProjectile
{
    public const uint ClientFireDelayMs = 50;

    public uint AmmoType;
    public float Damage;
    public float Range;
    public float Spread;
    public byte BurstCount;
    public ushort Hardpoint;
    public bool AimAtTarget;
    public bool UseHomingTarget;
    public bool UseWeaponDamage;
    public uint ActivationTime;
    public Guid ExecutionId;
    public uint SourceAbilityId;
    public byte SpreadSeed;
    public uint QueueTime;
    public uint FireTime;
    public Vector3? Origin;
    public Vector3? Aim;
}

using System.Globalization;
using System.Linq;
using System.Numerics;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.aptfs;
using GameServer.Systems.WeaponSim;

namespace GameServer.Systems.Aptitude.Commands.Damage;

public class FireProjectileCommand : Command, ICommand
{
    private readonly FireProjectileCommandDef Params;
    private readonly Vector3 _aimOffset;
    private readonly Vector3 _aimOriginOffset;

    public FireProjectileCommand(FireProjectileCommandDef par)
        : base(par)
    {
        Params = par;
        _aimOffset = ParseVector(par.AimOffset);
        _aimOriginOffset = ParseVector(par.AimOriginOffset);
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not CharacterEntity character)
        {
            Logger.Warning("{Command} {CommandId} does nothing because self is not a Character. Self is {SourceType}", nameof(FireProjectileCommand), Params.Id, context.Self.GetType().Name);
            result.SetPass();
            return;
        }

        if (context.InitTime is not { } activationTime)
        {
            Logger.Warning("{Command} {CommandId} fails because the context isn't initiated", nameof(FireProjectileCommand), Params.Id);
            result.SetFail();
            return;
        }

        float damage = AbilitySystem.ConsumingRegistryOp(context, Params.Damage, (Operand)Params.DamageRegop);
        float range = AbilitySystem.ConsumingRegistryOp(context, Params.Range, (Operand)Params.RangeRegop);
        ResolvePose(context, character, out var origin, out var aim);

        character.Shard.WeaponSim.QueueAbilityProjectile(character, new PendingAbilityProjectile
        {
            AmmoType = Params.Ammotype,
            Damage = damage,
            Range = range,
            Spread = Params.Spread,
            BurstCount = Params.Burstcount,
            Hardpoint = Params.Hardpoint,
            AimAtTarget = Params.AimAtTarget != 0,
            UseHomingTarget = Params.UseHomingTarget != 0,
            UseWeaponDamage = Params.UseWeaponDamage != 0,
            ActivationTime = activationTime,
            ExecutionId = context.ExecutionId,
            SourceAbilityId = context.SourceAbilityId,
            SpreadSeed = SpreadSeed(Params.Id),

            // The logical time the projectile should fire at. UpdateWaitAndFireOnceCommand temporarily rewinds
            // context.CurrentTime to the delayed fire time, so this is the attack time rather than the tick time.
            QueueTime = context.CurrentTime,
            FireTime = context.CurrentTime + PendingAbilityProjectile.ClientFireDelayMs,
            Origin = origin,
            Aim = aim,
        });

        Logger.Information(
            "{Command} {CommandId} queued ability projectile ammo={AmmoType} damage={Damage} range={Range} spread={Spread} burst={Burst} origin={Origin} aim={Aim} for entity={Entity} exec={ExecId}",
            nameof(FireProjectileCommand),
            Params.Id,
            Params.Ammotype,
            damage,
            range,
            Params.Spread,
            Params.Burstcount,
            origin,
            aim,
            character.EntityId,
            context.ExecutionId);

        result.SetPass();
    }

    private static byte SpreadSeed(uint commandId)
    {
        var value = PRNG.PRNG.UInt(commandId);
        return (byte)((value >> 24) ^ (value >> 16) ^ (value >> 8) ^ value);
    }

    private static Vector3 ParseVector(string value)
    {
        var parts = (value ?? string.Empty).Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3)
        {
            return Vector3.Zero;
        }

        var components = parts.Select(p => float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 0f).ToArray();
        return new Vector3(components[0], components[1], components[2]);
    }

    private static bool IsZero(Vector3 value)
    {
        return value.LengthSquared() <= QueryPose._epsilon * QueryPose._epsilon;
    }

    private static Vector3 TargetPoint(IAptitudeTarget target)
    {
        return target is CharacterEntity character
            ? new Vector3(character.Position.X, character.Position.Y, character.Position.Z + character.AimHeights.Torso)
            : target.Position;
    }

    private void ResolvePose(Context context, CharacterEntity character, out Vector3? origin, out Vector3? aim)
    {
        origin = null;
        aim = null;
        var impact = Params.ImpactOrient != 0;
        var basis = QueryPose.BuildBasis(character);

        if (character.IsPlayerControlled)
        {
            if (impact)
            {
                origin = context.InitAimOrigin + basis.Offset(_aimOriginOffset);
            }

            return;
        }

        var baseAim = impact && !IsZero(context.InitAimDirection) ? context.InitAimDirection : character.AimDirection;
        if (impact)
        {
            origin = context.InitAimOrigin;
        }
        else if (HardpointOffsets.TryGet(character, Params.Hardpoint, out var hardpoint))
        {
            origin = QueryPose.LiveBodyPosition(context) + basis.Offset(hardpoint);
        }
        else if (Params.BodyOrigin != 0)
        {
            origin = QueryPose.LiveBodyPosition(context);
        }

        if (!IsZero(_aimOriginOffset))
        {
            origin = (origin ?? character.GetProjectileOrigin(context.CurrentTime, baseAim)) + basis.Offset(_aimOriginOffset);
        }

        if (Params.AimAtTarget != 0 && context.Targets.FirstOrDefault(t => t.EntityId != character.EntityId) is { } target)
        {
            var from = origin ?? character.GetProjectileOrigin(context.CurrentTime, baseAim);
            var point = TargetPoint(target);
            if (Params.AimWithGravity != 0 && SDBInterface.GetAmmo(Params.Ammotype) is { } ammo
                && BallisticAim.TrySolve(from, point, ammo.ProjectileSpeed, ammo.Gravity, out var solved))
            {
                aim = solved;
            }
            else if (!IsZero(point - from))
            {
                aim = Vector3.Normalize(point - from);
            }
        }

        if (!IsZero(_aimOffset))
        {
            var offsetAim = Params.AbsoluteOffset != 0 ? basis.Offset(_aimOffset) : (aim ?? baseAim) + _aimOffset;
            if (!IsZero(offsetAim))
            {
                aim = Vector3.Normalize(offsetAim);
            }
        }
        else if (impact && aim == null)
        {
            aim = baseAim;
        }
    }
}

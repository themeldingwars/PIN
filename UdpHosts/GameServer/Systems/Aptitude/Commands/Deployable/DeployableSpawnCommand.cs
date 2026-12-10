using System;
using System.Numerics;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Deployable;

public class DeployableSpawnCommand : Command, ICommand
{
    public DeployableSpawnCommandDef Params;

    public DeployableSpawnCommand(DeployableSpawnCommandDef par)
    : base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var position = context.InitPosition;
        var orientation = Quaternion.Identity;
        var facing = new Vector2(context.InitAimDirection.X, context.InitAimDirection.Y);
        if (facing.LengthSquared() > 1e-6f)
        {
            orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(facing.X, facing.Y));
        }

        if (Params.DeployableTypeId != null && Params.DeployableTypeId != 0)
        {
            var typeId = (uint)Params.DeployableTypeId;
            var owner = context.Initiator as Entities.Character.CharacterEntity;
            var entity = context.Shard.EntityMan.SpawnDeployable(typeId, position, orientation, owner, useOwnerFaction: owner != null, abilitySrcId: context.SourceAbilityId);

            if (entity == null)
            {
                Logger.Warning("{Command} {CommandId}, Failed to spawn?", nameof(DeployableSpawnCommand), Params.Id);
                result.SetPass();
                return;
            }

            if (Params.Lifetime != null && Params.Lifetime != 0)
            {
                context.Shard.EntityMan.SetRemainingLifetime(entity, (uint)Params.Lifetime);
            }

            context.Targets.Push(entity);

            result.SetPass();
            return;
        }
        else
        {
            Logger.Warning("Don't know which deployable to spawn in {Command} {CommandId}", nameof(DeployableSpawnCommand), Params.Id);
            result.SetPass();
            return;
        }
    }
}
using System.Numerics;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class SetProjectileTargetCommand : Command, ICommand
{
    private SetProjectileTargetCommandDef Params;

    public SetProjectileTargetCommand(SetProjectileTargetCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not CharacterEntity character)
        {
            result.SetFail();
            return;
        }

        ulong targetId = 0;
        var basePoint = Vector3.Zero;
        if (Params.TargetingThis == 1)
        {
            targetId = character.EntityId;
        }
        else if (context.Targets.TryPeek(out var target))
        {
            targetId = target.EntityId;
        }
        else if (context.TargetOffset == null)
        {
            basePoint = character.Position;
        }

        var point = (context.TargetOffset ?? Vector3.Zero) + basePoint;
        character.SetProjectileTarget(Params.ForAmmoType, targetId, point, context.CurrentTime);
        context.Shard.ProjectileSim.RetargetProjectiles(character.EntityId, Params.ForAmmoType, targetId, point);
        result.SetPass();
    }
}

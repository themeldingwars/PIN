using System.Numerics;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.apt;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetSingleCommand : Command, ICommand
{
    private TargetSingleCommandDef Params;

    public TargetSingleCommand(TargetSingleCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not CharacterEntity character)
        {
            result.SetPass();
            return;
        }

        var aim = Params.UseInitPos == 1 && context.InitAimDirection.LengthSquared() > 1e-6f ? context.InitAimDirection : character.AimDirection;
        if (aim.LengthSquared() < 1e-6f)
        {
            result.SetPass();
            return;
        }

        aim = Vector3.Normalize(aim);
        var origin = Params.UseInitPos == 1 && context.InitAimDirection.LengthSquared() > 1e-6f ? context.InitAimOrigin : character.GetProjectileOrigin(aim);
        var end = origin + (aim * Params.Range);
        var hit = context.Shard.Physics.SegmentRayCast(origin, end, character.EntityId);

        if (Params.SetOffset == 1)
        {
            context.TargetOffset = hit.Hit ? hit.HitPosition : end;
        }
        else if (hit.Hit && hit.HitEntityId != 0 && context.Shard.Entities.TryGetValue(hit.HitEntityId, out var entity) && entity is IAptitudeTarget target)
        {
            context.Targets.Push(target);
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        return;
    }
}

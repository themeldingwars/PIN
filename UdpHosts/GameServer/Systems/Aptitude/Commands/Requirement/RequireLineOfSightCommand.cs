using System.Numerics;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireLineOfSightCommand : Command, ICommand
{
    private const float _targetHeight = 1f;

    private RequireLineOfSightCommandDef Params;

    public RequireLineOfSightCommand(RequireLineOfSightCommandDef par)
        : base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (!context.Targets.TryPeekFirst(out var target))
        {
            result.SetFail();
            return;
        }

        Vector3 from = Params.UseInitPos != 0
            ? context.InitAimOrigin
            : context.Self is CharacterEntity character ? character.GetProjectileOrigin() : context.Self.Position;
        Vector3 to = target.Position + new Vector3(0f, 0f, _targetHeight);

        var hit = context.Shard.Physics.SegmentRayCast(from, to, context.Self.EntityId, lineOfSight: true);
        if (!hit.Hit || hit.HitEntityId == target.EntityId)
        {
            result.SetPass();
        }
        else
        {
            result.SetFail();
        }
    }

    public override void Reset(Context context)
    {
        return;
    }
}

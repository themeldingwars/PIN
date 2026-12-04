using System.Linq;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetAiTargetCommand : Command, ICommand
{
    private TargetAiTargetCommandDef Params;

    public TargetAiTargetCommand(TargetAiTargetCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var targetId = (context.Self as CharacterEntity)?.NpcMovement?.CombatTargetId ?? 0;

        if (targetId != 0
            && context.Shard.Entities.TryGetValue(targetId, out var entity)
            && entity is IAptitudeTarget target
            && !context.Targets.Contains(target))
        {
            context.Targets.Push(target);
        }

        result.SetPass(StatusCode.None);
    }

    public override void Reset(Context context)
    {
        return;
    }
}

using System.Linq;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetByEffectTagCommand : Command, ICommand
{
    private TargetByEffectTagCommandDef Params;

    public TargetByEffectTagCommand(TargetByEffectTagCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var previousTargets = context.Targets;
        var newTargets = new AptitudeTargets();
        var effectTagEffectIds = SDBInterface.GetStatusEffectTag(Params.TagId);

        foreach (IAptitudeTarget target in previousTargets)
        {
            var count = target.GetActiveEffects().Count(active => active != null && effectTagEffectIds.Contains(active.Effect.Id));
            if ((count >= Params.StackCount) != (Params.Negate == 1))
            {
                newTargets.Push(target);
            }
        }

        context.FormerTargets = previousTargets;
        context.Targets = newTargets;

        if (Params.FailNoTargets == 1 && context.Targets.Count == 0)
        {
            result.SetFail();
        }
        else
        {
            result.SetPass();
        }
    }

    public override void Reset(Context context)
    {
        return;
    }
}
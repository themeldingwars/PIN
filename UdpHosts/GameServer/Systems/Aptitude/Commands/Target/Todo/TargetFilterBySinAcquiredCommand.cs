using GameServer.Entities;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetFilterBySinAcquiredCommand : Command, ICommand
{
    private TargetFilterBySinAcquiredCommandDef Params;

    public TargetFilterBySinAcquiredCommand(TargetFilterBySinAcquiredCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var faction = (context.Initiator as IEntity)?.HostilityInfo.FactionId;
        var filtered = new AptitudeTargets();
        foreach (var target in context.Targets)
        {
            var acquired = faction is { } factionId && target is BaseAptitudeEntity entity && entity.IsSinAcquiredBy(factionId);
            if (acquired != (Params.Negate == 1))
            {
                filtered.Push(target);
            }
        }

        context.Targets = filtered;
        if (Params.FailNoTargets == 1 && filtered.Count == 0)
        {
            result.SetFail(StatusCode.TargetRequirementFailed);
            return;
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        return;
    }
}
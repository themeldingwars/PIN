using GameServer.Entities;
using GameServer.StaticDB.Records.aptfs;
using GameServer.Systems.Combat;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetByHostilityCommand : Command, ICommand
{
    private TargetByHostilityCommandDef Params;

    public TargetByHostilityCommand(TargetByHostilityCommandDef par)
: base(par)
    {
        Params = par;
    }

    private enum FilterType : byte
    {
        Friendly = 0,
        Hostile = 1,
        HostileOrNeutral = 2,
    }

    private enum ExcludeMode : byte
    {
        OnlyCaster = 0,
        Never = 1,
        Always = 2,
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Targets.Count == 0 && Params.FailNoTargets == 1)
        {
            result.SetFail(StatusCode.TargetRequirementFailed);
            return;
        }

        var compareFrom = (Params.CompareFromInitiator == 1 ? context.Initiator : context.Self) as IEntity;
        var filtered = new AptitudeTargets();
        foreach (var target in context.Targets)
        {
            if (Keep(context, compareFrom, target))
            {
                filtered.Push(target);
            }
        }

        context.Targets = filtered;

        if (context.Targets.Count == 0 && Params.FailNoTargets == 1)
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

    private bool Keep(Context context, IEntity compareFrom, IAptitudeTarget target)
    {
        if (target is not IEntity entity)
        {
            return true;
        }

        var stance = context.Shard.Hostility.GetStance(compareFrom, entity);
        var excludeMode = (ExcludeMode)Params.ExcludeMode;

        if (MatchesFilter(stance))
        {
            return excludeMode != ExcludeMode.Always || !IsExcluded(context, target);
        }

        if (CatchesCaster(stance))
        {
            return excludeMode == ExcludeMode.Never || !IsExcluded(context, target);
        }

        return IsIncluded(context, target);
    }

    private bool MatchesFilter(HostilityStance stance)
    {
        switch ((FilterType)Params.FilterType)
        {
            case FilterType.Friendly:
                return stance is HostilityStance.Friendly;
            case FilterType.Hostile:
                return stance is HostilityStance.Hostile;
            case FilterType.HostileOrNeutral:
                return stance is HostilityStance.Hostile or HostilityStance.Neutral;
            default:
                Logger.Warning("{Command} {CommandId} has unhandled filter type {FilterType}, keeping every target", nameof(TargetByHostilityCommand), Params.Id, Params.FilterType);
                return true;
        }
    }

    private bool CatchesCaster(HostilityStance stance)
    {
        return stance is HostilityStance.Self
            && (FilterType)Params.FilterType == FilterType.Friendly
            && Params.IncludeNormalOnly == 0;
    }

    private bool IsExcluded(Context context, IAptitudeTarget target)
    {
        return (target == context.Self && Params.IncludeSelf == 0) ||
            (target == context.Initiator && Params.IncludeInitiator == 0) ||
            (target == context.Self.Owner && Params.IncludeOwner == 0);
    }

    private bool IsIncluded(Context context, IAptitudeTarget target)
    {
        return (target == context.Self && Params.IncludeSelf == 1) ||
            (target == context.Initiator && Params.IncludeInitiator == 1) ||
            (target == context.Self.Owner && Params.IncludeOwner == 1);
    }
}

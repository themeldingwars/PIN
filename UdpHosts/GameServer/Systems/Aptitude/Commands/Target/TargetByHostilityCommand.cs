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
        SameTeam = 3,
        HostileFaction = 4,
        NotFriendlyFaction = 5,
    }

    private enum ExcludeMode : byte
    {
        LooseMatches = 0,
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

    private static bool IsSameTeam(IEntity compareFrom, IEntity target)
    {
        var from = compareFrom?.HostilityInfo ?? default;
        var to = target.HostilityInfo;
        return from.FactionId == to.FactionId && from.TeamId == to.TeamId && from.Unk2 == to.Unk2 && from.Unk3 == to.Unk3;
    }

    private bool Keep(Context context, IEntity compareFrom, IAptitudeTarget target)
    {
        if (target is not IEntity entity)
        {
            return true;
        }

        var (normal, loose) = Match(context.Shard.Hostility, compareFrom, entity);
        var matched = Params.IncludeNormalOnly == 1 ? normal : loose;
        var owner = (compareFrom as IAptitudeTarget)?.Owner;

        if (!matched)
        {
            return IsIncluded(context, owner, target);
        }

        return (ExcludeMode)Params.ExcludeMode switch
        {
            ExcludeMode.Never => true,
            ExcludeMode.Always => !IsExcluded(context, owner, target),
            _ => normal || !IsExcluded(context, owner, target),
        };
    }

    private (bool Normal, bool Loose) Match(HostilityResolver hostility, IEntity compareFrom, IEntity target)
    {
        var factionStance = compareFrom == null ? HostilityStance.Friendly : hostility.GetFactionStance(compareFrom, target);
        var dueling = compareFrom != null && hostility.IsDueling(compareFrom.HostilityInfo, target.HostilityInfo);
        var friendly = factionStance == HostilityStance.Friendly && !dueling;
        var hostile = factionStance == HostilityStance.Hostile || dueling;
        var flagged = HostilityResolver.IsPvpFlagged(target.HostilityInfo);

        switch ((FilterType)Params.FilterType)
        {
            case FilterType.Friendly:
                return (friendly, friendly);
            case FilterType.Hostile:
                return (hostile, hostile || flagged);
            case FilterType.HostileOrNeutral:
                return (!friendly, !friendly || flagged);
            case FilterType.SameTeam:
                var sameTeam = friendly && IsSameTeam(compareFrom, target);
                return (sameTeam, sameTeam);
            case FilterType.HostileFaction:
                var hostileFaction = factionStance == HostilityStance.Hostile;
                return (hostileFaction, hostileFaction);
            case FilterType.NotFriendlyFaction:
                var notFriendly = factionStance != HostilityStance.Friendly;
                return (notFriendly, notFriendly);
            default:
                Logger.Warning("{Command} {CommandId} has unhandled filter type {FilterType}, no target matches", nameof(TargetByHostilityCommand), Params.Id, Params.FilterType);
                return (false, false);
        }
    }

    private bool IsExcluded(Context context, IAptitudeTarget owner, IAptitudeTarget target)
    {
        return (target == context.Self && Params.IncludeSelf == 0) ||
            (target == context.Initiator && Params.IncludeInitiator == 0) ||
            (owner != null && target == owner && Params.IncludeOwner == 0);
    }

    private bool IsIncluded(Context context, IAptitudeTarget owner, IAptitudeTarget target)
    {
        return (target == context.Self && Params.IncludeSelf == 1) ||
            (target == context.Initiator && Params.IncludeInitiator == 1) ||
            (owner != null && target == owner && Params.IncludeOwner == 1);
    }
}

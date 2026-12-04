using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetByDamageResponseCommand : Command, ICommand
{
    private TargetByDamageResponseCommandDef Params;

    public TargetByDamageResponseCommand(TargetByDamageResponseCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.InitTime is null)
        {
            // The client refuses with status 1 when the context has not been initiated.
            Logger.Debug("{Command} {CommandId} fails because the context isn't initiated, returning false", nameof(TargetByDamageResponseCommand), Params.Id);
            result.SetFail(StatusCode.Error);
            return;
        }

        byte damageTypeId = Params.VulnerableDamagetypeId;
        if (Params.UseWeaponDamageType == 1)
        {
            damageTypeId = context.DamageType;
            Logger.Debug("{Command} {CommandId} has UseWeaponDamageType set, testing damage type {damageTypeId} from the context", nameof(TargetByDamageResponseCommand), Params.Id, damageTypeId);
        }

        var previousTargets = context.Targets;
        var newTargets = new AptitudeTargets();

        foreach (IAptitudeTarget target in previousTargets)
        {
            if (MatchesDamageResponse(context, target, damageTypeId) != (Params.Negate == 1))
            {
                newTargets.Push(target);
            }
        }

        context.FormerTargets = previousTargets;
        context.Targets = newTargets;

        result.SetPass();
        return;
    }

    public override void Reset(Context context)
    {
        return;
    }

    private bool MatchesDamageResponse(Context context, IAptitudeTarget target, byte damageTypeId)
    {
        if (Params.NotInvulnerable == 1)
        {
            Logger.Debug("{Command} {CommandId} has NotInvulnerable set, which the server has no state for", nameof(TargetByDamageResponseCommand), Params.Id);
        }

        return DamageResponseMatch.Matches(context, target, Params.DamageresponseId, damageTypeId, Params.VulnerableTol);
    }
}

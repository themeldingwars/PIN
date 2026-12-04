using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireDamageResponseCommand : Command, ICommand
{
    private RequireDamageResponseCommandDef Params;

    public RequireDamageResponseCommand(RequireDamageResponseCommandDef par)
        : base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.InitTime is null)
        {
            result.SetFail();
            return;
        }

        byte damageTypeId = Params.UseWeaponDamageType != 0 ? context.DamageType : Params.VulnerableDamagetypeId;
        bool matches = DamageResponseMatch.Matches(context, context.Self, Params.DamageresponseId, damageTypeId, Params.VulnerableTol);

        if (matches != (Params.Negate != 0))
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

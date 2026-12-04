using GameServer.Enums;
using GameServer.StaticDB.Records.apt;

namespace GameServer.Systems.Aptitude.Commands.Register;

public class LoadRegisterFromDamageCommand : Command, ICommand
{
    private LoadRegisterFromDamageCommandDef Params;

    public LoadRegisterFromDamageCommand(LoadRegisterFromDamageCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var damage = context.Trigger?.Amount ?? context.DamagePoints;
        context.Register = AbilitySystem.RegistryOp(context.Register, damage * Params.Multiplier, (Operand)Params.Regop);

        result.SetPass();
    }

    public override void Reset(Context context)
    {
    }
}
using GameServer.Enums;
using GameServer.StaticDB.Records.apt;

namespace GameServer.Systems.Aptitude.Commands.Register;

public class PeekRegisterCommand : Command, ICommand
{
    private PeekRegisterCommandDef Params;

    public PeekRegisterCommand(PeekRegisterCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (!context.RegisterStack.TryPeek(out var value))
        {
            result.SetFail(StatusCode.Error);
            return;
        }

        context.Register = AbilitySystem.RegistryOp(context.Register, value, (Operand)Params.Regop);
        result.SetPass();
    }

    public override void Reset(Context context)
    {
    }
}

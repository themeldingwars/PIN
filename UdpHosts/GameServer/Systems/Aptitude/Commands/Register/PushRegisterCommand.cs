using GameServer.Enums;
using GameServer.StaticDB.Records.apt;

namespace GameServer.Systems.Aptitude.Commands.Register;

public class PushRegisterCommand : Command, ICommand
{
    private const int MaxRegisterStack = 100;
    private PushRegisterCommandDef Params;

    public PushRegisterCommand(PushRegisterCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.RegisterStack.Count >= MaxRegisterStack)
        {
            Logger.Error("{Command} {CommandId}: register stack overflow in ability {AbilityId}", nameof(PushRegisterCommand), Params.Id, context.AbilityId);
            result.SetPass();
            return;
        }

        context.RegisterStack.Push(AbilitySystem.RegistryOp(context.Register, context.Register, (Operand)Params.Regop));
        result.SetPass();
    }

    public override void Reset(Context context)
    {
    }
}

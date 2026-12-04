using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class RegisterAbilityTriggerCommand : Command, ICommand
{
    private RegisterAbilityTriggerCommandDef Params;

    public RegisterAbilityTriggerCommand(RegisterAbilityTriggerCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.ImmediateChain is not { } chainId)
        {
            return;
        }

        var chain = context.Abilities.Factory.LoadChain(chainId);
        var chainResult = new CommandResult { Success = true };
        chain?.Execute(context, ref chainResult);
    }
}

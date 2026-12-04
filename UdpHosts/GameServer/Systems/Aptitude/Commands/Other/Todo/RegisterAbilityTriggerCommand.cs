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
        if (Params?.Event == null || (Params.Chain == null && Params.Ability == null) || context.Self == null)
        {
            return;
        }

        Reset(context);
        context.CommandState[Id] = context.Abilities.RegisterAbilityTrigger(context.Self.EntityId, Params, context);
    }

    public override void Reset(Context context)
    {
        if (context.CommandState.Remove(Id, out var state) && state is AbilityTriggerRegistration registration)
        {
            context.Abilities.UnregisterAbilityTrigger(registration);
        }
    }
}

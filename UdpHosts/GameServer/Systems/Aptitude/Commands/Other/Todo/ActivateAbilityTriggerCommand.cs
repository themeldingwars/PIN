using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class ActivateAbilityTriggerCommand : Command, ICommand
{
    private ActivateAbilityTriggerCommandDef Params;

    public ActivateAbilityTriggerCommand(ActivateAbilityTriggerCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.Event is { } triggerEvent && context.Initiator != null)
        {
            if (context.Targets.Count == 0)
            {
                context.Abilities.FireAbilityTrigger(context.Initiator.EntityId, triggerEvent, new AbilityTriggerArgs());
            }
            else
            {
                foreach (var target in context.Targets.ToArray())
                {
                    context.Abilities.FireAbilityTrigger(context.Initiator.EntityId, triggerEvent, new AbilityTriggerArgs(target));
                }
            }
        }

        result.SetPass();
    }
}
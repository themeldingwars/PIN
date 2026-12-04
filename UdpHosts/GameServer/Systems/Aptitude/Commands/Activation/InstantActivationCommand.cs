using GameServer.Entities.Character;
using GameServer.StaticDB.Records.apt;
using GameServer.Systems.Aptitude.Cooldowns;

namespace GameServer.Systems.Aptitude.Commands.Activation;

public class InstantActivationCommand : Command, ICommand
{
    private InstantActivationCommandDef Params;

    public InstantActivationCommand(InstantActivationCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        context.InitTime ??= context.CurrentTime;
        CooldownInfliction.Inflict(
            context,
            new CooldownInfliction.Spec(
                Params.LocalCooldown,
                Params.LocalCooldownPrecoolCount,
                Params.CategoryCooldown,
                Params.CategoryCooldownPrecoolCount,
                Params.Category,
                Params.GlobalCooldown,
                Params.DurationRegop,
                Params.PrecoolRegop,
                Params.CategoryPrecoolRegop,
                Params.PreventReset == 1,
                false),
            $"instantActivation {Params.Id}");

        context.Activated = true;
        if (CooldownInfliction.Owner(context) is CharacterEntity { IsPlayerControlled: true } character)
        {
            character.SendAbilityActivated(context.AbilityId, context.InitTime ?? context.CurrentTime);
        }

        result.SetPass();
    }
}
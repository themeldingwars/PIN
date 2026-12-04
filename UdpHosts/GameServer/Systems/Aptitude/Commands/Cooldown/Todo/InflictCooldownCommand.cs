using GameServer.Entities.Character;
using GameServer.StaticDB.Records.apt;
using GameServer.Systems.Aptitude.Cooldowns;

namespace GameServer.Systems.Aptitude.Commands.Cooldown;

public class InflictCooldownCommand : Command, ICommand
{
    private InflictCooldownCommandDef Params;

    public InflictCooldownCommand(InflictCooldownCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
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
                Params.MainSlot == 1),
            $"inflictCooldown {Params.Id}",
            consumeRegisters: true);

        if (CooldownInfliction.Owner(context) is CharacterEntity { IsPlayerControlled: true } character)
        {
            character.SendAbilityCooldowns();
        }

        result.SetPass();
    }
}
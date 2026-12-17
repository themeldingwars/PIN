using GameServer.Entities.Character;
using GameServer.Systems.Aptitude.Cooldowns;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand("Reset all your ability cooldowns, or one ability's", "resetcooldowns [ability id]", "resetcooldowns", "resetcd", "rcd")]
public class ResetCooldownsServerCommand : ServerCommand
{
    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        var character = context.SourcePlayer?.CharacterEntity;
        if (character == null)
        {
            SourceFeedback("Cannot reset cooldowns without a valid player character", context);
            return;
        }

        if (parameters.Length > 1)
        {
            SourceFeedback("Usage: resetcooldowns [ability id]", context);
            return;
        }

        if (parameters.Length == 1)
        {
            var abilityId = ParseUIntParameter(parameters[0]);
            var changed = character.Cooldowns.Reset(CooldownScope.Ability, abilityId, _ => false);
            Refresh(character);
            SourceFeedback(changed ? $"Reset the cooldown of ability {abilityId}" : $"Ability {abilityId} has no cooldown to reset", context);
            return;
        }

        var count = character.Cooldowns.Clear();
        Refresh(character);
        SourceFeedback(count == 0 ? "No cooldowns to reset" : $"Reset {count} cooldowns", context);
    }

    private static void Refresh(CharacterEntity character)
    {
        character.RefreshAbilitySlotCooldownEnds();
        character.SendAbilityCooldowns();
    }
}

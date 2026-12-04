using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;
using GameServer.Systems.Aptitude.Cooldowns;

namespace GameServer.Systems.Aptitude.Commands.Cooldown;

public class ResetCooldownsCommand : Command, ICommand
{
    private ResetCooldownsCommandDef Params;

    public ResetCooldownsCommand(ResetCooldownsCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.Scope is { } scope && CooldownInfliction.Owner(context) is { } owner)
        {
            var character = owner as CharacterEntity;
            if (owner.Cooldowns.Reset(scope, Params.TargetId, abilityId => character?.IsMainSlotAbility(abilityId) ?? false) && character != null)
            {
                character.RefreshAbilitySlotCooldownEnds();
                character.SendAbilityCooldowns();
            }
        }

        result.SetPass();
    }
}
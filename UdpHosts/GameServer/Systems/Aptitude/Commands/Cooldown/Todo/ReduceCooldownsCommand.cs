using System;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.StaticDB.Records.customdata;
using GameServer.Systems.Aptitude.Cooldowns;

namespace GameServer.Systems.Aptitude.Commands.Cooldown;

public class ReduceCooldownsCommand : Command, ICommand
{
    private ReduceCooldownsCommandDef Params;

    public ReduceCooldownsCommand(ReduceCooldownsCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.Scope is { } scope && CooldownInfliction.Owner(context) is { } owner)
        {
            var amount = AbilitySystem.RegistryOp(context.Register, Params.AmountMs, (Operand)Params.AmountRegop);
            var character = owner as CharacterEntity;
            if (amount > 0
                && owner.Cooldowns.Reduce(scope, Params.TargetId, (uint)MathF.Round(amount), context.CurrentTime, abilityId => character?.IsMainSlotAbility(abilityId) ?? false)
                && character != null)
            {
                character.RefreshAbilitySlotCooldownEnds();
                character.SendAbilityCooldowns();
            }
        }

        result.SetPass();
    }
}
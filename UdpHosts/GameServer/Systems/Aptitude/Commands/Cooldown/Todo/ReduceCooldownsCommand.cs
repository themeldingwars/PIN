using System;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.StaticDB.Records.customdata;
using GameServer.Systems.Aptitude.Cooldowns;
using Serilog;

namespace GameServer.Systems.Aptitude.Commands.Cooldown;

public class ReduceCooldownsCommand : Command, ICommand
{
    private static readonly ILogger _logger = Log.ForContext<ReduceCooldownsCommand>();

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
            var before = owner.Cooldowns.Describe(context.CurrentTime);
            var changed = amount > 0 && owner.Cooldowns.Reduce(scope, Params.TargetId, (uint)MathF.Round(amount), context.CurrentTime, abilityId => character?.IsMainSlotAbility(abilityId) ?? false);
            if (character?.IsPlayerControlled == true)
            {
                _logger.Debug("[Cooldown] {Entity} reduceCooldowns {CommandId} scope {Scope} target {TargetId} by {Amount}ms: changed {Changed}, before {Before}, after {After}", owner, Id, scope, Params.TargetId, amount, changed, before, owner.Cooldowns.Describe(context.CurrentTime));
            }

            if (changed && character != null)
            {
                character.RefreshAbilitySlotCooldownEnds();
                character.SendAbilityCooldowns();
            }
        }
        else if (Params?.Scope == null)
        {
            _logger.Debug("[Cooldown] reduceCooldowns {CommandId} ability {AbilityId} register {Register} has no custom data, nothing reduced", Id, context.AbilityId, context.Register);
        }

        result.SetPass();
    }
}
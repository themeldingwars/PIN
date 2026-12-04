using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;
using GameServer.Systems.Aptitude.Cooldowns;
using Serilog;

namespace GameServer.Systems.Aptitude.Commands.Cooldown;

public class ResetCooldownsCommand : Command, ICommand
{
    private static readonly ILogger _logger = Log.ForContext<ResetCooldownsCommand>();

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
            var before = owner.Cooldowns.Describe(context.CurrentTime);
            var changed = owner.Cooldowns.Reset(scope, Params.TargetId, abilityId => character?.IsMainSlotAbility(abilityId) ?? false);
            if (character?.IsPlayerControlled == true)
            {
                _logger.Debug("[Cooldown] {Entity} resetCooldowns {CommandId} scope {Scope} target {TargetId} ability {AbilityId}: changed {Changed}, before {Before}, after {After}", owner, Id, scope, Params.TargetId, context.AbilityId, changed, before, owner.Cooldowns.Describe(context.CurrentTime));
            }

            if (changed && character != null)
            {
                character.RefreshAbilitySlotCooldownEnds();
                character.SendAbilityCooldowns();
            }
        }
        else if (Params?.Scope == null)
        {
            _logger.Debug("[Cooldown] resetCooldowns {CommandId} ability {AbilityId} has no custom data, nothing reset", Id, context.AbilityId);
        }

        result.SetPass();
    }
}
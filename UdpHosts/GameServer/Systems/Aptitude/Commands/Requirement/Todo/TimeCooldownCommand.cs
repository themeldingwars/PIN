using GameServer.Entities.Character;
using GameServer.StaticDB.Records.apt;
using GameServer.Systems.Aptitude.Cooldowns;
using Serilog;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class TimeCooldownCommand : Command, ICommand
{
    private static readonly ILogger _logger = Log.ForContext<TimeCooldownCommand>();

    private TimeCooldownCommandDef Params;

    public TimeCooldownCommand(TimeCooldownCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (CooldownInfliction.Owner(context) is not { } owner)
        {
            result.SetPass();
            return;
        }

        var now = context.CurrentTime;
        var cooldowns = owner.Cooldowns;
        var localBlocked = Params.CheckLocal != 0 && !cooldowns.IsLocalReady(context.AbilityId, now);
        var globalBlocked = Params.CheckGlobal != 0 && !cooldowns.IsGlobalReady(now);
        var categoryBlocked = Params.CheckCategory != 0 && Params.Category != 0 && !cooldowns.IsCategoryReady(Params.Category, now);
        var ready = !localBlocked && !globalBlocked && !categoryBlocked;

        if (owner is CharacterEntity { IsPlayerControlled: true })
        {
            if (!ready)
            {
                _logger.Debug(
                    "[Cooldown] {Entity} timeCooldown {CommandId} ability {AbilityId} blocked: local {Local}, global {Global}, category {Category} {CategoryBlocked}; now {State}",
                    owner,
                    Id,
                    context.AbilityId,
                    localBlocked,
                    globalBlocked,
                    Params.Category,
                    categoryBlocked,
                    cooldowns.Describe(now));
            }

            if (Params.Duration != 0)
            {
                _logger.Debug(
                    "[Cooldown] {Entity} timeCooldown {CommandId} ability {AbilityId} has Duration {Duration}ms (not enforced), context age {Age}ms, result {Result}",
                    owner,
                    Id,
                    context.AbilityId,
                    Params.Duration,
                    context.InitTime is { } init ? unchecked((int)(now - init)) : -1,
                    ready ? "pass" : "fail");
            }
        }

        if (ready)
        {
            result.SetPass();
        }
        else
        {
            result.SetFail(StatusCode.CooldownRequirementFailed);
        }
    }

    public override void Reset(Context context)
    {
        return;
    }
}
using GameServer.StaticDB.Records.apt;
using GameServer.Systems.Aptitude.Cooldowns;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class TimeCooldownCommand : Command, ICommand
{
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
        var ready = (Params.CheckLocal == 0 || cooldowns.IsLocalReady(context.AbilityId, now))
                    && (Params.CheckGlobal == 0 || cooldowns.IsGlobalReady(now))
                    && (Params.CheckCategory == 0 || Params.Category == 0 || cooldowns.IsCategoryReady(Params.Category, now));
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
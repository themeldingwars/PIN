using GameServer.StaticDB;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireHasEffectTagCommand : Command, ICommand
{
    private RequireHasEffectTagCommandDef Params;

    public RequireHasEffectTagCommand(RequireHasEffectTagCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        Logger.Debug("[{Command} {CommandId}] EffectTag: {TagId}", nameof(RequireHasEffectTagCommand), Params.Id, Params.TagId);
        bool cmdResult = false;

        // Tag 44 is on no effect, the client counts 0 for it
        var effectTagEffectIds = SDBInterface.GetStatusEffectTag(Params.TagId) ?? [];

        // The client tests the ability's self, never its targets. A station's checker targets the player but asks whether
        // the station is ready.
        var target = context.Self;
        foreach (EffectState active in target.GetActiveEffects())
        {
            if (active == null)
            {
                continue;
            }

            if (effectTagEffectIds.Contains(active.Effect.Id) && target.CountEffect(active.Effect.Id) >= Params.StackCount)
            {
                cmdResult = true;
                break;
            }
        }

        if (Params.Negate == 1)
        {
            cmdResult = !cmdResult;
        }

        if (cmdResult)
        {
            result.SetPass();
        }
        else
        {
            result.SetFail();
        }

        return;
    }

    public override void Reset(Context context)
    {
        return;
    }
}
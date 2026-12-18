using System.Linq;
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

        // Tag 44 is on no effect, the client counts 0 for it
        var effectTagEffectIds = SDBInterface.GetStatusEffectTag(Params.TagId) ?? [];

        // The client tests the ability's self, never its targets. A station's checker targets the player but asks whether
        // the station is ready.
        // Every stack of every tagged effect counts toward the stack count, not the stacks of one effect.
        var stacks = context.Self.GetActiveEffects().Count(active => active != null && effectTagEffectIds.Contains(active.Effect.Id));
        bool cmdResult = stacks >= Params.StackCount;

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
using System.Numerics;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireInRangeCommand : Command, ICommand
{
    private RequireInRangeCommandDef Params;

    public RequireInRangeCommand(RequireInRangeCommandDef par)
        : base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.InitTime is null || !context.Targets.TryPeekFirst(out var target))
        {
            result.SetFail();
            return;
        }

        bool inRange = Vector3.DistanceSquared(context.Self.Position, target.Position) <= Params.Range * Params.Range;

        if (inRange != (Params.Negate != 0))
        {
            result.SetPass();
        }
        else
        {
            result.SetFail();
        }
    }

    public override void Reset(Context context)
    {
        return;
    }
}

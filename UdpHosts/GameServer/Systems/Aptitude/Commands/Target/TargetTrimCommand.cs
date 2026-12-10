using System;
using GameServer.StaticDB.Records.apt;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetTrimCommand : Command, ICommand
{
    private TargetTrimCommandDef Params;

    public TargetTrimCommand(TargetTrimCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var trimSize = Math.Max(0, (int)AbilitySystem.RegistryOp(context.Register, Params.Trimsize, (Enums.Operand)Params.TrimsizeRegop));

        if (Params.Former == 1)
        {
            Trim(context.FormerTargets, trimSize);
        }

        if (Params.Current == 1)
        {
            Trim(context.Targets, trimSize);
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        return;
    }

    private void Trim(AptitudeTargets targets, int trimSize)
    {
        var kept = Math.Min(trimSize, targets.Count);
        var remove = Params.Chomp == 1 ? kept : targets.Count - kept;
        if (remove == 0)
        {
            return;
        }

        if (Params.FromFront == 1)
        {
            targets.RemoveBottomN(remove);
        }
        else
        {
            targets.PopN(remove);
        }
    }
}
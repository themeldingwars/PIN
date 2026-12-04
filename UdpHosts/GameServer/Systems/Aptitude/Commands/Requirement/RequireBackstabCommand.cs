using System;
using System.Numerics;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireBackstabCommand : Command, ICommand
{
    private RequireBackstabCommandDef Params;

    public RequireBackstabCommand(RequireBackstabCommandDef par)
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

        var toTarget = target.Position - context.Self.Position;
        if (toTarget.LengthSquared() > QueryPose._epsilon)
        {
            toTarget = Vector3.Normalize(toTarget);
        }

        var facing = QueryPose.BuildBasis(target).Forward;
        float threshold = MathF.Cos(Params.Backangle * MathF.PI / 180f);

        if (Vector3.Dot(toTarget, facing) > threshold)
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

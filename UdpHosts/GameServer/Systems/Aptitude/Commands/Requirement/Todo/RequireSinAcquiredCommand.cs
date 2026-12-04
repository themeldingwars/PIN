using GameServer.Entities;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireSinAcquiredCommand : Command, ICommand
{
    private RequireSinAcquiredCommandDef Params;

    public RequireSinAcquiredCommand(RequireSinAcquiredCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var acquired = context.Self is BaseAptitudeEntity { IsSinAcquired: true };
        if (acquired != (Params.Negate == 1))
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
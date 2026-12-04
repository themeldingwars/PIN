using GameServer.Entities;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Damage;

public class DetonateProjectilesCommand : Command, ICommand
{
    private DetonateProjectilesCommandDef Params;

    public DetonateProjectilesCommand(DetonateProjectilesCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is IEntity shooter)
        {
            var count = context.Shard.ProjectileSim.DetonateProjectiles(shooter.EntityId, Params.AmmoTypeId, context.CurrentTime);
            Logger.Debug("{Command} {CommandId} detonated {Count} projectiles of ammo {AmmoId} from {Self}", nameof(DetonateProjectilesCommand), Params.Id, count, Params.AmmoTypeId, context.Self);
        }

        result.SetPass();
    }
}

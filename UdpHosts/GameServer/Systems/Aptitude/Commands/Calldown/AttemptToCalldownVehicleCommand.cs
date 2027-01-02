using GameServer.Entities.Character;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Calldown;

public class AttemptToCalldownVehicleCommand : Command, ICommand
{
    private AttemptToCalldownVehicleCommandDef Params;

    public AttemptToCalldownVehicleCommand(AttemptToCalldownVehicleCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var caller = context.Self;

        var request = context.Abilities.TryConsumeVehicleCalldownRequest(caller.EntityId);
        if (request != null)
        {
            var entityMan = context.Shard.EntityMan;
            var typeId = request.VehicleID;
            var position = request.Position;
            var orientation = request.Rotation;
            entityMan.SpawnVehicle(typeId, position, orientation, caller as CharacterEntity);
            context.Shard.Achievements.OnVehicleCalldown((caller as CharacterEntity)?.Player, typeId);
            result.SetPass();
            return;
        }
        else
        {
            result.SetFail();
            return;

            // Atlernate approach spawning without a request
            /*
            var entityMan = context.Shard.EntityMan;
            var typeId = Params.VehicleType;
            var position = (caller as CharacterEntity).Position;
            var orientation = Quaternion.Identity;
            entityMan.SpawnVehicle(typeId, position, orientation, (Entities.IEntity)caller);
            return true;
            */
        }
    }
}
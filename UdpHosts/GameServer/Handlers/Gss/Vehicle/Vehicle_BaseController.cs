using Aero.Protocol;
using AeroMessages.GSS.Vehicle.Command;
using GameServer.Entities;
using GameServer.Extensions;
using GameServer.Protocol;

namespace GameServer.Handlers.Gss.Vehicle;

/// <summary>
///     Handlers for the vehicle base controller view.
/// </summary>
[Typecode(GssVehicleView.BaseController)]
public static class Vehicle_BaseController
{
    [MessageID(GssVehicleCommand.MovementInput)]
    public static void MovementInput(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var movementInput = packet.Unpack<MovementInput>();
        if (ControlledVehicle(shard, player, entityId) is { } vehicle)
        {
            shard.Movement.VehicleMovementInput(client, vehicle, movementInput);
        }
    }

    [MessageID(GssVehicleCommand.SetWaterLevelAndDesc)]
    public static void SetWaterLevelAndDesc(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var query = packet.Unpack<SetWaterLevelAndDesc>();
        ControlledVehicle(shard, player, entityId)?.SetWaterLevelAndDesc(query.Value);
    }

    [MessageID(GssVehicleCommand.SetEffectsFlag)]
    public static void SetEffectsFlag(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var query = packet.Unpack<SetEffectsFlag>();
        ControlledVehicle(shard, player, entityId)?.SetEffectsFlags(query.Headlights);
    }

    // Only the driver's client may control the vehicle
    internal static Entities.Vehicle.VehicleEntity ControlledVehicle(IShard shard, IPlayer player, ulong entityId)
    {
        return shard.Entities.TryGetValue(entityId & 0xffffffffffffff00, out var entity) && entity is Entities.Vehicle.VehicleEntity vehicle && vehicle.ControllingPlayer == player
                   ? vehicle
                   : null;
    }
}

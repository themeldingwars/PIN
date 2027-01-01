using System.Linq;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand("Show where the Accord taxi dropships are and what they are doing", "taxis", "taxis")]
public class ListTaxisServerCommand : ServerCommand
{
    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        var stops = context.Shard.Content.Settings.DropshipTaxis.Stops;
        var ships = context.Shard.Taxis.Ships.ToList();
        if (ships.Count == 0)
        {
            SourceFeedback("No taxi dropships in this zone", context);
            return;
        }

        foreach (var (vehicle, flight) in ships)
        {
            SourceFeedback($"Vehicle {vehicle.VehicleId}: {flight.Phase}, next stop {stops[flight.TargetStop].Id}, at {flight.Position}", context);
        }
    }
}

using GameServer.Data;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Requirement;

public class RequireZoneTypeCommand : Command, ICommand
{
    private RequireZoneTypeCommandDef Params;

    public RequireZoneTypeCommand(RequireZoneTypeCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var zoneId = context.Shard.ZoneId;

        bool typeMatch = Zone.TypeOf(zoneId) switch
        {
            ZoneType.OpenWorld or ZoneType.OpenWorldPvP => Params.OpenWorld == 1,
            ZoneType.Adventure => Params.Adventure == 1,
            ZoneType.Holmgang => Params.Holmgang == 1,
            _ => Params.Other == 1,
        };

        bool zoneMatch = Params.SpecificZoneId == 0 || Params.SpecificZoneId == zoneId;
        bool cmdResult = (zoneMatch && typeMatch) != (Params.Negate == 1);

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
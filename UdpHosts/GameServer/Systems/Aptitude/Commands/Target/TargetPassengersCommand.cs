using System.Collections.Generic;
using System.Linq;
using GameServer.Entities.Vehicle;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetPassengersCommand : Command, ICommand
{
    private TargetPassengersCommandDef Params;

    public TargetPassengersCommand(TargetPassengersCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var occupants = new List<IAptitudeTarget>();

        if (context.Self is VehicleEntity vehicle)
        {
            foreach (var seat in vehicle.Occupants.Values)
            {
                if (seat.Occupant is IAptitudeTarget occupant && !occupants.Any(o => o.EntityId == occupant.EntityId))
                {
                    occupants.Add(occupant);
                }
            }
        }

        if (Params.Filter != 0)
        {
            var current = context.Targets;
            context.Targets = new AptitudeTargets();

            foreach (var occupant in occupants)
            {
                if (current.Any(t => t.EntityId == occupant.EntityId))
                {
                    context.Targets.Push(occupant);
                }
            }
        }
        else
        {
            foreach (var occupant in occupants)
            {
                context.Targets.Push(occupant);
            }
        }

        if (Params.FailNone != 0 && context.Targets.Count == 0)
        {
            result.SetFail();
            return;
        }

        result.SetPass();
    }

    public override void Reset(Context context)
    {
        return;
    }
}

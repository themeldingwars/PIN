using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Vehicle;
using GameServer.Enums;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Target;

public class TargetByHealthCommand : Command, ICommand
{
    private TargetByHealthCommandDef Params;

    public TargetByHealthCommand(TargetByHealthCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var previousTargets = context.Targets;
        var newTargets = new AptitudeTargets();

        var healthPct = AbilitySystem.RegistryOp(context.Register, Params.HealthPct, (Operand)Params.HealthRegop);

        foreach (IAptitudeTarget target in previousTargets)
        {
            if (HealthAtLeast(target, healthPct) != (Params.Negate == 1))
            {
                newTargets.Push(target);
            }
        }

        context.FormerTargets = previousTargets;
        context.Targets = newTargets;

        if (Params.FailNoTargets == 1 && context.Targets.Count == 0)
        {
            result.SetFail();
            return;
        }

        result.SetPass();
        return;
    }

    public override void Reset(Context context)
    {
        return;
    }

    private static bool HealthAtLeast(IAptitudeTarget target, float healthPct)
    {
        (long current, long max) = target switch
        {
            CharacterEntity character => ((long)character.Character_BaseController.CurrentHealthProp, (long)character.Character_BaseController.MaxHealthProp.Value),
            DeployableEntity deployable => (deployable.CurrentHealth, deployable.MaxHealth),
            VehicleEntity vehicle => (vehicle.CurrentHealth, vehicle.MaxHealth),
            _ => (0L, 0L),
        };

        return max > 0 && current * 100 / max >= healthPct;
    }
}
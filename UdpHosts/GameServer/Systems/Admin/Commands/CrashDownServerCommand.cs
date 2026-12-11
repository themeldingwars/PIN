using System.Linq;
using GameServer.Systems.Encounters.Encounters;

namespace GameServer.Systems.Admin.Commands;

/// <summary>
///     The Crash Down mission of the instance you are in: <c>crashdown</c> tells where it stands,
///     <c>crashdown restart</c> starts it over, <c>crashdown step defend|meet|repair|boss|escape</c> skips ahead.
/// </summary>
[ServerCommand("Crash Down mission: crashdown | restart | step <name>", "crashdown [restart|step defend|meet|repair|boss|escape]", "crashdown")]
public class CrashDownServerCommand : ServerCommand
{
    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        var mission = context.Shard.Encounters.Values.OfType<CrashDown>().FirstOrDefault();
        if (mission == null)
        {
            SourceFeedback("No Crash Down here, it runs in instances of zone 1003.", context);
            return;
        }

        var action = parameters.Length > 0 ? parameters[0].ToLowerInvariant() : string.Empty;
        switch (action)
        {
            case "restart":
                SourceFeedback(mission.Restart(), context);
                break;
            case "step":
                SourceFeedback(mission.JumpTo(parameters.Length > 1 ? parameters[1].ToLowerInvariant() : string.Empty), context);
                break;
            default:
                SourceFeedback(mission.Describe(), context);
                break;
        }
    }
}

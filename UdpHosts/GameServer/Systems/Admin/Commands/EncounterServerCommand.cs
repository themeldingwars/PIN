using System.Linq;
using GameServer.Systems.Encounters;

namespace GameServer.Systems.Admin.Commands;

/// <summary>
///     The encounters of the shard you're in that take commands, e.g. a mission. Without a number it's the first one,
///     <c>encounter list</c> numbers them.
/// </summary>
[ServerCommand(
    "Inspect and drive an encounter of this shard: where it stands, start it over, skip to a step or send it a message",
    "encounter [list] | encounter [<n>] [status|restart|step <name>|send <message> [arguments]]",
    "encounter",
    "enc")]
public class EncounterServerCommand : ServerCommand
{
    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        var encounters = context.Shard.Encounters.Values.OfType<IDebuggableEncounter>().OrderBy(e => e.EntityId).ToList();
        if (encounters.Count == 0)
        {
            SourceFeedback("No encounter here takes commands.", context);
            return;
        }

        var arguments = parameters.Select(p => p.ToLowerInvariant()).ToList();
        if (arguments.FirstOrDefault() == "list")
        {
            SourceFeedback(string.Join(" | ", encounters.Select((e, i) => $"{i + 1}: {e.Describe()}")), context);
            return;
        }

        var encounter = encounters[0];
        if (arguments.Count > 0 && int.TryParse(arguments[0], out var number))
        {
            if (number < 1 || number > encounters.Count)
            {
                SourceFeedback($"There are {encounters.Count} encounters, see encounter list.", context);
                return;
            }

            encounter = encounters[number - 1];
            arguments.RemoveAt(0);
        }

        var action = arguments.FirstOrDefault() ?? "status";
        var rest = arguments.Skip(1).ToList();
        switch (action)
        {
            case "restart":
                SourceFeedback(encounter.Restart(), context);
                break;
            case "step":
                SourceFeedback(rest.Count == 0 ? $"Steps: {string.Join(", ", encounter.Steps)}" : encounter.JumpTo(rest[0]), context);
                break;
            case "send":
                SourceFeedback(rest.Count == 0 ? "Usage: encounter send <message> [arguments]" : encounter.Send(rest[0], rest.Skip(1).ToList()), context);
                break;
            case "status":
                SourceFeedback(encounter.Describe(), context);
                break;
            default:
                SourceFeedback("Usage: encounter [list] | encounter [<n>] [status|restart|step <name>|send <message> [arguments]]", context);
                break;
        }
    }
}

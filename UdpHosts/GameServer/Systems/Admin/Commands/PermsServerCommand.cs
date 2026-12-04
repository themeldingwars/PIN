using System;
using System.Collections.Generic;
using System.Linq;
using GameServer.Entities.Character;
using static AeroMessages.GSS.Character.Controller.PermissionFlagsData;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand("Toggle a character permission flag and report its new state", "perms <flag> [on|off] | perms list", "perms", "pflags", "pflag")]
public class PermsServerCommand : ServerCommand
{
    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        var character = context.SourcePlayer?.CharacterEntity;
        if (context.Target is CharacterEntity target)
        {
            character = target;
        }

        if (character == null)
        {
            SourceFeedback("Need a character to change the permissions of", context);
            return;
        }

        if (parameters.Length == 0 || parameters[0].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            var flags = character.CurrentPermissions.Where(pair => pair.Value).Select(pair => pair.Key.ToString());
            SourceFeedback($"Permissions on: {string.Join(", ", flags)}. Usage: perms <flag> [on|off]", context);
            return;
        }

        if (!Enum.TryParse(parameters[0], true, out CharacterPermissionFlags flag))
        {
            SourceFeedback($"Unknown permission {parameters[0]}, see perms list", context);
            return;
        }

        var value = !character.CurrentPermissions.GetValueOrDefault(flag);
        if (parameters.Length > 1)
        {
            if (parameters[1].Equals("on", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
            }
            else if (parameters[1].Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
            }
            else
            {
                SourceFeedback("Usage: perms <flag> [on|off]", context);
                return;
            }
        }

        character.SetPermissionFlag(flag, value);
        var now = character.CurrentPermissions.GetValueOrDefault(flag);
        SourceFeedback($"{flag} (bit {(int)Math.Log2((ulong)flag)}) is now {(now ? "on" : "off")}{(now != value ? ", an active effect overrides the base value" : string.Empty)}", context);
    }
}

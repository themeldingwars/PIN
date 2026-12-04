using System;
using System.Collections.Generic;
using GameServer.Entities.Character;
using static AeroMessages.GSS.Character.Controller.PermissionFlagsData;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand("Hover with a dbcharacter::HoverParameters profile, 0 for the client's hover.* cvar defaults", "hover <profile> | hover off", "hover", "float")]
public class HoverServerCommand : ServerCommand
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
            SourceFeedback("Need a character to hover", context);
            return;
        }

        if (parameters.Length == 0)
        {
            var hovering = character.CurrentPermissions.GetValueOrDefault(CharacterPermissionFlags.hover);
            SourceFeedback($"Hover is {(hovering ? "on" : "off")}. Usage: hover <profile> | hover off", context);
            return;
        }

        if (parameters[0].Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            character.SetPermissionFlag(CharacterPermissionFlags.hover, false);
            character.SetHoverProfileId(0);
            SourceFeedback("Hover off", context);
            return;
        }

        if (!uint.TryParse(parameters[0], out var profile))
        {
            SourceFeedback("Usage: hover <profile> | hover off", context);
            return;
        }

        character.SetHoverProfileId(profile);
        character.SetPermissionFlag(CharacterPermissionFlags.hover, true);
        SourceFeedback(profile is 0 or (>= 1 and <= 6) ? $"Hovering with profile {profile}" : $"Hovering with profile {profile}, which is not a 1962 HoverParameters row (1-6)", context);
    }
}

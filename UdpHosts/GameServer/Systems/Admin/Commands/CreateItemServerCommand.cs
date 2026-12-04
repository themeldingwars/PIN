using System;
using AeroMessages.GSS.Character.Event;
using GameServer.Enums;
using GameServer.Protocol;
using GameServer.StaticDB;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand("Add an item to your inventory", "createitem <typeId> [quantity|moduleId]", "createitem", "create_item", "giveitem", "give_item")]
public class CreateItemServerCommand : ServerCommand
{
    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        if (context.SourcePlayer == null && context.SourcePlayer.Inventory == null)
        {
            SourceFeedback("Need a player inventory", context);
            return;
        }

        if (parameters.Length == 0)
        {
            SourceFeedback("No typeId was provided to create item command", context);
            return;
        }

        uint typeId = ParseUIntParameter(parameters[0]);
        var itemInfo = SDBInterface.GetRootItem(typeId);
        if (itemInfo == null)
        {
            SourceFeedback("No item data for this typeId", context);
            return;
        }

        uint quantity = 1;
        uint moduleId = 0;
        bool isResource = ((ItemFlags)itemInfo.Flags).HasFlag(ItemFlags.Resource);
        if (isResource)
        {
            if (parameters.Length > 1)
            {
                quantity = Math.Max(1, ParseUIntParameter(parameters[1]));
            }

            context.SourcePlayer.Inventory.AddResource(typeId, quantity);
        }
        else
        {
            if (parameters.Length > 1)
            {
                moduleId = ParseUIntParameter(parameters[1]);
                if (SDBInterface.GetItemModule(moduleId) == null)
                {
                    SourceFeedback($"No item module with id {moduleId}", context);
                    return;
                }
            }

            context.SourcePlayer.Inventory.CreateItem(typeId, moduleId);
        }

        var msg = new SimulateLootPickup()
        {
            Item = new()
            {
                SdbId = typeId,
                Quantity = (ushort)quantity,
                Module1 = moduleId,
            },
            RewardType = SimulateLootPickup.Type.General,
        };
        context.SourcePlayer.NetChannels[ChannelType.ReliableGss]
                   .SendMessage(msg, context.SourcePlayer.CharacterEntity.EntityId);
    }
}
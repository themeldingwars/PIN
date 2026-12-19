using System.Linq;
using GameServer.Entities.Character;
using GameServer.Systems.Ai;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand("Show or set your crystite", "crystite [amount]", "crystite", "setcrystite")]
public class CrystiteServerCommand : ServerCommand
{
    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        var inventory = context.SourcePlayer?.Inventory;
        if (inventory == null)
        {
            SourceFeedback("Need a player inventory", context);
            return;
        }

        var have = inventory.GetResourceQuantity(CharacterEntity.CrystiteSdbId);
        if (parameters.Length == 0)
        {
            SourceFeedback($"{have} crystite{Mood(have, context)}", context);
            return;
        }

        if (!uint.TryParse(parameters[0], out var amount))
        {
            SourceFeedback("Usage: crystite [amount]", context);
            return;
        }

        if (amount > have)
        {
            inventory.AddResource(CharacterEntity.CrystiteSdbId, amount - have);
        }
        else if (amount < have)
        {
            inventory.ConsumeResource(CharacterEntity.CrystiteSdbId, have - amount);
        }

        var now = inventory.GetResourceQuantity(CharacterEntity.CrystiteSdbId);
        SourceFeedback($"Crystite {have} -> {now}{Mood(now, context)}", context);
    }

    private static string Mood(uint crystite, ServerCommandContext context)
    {
        var owner = context.SourcePlayer.CharacterEntity;
        if (owner == null || !context.Shard.AI.Pets.PetsOf(owner.EntityId).Any(pet => pet.StaticInfo.CharacterTypeId == MerchMood.MerchMonsterId))
        {
            return string.Empty;
        }

        return $" (Merch {MerchMood.Describe(MerchMood.StateFor(crystite))})";
    }
}

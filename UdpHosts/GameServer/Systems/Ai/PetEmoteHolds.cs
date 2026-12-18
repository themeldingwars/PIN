#nullable enable
using System.Collections.Generic;

namespace GameServer.Systems.Ai;

/// <summary>
///     How long a pet stays put playing a one-shot emote (one that ends by itself, see <see cref="PetAnimations.Loops" />)
///     before it clears the emote and strolls again: about the length of the clip. Measured in the 1962 replays from
///     the pets' own unprompted emotes, which the original server cleared once the clip was over (median of each
///     pet and emote; answers there instead mirrored the emoter, who rarely cleared a one-shot, so they don't show it).
///     Dance, salute and talk were measured too but loop like the player's, so they need no hold.
/// </summary>
public static class PetEmoteHolds
{
    /// <summary>For an emote no replay timed: covers every measured one-shot.</summary>
    public const ulong DefaultMs = 4000;

    // (monster, emote) -> ms. Samples in brackets.
    private static readonly Dictionary<(uint Monster, uint Emote), ulong> _byPet = new()
    {
        [(567, 55)] = 1230, // The Merch roar [18, 1.17-1.29 s]
        [(567, 1089)] = 1370, // The Merch [18, 1.19-1.53 s]
        [(1024, 1166)] = 4310, // Tiny Tempest [10, 3.3-4.5 s]
        [(1024, 1168)] = 3390, // Tiny Tempest [14, 2.4-4.1 s]
    };

    /// <summary>How long the pet holds the one-shot emote.</summary>
    /// <param name="monsterId">The pet's monster id.</param>
    /// <param name="emoteId">The <c>dbcharacter::EmoteRecord</c> id.</param>
    /// <returns>The hold in milliseconds.</returns>
    public static ulong For(uint monsterId, uint emoteId)
    {
        return _byPet.TryGetValue((monsterId, emoteId), out var ms) ? ms : DefaultMs;
    }
}

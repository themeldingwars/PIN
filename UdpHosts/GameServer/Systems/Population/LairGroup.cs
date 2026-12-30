using System.Collections.Generic;
using GameServer.Entities.Character;

namespace GameServer.Systems.Population;

/// <summary>The creatures that came out of a lair, they belong to no region.</summary>
public sealed class LairGroup(ulong lairId, IReadOnlyList<CharacterEntity> members)
{
    public ulong LairId { get; } = lairId;

    public IReadOnlyList<CharacterEntity> Members { get; } = members;

    internal ulong LastPlayerNear { get; set; }
}

using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Thumper;
using GameServer.Systems.Aptitude;

namespace GameServer.Systems.Ai;

/// <summary>What an NPC can fight: live characters and thumpers that can still be hurt.</summary>
public static class NpcTargets
{
    public static bool IsValid(IEntity entity, out IAptitudeTarget target)
    {
        target = entity switch
        {
            CharacterEntity { IsAlive: true } character => character,
            ThumperEntity { CanTakeDamage: true } thumper => thumper,
            _ => null,
        };

        return target != null;
    }
}

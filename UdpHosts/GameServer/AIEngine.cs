using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using GameServer.Entities.Character;
using GameServer.Systems.Ai;

namespace GameServer;

public class AIEngine
{
    private readonly NpcBehaviorSystem _behavior;
    private readonly NpcMovementSystem _movement;
    private readonly IShard _shard;

    public AIEngine(IShard shard)
    {
        _shard = shard;
        _behavior = new NpcBehaviorSystem(shard);
        _movement = new NpcMovementSystem(shard);
        Pets = new PetService(shard);
    }

    /// <summary>The cosmetic pets players have summoned.</summary>
    public PetService Pets { get; }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        // Pets whose owner left or that were dismissed go first, so nothing below steers a pet that is about to vanish.
        Pets.Tick(_shard.CurrentTimeLong);

        // Behavior runs first: it decides each NPC's state and sets movement goals that the movement system then steers.
        _behavior.Tick(deltaTime, currentTime, ct);
        _movement.Tick(deltaTime, currentTime, ct);
    }

    /// <summary>
    ///     Drops the per-NPC state of a removed entity, a respawned NPC comes back with a new guid
    /// </summary>
    public void Forget(ulong entityId)
    {
        _behavior.Forget(entityId);
    }

    public void MoveTo(CharacterEntity npc, Vector3 destination)
    {
        _movement.MoveTo(npc, destination);
    }

    public void Stop(CharacterEntity npc)
    {
        _movement.Stop(npc);
    }

    public void Follow(CharacterEntity npc, ulong targetId, float leashRadius = NpcMovementSystem.FollowDefaultRadius)
    {
        _movement.Follow(npc, targetId, leashRadius);
    }

    public void PetFollow(CharacterEntity npc, ulong ownerId, PetFollowSettings settings, bool passive = true)
    {
        _movement.PetFollow(npc, ownerId, settings, passive);
    }

    public void ClearTarget(CharacterEntity npc)
    {
        _movement.ClearTarget(npc);
    }

    public void Patrol(CharacterEntity npc, IReadOnlyList<Vector3> route, bool run = false)
    {
        _movement.Patrol(npc, route, run);
    }

    public void ClearPatrol(CharacterEntity npc)
    {
        _movement.ClearPatrol(npc);
    }

    public void Wander(CharacterEntity npc, Vector3 center, float radius = NpcMovementSystem.WanderDefaultRadius)
    {
        _movement.Wander(npc, center, radius);
    }

    public void ClearWander(CharacterEntity npc)
    {
        _movement.ClearWander(npc);
    }

    public bool IsMoving(CharacterEntity npc)
    {
        return npc.NpcMovement is { IsMoving: true };
    }

    public bool HasTarget(CharacterEntity npc)
    {
        return npc.NpcMovement is { HasTarget: true };
    }
}

#nullable enable
using System;
using System.Numerics;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;

namespace GameServer.Systems.Ai;

/// <summary>
///     What an NPC can fight: characters, and deployables with hit points. The 1.6 Crash Down replay has creatures
///     targeting the wreck, its vulnerable spots, a player's turret and a Teleportal.
/// </summary>
public static class CombatTarget
{
    // Not in the replays, a deployable's position is the foot of its model
    private const float DeployableAimHeight = 1f;

    public static bool IsAlive(IEntity? entity) => entity switch
    {
        CharacterEntity character => character.IsAlive,
        DeployableEntity deployable => !deployable.IsDead && deployable.MaxHealth > 0 && deployable.CurrentHealth > 0,
        _ => false,
    };

    public static BaseAptitudeEntity? Find(IShard shard, ulong entityId)
    {
        return entityId != 0 && shard.Entities.TryGetValue(entityId, out var entity) && entity is BaseAptitudeEntity target && IsAlive(target) ? target : null;
    }

    /// <summary>Where an NPC closes in on the target: the nearest point of a deployable's footprint, else its position.</summary>
    public static Vector3 ReachPoint(IEntity target, Vector3 from) => target is DeployableEntity { Footprint: { } box }
        ? new Vector3(Math.Clamp(from.X, box.Min.X, box.Max.X), Math.Clamp(from.Y, box.Min.Y, box.Max.Y), from.Z)
        : target.Position;

    public static Vector3 AimPoint(IEntity target) => target is CharacterEntity character
        ? new Vector3(character.Position.X, character.Position.Y, character.Position.Z + character.AimHeights.Torso)
        : new Vector3(target.Position.X, target.Position.Y, target.Position.Z + DeployableAimHeight);
}

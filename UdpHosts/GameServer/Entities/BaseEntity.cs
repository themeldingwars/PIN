using System;
using System.Numerics;
using AeroMessages.Common;
using AeroMessages.GSS;
using GameServer.Systems.Combat;
using Serilog;

namespace GameServer.Entities;

public class BaseEntity : IEntity
{
    protected static readonly ILogger Logger = Log.ForContext<BaseEntity>();

    public BaseEntity(IShard shard, ulong id)
    {
        Shard = shard;
        EntityId = id;
        AeroEntityId = new EntityId() { Backing = EntityId, ControllerId = Controller.Generic };
    }

    public ulong EntityId { get; }
    public EntityId AeroEntityId { get; protected set; }
    public IShard Shard { get; }
    public Vector3 Position { get; set; } = Vector3.Zero;
    public Quaternion Orientation { get; set; } = Quaternion.Identity;
    public HostilityInfoData HostilityInfo { get; set; }

    public PersonalFactionStance? PersonalFactionStance { get; set; }

    public byte DamageResponse { get; protected set; }

    public CollisionComponent Collision { get; set; }
    public InteractionComponent Interaction { get; set; }
    public ScopingComponent Scoping { get; set; }
    public EncounterComponent Encounter { get; set; }

    public virtual bool IsInteractable()
    {
        return false;
    }

    public virtual bool CanBeInteractedBy(IEntity other)
    {
        return false;
    }

    public byte GetInteractionType()
    {
        return (Interaction != null) ? (byte)Interaction.Type : (byte)0;
    }

    public uint GetInteractionDuration()
    {
        return (Interaction != null) ? Interaction.DurationMs : 0;
    }

    public bool IsGlobalScope()
    {
        return (Scoping != null) && Scoping.Global;
    }

    public float GetScopeRange()
    {
        return (Scoping != null) ? Scoping.Range : 100f;
    }

    protected static byte HealthPercent(long current, long max)
    {
        return max > 0 ? (byte)Math.Ceiling(current * 100.0 / max) : (byte)0;
    }
}
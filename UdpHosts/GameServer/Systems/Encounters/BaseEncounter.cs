using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Aero.Gen;
using AeroMessages.Common;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Generic;
using GameServer.Entities.Vehicle;
using GameServer.Extensions;
using GameServer.Protocol;

namespace GameServer.Systems.Encounters;

public abstract class BaseEncounter : IEncounter
{
    // Encounters of different shards run on different threads
    protected static readonly Random Rng = Random.Shared;

    private const ulong _vehicleRemovalDelayMs = 100;

    protected BaseEncounter(IShard shard, ulong entityId, HashSet<INetworkPlayer> participants)
    {
        Shard = shard;
        EntityId = entityId;
        AeroEntityId = new EntityId() { Backing = EntityId, ControllerId = Controller.Encounter };
        Participants = participants;
    }

    protected BaseEncounter(IShard shard, ulong entityId, INetworkPlayer soloParticipant)
        : this(shard, entityId, [soloParticipant])
    {
    }

    public IShard Shard { get; protected set; }
    public ulong EntityId { get; }
    public EntityId AeroEntityId { get; protected set; }

    public HashSet<INetworkPlayer> Participants { get; }
    public INetworkPlayer SoloParticipant => Participants.Single();
    public virtual IAeroEncounter View => null;

    public virtual void OnUpdate(ulong currentTime)
    {
    }

    public virtual void OnSignal()
    {
    }

    public virtual void OnSuccess()
    {
        // todo rewards
        Shard.EncounterMan.Remove(this);
    }

    public virtual void OnFailure()
    {
        Shard.EncounterMan.Remove(this);
    }

    protected void PlayDialog(uint id)
    {
        var msg = new PlayDialogScriptMessage() { DialogId = id, Speakers = [0] };

        if (!WireIds.TryGetGssWireIds(typeof(PlayDialogScriptMessage), Shard.Settings.GssProtocolVersion, out var typecode, out var messageId) || messageId == 0)
        {
            Shard.Logger.Error("Could not resolve GSS wire ids for {Type} in protocol version {Version}", typeof(PlayDialogScriptMessage).FullName, Shard.Settings.GssProtocolVersion);
            return;
        }

        msg.SerializeToMemory(out var messageData);

        foreach (var p in Participants)
        {
            p.NetChannels[ChannelType.ReliableGss].SendGssMessage(p.CharacterEntity.EntityId, messageId, typecode, messageData.Span);
        }
    }

    protected void RewardWithResource(uint resourceId, uint quantity)
    {
        foreach (var p in Participants)
        {
            RewardWithResource(p, resourceId, quantity);
        }
    }

    protected RewardInfoData RewardWithResource(INetworkPlayer player, uint resourceId, uint quantity)
    {
        var boosted = player.CharacterEntity?.BoostReward(resourceId, quantity) ?? quantity;
        player.Inventory.AddResource(resourceId, boosted);
        return new RewardInfoData
        {
            SdbId = resourceId,
            Quantity = (ushort)Math.Min(boosted, ushort.MaxValue),
            Boosted = (ushort)Math.Min(boosted > quantity ? boosted - quantity : 0, ushort.MaxValue),
        };
    }

    protected void DismountAndRemoveVehicle(VehicleEntity vehicle)
    {
        var character = SoloParticipant.CharacterEntity;

        vehicle.RemoveOccupant(character);
        character.ClearAttachedTo();

        var msg = new ExitingAttachment() { ExitPosition = new Vector3(-0.5f, -0.5f, -0.47f) };
        SoloParticipant.NetChannels[ChannelType.ReliableGss].SendMessage(msg, character.EntityId);

        RemoveVehicle(vehicle);
    }

    protected void RemoveVehicleOfLeftParticipant(VehicleEntity vehicle)
    {
        if (SoloParticipant.CharacterEntity is { } character && character.AttachedToEntity == vehicle)
        {
            vehicle.RemoveOccupant(character);
            character.ClearAttachedTo();
        }

        RemoveVehicle(vehicle);
    }

    protected void RemoveVehicle(VehicleEntity vehicle)
    {
        // Give the cleared attachment time to reach the client before the vehicle it was attached to scopes out.
        Shard.Post(() => Shard.EntityMan.Remove(vehicle), _vehicleRemovalDelayMs);
    }
}
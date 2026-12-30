using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Aero.Gen;
using AeroMessages.Common;
using AeroMessages.GSS.Character.Command;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Generic;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Extensions;
using GameServer.Protocol;
using GameServer.StaticDB.Records.aptfs;
using GameServer.Systems.Content;
using GameServer.Systems.Encounters.Encounters;
using Shared.Content.Zones.Encounters;

namespace GameServer.Systems.Encounters;

public class EncounterManager
{
    public Factory Factory;

    private const ulong _updateFlushIntervalMs = 40;
    private const ulong _lifetimeCheckIntervalMs = 1000;

    private readonly Dictionary<BaseEntity, IProximityHandler> _entitiesToCheckProximity = [];
    private readonly Dictionary<ulong, IEncounter> _uiQueries = [];
    private readonly HashSet<IEncounter> _encountersToUpdate = [];
    private readonly ConcurrentDictionary<ulong, Lifetime> _lifetimeByEncounter = new();

    private readonly Shard _shard;
    private ulong _lastUpdateFlush;
    private ulong _lastLifetimeCheck;
    private bool _hasSpawnedZoneEncounters;

    public EncounterManager(Shard shard)
    {
        _shard = shard;
        Factory = new Factory(shard);
    }

    public void SendUiQuery(NewUiQuery uiQuery, INetworkPlayer target, IEncounter encounter)
    {
        _uiQueries.Add(uiQuery.QueryGuid, encounter);

        target.NetChannels[ChannelType.ReliableGss].SendMessage(uiQuery, target.CharacterEntity.EntityId);
    }

    public void CancelUiQuery(ulong queryGuid, INetworkPlayer target)
    {
        if (!ForgetUiQuery(queryGuid) || target.CharacterEntity == null)
        {
            return;
        }

        target.NetChannels[ChannelType.ReliableGss].SendMessage(new UiQueryCancelled() { QueryGuid = queryGuid }, target.CharacterEntity.EntityId);
    }

    public bool ForgetUiQuery(ulong queryGuid)
    {
        return _uiQueries.Remove(queryGuid);
    }

    public void OnPlayerLeft(INetworkPlayer player)
    {
        var encounters = _shard.Encounters.Values.Where(e => e.Participants.Contains(player)).ToList();
        foreach (var encounter in encounters)
        {
            if (encounter is IParticipantLeftHandler handler)
            {
                handler.OnParticipantLeft(player);
            }
        }
    }

    public void HandleUiQueryResponse(UiQueryResponse uiQueryResponse, INetworkPlayer player)
    {
        if (_uiQueries.TryGetValue(uiQueryResponse.QueryGuid, out var encounter)
            && encounter is IDonationHandler donationHandler)
        {
            donationHandler.OnDonation(uiQueryResponse, player);

            _uiQueries.Remove(uiQueryResponse.QueryGuid);
        }
    }

    public Thumper CreateThumper(
        uint nodeType,
        Vector3 position,
        CharacterEntity owner,
        ResourceNodeBeaconCalldownCommandDef commandDef)
    {
        var thumperEntity = _shard.EntityMan.SpawnThumper(nodeType, position, owner, commandDef);

        // add squadmates later
        var thumper = new Thumper(
          _shard,
          _shard.GetNextGuid(),
          [owner.Player],
          thumperEntity);

        thumperEntity.Encounter = new EncounterComponent() { EncounterId = thumper.EntityId, Instance = thumper };

        Add(thumper.EntityId, thumper);

        return thumper;
    }

    public void SpawnZoneEncounters(uint zoneId)
    {
        var content = _shard.Content;
        if (content.Encounters.OfType<ZoneCrashDown>().FirstOrDefault() is { } crashDown)
        {
            var guid = _shard.GetNextGuid((byte)Controller.Encounter);
            var mission = new CrashDown(_shard, guid, crashDown);
            Add(guid, mission);
            StartUpdatingEncounter(mission);
        }

        foreach (var repulsor in content.Encounters.OfType<ZoneMeldingRepulsor>())
        {
            var guid = _shard.GetNextGuid((byte)Controller.Encounter);
            Add(guid, new MeldingRepulsor(_shard, guid, [], repulsor.ToRecord(zoneId)));
        }

        foreach (var race in content.Encounters.OfType<ZoneLgvRace>())
        {
            var def = race.ToRecord(zoneId);
            var terminal = _shard.EntityMan.SpawnDeployable(820, def.Terminal.Position, def.Terminal.Orientation);
            terminal.Encounter = new EncounterComponent() { SpawnDef = def, Events = EncounterComponent.Event.Interaction };
        }

        foreach (var challenge in content.Encounters.OfType<ZoneKisutonLgvChallenge>())
        {
            var def = challenge.ToRecord(zoneId);
            var terminal = _shard.EntityMan.SpawnDeployable(KisutonLgvChallenge.TerminalTypeId, def.Terminal.Position, def.Terminal.Orientation);
            terminal.Encounter = new EncounterComponent() { SpawnDef = def, Events = EncounterComponent.Event.Interaction };

            var leaderboardTypeId = KisutonLgvChallenge.LeaderboardTypeId(zoneId);
            if (leaderboardTypeId == 0)
            {
                continue;
            }

            var leaderboard = _shard.EntityMan.SpawnDeployable(leaderboardTypeId, def.LeaderboardTerminal.Position, def.LeaderboardTerminal.Orientation);
            leaderboard.Interaction.LeaderboardId = def.LeaderboardId;
        }
    }

    public void SetRemainingLifetime(ICanTimeout encounter, uint timeMs)
    {
        var tracker = _lifetimeByEncounter.TryGetValue(encounter.EntityId, out var value) ? value : new Lifetime();

        tracker.ExpireAt = _shard.CurrentTimeLong + timeMs;
        _lifetimeByEncounter[encounter.EntityId] = tracker;
    }

    public void ClearRemainingLifetime(ICanTimeout encounter)
    {
        _lifetimeByEncounter.TryRemove(encounter.EntityId, out _);
    }

    public void StartUpdatingEncounter(IEncounter encounter)
    {
        _encountersToUpdate.Add(encounter);
    }

    public void StopUpdatingEncounter(IEncounter encounter)
    {
        _encountersToUpdate.Remove(encounter);
    }

    public void AddCheckingOfProximity(BaseEntity entity, IProximityHandler encounter)
    {
        _entitiesToCheckProximity.Add(entity, encounter);
    }

    public void RemoveCheckingOfProximity(BaseEntity entity)
    {
        _entitiesToCheckProximity.Remove(entity);
    }

    public void Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        if (!_hasSpawnedZoneEncounters && currentTime != 0)
        {
            _hasSpawnedZoneEncounters = true;

            if (_shard.Settings.LoadZoneEntities)
            {
                SpawnZoneEncounters(_shard.ZoneId);
            }
        }

        if (currentTime > _lastUpdateFlush + _updateFlushIntervalMs)
        {
            _lastUpdateFlush = currentTime;

            foreach (var encounter in _encountersToUpdate)
            {
                // todo add update queue
                encounter.OnUpdate(currentTime);

                // FlushChanges(encounter);
            }

            foreach (var (entity, encounter) in _entitiesToCheckProximity)
            {
                foreach (var p in encounter.Participants)
                {
                    if (!_shard.EntityMan.HasScopedInEntity(entity.EntityId, p))
                    {
                        continue;
                    }

                    if (Vector3.Distance(entity.Position, p.CharacterEntity.Position) < entity.Encounter.ProximityDistance)
                    {
                        encounter.OnProximity(entity, p);
                    }
                }
            }
        }

        if (currentTime > _lastLifetimeCheck + _lifetimeCheckIntervalMs)
        {
            _lastLifetimeCheck = currentTime;

            foreach ((ulong entityId, Lifetime tracker) in _lifetimeByEncounter)
            {
                if (currentTime > tracker.ExpireAt)
                {
                    if (_shard.Encounters.TryGetValue(entityId, out var e) && e is ICanTimeout encounter)
                    {
                        encounter.OnTimeOut();

                        _lifetimeByEncounter.Remove(encounter.EntityId, out _);
                    }
                }
            }
        }
    }

    public void Add(ulong guid, IEncounter encounter)
    {
        _shard.Encounters.Add(guid, encounter);
        ScopeIn(encounter);
    }

    public void Remove(IEncounter encounter)
    {
        ScopeOut(encounter);
        Remove(encounter.EntityId);
    }

    public void Remove(ulong guid)
    {
        _shard.Encounters.TryGetValue(guid, out IEncounter encounter);
        if (encounter != null)
        {
            _shard.Encounters.Remove(guid);
        }
    }

    public void FlushChanges(IEncounter encounter)
    {
        if (encounter.View == null || encounter.View.GetPackedChangesSize() == 0)
        {
            return;
        }

        var size = encounter.View.GetPackedChangesSize();
        var serializedData = new Memory<byte>(new byte[size]);
        encounter.View.PackChanges(serializedData.Span);

        var msg = new EncounterUIUpdate(size)
                  {
                      EncounterId = encounter.AeroEntityId,
                      ShadowFieldValues = serializedData.ToArray(),
                      SinCardChanges = [],
                  };

        SendToParticipants(encounter, msg);
    }

    private void ScopeIn(IEncounter encounter)
    {
        if (encounter.View == null || encounter.View.GetPackedChangesSize() == 0)
        {
            return;
        }

        var size = encounter.View.GetPackedChangesSize();
        var serializedData = new Memory<byte>(new byte[size]);
        encounter.View.PackChanges(serializedData.Span);

        var msg = new EncounterUIScopeIn(size)
                  {
                      EncounterId = encounter.AeroEntityId,
                      Header = encounter.View.GetHeader(),
                      SinCard = [],
                      SchemaVersion = 2,
                      ShadowFieldValues = serializedData.ToArray()
                  };

        SendToParticipants(encounter, msg);
    }

    private void ScopeOut(IEncounter encounter)
    {
        if (encounter.View == null)
        {
            return;
        }

        var msg = new EncounterUIScopeOut() { EncounterId = encounter.AeroEntityId };
        SendToParticipants(encounter, msg);
    }

    /// <summary>
    ///     Send an Aero message to every participant of an encounter on the ReliableGss channel. The message
    ///     is serialized once regardless of how many participants there are.
    /// </summary>
    /// <param name="encounter">The encounter whose participants receive the message</param>
    /// <param name="message">The Aero message to send</param>
    private void SendToParticipants(IEncounter encounter, IAero message)
    {
        if (!WireIds.TryGetGssWireIds(message.GetType(), _shard.Settings.GssProtocolVersion, out var typecode, out var messageId) || messageId == 0)
        {
            _shard.Logger.Error("Could not resolve GSS wire ids for {Type} in protocol version {Version}", message.GetType().FullName, _shard.Settings.GssProtocolVersion);
            return;
        }

        message.SerializeToMemory(out var messageData);

        foreach (var player in encounter.Participants)
        {
            player.NetChannels[ChannelType.ReliableGss].SendGssMessage(player.CharacterEntity.EntityId, messageId, typecode, messageData.Span);
        }
    }

    private class Lifetime
    {
        public ulong ExpireAt;
    }
}
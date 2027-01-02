using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AeroMessages.Common;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities.Character;
using GameServer.Protocol;

namespace GameServer.Systems.Squads;

/// <summary>
///     The markers for squadmates on the map and compass: each player is told about every mate in the same zone, however far
///     away, and gets their health, energy, position and heading once a second.
/// </summary>
public sealed class SquadTracker
{
    private const ulong PulseMs = 1000;
    private const byte StopTracking = 0;
    private const byte TrackCharacter = 1;

    // The fields a character's marker uses
    private const byte PulseFlags = 63;

    private readonly IShard _shard;

    // For each viewer, the mates tracked now
    private readonly Dictionary<CharacterEntity, Dictionary<ulong, EntityId>> _tracked = [];
    private ulong _lastPulse;

    public SquadTracker(IShard shard)
    {
        _shard = shard;
    }

    public void Tick(ulong currentTime)
    {
        if (currentTime < _lastPulse + PulseMs)
        {
            return;
        }

        _lastPulse = currentTime;
        var here = new Dictionary<ulong, CharacterEntity>();
        foreach (var client in _shard.Clients.Values)
        {
            if (client.CharacterEntity is { } character && _shard.Entities.ContainsKey(character.EntityId))
            {
                here[client.EntityId] = character;
            }
        }

        // A viewer who left the zone starts over when it is back
        foreach (var gone in _tracked.Keys.Where(viewer => !here.ContainsValue(viewer)).ToList())
        {
            _tracked.Remove(gone);
        }

        foreach (var (id, viewer) in here)
        {
            var mates = SquadService.MembersOf(id)
                .Where(mate => mate != id && here.ContainsKey(mate))
                .ToDictionary(mate => mate, mate => here[mate]);

            if (!_tracked.TryGetValue(viewer, out var tracked))
            {
                if (mates.Count == 0)
                {
                    continue;
                }

                _tracked[viewer] = tracked = [];
            }

            foreach (var gone in tracked.Keys.Where(mate => !mates.ContainsKey(mate)).ToList())
            {
                Send(viewer, new TrackerEvent { Entity = tracked[gone], TrackingType = StopTracking, Text = string.Empty });
                tracked.Remove(gone);
            }

            foreach (var (mateId, mate) in mates)
            {
                if (!tracked.ContainsKey(mateId))
                {
                    // 11 and 1 are what the live servers sent, their meaning isn't known
                    Send(viewer, new TrackerEvent
                    {
                        Entity = mate.AeroEntityId,
                        TrackingType = TrackCharacter,
                        Unk2 = 11,
                        Unk3 = 1,
                        Text = mate.StaticInfo.DisplayName,
                        PulseFlags = PulseFlags,
                    });
                    Send(viewer, new TrackerPulse { Entity = mate.AeroEntityId });
                    tracked[mateId] = mate.AeroEntityId;
                }

                Send(viewer, new TrackerPulse
                {
                    Entity = mate.AeroEntityId,
                    Health = mate.CurrentHealth,
                    MaxHealth = mate.MaxHealth.Value,
                    Unk5_Current = mate.JetEnergy.Energy,
                    Unk5_Max = mate.EnergyParams.Max,
                    Position = mate.Position,
                    Heading = YawDegrees(mate.Orientation),
                    Unk8 = 6,
                });
            }
        }
    }

    private static float YawDegrees(Quaternion q) =>
        (float)(Math.Atan2(2.0 * ((q.W * q.Z) + (q.X * q.Y)), 1.0 - (2.0 * ((q.Y * q.Y) + (q.Z * q.Z)))) * 180.0 / Math.PI);

    private static void Send<T>(CharacterEntity viewer, T message)
        where T : class, Aero.Gen.IAero
    {
        viewer.Player?.NetChannels[ChannelType.ReliableGss].SendMessage(message, viewer.EntityId);
    }
}

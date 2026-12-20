using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AeroMessages.GSS;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities.Character;
using GameServer.Entities.Vehicle;
using GameServer.Protocol;

namespace GameServer.Systems.Encounters;

/// <summary>
///     A vehicle an encounter moves itself, e.g. a dropship that flies a squad in along a path. Its riders move along
///     with it, and they get off through <see cref="Unload" /> before it goes.
/// </summary>
public sealed class EncounterDropship
{
    // How often the vehicle's position is sent while it flies
    private const ulong TickMs = 100;

    // The detach has to reach the client before the vehicle scopes out, like BaseEncounter.RemoveVehicle
    private const ulong RemovalDelayMs = 100;

    private readonly IShard _shard;
    private readonly List<CharacterEntity> _riders = [];
    private List<Vector3> _path = [];
    private ulong _start;
    private ulong _duration;
    private ulong _lastTick;

    private EncounterDropship(IShard shard, VehicleEntity vehicle)
    {
        _shard = shard;
        Vehicle = vehicle;
    }

    public VehicleEntity Vehicle { get; }

    /// <summary>On its way out, it's removed at the end of the path.</summary>
    public bool Leaving { get; private set; }

    // The 1962 replay leaves the driver seat empty, a driver would steer the ship and set it coasting on getting out
    public int FreeSeats => Vehicle.GetNumberOfFreeSeats(passengerOnly: true);

    /// <summary>
    ///     Spawns at exactly the given position. With the landing pose the hull is open and players can walk in. Null when
    ///     the vehicle couldn't be spawned, which is logged.
    /// </summary>
    public static EncounterDropship Spawn(IShard shard, ushort type, Vector3 position, Quaternion orientation, short state, bool landingPose)
    {
        try
        {
            var dropship = new EncounterDropship(shard, shard.EntityMan.SpawnVehicle(type, position, orientation, null));

            // SpawnVehicle adds the spawn height of a calldown, 2.75 m for Oilspill's ship
            dropship.Park(position, orientation, state);
            if (landingPose)
            {
                dropship.Vehicle.ApplyLandingPose();
            }

            return dropship;
        }
        catch (Exception ex)
        {
            shard.Logger.Warning(ex, "Could not spawn vehicle {Type} for an encounter", type);
            return null;
        }
    }

    public static void Teleport(IShard shard, INetworkPlayer player, Vector3 destination)
    {
        var character = player.CharacterEntity;
        character.SetPosition(destination);
        var effectiveTime = character.BeginTeleport(destination, false);
        player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new ForcedMovement
            {
                Data = new ForcedMovementData
                {
                    Type = 1,
                    CommandId = 0,
                    HaveRelativeTo = 0,
                    Params1 = new ForcedMovementType1Params { Position = destination, Direction = character.AimDirection, Velocity = Vector3.Zero, Time = effectiveTime },
                },
                ShortTime = shard.CurrentShortTime,
            },
            character.EntityId);
    }

    public bool Carries(CharacterEntity character) => _riders.Contains(character);

    // The replays send the nose as the pose direction, +Y turned by the inverse rotation
    public void Face(Quaternion orientation, short state)
    {
        Vehicle.MovementState = state;
        Vehicle.SetOrientation(orientation);
        Vehicle.SetAimDirection(Vector3.Transform(Vector3.UnitY, Quaternion.Conjugate(orientation)));
    }

    public void Board(INetworkPlayer player)
    {
        Teleport(_shard, player, Vehicle.Position);
        Vehicle.AddOccupant(player.CharacterEntity, passengerOnly: true);
        _riders.Add(player.CharacterEntity);
    }

    /// <summary>A rider who left the shard has another character by now.</summary>
    public void DropRidersWhoLeft() => _riders.RemoveAll(rider => rider.Player?.CharacterEntity != rider);

    /// <summary>Flies along the path, evenly in time between its points. Leaving removes the vehicle at the end.</summary>
    public void Fly(IEnumerable<Vector3> path, ulong now, ulong durationMs, bool leaving)
    {
        _path = [.. path];
        _start = now;
        _duration = durationMs;
        Leaving = leaving;
    }

    public void Park(Vector3 position, Quaternion orientation, short state)
    {
        _path = [];
        Vehicle.SetPosition(position);
        Face(orientation, state);
        _shard.Physics.UpdateEntity(Vehicle);
    }

    /// <summary>Moves the vehicle along its path. True once it left and is gone.</summary>
    public bool Tick(ulong now, short flyingState)
    {
        if (_path.Count < 2 || now - _lastTick < TickMs)
        {
            return false;
        }

        _lastTick = now;
        var t = Math.Clamp((now - _start) / (float)_duration, 0f, 1f);
        var segments = _path.Count - 1;
        var index = Math.Min(segments - 1, (int)(t * segments));
        var from = _path[index];
        var to = _path[index + 1];
        var at = Vector3.Lerp(from, to, (t * segments) - index);
        var heading = new Vector2(to.X - from.X, to.Y - from.Y);
        if (heading.LengthSquared() > 1f)
        {
            // The hull's forward axis is +Y, the game sends the inverse rotation
            var yaw = MathF.Atan2(heading.Y, heading.X) - (MathF.PI / 2f);
            Face(Quaternion.Conjugate(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw)), flyingState);
        }

        Vehicle.SetPosition(at);
        _shard.Physics.UpdateEntity(Vehicle);
        foreach (var rider in _riders)
        {
            rider.Position = at;
        }

        if (t < 1f || !Leaving)
        {
            return false;
        }

        Unload([], null);
        Remove();
        return true;
    }

    /// <summary>
    ///     Lets the riders and whoever of the given characters sits in it off, put down at a spot when one is given.
    /// </summary>
    public void Unload(IEnumerable<CharacterEntity> seated, Vector3? at)
    {
        foreach (var rider in _riders.Union(seated.Where(Vehicle.IsEntitySeated)).ToList())
        {
            Vehicle.RemoveOccupant(rider);
            rider.ClearAttachedTo();
            if (rider.Player is { CanReceiveGSS: true } player)
            {
                player.NetChannels[ChannelType.ReliableGss].SendMessage(new ExitingAttachment { ExitPosition = new Vector3(-0.5f, -0.5f, -0.47f) }, rider.EntityId);
                if (at is { } spot)
                {
                    Teleport(_shard, player, spot);
                }
            }
        }

        _riders.Clear();
    }

    /// <summary>Removes the vehicle once what Unload sent got out.</summary>
    public void Remove()
    {
        _path = [];
        var vehicle = Vehicle;
        void RemoveVehicle()
        {
            if (_shard.Entities.ContainsKey(vehicle.EntityId))
            {
                _shard.EntityMan.Remove(vehicle);
            }
        }

        _shard.Post(RemoveVehicle, RemovalDelayMs);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Aero.Gen;
using Aero.Protocol;
using AeroMessages.GSS.Generic;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Vehicle;
using GameServer.Extensions;
using GameServer.Protocol;
using Serilog;
using Shared.Content.Travel;
using Shared.Content.Zones;

namespace GameServer.Systems.Travel;

/// <summary>
///     The Accord taxi dropships: the Red Line goes round the zone's taxi stops in the order the zone lists them, the Blue
///     Line the other way. Each lands at every stop, waits, takes off and flies to the next. Players board and leave with the
///     usual vehicle interaction and hear the pilot's radio lines. Nobody drives the ships, <see cref="TaxiFlight"/> works
///     out where they are and this class sets their pose.
/// </summary>
public sealed class DropshipTaxis
{
    private const ushort _redLineVehicleId = 125;
    private const ushort _blueLineVehicleId = 126;

    // A pose has no velocity, so the client gets many small steps, each stamped to be reached when the next one comes
    private const ulong _stepMs = 100;

    // A step after a stalled server doesn't fling a ship across the map
    private const ulong _longestStepMs = 1000;

    private readonly Shard _shard;
    private readonly ILogger _logger;
    private readonly List<Ship> _ships = [];
    private DropshipTaxiSettings _launched;
    private ulong _lastStep;

    public DropshipTaxis(Shard shard)
    {
        _shard = shard;
        _logger = shard.Logger.ForContext<DropshipTaxis>();
    }

    /// <summary>The ships that are out, for the admin command.</summary>
    public IEnumerable<(VehicleEntity Vehicle, TaxiFlight Flight)> Ships => _ships.Select(ship => (ship.Vehicle, ship.Flight));

    public void Tick(ulong currentTime)
    {
        // Starts with the first real tick, like the zone entities
        if (currentTime == 0 || currentTime < _lastStep + _stepMs || !_shard.Settings.LoadZoneEntities)
        {
            return;
        }

        var delta = Math.Min(currentTime - _lastStep, _longestStepMs);
        _lastStep = currentTime;

        // Changed settings put the ships out anew
        var settings = _shard.Content.Settings.DropshipTaxis;
        if (settings != _launched)
        {
            Retire();
            _launched = settings;
            if (settings.Enabled)
            {
                Launch(settings);
            }
        }

        // The ships rest while the zone is empty
        if (_ships.Count == 0 || !_shard.Clients.Values.Any(client => client.CanReceiveGSS && client.CharacterEntity != null))
        {
            return;
        }

        foreach (var ship in _ships)
        {
            Move(ship, delta);
        }
    }

    // The game's heading is (sin, cos) of the turn about the up axis
    private static Quaternion OrientationOf(Vector2 heading) => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(heading.X, heading.Y));

    private static List<CharacterEntity> RidersOf(VehicleEntity vehicle) => [.. vehicle.Occupants.Values.Select(seat => seat.Occupant).OfType<CharacterEntity>()];

    private void Launch(DropshipTaxiSettings settings)
    {
        // Red starts at the first stop and Blue at the last, so they head away from each other
        Add(_redLineVehicleId, false, 0);
        Add(_blueLineVehicleId, true, settings.Stops.Count - 1);
        _logger.Information("Launched the taxi dropships of zone {ZoneId} at {Red} and {Blue}", _shard.ZoneId, settings.Stops[0].Id, settings.Stops[^1].Id);

        void Add(ushort vehicleId, bool reverse, int startStop)
        {
            var flight = new TaxiFlight(settings, reverse, startStop);
            flight.PadTaken = stop => _ships.Any(other => other.Flight != flight && other.Flight.OccupiesPad(stop));
            var vehicle = _shard.EntityMan.SpawnVehicle(vehicleId, flight.Position, OrientationOf(flight.Heading), null);
            vehicle.PoseLeadMs = (uint)_stepMs;
            _ships.Add(new Ship(vehicle, flight, settings.Stops));
        }
    }

    // Whoever is aboard is put off
    private void Retire()
    {
        foreach (var ship in _ships)
        {
            foreach (var rider in RidersOf(ship.Vehicle))
            {
                ship.Vehicle.RemoveOccupant(rider);
                rider.ClearAttachedTo();
            }

            _shard.EntityMan.Remove(ship.Vehicle);
        }

        _ships.Clear();
    }

    private void Move(Ship ship, ulong deltaMs)
    {
        var events = new List<(TaxiEvent Event, int Stop)>();
        ship.Flight.Advance(deltaMs, events);
        ship.Vehicle.SetServerMotion(ship.Flight.Position, OrientationOf(ship.Flight.Heading), ship.Flight.Velocity);
        _shard.Physics.UpdateEntity(ship.Vehicle);

        var riders = RidersOf(ship.Vehicle);
        foreach (var rider in riders)
        {
            // A rider who left the zone frees the seat, the others move along so scoping and the exit spot are right
            if (!_shard.Entities.ContainsKey(rider.EntityId))
            {
                ship.Vehicle.RemoveOccupant(rider);
                continue;
            }

            rider.SetPosition(ship.Flight.Position);
        }

        foreach (var (taxiEvent, stopIndex) in events)
        {
            var stop = ship.Stops[stopIndex];
            _logger.Debug("Taxi {VehicleId}: {Event} {Stop}", ship.Vehicle.VehicleId, taxiEvent, stop.Id);

            // The order of the stop's pilot lines
            uint? line = taxiEvent switch
            {
                TaxiEvent.RequestLanding => 0,
                TaxiEvent.Arriving => 1,
                TaxiEvent.Landing => 2,
                TaxiEvent.TookOff => 3,
                TaxiEvent.PadCleared => 4,
                _ => null,
            };
            if (stop.Dialog != 0 && line is { } offset)
            {
                PlayDialog(riders, stop.Dialog + offset);
            }
        }
    }

    private void PlayDialog(List<CharacterEntity> riders, uint id)
    {
        if (!WireIds.TryGetGssWireIds(typeof(PlayDialogScriptMessage), _shard.Settings.GssProtocolVersion, out var typecode, out var messageId) || messageId == 0)
        {
            _logger.Error("Could not resolve GSS wire ids for {Type} in protocol version {Version}", typeof(PlayDialogScriptMessage).FullName, _shard.Settings.GssProtocolVersion);
            return;
        }

        new PlayDialogScriptMessage { DialogId = id, Speakers = [0] }.SerializeToMemory(out var messageData);
        foreach (var rider in riders.Where(rider => rider.IsPlayerControlled))
        {
            rider.Player.NetChannels[ChannelType.ReliableGss].SendGssMessage(rider.EntityId, messageId, typecode, messageData.Span);
        }
    }

    private sealed record Ship(VehicleEntity Vehicle, TaxiFlight Flight, IReadOnlyList<TaxiStop> Stops);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Shared.Content.Zones;

namespace Shared.Content.Travel;

/// <summary>Where a taxi dropship is in its trip from one stop to the next.</summary>
public enum TaxiPhase
{
    /// <summary>On the pad, taking on riders.</summary>
    Waiting,

    /// <summary>Rising straight up from the pad.</summary>
    Climbing,

    /// <summary>Flying along the leg's waypoints.</summary>
    Cruising,

    /// <summary>In the air beside the pad until the other ship has left it.</summary>
    Holding,

    /// <summary>Sinking straight down onto the pad.</summary>
    Descending,
}

/// <summary>What happens during a taxi dropship's flight, the pilot has a radio line for each but the last.</summary>
public enum TaxiEvent
{
    TookOff,

    /// <summary>The ship left the pad's surroundings, the pilot names the next stop.</summary>
    PadCleared,

    RequestLanding,

    Arriving,

    /// <summary>The ship is close to the ground.</summary>
    Landing,

    Landed,
}

/// <summary>
///     The flight of one taxi dropship round the loop of stops, free of game state so it can be tested.
///     <see cref="Advance"/> moves it by a slice of time.
/// </summary>
public sealed class TaxiFlight
{
    /// <summary>
    ///     How high above the pad a landed ship is placed, in meters. Its hull reaches 4.45 m below the point the client places it
    ///     by, and the Melding Pocket Transports of the 2016 replay, a hull of the same depth, stand 4.1 to 4.4 m above their pads.
    /// </summary>
    public const float RestHeight = 4.1f;

    /// <summary>The slowest the ship sinks, just before it touches down, in meters per second, from the client's flight path.</summary>
    public const float TouchdownSpeed = 0.6f;

    /// <summary>The height above the pad at which the pilot says the ship is landing, in meters. A guess.</summary>
    public const float LandingCallHeight = 20f;

    /// <summary>How fast a ship moves aside to wait and back over the pad, in meters per second. A guess.</summary>
    public const float HoldSpeed = 10f;

    /// <summary>A ship that took off is out of the way of the next one when it is this far from the pad along the ground, in meters. A guess.</summary>
    public const float PadClearDistance = 30f;

    /// <summary>
    ///     How far aside the second line flies the legs, so the two ships don't meet head on, and how far beside the pad a ship
    ///     waits. A guess, a ship is about 20 m wide.
    /// </summary>
    public static readonly Vector3 LineSpacing = new(25f, 0f, 0f);

    private readonly DropshipTaxiSettings _settings;
    private readonly bool _reverse;
    private readonly List<Vector3> _pads;
    private TaxiLeg _leg;
    private int _waypoint;
    private ulong _waitedMs;
    private bool _landingSaid;

    /// <param name="settings">The stops, the legs and the speeds.</param>
    /// <param name="reverse">Whether the ship goes round the other way.</param>
    /// <param name="startStop">Index of the stop the ship starts at.</param>
    public TaxiFlight(DropshipTaxiSettings settings, bool reverse, int startStop)
    {
        _settings = settings;
        _reverse = reverse;
        _pads = settings.Stops.Select(stop => stop.Position + new Vector3(0f, 0f, RestHeight)).ToList();
        CurrentStop = startStop;
        TargetStop = Next(startStop);
        Position = _pads[startStop];
        _leg = LegToTarget();
        Heading = Direction(Position, WaypointPosition(0)) ?? Vector2.UnitY;
    }

    /// <summary>Whether another ship is on a stop's pad or on its way down to it or up from it.</summary>
    public Func<int, bool> PadTaken { get; set; } = _ => false;

    public Vector3 Position { get; private set; }

    /// <summary>In meters per second.</summary>
    public Vector3 Velocity { get; private set; }

    /// <summary>Which way the ship faces along the ground, a unit vector.</summary>
    public Vector2 Heading { get; private set; }

    public TaxiPhase Phase { get; private set; } = TaxiPhase.Waiting;

    /// <summary>The stop the ship is at or left last, an index into the zone's stops.</summary>
    public int CurrentStop { get; private set; }

    /// <summary>The stop the ship flies to next.</summary>
    public int TargetStop { get; private set; }

    /// <summary>Whether another ship can't land on the stop's pad yet because of this one.</summary>
    public bool OccupiesPad(int stop) => Phase switch
    {
        TaxiPhase.Waiting or TaxiPhase.Climbing => stop == CurrentStop,
        TaxiPhase.Cruising => stop == CurrentStop && Vector2.Distance(Flat(Position), Flat(_pads[stop])) < PadClearDistance,
        TaxiPhase.Descending => stop == TargetStop,
        _ => false,
    };

    /// <summary>Moves the ship by the given time and adds what happened, each event with the stop it is about.</summary>
    public void Advance(ulong deltaMs, List<(TaxiEvent Event, int Stop)> events)
    {
        var seconds = deltaMs / 1000f;
        var pad = _pads[TargetStop];
        switch (Phase)
        {
            case TaxiPhase.Waiting:
                _waitedMs += deltaMs;
                if (_waitedMs >= _settings.WaitSeconds * 1000UL)
                {
                    Phase = TaxiPhase.Climbing;
                    Heading = Direction(Position, WaypointPosition(0)) ?? Heading;
                    events.Add((TaxiEvent.TookOff, TargetStop));
                }

                break;

            case TaxiPhase.Climbing:
                if (MoveTo(Position with { Z = _leg.ClimbTo }, _settings.LiftoffSpeed, seconds))
                {
                    _waypoint = 0;
                    Phase = TaxiPhase.Cruising;
                }

                break;

            case TaxiPhase.Cruising:
                var target = _waypoint < _leg.Waypoints.Count ? WaypointPosition(_waypoint) : Approach();
                Heading = Direction(Position, target) ?? Heading;
                if (!MoveTo(target, _settings.CruiseSpeed, seconds))
                {
                    break;
                }

                if (_waypoint < _leg.Waypoints.Count)
                {
                    if (_leg.Waypoints[_waypoint].Signal is { } signal)
                    {
                        events.Add((Event(signal), TargetStop));
                    }

                    _waypoint++;
                }
                else
                {
                    Phase = PadTaken(TargetStop) ? TaxiPhase.Holding : TaxiPhase.Descending;
                }

                break;

            case TaxiPhase.Holding:
                if (!PadTaken(TargetStop) && MoveTo(Approach(), HoldSpeed, seconds))
                {
                    Phase = TaxiPhase.Descending;
                }

                break;

            case TaxiPhase.Descending:
                // Fast while high, slowing to the touchdown speed near the ground
                var height = Position.Z - pad.Z;
                var landed = MoveTo(pad, Math.Clamp(height * 0.4f, TouchdownSpeed, _settings.LandingSpeed), seconds);
                if (!_landingSaid && Position.Z - pad.Z <= LandingCallHeight)
                {
                    _landingSaid = true;
                    events.Add((TaxiEvent.Landing, TargetStop));
                }

                if (landed)
                {
                    Phase = TaxiPhase.Waiting;
                    Velocity = Vector3.Zero;
                    CurrentStop = TargetStop;
                    TargetStop = Next(CurrentStop);
                    _leg = LegToTarget();
                    _waitedMs = 0;
                    _landingSaid = false;
                    events.Add((TaxiEvent.Landed, CurrentStop));
                }

                break;
        }
    }

    private static TaxiEvent Event(TaxiSignal signal) => signal switch
    {
        TaxiSignal.PadCleared => TaxiEvent.PadCleared,
        TaxiSignal.RequestLanding => TaxiEvent.RequestLanding,
        _ => TaxiEvent.Arriving,
    };

    private static Vector2 Flat(Vector3 position) => new(position.X, position.Y);

    private static Vector2? Direction(Vector3 from, Vector3 to)
    {
        var way = Flat(to) - Flat(from);
        return way.LengthSquared() < 0.0001f ? null : Vector2.Normalize(way);
    }

    private int Next(int stop) => (stop + (_reverse ? _pads.Count - 1 : 1)) % _pads.Count;

    private TaxiLeg LegToTarget() => _settings.Legs.First(leg => leg.From == _settings.Stops[CurrentStop].Id && leg.To == _settings.Stops[TargetStop].Id);

    private Vector3 WaypointPosition(int index) => _leg.Waypoints[index].Position + (_reverse ? LineSpacing : Vector3.Zero);

    // Above the pad, or beside it while the other ship needs the air above it
    private Vector3 Approach() => _pads[TargetStop] with { Z = _leg.HoverAt } + (PadTaken(TargetStop) ? LineSpacing : Vector3.Zero);

    // Whether the ship reached the target
    private bool MoveTo(Vector3 target, float speed, float seconds)
    {
        var way = target - Position;
        var left = way.Length();
        if (left <= speed * seconds || left < 0.01f)
        {
            Position = target;
            Velocity = Vector3.Zero;
            return true;
        }

        Velocity = way / left * speed;
        Position += Velocity * seconds;
        return false;
    }
}

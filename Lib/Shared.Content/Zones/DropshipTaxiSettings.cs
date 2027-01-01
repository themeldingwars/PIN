using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Serialization;
using Shared.Content.Travel;

namespace Shared.Content.Zones;

/// <summary>The calls the client's flight paths have at their waypoints.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TaxiSignal>))]
public enum TaxiSignal
{
    [JsonStringEnumMemberName("pad-cleared")]
    PadCleared,

    [JsonStringEnumMemberName("request-landing")]
    RequestLanding,

    [JsonStringEnumMemberName("arriving")]
    Arriving,
}

/// <summary>
///     The Accord taxi dropships, the Red and the Blue Line (vehicles 125 and 126): two ships that fly a loop between the
///     stops, land and wait at each, and carry anyone who gets on. Red flies the stops in the order listed, Blue the other
///     way round. The speeds are those of the client's own dropship flight path, the wait is a guess.
/// </summary>
public sealed record DropshipTaxiSettings
{
    /// <summary>Whether the zone has taxi dropships.</summary>
    public bool Enabled { get; init; }

    /// <summary>The stops of the loop in clockwise order, two or more.</summary>
    public IReadOnlyList<TaxiStop> Stops { get; init; } = [];

    /// <summary>The flight between each two neighbouring stops, in both directions.</summary>
    public IReadOnlyList<TaxiLeg> Legs { get; init; } = [];

    /// <summary>How long a ship waits on the ground at each stop. A guess.</summary>
    public uint WaitSeconds { get; init; } = 30;

    /// <summary>The speed in flight, in meters per second.</summary>
    public float CruiseSpeed { get; init; } = 40f;

    /// <summary>The climbing speed after takeoff, in meters per second.</summary>
    public float LiftoffSpeed { get; init; } = 10f;

    /// <summary>The fastest a ship sinks when it lands, in meters per second. It slows to <see cref="TaxiFlight.TouchdownSpeed"/> near the ground.</summary>
    public float LandingSpeed { get; init; } = 6f;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Notes { get; init; }

    // Settings read twice from the same file are equal, so a reload only relaunches the ships when something changed
    public bool Equals(DropshipTaxiSettings? other) =>
        other is not null
        && Enabled == other.Enabled
        && Stops.SequenceEqual(other.Stops)
        && Legs.SequenceEqual(other.Legs)
        && WaitSeconds == other.WaitSeconds
        && CruiseSpeed == other.CruiseSpeed
        && LiftoffSpeed == other.LiftoffSpeed
        && LandingSpeed == other.LandingSpeed;

    public override int GetHashCode() => HashCode.Combine(Enabled, Stops.Count, Legs.Count, WaitSeconds, CruiseSpeed);
}

/// <summary>
///     The flight from one stop to another: straight up to <see cref="ClimbTo"/> above the pad it leaves, through the
///     waypoints, to <see cref="HoverAt"/> above the pad it lands on, and straight down.
/// </summary>
public sealed record TaxiLeg
{
    /// <summary>The id of the stop the ship leaves.</summary>
    public string From { get; init; } = string.Empty;

    /// <summary>The id of the stop the ship lands at.</summary>
    public string To { get; init; } = string.Empty;

    /// <summary>The height (world z) the ship rises to straight above the pad it leaves.</summary>
    public float ClimbTo { get; init; }

    /// <summary>The height (world z) the ship has above the pad it lands on before it sinks.</summary>
    public float HoverAt { get; init; }

    public IReadOnlyList<TaxiWaypoint> Waypoints { get; init; } = [];

    public bool Equals(TaxiLeg? other) =>
        other is not null
        && From == other.From
        && To == other.To
        && ClimbTo == other.ClimbTo
        && HoverAt == other.HoverAt
        && Waypoints.SequenceEqual(other.Waypoints);

    public override int GetHashCode() => HashCode.Combine(From, To, ClimbTo, HoverAt, Waypoints.Count);
}

/// <summary>A point on a taxi leg, with the call the pilot makes there, if any.</summary>
public sealed record TaxiWaypoint
{
    public Vector3 Position { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaxiSignal? Signal { get; init; }
}

/// <summary>One landing spot of the taxi dropships.</summary>
public sealed record TaxiStop
{
    /// <summary>A name for the stop, the legs and the log refer to it.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Where the ships set down, on the ground.</summary>
    public Vector3 Position { get; init; }

    /// <summary>
    ///     The first of the stop's seven pilot lines (dialog ids: coming in, arriving, landing, next stop, is next, bypassing,
    ///     can't land), 0 for none.
    /// </summary>
    public uint Dialog { get; init; }
}

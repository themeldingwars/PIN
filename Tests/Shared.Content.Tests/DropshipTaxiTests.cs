using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Shared.Content.Travel;
using Shared.Content.Zones;

namespace Shared.Content.Tests;

[TestClass]
public sealed class DropshipTaxiTests
{
    private static readonly Vector3 Rest = new(0f, 0f, TaxiFlight.RestHeight);

    [TestMethod]
    public void AShip_WaitsClimbsFliesTheWaypointsAndLandsAtTheNextStop()
    {
        var settings = Loop();
        var flight = new TaxiFlight(settings, reverse: false, startStop: 0);
        var phases = new List<TaxiPhase> { flight.Phase };
        var passed = new List<Vector3>();

        var events = FlyToNextStop(flight, () =>
        {
            if (flight.Phase != phases[^1])
            {
                phases.Add(flight.Phase);
            }

            if (flight.Phase == TaxiPhase.Cruising && settings.Legs[0].Waypoints.Any(w => w.Position == flight.Position))
            {
                passed.Add(flight.Position);
            }
        });

        CollectionAssert.AreEqual(new[] { TaxiPhase.Waiting, TaxiPhase.Climbing, TaxiPhase.Cruising, TaxiPhase.Descending, TaxiPhase.Waiting }, phases);
        CollectionAssert.AreEqual(settings.Legs[0].Waypoints.Select(w => w.Position).ToList(), passed);
        CollectionAssert.AreEqual(
            new[] { TaxiEvent.TookOff, TaxiEvent.PadCleared, TaxiEvent.RequestLanding, TaxiEvent.Arriving, TaxiEvent.Landing, TaxiEvent.Landed },
            events.Select(e => e.Event).ToArray());
        Assert.IsTrue(events.All(e => e.Stop == 1), "every event is about the stop it flies to");
        Assert.AreEqual(settings.Stops[1].Position + Rest, flight.Position);
        Assert.AreEqual(1, flight.CurrentStop);
        Assert.AreEqual(2, flight.TargetStop);
    }

    [TestMethod]
    public void AShip_NeverMovesFasterThanItsPhaseAllows()
    {
        var settings = Loop();
        var flight = new TaxiFlight(settings, reverse: true, startStop: 2);
        var before = flight.Position;
        var phase = flight.Phase;

        _ = FlyToNextStop(flight, () =>
        {
            var top = phase switch
            {
                TaxiPhase.Climbing => settings.LiftoffSpeed,
                TaxiPhase.Cruising => settings.CruiseSpeed,
                TaxiPhase.Descending => settings.LandingSpeed,
                _ => 0f,
            };
            Assert.IsLessThanOrEqualTo((top * 0.1f) + 0.01f, Vector3.Distance(before, flight.Position), $"{phase}");
            Assert.IsLessThanOrEqualTo(settings.CruiseSpeed + 0.01f, flight.Velocity.Length());
            Assert.AreEqual(1f, flight.Heading.Length(), 0.001f);
            (before, phase) = (flight.Position, flight.Phase);
        });

        Assert.AreEqual(Vector3.Zero, flight.Velocity, "still once landed");
    }

    [TestMethod]
    public void TheReverseShip_GoesTheOtherWayRound()
    {
        Assert.AreEqual(1, new TaxiFlight(Loop(), reverse: false, startStop: 0).TargetStop);
        Assert.AreEqual(2, new TaxiFlight(Loop(), reverse: true, startStop: 0).TargetStop);
    }

    [TestMethod]
    public void AShip_WaitsBesideATakenPadInTheAirAndThenLandsOnIt()
    {
        var settings = Loop();
        var flight = new TaxiFlight(settings, reverse: false, startStop: 0);
        var held = 0;
        flight.PadTaken = _ => held < 200;

        _ = FlyToNextStop(flight, () =>
        {
            if (flight.Phase == TaxiPhase.Holding)
            {
                held++;
                Assert.AreEqual(settings.Legs[0].HoverAt, flight.Position.Z, 0.01f);
                Assert.IsFalse(flight.OccupiesPad(1), "a waiting ship doesn't keep the pad from anyone");
            }
        });

        Assert.IsGreaterThanOrEqualTo(200, held);
        Assert.AreEqual(settings.Stops[1].Position + Rest, flight.Position);
    }

    [TestMethod]
    public void TheShipsOfEveryZone_KeepFlyingAndStayApart()
    {
        foreach (var zone in ZonesWithTaxis())
        {
            var settings = zone.Settings.DropshipTaxis;
            var red = new TaxiFlight(settings, reverse: false, startStop: 0);
            var blue = new TaxiFlight(settings, reverse: true, startStop: settings.Stops.Count - 1);
            red.PadTaken = blue.OccupiesPad;
            blue.PadTaken = red.OccupiesPad;
            var redEvents = new List<(TaxiEvent Event, int Stop)>();
            var blueEvents = new List<(TaxiEvent Event, int Stop)>();
            var closest = float.MaxValue;

            // Two hours
            for (var step = 0; step < 72_000; step++)
            {
                red.Advance(100, redEvents);
                blue.Advance(100, blueEvents);
                closest = Math.Min(closest, Vector3.Distance(red.Position, blue.Position));
            }

            foreach (var events in new[] { redEvents, blueEvents })
            {
                Assert.IsGreaterThan(40, events.Count(e => e.Event == TaxiEvent.Landed));
                Assert.AreEqual(settings.Stops.Count, events.Where(e => e.Event == TaxiEvent.Landed).Select(e => e.Stop).Distinct().Count());
            }

            Assert.IsGreaterThan(20f, closest, $"the ships of zone {zone.ZoneId} come within {closest} m of each other");
        }
    }

    [TestMethod]
    public void TheStopsOfEveryZone_AreClearOfPlacedObjects()
    {
        // A ship is about 20 m wide
        foreach (var zone in ZonesWithTaxis())
        {
            foreach (var stop in zone.Settings.DropshipTaxis.Stops)
            {
                var near = zone.Deployables.Where(d => Vector2.Distance(new(d.Position.X, d.Position.Y), new(stop.Position.X, stop.Position.Y)) < 20f).Select(d => d.Id);

                Assert.IsEmpty(near, $"{stop.Id} in zone {zone.ZoneId} has {string.Join(", ", near)} on it");
            }
        }
    }

    [TestMethod]
    public void Validate_AcceptsALoopAndAZoneWithoutTaxis()
    {
        Assert.IsEmpty(Problems(Loop()));
        Assert.IsEmpty(Problems(new DropshipTaxiSettings()));
    }

    [TestMethod]
    public void Validate_FindsWhatTheShipsCannotFly()
    {
        var loop = Loop();

        AssertProblem("two stops or more", loop with { Stops = [loop.Stops[0]], Legs = [] });
        AssertProblem("has the id a 2 times", loop with { Stops = [loop.Stops[0], loop.Stops[0]] });
        AssertProblem("both have to be stops", loop with { Legs = [.. loop.Legs, loop.Legs[0] with { To = "nowhere" }] });
        AssertProblem("one from a to b, it has 0", loop with { Legs = [.. loop.Legs.Skip(1)] });
        AssertProblem("one from a to b, it has 2", loop with { Legs = [.. loop.Legs, loop.Legs[0]] });
        AssertProblem("has no waypoints", loop with { Legs = [loop.Legs[0] with { Waypoints = [] }, .. loop.Legs.Skip(1)] });
        AssertProblem("above its stops", loop with { Legs = [loop.Legs[0] with { HoverAt = 0f }, .. loop.Legs.Skip(1)] });
        AssertProblem("more than 0", loop with { CruiseSpeed = 0f });
        AssertProblem("touchdown speed", loop with { LandingSpeed = 0.5f });
    }

    [TestMethod]
    public void Settings_ReadTwiceAreEqual()
    {
        Assert.AreEqual(Loop(), Loop());
        Assert.AreNotEqual(Loop(), Loop() with { WaitSeconds = 31 });
    }

    private static void AssertProblem(string expected, DropshipTaxiSettings settings) =>
        Assert.IsTrue(Problems(settings).Any(p => p.Message.Contains(expected)), $"no problem says '{expected}': {string.Join("; ", Problems(settings))}");

    private static IReadOnlyList<ContentProblem> Problems(DropshipTaxiSettings settings) =>
        ContentValidator.Validate(new ZoneContent(448) { Settings = new ZoneSettings { DropshipTaxis = settings } }, []);

    private static List<(TaxiEvent Event, int Stop)> FlyToNextStop(TaxiFlight flight, Action afterStep)
    {
        var events = new List<(TaxiEvent Event, int Stop)>();
        for (var step = 0; step < 10_000 && events.All(e => e.Event != TaxiEvent.Landed); step++)
        {
            flight.Advance(100, events);
            afterStep();
        }

        return events;
    }

    /// <summary>Three stops, each leg with a waypoint for every signal.</summary>
    private static DropshipTaxiSettings Loop()
    {
        TaxiStop[] stops =
        [
            new() { Id = "a", Position = new Vector3(0f, 0f, 400f) },
            new() { Id = "b", Position = new Vector3(800f, 0f, 420f) },
            new() { Id = "c", Position = new Vector3(800f, 800f, 410f) },
        ];
        return new DropshipTaxiSettings { Enabled = true, WaitSeconds = 5, Stops = stops, Legs = [Leg(0, 1), Leg(1, 2), Leg(2, 0), Leg(1, 0), Leg(2, 1), Leg(0, 2)] };

        TaxiLeg Leg(int from, int to) => new()
        {
            From = stops[from].Id,
            To = stops[to].Id,
            ClimbTo = 460f,
            HoverAt = 465f,
            Waypoints =
            [
                new TaxiWaypoint { Position = Between(from, to, 0.2f), Signal = TaxiSignal.PadCleared },
                new TaxiWaypoint { Position = Between(from, to, 0.5f) },
                new TaxiWaypoint { Position = Between(from, to, 0.8f), Signal = TaxiSignal.RequestLanding },
                new TaxiWaypoint { Position = Between(from, to, 0.9f), Signal = TaxiSignal.Arriving },
            ],
        };

        Vector3 Between(int from, int to, float part) => Vector3.Lerp(stops[from].Position, stops[to].Position, part) with { Z = 480f };
    }

    private static IEnumerable<ZoneContent> ZonesWithTaxis()
    {
        var root = RepositoryContentTests.ContentRoot();
        var zones = ContentFolder.Zones(root).Select(id => ContentFolder.LoadZone(root, id)).Where(zone => zone.Settings.DropshipTaxis.Enabled).ToList();
        Assert.IsNotEmpty(zones);
        return zones;
    }
}

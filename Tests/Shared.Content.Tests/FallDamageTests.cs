using Shared.Content.Movement;

namespace Shared.Content.Tests;

[TestClass]
public class FallDamageTests
{
    private static readonly FallDamageTier[] Tiers = [new(35f, 0.2f), new(65f, 1.2f), new(105f, 2f)];

    [TestMethod]
    [DataRow(20f, 0f)]
    [DataRow(34.9f, 0f)]
    [DataRow(35f, 0.2f)]
    [DataRow(64.9f, 0.2f)]
    [DataRow(65f, 1.2f)]
    [DataRow(105f, 2f)]
    public void TheShareOfHealthFollowsTheTiers(float speed, float share)
        => Assert.AreEqual(share, FallDamageTier.ShareAt(Tiers, speed));

    [TestMethod]
    public void TheLandingSpeedIsTheLastOneInTheAirNotTheFastest()
    {
        var tracker = Standing();
        Assert.IsNull(tracker.Report(Air(60), 6000));
        Assert.IsNull(tracker.Report(Air(20), 6100));
        Assert.AreEqual(20f, tracker.Report(Ground(), 6200));
        Assert.IsNull(tracker.Report(Ground(), 6300), "a landing counts once");
    }

    [TestMethod]
    [DataRow(true, false, false, false, DisplayName = "jets")]
    [DataRow(false, true, false, false, DisplayName = "gliding")]
    [DataRow(false, false, true, false, DisplayName = "immune")]
    [DataRow(false, false, false, true, DisplayName = "riding")]
    public void ALandingIsExcused(bool jets, bool gliding, bool immune, bool riding)
    {
        var inAir = Standing();
        inAir.Report(Air(50, jets, gliding, immune, riding), 6000);
        Assert.IsNull(inAir.Report(Ground(), 6100));

        var atTouchdown = Standing();
        atTouchdown.Report(Air(50), 6000);
        Assert.IsNull(atTouchdown.Report(Ground(jets, gliding, false, immune, riding), 6100));
    }

    [TestMethod]
    public void LandingInWaterHurtsNothing()
    {
        var tracker = Standing();
        tracker.Report(Air(50), 6000);
        Assert.IsNull(tracker.Report(Ground(water: true), 6100));
    }

    [TestMethod]
    public void ClosingTheGliderOrLettingGoOfTheJetsHighUpStillHurts()
    {
        var tracker = Standing();
        tracker.Report(Air(5, gliding: true), 6000);
        tracker.Report(Air(5, jets: true), 6100);
        tracker.Report(Air(45), 7000);
        Assert.AreEqual(45f, tracker.Report(Ground(), 7100));
    }

    [TestMethod]
    public void ImmunityLastsAMomentAfterItEnds()
    {
        var slam = Standing();
        slam.Report(Air(100, immune: true), 6000);
        slam.Report(Air(100), 6100);
        Assert.IsNull(slam.Report(Ground(), 6200));

        var fall = Standing();
        fall.Report(Air(5, immune: true), 6000);
        fall.Report(Air(40), 10000);
        Assert.AreEqual(40f, fall.Report(Ground(), 10100));
    }

    [TestMethod]
    public void ADropAfterTheServerMovedThePlayerIsExcusedOnce()
    {
        var tracker = Standing();
        tracker.Excuse(10000);
        tracker.Report(Ground(), 10100);
        tracker.Report(Air(40), 10200);
        Assert.IsNull(tracker.Report(Ground(), 11000), "the drop after a teleport, even after one late report on the ground");

        tracker.Report(Ground(), 15000);
        tracker.Report(Air(40), 16000);
        Assert.AreEqual(40f, tracker.Report(Ground(), 17000));
    }

    [TestMethod]
    public void SomeoneWhoHasJustAppearedIsExcused()
    {
        var tracker = new FallTracker();
        tracker.Report(Air(40), 100);
        Assert.IsNull(tracker.Report(Ground(), 3000));
    }

    private static FallReport Air(float down, bool jets = false, bool gliding = false, bool immune = false, bool riding = false)
        => new(Airborne: true, DownSpeed: down, JetsFiring: jets, Gliding: gliding, InWater: false, Riding: riding, Immune: immune);

    private static FallReport Ground(bool jets = false, bool gliding = false, bool water = false, bool immune = false, bool riding = false)
        => new(Airborne: false, DownSpeed: 0, JetsFiring: jets, Gliding: gliding, InWater: water, Riding: riding, Immune: immune);

    // A tracker that has stood on the ground, so the excuse for having just appeared is over
    private static FallTracker Standing()
    {
        var tracker = new FallTracker();
        tracker.Report(Ground(), 0);
        tracker.Report(Ground(), 5000);
        return tracker;
    }
}

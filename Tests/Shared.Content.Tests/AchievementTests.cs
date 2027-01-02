using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shared.Content.Achievements;

namespace Shared.Content.Tests;

[TestClass]
public class AchievementTests
{
    [TestMethod]
    public void EveryAchievementIsListedOnce()
    {
        Assert.AreEqual(AchievementCatalog.All.Count, AchievementCatalog.All.Select(def => def.Id).Distinct().Count());
    }

    [TestMethod]
    public void CounterCompletesAtItsTargetOnce()
    {
        var progress = new AchievementProgress();

        for (var i = 0; i < 4; i++)
        {
            Assert.AreEqual(0, progress.Add(AchievementCatalog.SurfaceDeposits, 100).Count);
        }

        CollectionAssert.AreEqual(new[] { 342u }, progress.Add(AchievementCatalog.SurfaceDeposits, 100).ToArray());
        Assert.AreEqual(0, progress.Add(AchievementCatalog.SurfaceDeposits, 200).Count);
        Assert.AreEqual(100u, progress.Completed[342]);
    }

    [TestMethod]
    public void OneLevelCompletesEveryLevelBelow()
    {
        var progress = new AchievementProgress();

        CollectionAssert.AreEquivalent(new[] { 522u, 524u }, progress.Raise(AchievementCatalog.FrameLevel, 25, 1).ToArray());
        Assert.AreEqual(0, progress.Raise(AchievementCatalog.FrameLevel, 12, 1).Count);
        Assert.AreEqual(25u, progress.Get(AchievementCatalog.FrameLevel));
    }

    [TestMethod]
    public void SpecialistNeedsBothBattleframes()
    {
        var progress = new AchievementProgress();

        Assert.AreEqual(0, progress.Raise(AchievementCatalog.FrameLevelOf(76132), 45, 1).Count);
        CollectionAssert.AreEqual(new[] { 527u }, progress.Raise(AchievementCatalog.FrameLevelOf(76133), 45, 1).ToArray());
    }

    [TestMethod]
    public void ChangesAreTakenOnce()
    {
        var progress = new AchievementProgress();
        progress.Add(AchievementCatalog.SupplyCanisters, 7);

        var changes = progress.TakeChanges();

        CollectionAssert.AreEqual(new[] { (691u, 7u) }, changes.Completed);
        CollectionAssert.AreEqual(new[] { (AchievementCatalog.SupplyCanisters, 1u) }, changes.Counters);
        Assert.IsFalse(progress.HasChanges);

        progress.PutBack(changes.Completed, changes.Counters);
        Assert.IsTrue(progress.HasChanges);
    }

    [TestMethod]
    public void LoadedProgressIsNotSavedAgain()
    {
        var progress = new AchievementProgress();
        progress.Load([(691, 7)], [(AchievementCatalog.SupplyCanisters, 9)]);

        Assert.IsFalse(progress.HasChanges);
        CollectionAssert.AreEqual(new[] { 702u }, progress.Add(AchievementCatalog.SupplyCanisters, 8).ToArray());
    }

    [TestMethod]
    public void CounterNothingReadsIsNotKept()
    {
        var progress = new AchievementProgress();
        progress.Raise(AchievementCatalog.FrameLevelOf(76164), 10, 1);

        Assert.IsFalse(progress.HasChanges);
    }

    [TestMethod]
    public void KillsCountByFactionAndTag()
    {
        CollectionAssert.AreEqual(
            new[] { AchievementCatalog.ChosenKills, AchievementCatalog.ChosenOrMeldingKills },
            AchievementCatalog.KillCounters(2, []).ToArray());
        CollectionAssert.AreEqual(
            new[] { AchievementCatalog.GaeaKills, AchievementCatalog.AranhaKills },
            AchievementCatalog.KillCounters(7, [61u]).ToArray());
        Assert.AreEqual(0, AchievementCatalog.KillCounters(1, []).Count());
    }

    [TestMethod]
    public void SevenKillsInSevenSecondsAreABurst()
    {
        var tracker = new KillBurstTracker();

        for (ulong i = 0; i < 6; i++)
        {
            Assert.IsFalse(tracker.Kill(i * 1000));
        }

        Assert.IsTrue(tracker.Kill(7000));
        Assert.IsFalse(tracker.Kill(7001));
    }

    [TestMethod]
    public void SlowKillsAreNoBurst()
    {
        var tracker = new KillBurstTracker();

        for (ulong i = 0; i < 20; i++)
        {
            Assert.IsFalse(tracker.Kill(i * 1200));
        }
    }
}

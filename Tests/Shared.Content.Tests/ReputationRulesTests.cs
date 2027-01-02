using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shared.Content.Progression;

namespace Shared.Content.Tests;

[TestClass]
public class ReputationRulesTests
{
    private static readonly FactionAlliance[] _alliances =
    [
        new(14, 1, 0.1f, false),
        new(1, 2, -0.1f, true),
        new(3, 1, 0f, true),
    ];

    [TestMethod]
    public void OneWayRowOnlyHandsOnFromItsFirstFaction()
    {
        CollectionAssert.AreEqual(new[] { (1u, 0.1f) }, ReputationRules.Shares(14, _alliances).ToArray());
        CollectionAssert.AreEqual(new[] { (2u, -0.1f) }, ReputationRules.Shares(1, _alliances).ToArray());
    }

    [TestMethod]
    public void TwoWayRowHandsOnFromEitherFaction()
    {
        CollectionAssert.AreEqual(new[] { (1u, -0.1f) }, ReputationRules.Shares(2, _alliances).ToArray());
    }

    [TestMethod]
    public void RowWithoutShareIsLeftOut()
    {
        Assert.AreEqual(0, ReputationRules.Shares(3, _alliances).Count());
    }

    [TestMethod]
    public void FractionsAreCarriedOver()
    {
        var carry = 0.0;
        var total = 0;

        for (var i = 0; i < 10; i++)
        {
            total += ReputationRules.Whole(-4 * -0.1f, ref carry);
        }

        Assert.AreEqual(4, total);
        Assert.AreEqual(0.0, carry, 0.001);
    }

    [TestMethod]
    public void StandingStaysInTheFactionsRange()
    {
        Assert.AreEqual(24000, ReputationRules.Add(23900, 500, -16000, 24000));
        Assert.AreEqual(-16000, ReputationRules.Add(-15999, -4, -16000, 24000));
        Assert.AreEqual(496, ReputationRules.Add(500, -4, -16000, 24000));
    }

    [TestMethod]
    public void KillCostsAtLeastOnePoint()
    {
        Assert.AreEqual(1, ReputationRules.KillPenalty(1));
        Assert.AreEqual(15, ReputationRules.KillPenalty(45));
    }
}

using System.Numerics;
using Shared.Content.Chat;

namespace Shared.Content.Tests;

[TestClass]
public class ChatTests
{
    private static readonly string[] _online = ["Sam", "Mary Jane", "Bo Peep", "BoPeep", "Bo Pe Ep"];

    [TestMethod]
    public void SayAndYellCarryUpToTheirRange()
    {
        Assert.IsTrue(ChatRange.Hears(ChatRange.Say, Vector3.Zero, new Vector3(30, 40, 0)));
        Assert.IsFalse(ChatRange.Hears(ChatRange.Say, Vector3.Zero, new Vector3(30, 40, 1)));
        Assert.IsTrue(ChatRange.Hears(ChatRange.Yell, Vector3.Zero, new Vector3(0, 0, 150)));
        Assert.IsFalse(ChatRange.Hears(ChatRange.Yell, Vector3.Zero, new Vector3(0, 0, 150.1f)));
    }

    [TestMethod]
    [DataRow("sam", "Sam")]
    [DataRow("[TAG] Sam", "Sam")]
    [DataRow("maryjane", "Mary Jane")]
    [DataRow("Mary Jane", "Mary Jane")]
    [DataRow("bopeep", "BoPeep")]
    [DataRow("bo peep", "Bo Peep")]
    public void FindsTheNamedPlayer(string typed, string expected)
    {
        Assert.AreEqual(expected, PlayerNames.Find(_online, n => n, typed));
    }

    [TestMethod]
    [DataRow("Mary")]
    [DataRow("Nobody")]
    [DataRow("")]
    [DataRow(null)]
    [DataRow("B oPeep")]
    public void FindsNobodyForOtherOrAmbiguousNames(string typed)
    {
        Assert.IsNull(PlayerNames.Find(_online, n => n, typed));
    }
}

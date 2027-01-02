using System.Linq;
using Shared.Content.Squads;

namespace Shared.Content.Tests;

[TestClass]
public class SquadBookTests
{
    private static readonly SquadMember Ann = new(0x100, "Ann");
    private static readonly SquadMember Ben = new(0x200, "Ben");
    private static readonly SquadMember Cat = new(0x300, "Cat");

    [TestMethod]
    public void AnInviteMakesASquadAndAcceptingTellsBoth()
    {
        var book = new SquadBook();

        var invite = book.Invite(Ann, Ben, Ben.Name, 0);
        var asked = invite.Single(u => u.To == Ben.Id);
        Assert.AreEqual(SquadStatus.Invited, asked.Subject!.Status);
        Assert.AreEqual(Ann.Id, asked.LeaderId);
        Assert.IsNull(asked.NewLeaderId);

        var joined = book.Accept(Ben, Ann.Id, 1);
        CollectionAssert.AreEquivalent(new[] { Ann.Id, Ben.Id }, joined.Select(u => u.To).ToArray());
        Assert.IsTrue(joined.All(u => u.Members.Count == 2 && u.NewLeaderId == Ann.Id && u.Subject == null));
    }

    [TestMethod]
    public void DecliningTellsTheLeaderAndDropsASquadOfOne()
    {
        var book = new SquadBook();
        book.Invite(Ann, Ben, Ben.Name, 0);

        var updates = book.Decline(Ben, Ann.Id, 1);

        Assert.AreEqual(SquadStatus.Declined, updates[0].Subject!.Status);
        Assert.AreEqual(0UL, updates[1].NewLeaderId);
        Assert.AreEqual(0UL, book.LeaderOf(Ann.Id));
    }

    [TestMethod]
    public void ALapsedInviteCannotBeAccepted()
    {
        var book = new SquadBook();
        book.Invite(Ann, Ben, Ben.Name, 0);

        var updates = book.Accept(Ben, Ann.Id, SquadBook.InviteSeconds);

        Assert.AreEqual(SquadStatus.GroupDoesNotExist, updates.Single(u => u.To == Ben.Id).Subject!.Status);
        Assert.AreEqual(0UL, book.LeaderOf(Ann.Id));
    }

    [TestMethod]
    public void OnlyTheLeaderInvitesKicksAndPromotes()
    {
        var book = Trio();
        var dan = new SquadMember(0x400, "Dan");

        Assert.AreEqual(SquadStatus.InvalidAction, book.Invite(Ben, dan, dan.Name, 2).Single().Subject!.Status);
        Assert.AreEqual(SquadStatus.InvalidAction, book.Kick(Ben.Id, Cat, 2).Single().Subject!.Status);
        Assert.AreEqual(SquadStatus.InvalidAction, book.Promote(Ben.Id, Cat, 2).Single().Subject!.Status);
        Assert.HasCount(3, book.MembersOf(Ann.Id));
    }

    [TestMethod]
    public void ASquadAndItsOpenInvitesStopAtFive()
    {
        var book = Trio();
        var more = Enumerable.Range(4, 3).Select(i => new SquadMember((ulong)i * 0x100, $"P{i}")).ToArray();

        book.Invite(Ann, more[0], more[0].Name, 2);
        book.Invite(Ann, more[1], more[1].Name, 2);
        var refused = book.Invite(Ann, more[2], more[2].Name, 2);

        Assert.AreEqual(SquadStatus.InvalidAction, refused.Single().Subject!.Status);
    }

    [TestMethod]
    public void ALeavingLeaderHandsOverUnderTheOldLeader()
    {
        var book = Trio();

        var updates = book.Leave(Ann.Id, 2);

        Assert.AreEqual(0UL, updates.Single(u => u.To == Ann.Id).NewLeaderId);
        var forCat = updates.Where(u => u.To == Cat.Id).ToList();
        Assert.AreEqual(Ann.Id, forCat[0].LeaderId);
        Assert.AreEqual(SquadStatus.Promoted, forCat[0].Members.Single(m => m.Id == Ben.Id).Status);
        Assert.AreEqual(Ben.Id, forCat[1].LeaderId);
    }

    [TestMethod]
    public void KickingTheLastMemberEndsTheSquad()
    {
        var book = new SquadBook();
        book.Invite(Ann, Ben, Ben.Name, 0);
        book.Accept(Ben, Ann.Id, 1);

        var updates = book.Kick(Ann.Id, Ben, 2);

        Assert.AreEqual(SquadStatus.Kicked, updates.Single(u => u.To == Ben.Id).Subject!.Status);
        Assert.AreEqual(Ann.Id, updates.Single(u => u.To == Ann.Id).LeaderId);
        Assert.IsEmpty(book.MembersOf(Ann.Id));
    }

    [TestMethod]
    public void AMemberThatStaysAwayLosesThePlace()
    {
        var book = Trio();

        var away = book.MarkOffline(Cat.Id, 10);
        Assert.IsFalse(away.Any(u => u.To == Cat.Id));
        Assert.AreEqual(SquadStatus.Transferring, away[0].Members.Single(m => m.Id == Cat.Id).Status);
        Assert.IsEmpty(book.Expire(10 + SquadBook.OfflineSeconds - 1));

        book.Expire(10 + SquadBook.OfflineSeconds);
        Assert.HasCount(2, book.MembersOf(Ann.Id));
    }

    [TestMethod]
    public void ASquadWhoseMembersAllStayAwayEnds()
    {
        var book = Trio();
        book.MarkOffline(Ann.Id, 10);
        book.MarkOffline(Ben.Id, 10);
        book.MarkOffline(Cat.Id, 10);

        book.Expire(10 + SquadBook.OfflineSeconds);

        Assert.IsEmpty(book.MembersOf(Ann.Id));
        Assert.IsEmpty(book.MembersOf(Ben.Id));
        Assert.IsEmpty(book.MembersOf(Cat.Id));
    }

    [TestMethod]
    public void AMemberThatComesBackGetsTheNewLeader()
    {
        var book = Trio();
        book.MarkOffline(Cat.Id, 10);
        book.Promote(Ann.Id, Ben, 11);

        var updates = book.MarkOnline(Cat.Id, 12).Where(u => u.To == Cat.Id).ToList();

        Assert.AreEqual(Ann.Id, updates[0].LeaderId);
        Assert.AreEqual(Ben.Id, updates[1].LeaderId);
    }

    [TestMethod]
    public void LeavingASquadTheServerDoesNotHaveIsAnsweredUnderTheNamedLeader()
    {
        var update = new SquadBook().Leave(Ben.Id, 0, Ann.Id).Single();

        Assert.AreEqual(Ann.Id, update.LeaderId);
        Assert.AreEqual(0UL, update.NewLeaderId);
    }

    private static SquadBook Trio()
    {
        var book = new SquadBook();
        book.Invite(Ann, Ben, Ben.Name, 0);
        book.Accept(Ben, Ann.Id, 1);
        book.Invite(Ann, Cat, Cat.Name, 1);
        book.Accept(Cat, Ann.Id, 1);
        return book;
    }
}

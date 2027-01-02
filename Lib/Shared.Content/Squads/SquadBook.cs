using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared.Content.Squads;

/// <summary>
///     Who is in which squad, who leads it and who has been invited. Every action answers with the updates to send. Squads
///     only live in memory. Times are seconds on any steady clock. Thread safe, the members can be on different shards.
/// </summary>
public sealed class SquadBook
{
    public const int MaxMembers = 5;

    /// <summary>The client's invite note times out after 120 seconds and declines on its own.</summary>
    public const double InviteSeconds = 120;

    /// <summary>How long a member whose connection dropped, e.g. for a zone change, keeps the place. A guess.</summary>
    public const double OfflineSeconds = 90;

    private readonly object _lock = new();
    private readonly Dictionary<ulong, Squad> _squadOf = [];
    private readonly List<Invitation> _invites = [];

    // The leader a former member's client may still have stored, so that leaving again can still be answered
    private readonly Dictionary<ulong, ulong> _formerLeader = [];

    /// <summary>The members of the player's squad, the player included. Empty when in none.</summary>
    public IReadOnlyList<SquadMember> MembersOf(ulong id)
    {
        lock (_lock)
        {
            return _squadOf.TryGetValue(id, out var squad) ? [.. squad.Members] : [];
        }
    }

    /// <summary>The leader of the player's squad, 0 when in none.</summary>
    public ulong LeaderOf(ulong id)
    {
        lock (_lock)
        {
            return _squadOf.TryGetValue(id, out var squad) ? squad.LeaderId : 0;
        }
    }

    /// <summary>
    ///     Asks a player to join. The squad is made at the first invite, only its leader invites. Inviting a member again
    ///     sends the list to the one asking, which is how a client that kept its squad through a zone change asks for it.
    /// </summary>
    /// <param name="inviter">The player inviting.</param>
    /// <param name="invitee">The player asked, null when nobody online has the name.</param>
    /// <param name="typedName">The name as sent, for the answer when nobody matches.</param>
    /// <param name="now">Seconds on a steady clock.</param>
    public IReadOnlyList<SquadUpdate> Invite(SquadMember inviter, SquadMember? invitee, string typedName, double now)
    {
        return Act(now, updates =>
        {
            _squadOf.TryGetValue(inviter.Id, out var squad);

            if (invitee == null)
            {
                updates.Add(Answer(inviter.Id, new SquadMember(0, typedName), SquadStatus.Unroutable));
                return;
            }

            if (squad != null && squad.Members.Any(m => m.Id == invitee.Id) && invitee.Id != inviter.Id)
            {
                updates.AddRange(Resync(squad, inviter.Id, 0));
                return;
            }

            if (_squadOf.ContainsKey(invitee.Id) && invitee.Id != inviter.Id)
            {
                updates.Add(Answer(inviter.Id, invitee, SquadStatus.AnotherGroup));
                return;
            }

            var waiting = _invites.Count(i => i.Squad == squad && i.InviteeId != invitee.Id);
            if (invitee.Id == inviter.Id || (squad != null && (squad.LeaderId != inviter.Id || squad.Members.Count + waiting >= MaxMembers)))
            {
                updates.Add(Answer(inviter.Id, invitee, SquadStatus.InvalidAction));
                return;
            }

            if (squad == null)
            {
                squad = new Squad { LeaderId = inviter.Id };
                squad.Members.Add(inviter with { Status = SquadStatus.Active });
                _squadOf[inviter.Id] = squad;
            }

            _invites.RemoveAll(i => i.Squad == squad && i.InviteeId == invitee.Id);
            _invites.Add(new Invitation(squad, invitee.Id, inviter.Id, now + InviteSeconds));

            updates.Add(Roster(squad, inviter.Id));
            updates.Add(new SquadUpdate(invitee.Id, squad.LeaderId, inviter.Name, invitee with { Status = SquadStatus.Invited }, [], null));
        });
    }

    /// <summary>
    ///     Takes an invite. The client also sends this on its own after a zone change, to the leader it has stored, to get
    ///     its squad back, so a member is answered with the list.
    /// </summary>
    /// <param name="who">The player accepting.</param>
    /// <param name="leaderId">The leader the client named, 0 takes the newest invite.</param>
    /// <param name="now">Seconds on a steady clock.</param>
    public IReadOnlyList<SquadUpdate> Accept(SquadMember who, ulong leaderId, double now)
    {
        return Act(now, updates =>
        {
            if (_squadOf.TryGetValue(who.Id, out var current))
            {
                updates.AddRange(Resync(current, who.Id, leaderId));
                return;
            }

            var invite = _invites.LastOrDefault(i => i.InviteeId == who.Id && (leaderId == 0 || i.InviterId == leaderId));
            if (invite == null)
            {
                // Under the named leader, so a squad that ended in the meantime is dropped by the client too
                updates.Add(new SquadUpdate(who.Id, leaderId, string.Empty, who with { Status = SquadStatus.GroupDoesNotExist }, [], 0));
                return;
            }

            _invites.RemoveAll(i => i.InviteeId == who.Id);
            invite.Squad.Members.Add(who with { Status = SquadStatus.Active });
            _squadOf[who.Id] = invite.Squad;
            updates.AddRange(Everyone(invite.Squad));
        });
    }

    public IReadOnlyList<SquadUpdate> Decline(SquadMember who, ulong leaderId, double now)
    {
        return Act(now, updates =>
        {
            var invite = _invites.LastOrDefault(i => i.InviteeId == who.Id && (leaderId == 0 || i.InviterId == leaderId));
            if (invite == null)
            {
                return;
            }

            _invites.Remove(invite);
            updates.Add(Answer(invite.Squad.LeaderId, who, SquadStatus.Declined));
            updates.AddRange(DropIfPointless(invite.Squad));
        });
    }

    /// <summary>Takes the player out of the squad. The lead goes to the member that has been in it the longest.</summary>
    /// <param name="id">Who leaves.</param>
    /// <param name="now">Seconds on a steady clock.</param>
    /// <param name="storedLeader">The leader the client named, for a client that has a squad the server doesn't.</param>
    public IReadOnlyList<SquadUpdate> Leave(ulong id, double now, ulong storedLeader = 0)
    {
        return Act(now, updates =>
        {
            if (_squadOf.TryGetValue(id, out var squad))
            {
                updates.AddRange(Remove(squad, id, SquadStatus.None));
            }
            else
            {
                updates.Add(Out(id, storedLeader != 0 ? storedLeader : _formerLeader.GetValueOrDefault(id), null));
            }
        });
    }

    public IReadOnlyList<SquadUpdate> Kick(ulong byId, SquadMember target, double now)
    {
        return Act(now, updates =>
        {
            if (!IsLeaderOf(byId, target.Id, out var squad))
            {
                updates.Add(Answer(byId, target, SquadStatus.InvalidAction));
                return;
            }

            updates.AddRange(Remove(squad, target.Id, SquadStatus.Kicked));
        });
    }

    public IReadOnlyList<SquadUpdate> Promote(ulong byId, SquadMember target, double now)
    {
        return Act(now, updates =>
        {
            if (!IsLeaderOf(byId, target.Id, out var squad))
            {
                updates.Add(Answer(byId, target, SquadStatus.InvalidAction));
                return;
            }

            squad.LeaderId = target.Id;
            updates.AddRange(ChangeLeader(squad, byId));
        });
    }

    /// <summary>The member's connection ended. The place is kept for <see cref="OfflineSeconds" />.</summary>
    public IReadOnlyList<SquadUpdate> MarkOffline(ulong id, double now)
    {
        return Act(now, updates =>
        {
            if (_squadOf.TryGetValue(id, out var squad))
            {
                squad.OfflineSince[id] = now;
                SetStatus(squad, id, SquadStatus.Transferring);
                updates.AddRange(Everyone(squad));
            }
        });
    }

    /// <summary>The player is ready in a zone, which is news to the squad when it was away.</summary>
    public IReadOnlyList<SquadUpdate> MarkOnline(ulong id, double now)
    {
        return Act(now, updates =>
        {
            if (!_squadOf.TryGetValue(id, out var squad))
            {
                return;
            }

            squad.OfflineSince.Remove(id);
            SetStatus(squad, id, SquadStatus.Active);

            if (squad.MissedLeader.Remove(id, out var old) && old != squad.LeaderId)
            {
                updates.Add(Handover(squad, id, old));
            }

            updates.AddRange(Everyone(squad));
        });
    }

    /// <summary>The member list again for one member, nothing changes. Empty when in no squad.</summary>
    public IReadOnlyList<SquadUpdate> Resend(ulong id, double now)
    {
        return Act(now, updates =>
        {
            if (_squadOf.TryGetValue(id, out var squad) && !squad.OfflineSince.ContainsKey(id))
            {
                updates.Add(Roster(squad, id));
            }
        });
    }

    /// <summary>Lets go of members that stayed away and of invites that ran out. Every other action does this first.</summary>
    public IReadOnlyList<SquadUpdate> Expire(double now) => Act(now, _ => { });

    // "You are in no squad": no members, under the leader the client has stored, or it ignores it
    private SquadUpdate Out(ulong to, ulong storedLeader, SquadMember? subject)
    {
        if (storedLeader != 0)
        {
            _formerLeader[to] = storedLeader;
        }

        return new SquadUpdate(to, storedLeader, string.Empty, subject, [], 0);
    }

    private static SquadUpdate Roster(Squad squad, ulong to) =>
        new(to, squad.LeaderId, squad.Leader.Name, null, [.. squad.Members], squad.LeaderId);

    // News about one player that doesn't change the member list
    private SquadUpdate Answer(ulong to, SquadMember subject, SquadStatus status)
    {
        var squad = _squadOf.GetValueOrDefault(to);
        return new SquadUpdate(to, squad?.LeaderId ?? 0, squad?.Leader.Name ?? string.Empty, subject with { Status = status }, [], null);
    }

    private static List<SquadUpdate> Everyone(Squad squad) =>
        squad.Members.Where(m => !squad.OfflineSince.ContainsKey(m.Id)).Select(m => Roster(squad, m.Id)).ToList();

    // The first of the two updates of a change of leader: under the old leader, naming the new one as Promoted
    private static SquadUpdate Handover(Squad squad, ulong to, ulong oldLeader)
    {
        var members = squad.Members.Select(m => m.Id == squad.LeaderId ? m with { Status = SquadStatus.Promoted } : m).ToList();
        return new SquadUpdate(to, oldLeader, squad.Leader.Name, null, members, null);
    }

    private static List<SquadUpdate> ChangeLeader(Squad squad, ulong oldLeader)
    {
        var updates = new List<SquadUpdate>();

        foreach (var member in squad.Members)
        {
            if (squad.OfflineSince.ContainsKey(member.Id))
            {
                squad.MissedLeader.TryAdd(member.Id, oldLeader);
                continue;
            }

            updates.Add(Handover(squad, member.Id, oldLeader));
            updates.Add(Roster(squad, member.Id));
        }

        return updates;
    }

    private static List<SquadUpdate> Resync(Squad squad, ulong id, ulong storedLeader)
    {
        var updates = new List<SquadUpdate>();
        squad.MissedLeader.Remove(id);

        if (storedLeader != 0 && storedLeader != squad.LeaderId)
        {
            updates.Add(Handover(squad, id, storedLeader));
        }

        updates.Add(Roster(squad, id));
        return updates;
    }

    private static void SetStatus(Squad squad, ulong id, SquadStatus status)
    {
        var index = squad.Members.FindIndex(m => m.Id == id);
        squad.Members[index] = squad.Members[index] with { Status = status };
    }

    private bool IsLeaderOf(ulong byId, ulong targetId, out Squad squad) =>
        _squadOf.TryGetValue(byId, out squad!) && squad.LeaderId == byId && targetId != byId && squad.Members.Any(m => m.Id == targetId);

    private List<SquadUpdate> Remove(Squad squad, ulong id, SquadStatus why)
    {
        var gone = squad.Members.First(m => m.Id == id);
        var had = squad.MissedLeader.GetValueOrDefault(id, squad.LeaderId);
        var wasLeader = squad.LeaderId == id;

        squad.Members.Remove(gone);
        squad.OfflineSince.Remove(id);
        squad.MissedLeader.Remove(id);
        _squadOf.Remove(id);

        // Kicked and dropped members get their own entry saying why
        var updates = new List<SquadUpdate> { Out(id, had, why == SquadStatus.None ? null : gone with { Status = why }) };

        if (wasLeader && squad.Members.Count > 0)
        {
            squad.LeaderId = squad.Members[0].Id;
        }

        // The one left over is told under the leader they still have, even when that was the one who went
        var dropped = DropIfPointless(squad, wasLeader ? id : squad.LeaderId);
        if (dropped.Count > 0)
        {
            updates.AddRange(dropped);
        }
        else
        {
            updates.AddRange(wasLeader ? ChangeLeader(squad, id) : Everyone(squad));
        }

        return updates;
    }

    // A squad of one with no invite waiting is over
    private List<SquadUpdate> DropIfPointless(Squad squad, ulong? storedLeader = null)
    {
        if (squad.Members.Count > 1 || (squad.Members.Count == 1 && _invites.Any(i => i.Squad == squad)))
        {
            return [];
        }

        _invites.RemoveAll(i => i.Squad == squad);
        var updates = new List<SquadUpdate>();

        foreach (var member in squad.Members)
        {
            _squadOf.Remove(member.Id);
            updates.Add(Out(member.Id, squad.MissedLeader.GetValueOrDefault(member.Id, storedLeader ?? squad.LeaderId), null));
        }

        squad.Members.Clear();
        return updates;
    }

    private IReadOnlyList<SquadUpdate> Act(double now, Action<List<SquadUpdate>> action)
    {
        lock (_lock)
        {
            var updates = new List<SquadUpdate>();
            var lapsed = _invites.Where(i => i.Expires <= now).ToList();
            _invites.RemoveAll(lapsed.Contains);

            foreach (var squad in _squadOf.Values.Distinct().ToList())
            {
                foreach (var id in squad.OfflineSince.Where(p => now - p.Value >= OfflineSeconds).Select(p => p.Key).ToList())
                {
                    // The squad can end with an earlier one
                    if (squad.Members.Any(m => m.Id == id))
                    {
                        updates.AddRange(Remove(squad, id, SquadStatus.Disconnected));
                    }
                }

                updates.AddRange(DropIfPointless(squad));
            }

            action(updates);
            return updates;
        }
    }

    private sealed class Squad
    {
        public ulong LeaderId { get; set; }

        public List<SquadMember> Members { get; } = [];

        public Dictionary<ulong, double> OfflineSince { get; } = [];

        // Members who were away when the lead changed, with the leader their client still has stored
        public Dictionary<ulong, ulong> MissedLeader { get; } = [];

        public SquadMember Leader => Members.First(m => m.Id == LeaderId);
    }

    private sealed record Invitation(Squad Squad, ulong InviteeId, ulong InviterId, double Expires);
}

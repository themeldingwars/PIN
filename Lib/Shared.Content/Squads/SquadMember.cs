using System.Collections.Generic;

namespace Shared.Content.Squads;

/// <summary>The client's ChatPartyStatus values, as far as squads use them.</summary>
public enum SquadStatus : byte
{
    None = 0,
    Declined = 1,
    Unroutable = 2,
    AnotherGroup = 3,
    Kicked = 4,
    Disconnected = 5,
    InvalidAction = 7,
    GroupDoesNotExist = 9,
    Invited = 11,
    InvitedSilent = 12,
    InvitedAutosquad = 13,
    Accepted = 14,
    Active = 15,
    Transferring = 16,
    Promoted = 17,
}

/// <summary>A player in a squad. The id is the character id with the last byte cleared.</summary>
public sealed record SquadMember(ulong Id, string Name, SquadStatus Status = SquadStatus.Active);

/// <summary>
///     One ChatPartyUpdate for one player. The client drops an update unless its party id equals its leader id, and one
///     about a squad it is in unless that is the leader it has stored, so <see cref="LeaderId" /> goes out as both.
/// </summary>
/// <param name="To">Who gets it.</param>
/// <param name="LeaderId">The leader the client knows the squad by.</param>
/// <param name="LeaderName">That leader's name, may be empty when the squad is gone.</param>
/// <param name="Subject">The one player the news is about. The client only reads the member list when there is none.</param>
/// <param name="Members">The member list, empty when it doesn't change or the player is in no squad.</param>
/// <param name="NewLeaderId">What the character's squad leader becomes: 0 for no squad, null to leave it.</param>
public sealed record SquadUpdate(ulong To, ulong LeaderId, string LeaderName, SquadMember? Subject, IReadOnlyList<SquadMember> Members, ulong? NewLeaderId);

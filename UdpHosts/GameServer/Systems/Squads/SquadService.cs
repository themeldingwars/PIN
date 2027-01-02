using System;
using System.Collections.Generic;
using System.Linq;
using AeroMessages.Common;
using AeroMessages.GSS;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Command;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Generic;
using GameServer.Enums;
using GameServer.Protocol;
using Serilog;
using Shared.Content.Chat;
using Shared.Content.Squads;
using AltType = AeroMessages.GSS.ChatMessageAlternateData.ChatMessageAlternateType;
using TeamCommand = AeroMessages.GSS.Character.Command.RunTeamManagerCommand.TeamManagerCommandType;

namespace GameServer.Systems.Squads;

/// <summary>
///     The squads of this server. They are shared by all shards, as the members can be in different zones, and only kept in
///     memory. The rules are in <see cref="SquadBook" />, this turns the client's requests into them and sends the answers.
/// </summary>
public static class SquadService
{
    // The client can miss a member list that arrives right after a join or a zone change, so it is sent again. A guess.
    private static readonly ulong[] ResendDelaysMs = [2000, 8000];

    private static readonly ILogger _logger = Log.ForContext(typeof(SquadService));
    private static readonly SquadBook _book = new();

    private static double Now => Environment.TickCount64 / 1000.0;

    /// <summary>The ids of the player's squad, the player included. Empty when in none.</summary>
    public static IReadOnlyList<ulong> MembersOf(ulong id) => _book.MembersOf(id).Select(m => m.Id).ToList();

    /// <summary>
    ///     The client's UpdateChatPartyMembers names players with the status wanted for each. Only Invited is known for
    ///     certain, that the other commands use the matching status is a guess.
    /// </summary>
    public static void HandleRequest(INetworkPlayer player, UpdateChatPartyMembers request)
    {
        var storedLeader = request.InvitingEntity.Backing & ~0xffUL;

        foreach (var entry in request.Data ?? [])
        {
            Handle(player, (SquadStatus)(byte)entry.Status, entry.Id.Backing & ~0xffUL, entry.Name, storedLeader);
        }
    }

    /// <summary>The older team commands by player name, they mean the same.</summary>
    public static void HandleTeamCommand(INetworkPlayer player, TeamCommand type, string name)
    {
        var status = type switch
        {
            TeamCommand.Invite => SquadStatus.Invited,
            TeamCommand.Accept => SquadStatus.Accepted,
            TeamCommand.Decline => SquadStatus.Declined,
            TeamCommand.Change => SquadStatus.Promoted,
            TeamCommand.Kick => SquadStatus.Kicked,
            _ => SquadStatus.None,
        };

        if (status == SquadStatus.None)
        {
            return;
        }

        // Accepting and declining name the inviter
        var inviter = status is SquadStatus.Accepted or SquadStatus.Declined ? FindByName(name)?.EntityId ?? 0 : 0;
        Handle(player, status, 0, name, inviter);
    }

    public static void Chat(INetworkPlayer sender, string message)
    {
        var members = MembersOf(sender.EntityId);
        if (members.Count == 0)
        {
            sender.SendDebugChat("You are not in a squad");
            return;
        }

        foreach (var member in members.Select(Find))
        {
            if (member != null)
            {
                sender.AssignedShard.Chat.SendTo(message, ChatChannel.Squad, sender.CharacterEntity, member);
            }
        }
    }

    /// <summary>
    ///     Chat lines without text that the client sends to its squad: its player details, a request for the others' and the
    ///     squad waypoint. False when the line is none of these.
    /// </summary>
    public static bool HandleChatData(INetworkPlayer sender, ChatChannel channel, ChatMessageAlternateData data)
    {
        if (data.AlternateType is not (AltType.PlayerStateDetails or AltType.RequestPlayerStateDetails or AltType.GroupWaypoint))
        {
            return false;
        }

        var members = MembersOf(sender.EntityId);
        if (channel != ChatChannel.Squad || members.Count < 2)
        {
            return true;
        }

        var online = members.Select(Find).Where(member => member != null).ToList();

        if (data.AlternateType == AltType.GroupWaypoint)
        {
            // The client only offers the squad waypoint to the leader
            if (_book.LeaderOf(sender.EntityId) == sender.EntityId && data.HaveAltData == 1)
            {
                foreach (var member in online)
                {
                    SendWaypoint(sender, member, data.AltData_GroupWaypoint);
                }
            }

            return true;
        }

        // Built from the characters, what the client attached is not passed on
        foreach (var member in online)
        {
            member.AssignedShard?.Post(() => SendDetails(member, [sender]));
        }

        if (data.AlternateType == AltType.RequestPlayerStateDetails)
        {
            SendDetails(sender, online);
        }

        return true;
    }

    /// <summary>The player is ready in a zone and gets its squad again.</summary>
    public static void OnReady(INetworkPlayer player, bool streamingComplete)
    {
        Deliver(_book.MarkOnline(player.EntityId, Now));

        if (streamingComplete && _book.LeaderOf(player.EntityId) != 0)
        {
            ResendLater(player.EntityId);
        }
    }

    /// <summary>
    ///     The connection ended. Logging out leaves the squad, a lost connection or a zone change keeps the place for a while.
    /// </summary>
    public static void OnDisconnected(INetworkPlayer player)
    {
        var id = player.EntityId;
        if (_book.LeaderOf(id) == 0)
        {
            return;
        }

        if (player.LoggedOut && !player.TransferringZone)
        {
            Deliver(_book.Leave(id, Now));
            return;
        }

        Deliver(_book.MarkOffline(id, Now));

        // On the default shard, which is never closed
        InstanceTransfer.Shards.DefaultShard.Post(() => Deliver(_book.Expire(Now)), (ulong)((SquadBook.OfflineSeconds + 1) * 1000));
    }

    private static void Handle(INetworkPlayer player, SquadStatus status, ulong targetId, string name, ulong storedLeader)
    {
        if (player.CharacterEntity == null)
        {
            return;
        }

        var me = Member(player);
        var isMe = targetId == me.Id || (targetId == 0 && PlayerNames.Find([me], m => m.Name, name) != null);

        switch (status)
        {
            case SquadStatus.Invited:
            case SquadStatus.InvitedSilent:
            case SquadStatus.InvitedAutosquad:
                var invitee = FindByName(name) ?? Find(targetId);
                Deliver(_book.Invite(me, invitee == null ? null : Member(invitee), name ?? string.Empty, Now));
                break;
            case SquadStatus.Accepted:
                var updates = _book.Accept(me, storedLeader, Now);
                Deliver(updates);
                foreach (var id in updates.Where(u => u.Members.Count > 1).Select(u => u.To).Distinct())
                {
                    ResendLater(id);
                }

                break;
            case SquadStatus.Declined:
                Deliver(_book.Decline(me, storedLeader, Now));
                break;
            case SquadStatus.Kicked when !isMe:
                Deliver(_book.Kick(me.Id, Target(me.Id, targetId, name), Now));
                break;
            case SquadStatus.Promoted:
                Deliver(_book.Promote(me.Id, Target(me.Id, targetId, name), Now));
                break;
            case SquadStatus.Kicked:
            case SquadStatus.Disconnected:
            case SquadStatus.None when isMe:
                Deliver(_book.Leave(me.Id, Now, storedLeader));
                break;
            default:
                _logger.Debug("Squad request from {Id:X} with status {Status} is not understood", me.Id, status);
                break;
        }
    }

    // A member to kick or promote, who may be offline
    private static SquadMember Target(ulong askerId, ulong targetId, string name)
    {
        var members = _book.MembersOf(askerId);
        return PlayerNames.Find(members, m => m.Name, name)
               ?? members.FirstOrDefault(m => m.Id == targetId)
               ?? new SquadMember(targetId, name ?? string.Empty);
    }

    private static void ResendLater(ulong id)
    {
        foreach (var delay in ResendDelaysMs)
        {
            InstanceTransfer.Shards.DefaultShard.Post(() => Deliver(_book.Resend(id, Now)), delay);
        }
    }

    private static IEnumerable<INetworkPlayer> Online() =>
        InstanceTransfer.Shards.Shards
            .SelectMany(shard => shard.Clients.Values)
            .Where(player => player.NetClosedAt == null && player.CharacterEntity != null);

    private static INetworkPlayer Find(ulong id) => id == 0 ? null : Online().FirstOrDefault(player => player.EntityId == id);

    private static INetworkPlayer FindByName(string name) => PlayerNames.Find(Online(), player => player.CharacterEntity?.StaticInfo.DisplayName, name);

    private static SquadMember Member(INetworkPlayer player) => new(player.EntityId, player.CharacterEntity.StaticInfo.DisplayName);

    private static void Deliver(IEnumerable<SquadUpdate> updates)
    {
        foreach (var update in updates)
        {
            var target = Find(update.To);
            target?.AssignedShard?.Post(() => Send(target, update));
        }
    }

    // On the target's shard
    private static void Send(INetworkPlayer target, SquadUpdate update)
    {
        var character = target.CharacterEntity;
        if (character == null)
        {
            return;
        }

        // The member list takes levels and battleframes from the details, which have to be there first
        SendDetails(target, update.Members.Select(m => Find(m.Id)).Where(m => m != null).ToList());

        if (update.NewLeaderId is { } leader)
        {
            character.SetChatPartyLeaderId(CharacterId(leader));
        }

        var message = new ChatPartyUpdate
        {
            PartyId = CharacterId(update.LeaderId),
            LeaderName = update.LeaderName,
            Member = PartyMember(update.Subject ?? new SquadMember(0, string.Empty, SquadStatus.None)),
            Members = update.Members.Select(PartyMember).ToArray(),
            LeaderId = CharacterId(update.LeaderId),
        };
        target.NetChannels[ChannelType.ReliableGss].SendMessage(message, character.EntityId);

        // Out of a squad, its waypoint goes from the map too
        if (update.NewLeaderId == 0)
        {
            SendWaypoint(target, target, new ChatAltData_GroupWaypoint { HaveWaypoint = 0 });
        }
    }

    // On the shard of the one receiving, so that it keeps its place before a following member list
    private static void SendDetails(INetworkPlayer to, IReadOnlyCollection<INetworkPlayer> about)
    {
        var messages = about.SelectMany(FriendsList.SquadDetails).ToArray();

        if (messages.Length > 0 && to.AssignedShard is { } shard)
        {
            to.NetChannels[ChannelType.ReliableGss].SendMessage(new ChatMessageList { Messages = messages }, shard.InstanceId);
        }
    }

    // The client raises its waypoint event when the attachment comes back on the squad channel
    private static void SendWaypoint(INetworkPlayer sender, INetworkPlayer target, ChatAltData_GroupWaypoint waypoint)
    {
        // The bytes after the length: whether there is one, then zone, instance, layer and position
        waypoint.DataLength = (ushort)(waypoint.HaveWaypoint == 1 ? 29 : 1);

        var data = new ChatMessageAlternateData
        {
            AlternateType = AltType.GroupWaypoint,
            HaveAltData = 1,
            AltData_GroupWaypoint = waypoint,
        };
        sender.AssignedShard?.Chat.SendTo(string.Empty, ChatChannel.Squad, sender.CharacterEntity, target, data);
    }

    private static ChatPartyMember PartyMember(SquadMember member) =>
        new() { Id = CharacterId(member.Id), Name = member.Name, Status = (ChatPartyStatus)(byte)member.Status };

    private static EntityId CharacterId(ulong id) =>
        id == 0 ? new EntityId { Backing = 0 } : new EntityId { Backing = id, ControllerId = Controller.Character };
}

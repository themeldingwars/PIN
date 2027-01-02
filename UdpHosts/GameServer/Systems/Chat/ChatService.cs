using System;
using System.Linq;
using System.Numerics;
using System.Text;
using AeroMessages.Common;
using AeroMessages.GSS;
using AeroMessages.GSS.Character.Command;
using AeroMessages.GSS.Generic;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Vehicle;
using GameServer.Enums;
using GameServer.Extensions;
using GameServer.Protocol;
using GameServer.Systems.Squads;
using GameServer.Systems.SystemEvents;
using Serilog;
using Shared.Content.Chat;

namespace GameServer.Systems.Chat;

public class ChatService
{
    public static readonly ChatChannel[] PublicBroadcastChannels =
    [
        ChatChannel.Zone,
        ChatChannel.ZoneLang,
        ChatChannel.Say,
        ChatChannel.Yell,
    ];

    private readonly Shard _shard;
    private readonly EventBus _eventBus;
    private readonly ChatCommandService _commandService;
    private readonly ILogger _logger;

    public ChatService(Shard shard, EventBus eventBus)
    {
        _shard = shard;
        _eventBus = eventBus;
        _commandService = new ChatCommandService(shard);
        _logger = shard.Logger.ForContext<ChatService>();
        _eventBus.Subscribe<DebugChatDirectMessageEvent>(OnDebugChatDirectMessage);
        _eventBus.Subscribe<DebugChatBroadcastMessageEvent>(OnDebugChatBroadcastMessage);
    }

    public void CharacterPerformTextChat(INetworkClient client, IEntity entity, PerformTextChat query)
    {
        if (entity is CharacterEntity { Player: { } squadMate } && SquadService.HandleChatData(squadMate, (ChatChannel)query.Channel, query.AlternateData))
        {
            return;
        }

        if (query.Message.Length == 0 || query.AlternateData.AlternateType != ChatMessageAlternateData.ChatMessageAlternateType.NONE)
        {
            // TODO: AlternateType messages
            return;
        }

        ChatChannel queryChannel = (ChatChannel)query.Channel;

        var trimmed = query.Message.Trim();
        if (trimmed.StartsWith('\\'))
        {
            _commandService.ExecuteCommand(trimmed[1..], ((CharacterEntity)entity).Player);
            _logger.Information("Chat Command Executed: {message}", query.Message);
        }
        else if (PublicBroadcastChannels.Contains(queryChannel))
        {
            SendToAll(query.Message, queryChannel, entity);
        }
        else if (queryChannel == ChatChannel.Squad)
        {
            SquadService.Chat(((CharacterEntity)entity).Player, query.Message);
        }
        else if (queryChannel == ChatChannel.Whisper)
        {
            Whisper(((CharacterEntity)entity).Player, query.HaveTargetName == 1 ? query.TargetName : null, query.Message);
        }
        else if (queryChannel == ChatChannel.Admin)
        {
            _shard.Admin.ExecuteCommand(query.Message, ((CharacterEntity)entity).Player);
        }
        else
        {
            var player = ((CharacterEntity)entity).Player;
            player?.SendDebugChat("This channel is not available");
        }
    }

    public void SendToPlayer(string message, ChatChannel channel, INetworkClient player)
    {
        var response = PrepareSingleMessage(message, channel, null);
        player.NetChannels[ChannelType.UnreliableGss].SendMessage(response, _shard.InstanceId);
    }

    /// <summary>
    ///     Sends a chat line to the players of this shard. Say and Yell from a character only reach the players near it.
    /// </summary>
    public void SendToAll(string message, ChatChannel channel, IEntity sender)
    {
        var response = PrepareSingleMessage(message, channel, sender);
        float? range = channel switch
        {
            ChatChannel.Say => ChatRange.Say,
            ChatChannel.Yell => ChatRange.Yell,
            _ => null,
        };

        if (range is { } meters && sender is CharacterEntity speaker)
        {
            var origin = PositionOf(speaker);
            Broadcast(response, player => player.CharacterEntity != null && ChatRange.Hears(meters, origin, PositionOf(player.CharacterEntity)));
        }
        else
        {
            Broadcast(response);
        }
    }

    /// <summary>
    ///     Sends a character's line to one player, who may be in another zone, on the reliable channel.
    /// </summary>
    public void SendTo(string message, ChatChannel channel, IEntity sender, INetworkPlayer target, ChatMessageAlternateData? altData = null)
    {
        var response = PrepareSingleMessage(message, channel, sender);
        if (altData is { } data)
        {
            response.Messages[0].AltData = data;
        }

        // Sending is done on the thread of the target's shard
        var shard = target.AssignedShard;
        shard?.Post(() => target.NetChannels[ChannelType.ReliableGss].SendMessage(response, shard.InstanceId));
    }

    public void SendDuelResult(string winnerName, string loserName)
    {
        var response = PrepareSingleMessage(string.Empty, ChatChannel.Zone, null);

        response.Messages[0].AltData = new ChatMessageAlternateData
        {
            AlternateType = ChatMessageAlternateData.ChatMessageAlternateType.ChatDuelResult,
            HaveAltData = 1,
            AltData_ChatDuelResult = new ChatAltData_ChatDuelResult
            {
                // The bytes after the length: both names, each ending in a 0
                DataLength = (ushort)(Encoding.UTF8.GetByteCount(winnerName) + 1 + Encoding.UTF8.GetByteCount(loserName) + 1),
                CDR_WinnerName = winnerName,
                CDR_LoserName = loserName,
            },
        };

        Broadcast(response);
    }

    public string GetCommandList()
    {
        return _commandService.GetCommandList();
    }

    // Only the driver of a vehicle moves with it here, a passenger keeps the position it got in at
    private static Vector3 PositionOf(CharacterEntity character) =>
        character.AttachedToEntity is VehicleEntity vehicle ? vehicle.Position : character.Position;

    // The client shows its own copy of a whisper, so only the one it is for gets a line
    private void Whisper(INetworkPlayer sender, string targetName, string message)
    {
        var name = PlayerNames.StripArmyTag(targetName);
        if (name.Length == 0)
        {
            return;
        }

        var online = InstanceTransfer.Shards.Shards
            .SelectMany(shard => shard.Clients.Values)
            .Where(player => player.Status == IPlayer.PlayerStatus.Playing && player.CharacterEntity != null)
            .ToList();
        var target = PlayerNames.Find(online, player => player.CharacterEntity.StaticInfo.DisplayName, name);

        if (target == null)
        {
            // The client takes the first word as the name, so say how to reach a name with spaces
            var spaced = online.Select(player => player.CharacterEntity.StaticInfo.DisplayName)
                .FirstOrDefault(other => other.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase));
            sender.SendDebugChat(spaced == null
                ? $"{name} is not online"
                : $"To whisper {spaced}, type the name without spaces: {PlayerNames.WithoutSpaces(spaced)}");
            return;
        }

        if (target == sender)
        {
            return;
        }

        SendTo(message, ChatChannel.Whisper, sender.CharacterEntity, target);
    }

    private ChatMessageList PrepareSingleMessage(string message, ChatChannel channel, IEntity sender)
    {
        var senderId = sender != null ? sender.AeroEntityId : new EntityId() { Backing = _shard.InstanceId };
        var senderName = sender != null ? ((CharacterEntity)sender).StaticInfo.DisplayName : "Server";
        byte chatIconFlags = (byte)(sender != null ? 0 : 1);

        var response = new ChatMessageList()
        {
            Messages =
            [
                new()
                {
                    SenderId = senderId,
                    SenderName = senderName,
                    Message = message,
                    Channel = (byte)channel,
                    ChatIconFlags = chatIconFlags,
                    AltData = new()
                    {
                        AlternateType = ChatMessageAlternateData.ChatMessageAlternateType.NONE,
                        HaveAltData = 0,
                    },
                    HaveAltEntity = 0,
                    HaveAltString = 0,
                },
            ],
        };
        return response;
    }

    private void Broadcast(ChatMessageList response, Predicate<INetworkPlayer> filter = null)
    {
        if (!WireIds.TryGetGssWireIds(typeof(ChatMessageList), _shard.Settings.GssProtocolVersion, out var typecode, out var messageId))
        {
            _logger.Error("Could not resolve GSS wire id for {Type} in protocol version {Version}", typeof(ChatMessageList).FullName, _shard.Settings.GssProtocolVersion);
            return;
        }

        response.SerializeToMemory(out var messageData);
        _shard.BroadcastGssMessage(_shard.InstanceId, messageId, typecode, messageData.Span, ChannelType.UnreliableGss, player => player.Status.Equals(IPlayer.PlayerStatus.Playing) && (filter == null || filter(player)));
    }

    private void OnDebugChatDirectMessage(DebugChatDirectMessageEvent evt)
    {
        SendToPlayer(evt.Message, ChatChannel.Debug, evt.Target);
    }

    private void OnDebugChatBroadcastMessage(DebugChatBroadcastMessageEvent evt)
    {
        SendToAll(evt.Message, ChatChannel.Debug, evt.Source);
    }
}
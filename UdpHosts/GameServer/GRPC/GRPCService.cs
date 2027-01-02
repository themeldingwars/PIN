using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GameServer.GRPC.EventHandlers;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using GrpcGameServerAPIClient;
using Serilog;
using Serilog.Events;

namespace GameServer.GRPC;

public static class GRPCService
{
    private static readonly ILogger _logger = Log.ForContext(typeof(GRPCService));

    // Shard threads and the loot/admin systems all send commands, and the request stream only takes one writer at a time
    private static readonly SemaphoreSlim _writeLock = new(1, 1);

    private static GrpcChannel _channel;
    private static GameServerAPI.GameServerAPIClient _client;
    private static AsyncDuplexStreamingCall<Command, Event> _stream;

    public static string Address { get; private set; }

    public static void Init(string address)
    {
        Address = address;
        _channel = GrpcChannel.ForAddress(address);
        _client = new GameServerAPI.GameServerAPIClient(_channel);
    }

    public static bool IsAvailable()
    {
        return _channel.State == ConnectivityState.Ready;
    }

    public static Task ConnectAsync(CancellationToken ct) => _channel.ConnectAsync(ct);

    public static string DescribeFailure(Exception e) => e switch
    {
        RpcException { StatusCode: StatusCode.Unavailable } rpc => $"RIN's InternalAPI is unreachable ({rpc.Status.Detail})",
        RpcException { StatusCode: StatusCode.Cancelled } => "the call was cancelled",
        RpcException { StatusCode: StatusCode.DeadlineExceeded } => "RIN's InternalAPI did not answer in time",
        RpcException { StatusCode: StatusCode.Unimplemented } => "RIN's InternalAPI does not have this call, it may be an older build",
        RpcException { StatusCode: StatusCode.Unknown or StatusCode.Internal } rpc => $"RIN's InternalAPI failed the call ({rpc.Status.Detail}), its log has the details",
        IOException io => $"the connection to RIN's InternalAPI broke ({io.Message})",
        _ => null,
    };

    public static void LogFailure(ILogger logger, LogEventLevel level, Exception e, string messageTemplate, params object[] propertyValues)
    {
        if (DescribeFailure(e) is { } reason)
        {
            logger.Write(level, messageTemplate + ": {Reason}", [.. propertyValues, reason]);
        }
        else
        {
            logger.Write(level, e, messageTemplate, propertyValues);
        }
    }

    public static async Task<LoginAuthorizationResponse> AuthorizeLoginAsync(byte[] ticket, ulong characterGuid)
    {
        return await _client.AuthorizeLoginAsync(new LoginAuthorizationRequest
        {
            Ticket = ByteString.CopyFrom(ticket), CharacterGuid = characterGuid
        });
    }

    public static async Task<BattleframeProgressionResponse> GetBattleframeProgressionAsync(long characterId)
    {
        return await _client.GetBattleframeProgressionAsync(new CharacterID { ID = characterId });
    }

    public static async Task<CharacterAndBattleframeVisuals> GetCharacterAndBattleframeVisualsAsync(long characterId)
    {
        return await _client.GetCharacterAndBattleframeVisualsAsync(new CharacterID { ID = characterId });
    }

    public static async Task<CharacterFriendsResponse> GetCharacterFriendsAsync(long characterId)
    {
        return await _client.GetCharacterFriendsAsync(new CharacterID { ID = characterId });
    }

    /// <summary>
    ///     Adds a friend, which sends a friend request or accepts one, removes one, which ends a friendship, takes
    ///     back a request or declines one, or sets the note on one. Returns once RIN has written the friends lists.
    /// </summary>
    /// <param name="characterGuid">The full character guid, with the character type in its last byte</param>
    /// <param name="friendName">The name of the friend, matched without case</param>
    /// <param name="action">What to do</param>
    /// <param name="note">The note to keep with the friend, or null to keep the one it has</param>
    /// <returns>RIN's answer, its Reason says which of those happened or why nothing did. A failed rpc throws</returns>
    public static async Task<UpdateCharacterFriendResp> UpdateCharacterFriendAsync(ulong characterGuid, string friendName, FriendAction action, string note)
    {
        return await _client.UpdateCharacterFriendAsync(new UpdateCharacterFriendReq
        {
            CharacterGuid = characterGuid, FriendName = friendName, Action = (int)action, HasNote = note != null, Note = note ?? string.Empty
        });
    }

    /// <returns>Unless Kept, RIN delivers the payment back itself</returns>
    public static async Task<SettleWalletChargeResp> SettleWalletChargeAsync(WalletChargeRequested charge, bool paid, string paymentId)
    {
        return await _client.SettleWalletChargeAsync(new SettleWalletChargeReq
        {
            Kind = charge.Kind, Id = charge.Id, CharacterGuid = charge.CharacterGuid, Paid = paid, PaymentId = paymentId
        });
    }

    /// <returns>The currency to add to the wallet; RIN won't hand it out again</returns>
    public static async Task<CurrencyDeliveriesResponse> ClaimCurrencyDeliveriesAsync(ulong characterGuid)
    {
        return await _client.ClaimCurrencyDeliveriesAsync(new CharacterID { ID = (long)characterGuid });
    }

    public static async Task<RedBeanBalanceResponse> GetRedBeanBalanceAsync(long characterId)
    {
        return await _client.GetRedBeanBalanceAsync(new CharacterID { ID = characterId });
    }

    public static async Task<CharacterInventoryResponse> GetCharacterInventoryAsync(long characterId)
    {
        return await _client.GetCharacterInventoryAsync(new CharacterID { ID = characterId });
    }

    public static async Task<CharacterUnlocksResponse> GetCharacterUnlocksAsync(long characterId)
    {
        return await _client.GetCharacterUnlocksAsync(new CharacterID { ID = characterId });
    }

    public static async Task<CharacterAchievementsResponse> GetCharacterAchievementsAsync(long characterId)
    {
        return await _client.GetCharacterAchievementsAsync(new CharacterID { ID = characterId });
    }

    /// <returns>False when RIN couldn't write the progress. A failed rpc throws instead</returns>
    public static async Task<bool> SaveCharacterAchievementsAsync(ulong characterGuid, IEnumerable<(uint Id, uint Time)> completed, IEnumerable<(string Counter, uint Value)> counters)
    {
        var request = new SaveCharacterAchievementsReq { CharacterGuid = characterGuid };
        request.Completed.AddRange(completed.Select(c => new CharacterAchievement { AchievementId = c.Id, CompletedAt = c.Time }));
        request.Counters.AddRange(counters.Select(c => new CharacterAchievementCounter { Name = c.Counter, Value = c.Value }));

        var response = await _client.SaveCharacterAchievementsAsync(request);
        return response.Success;
    }

    public static async Task SaveCharacterSessionDataAsync(ulong characterId, uint zoneId, uint outpostId, uint timePlayed)
    {
        var data = new SaveGameSessionData()
           {
               CharacterId = characterId, ZoneId = zoneId, OutpostId = outpostId, TimePlayed = timePlayed
           };

        await SendCommandAsync(new Command() { SaveGameSessionData = data });
    }

    /// <summary>
    ///     Saves the zone a character is moving to and returns once RIN has written it, unlike the session save over the stream
    /// </summary>
    /// <param name="characterId">The full character guid, with the character type in its last byte</param>
    /// <param name="zoneId">The zone the character is moving to</param>
    /// <param name="outpostId">The outpost the character spawns at in the new zone</param>
    /// <param name="timePlayed">Seconds the character spent in the zone it is leaving</param>
    /// <returns>True when RIN has written the new zone; false when it refused the transfer. A failed rpc throws instead of returning false</returns>
    public static async Task<bool> TransferCharacterAsync(ulong characterId, uint zoneId, uint outpostId, uint timePlayed)
    {
        var resp = await _client.TransferCharacterAsync(new TransferCharacterReq
        {
            CharacterId = characterId, ZoneId = zoneId, OutpostId = outpostId, TimePlayed = timePlayed
        });

        return resp.Success;
    }

    /// <summary>
    ///     Sends a command over the stream. Commands are fire and forget: RIN never acks them and never reports a
    ///     validation or database error back, so a lost command is only visible here in the log.
    /// </summary>
    /// <param name="command">The command to send</param>
    /// <returns>An awaitable task. It completes normally even when the command is dropped or the write fails, since both only go to the log</returns>
    public static async Task SendCommandAsync(Command command)
    {
        var stream = _stream;
        if (stream == null)
        {
            _logger.Warning("Dropping GRPC command {Command}, no stream is open", command.SubtypeCase);
            return;
        }

        await _writeLock.WaitAsync();
        try
        {
            await stream.RequestStream.WriteAsync(command);
        }
        catch (Exception e)
        {
            // A database error on the RIN side tears the whole stream down. ListenAsync reconnects, so only this
            // command is lost and the next one goes over the new stream.
            LogFailure(_logger, LogEventLevel.Warning, e, "Failed to send GRPC command {Command}", command.SubtypeCase);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public static async Task ListenAsync(IShardManager shards, CancellationToken ct)
    {
        _stream = _client.Stream(cancellationToken: ct);

        // RIN forgets the presence a stream reported when it ends, this one has to report it again
        FriendsList.ReportAllOnline(shards);

        try
        {
            await foreach (var evt in _stream.ResponseStream.ReadAllAsync(ct))
            {
                _logger.Information("{Event}", evt);

                // The handlers change characters and send to players, which only the shard thread may do
                foreach (var shard in shards.Shards)
                {
                    var clients = shard.Clients;
                    shard.Post(() => Dispatch(evt, clients));
                }
            }
        }
        finally
        {
            // Stop sending into a stream that is gone; ListenAsync opens a new one on the next pass
            _stream = null;
        }
    }

    private static void Dispatch(Event evt, IDictionary<uint, INetworkPlayer> clients)
    {
        switch (evt.SubtypeCase)
        {
            case Event.SubtypeOneofCase.ArmyApplicationApproved:
                ArmyEventHandler.HandleEvent(evt.ArmyApplicationApproved, clients);
                break;
            case Event.SubtypeOneofCase.ArmyApplicationReceived:
                ArmyEventHandler.HandleEvent(evt.ArmyApplicationReceived, clients);
                break;
            case Event.SubtypeOneofCase.ArmyApplicationRejected:
                ArmyEventHandler.HandleEvent(evt.ArmyApplicationRejected, clients);
                break;
            case Event.SubtypeOneofCase.ArmyApplicationsUpdated:
                ArmyEventHandler.HandleEvent(evt.ArmyApplicationsUpdated, clients);
                break;
            case Event.SubtypeOneofCase.ArmyIdChanged:
                ArmyEventHandler.HandleEvent(evt.ArmyIdChanged, clients);
                break;
            case Event.SubtypeOneofCase.ArmyInfoUpdated:
                ArmyEventHandler.HandleEvent(evt.ArmyInfoUpdated, clients);
                break;
            case Event.SubtypeOneofCase.ArmyInviteApproved:
                ArmyEventHandler.HandleEvent(evt.ArmyInviteApproved, clients);
                break;
            case Event.SubtypeOneofCase.ArmyInviteReceived:
                ArmyEventHandler.HandleEvent(evt.ArmyInviteReceived, clients);
                break;
            case Event.SubtypeOneofCase.ArmyInviteRejected:
                ArmyEventHandler.HandleEvent(evt.ArmyInviteRejected, clients);
                break;
            case Event.SubtypeOneofCase.ArmyMembersUpdated:
                ArmyEventHandler.HandleEvent(evt.ArmyMembersUpdated, clients);
                break;
            case Event.SubtypeOneofCase.ArmyRanksUpdated:
                ArmyEventHandler.HandleEvent(evt.ArmyRanksUpdated, clients);
                break;
            case Event.SubtypeOneofCase.ArmyTagUpdated:
                ArmyEventHandler.HandleEvent(evt.ArmyTagUpdated, clients);
                break;
            case Event.SubtypeOneofCase.CharacterVisualsUpdated:
                CharacterEventHandler.HandleEvent(evt.CharacterVisualsUpdated, clients);
                break;
            case Event.SubtypeOneofCase.InventoryUpdated:
                InventoryEventHandler.HandleEvent(evt.InventoryUpdated, clients);
                break;
            case Event.SubtypeOneofCase.UnlocksUpdated:
                UnlockEventHandler.HandleEvent(evt.UnlocksUpdated, clients);
                break;
            case Event.SubtypeOneofCase.FriendNotification:
                FriendsList.HandleNotification(evt.FriendNotification, clients);
                break;
            case Event.SubtypeOneofCase.LoadoutPerksUpdated:
                InventoryEventHandler.HandleEvent(evt.LoadoutPerksUpdated, clients);
                break;
            case Event.SubtypeOneofCase.WalletChargeRequested:
                WalletEventHandler.HandleEvent(evt.WalletChargeRequested, clients);
                break;
            case Event.SubtypeOneofCase.CurrencyDeliveriesAvailable:
                WalletEventHandler.HandleEvent(evt.CurrencyDeliveriesAvailable, clients);
                break;
            case Event.SubtypeOneofCase.RedBeansUpdated:
                WalletEventHandler.HandleEvent(evt.RedBeansUpdated, clients);
                break;
            case Event.SubtypeOneofCase.None:
            default:
                break;
        }
    }
}

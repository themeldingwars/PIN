using System;
using System.Numerics;
using System.Threading.Tasks;
using AeroMessages.Matrix;
using GameServer.Protocol;
using GameServer.Systems.CharacterCreation;
using GameServer.Test;
using Serilog;

namespace GameServer;

/// <summary>
///     Moves a player to another shard of this process on the same connection, the way the live servers moved players
///     between zones: ExitZone, then on its ack the character is built again on the target shard from RIN and EnterZone
///     puts it at the given position. Used for instances like a Melding pocket, where a relogin through RIN can't name
///     the shard.
/// </summary>
public static class InstanceTransfer
{
    private static readonly ILogger _logger = Log.ForContext(typeof(InstanceTransfer));

    public static IShardManager Shards { get; private set; }

    public static void Init(IShardManager shards)
    {
        Shards = shards;
    }

    /// <summary>Starts the move, on the thread of the player's shard. False when the player can't move now.</summary>
    public static bool TryStart(INetworkPlayer player, IShard target, Vector3 position)
    {
        if (player is not NetworkPlayer networkPlayer || networkPlayer.PendingTransfer != null || networkPlayer.CharacterEntity == null)
        {
            return false;
        }

        if (IsOpenWorld(player.AssignedShard.ZoneId) && !IsOpenWorld(target.ZoneId))
        {
            networkPlayer.ReturnPoint = new ReturnPoint(player.AssignedShard.ZoneId, networkPlayer.CharacterEntity.Position);
        }

        // Only saves in the open world, so the character's zone in RIN stays the one it came from
        networkPlayer.SaveSession();
        networkPlayer.PendingTransfer = new Pending(target, position);
        networkPlayer.NetChannels[ChannelType.Matrix].SendMessage(new ExitZone());
        _logger.Information("Moving {CharacterId:X} from zone {FromZone} to {ShardId:X16} of zone {ToZone}", player.CharacterId, player.AssignedShard.ZoneId, target.InstanceId, target.ZoneId);
        return true;
    }

    /// <summary>
    ///     Takes a player in an instance back to the open world spot they left it from, or to the spawn point of the
    ///     server's zone when they didn't come from one, e.g. after logging in there. False in the open world, where the
    ///     client's "Leave Zone" is disabled as well, and while a move is still going on. The arrival dialog plays once
    ///     the player spawned there.
    /// </summary>
    public static bool TryReturnToOpenWorld(INetworkPlayer player, uint arrivalDialog = 0)
    {
        if (player is not NetworkPlayer networkPlayer || networkPlayer.CharacterEntity == null || networkPlayer.PendingTransfer != null
            || IsOpenWorld(networkPlayer.AssignedShard.ZoneId))
        {
            return false;
        }

        var back = networkPlayer.ReturnPoint ?? new ReturnPoint(Shards.DefaultShard.ZoneId, DataUtils.GetZone(Shards.DefaultShard.ZoneId).POIs["spawn"]);
        networkPlayer.ReturnPoint = null;
        networkPlayer.ArrivalDialog = arrivalDialog;

        // The zone's shard may still have to load its collision, which takes a while, so not on this shard's thread
        var source = networkPlayer.AssignedShard;
        _ = Task.Run(() =>
        {
            var shard = Shards.GetOrCreateShard(back.ZoneId);
            source.Post(() => TryStart(networkPlayer, shard, back.Position));
        });

        return true;
    }

    /// <summary>Called for ExitZoneAck. False when no move is pending, the ack then just leaves the zone.</summary>
    internal static bool TryComplete(NetworkPlayer player)
    {
        if (player.PendingTransfer is not { } pending)
        {
            return false;
        }

        player.PendingTransfer = null;
        var characterId = player.CharacterId;
        if (!LoginService.ReserveCharacter(characterId))
        {
            // A login of the character on another connection holds it, and would find it on no shard during the move
            player.Close("another login of the character is under way");
            return true;
        }

        // This runs in the middle of the source shard's network tick, whose rest still belongs to the zone the player
        // leaves. The target takes the client once the source let go of it, on its own thread, or both threads would
        // work on the client's channels.
        var source = player.AssignedShard;
        var target = pending.Target;
        var accountId = (long)player.PlayerId;
        var characterGuid = player.CharacterId + (byte)GuidService.AdditionalTypes.Character;
        source.Post(() =>
        {
            try
            {
                source.MigrateOut(player);
            }
            catch
            {
                LoginService.ReleaseCharacter(characterId);
                player.Close("its move to another shard failed");
                throw;
            }

            player.CharacterEntity = null;
            target.Post(() =>
            {
                try
                {
                    if (player.NetClosedAt == null)
                    {
                        target.TransferIn(player);
                    }
                }
                catch
                {
                    // On no shard nothing would tick the client or time it out
                    player.Close("its move to another shard failed");
                    throw;
                }
                finally
                {
                    // From here on the login checks find the client on the target shard
                    LoginService.ReleaseCharacter(characterId);
                }

                if (player.NetClosedAt != null)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var data = await LoginService.RetrieveCharacterAsync(characterGuid);
                        target.EventBus.Enqueue(new CharacterDataFetchedEvent(player, data, accountId, pending.Position));
                    }
                    catch (Exception e)
                    {
                        _logger.Error(e, "Couldn't move {CharacterId:X} to zone {ZoneId}", player.CharacterId, target.ZoneId);
                        target.Post(() => player.Close("instance transfer failed"));
                    }
                });
            });
        });

        return true;
    }

    private static bool IsOpenWorld(uint zoneId) => DataUtils.TryGetZone(zoneId, out var zone) && zone.IsOpenWorld;

    public sealed record Pending(IShard Target, Vector3 Position);

    /// <summary>The open world spot a player left for an instance, where leaving the instance takes them back.</summary>
    public sealed record ReturnPoint(uint ZoneId, Vector3 Position);
}

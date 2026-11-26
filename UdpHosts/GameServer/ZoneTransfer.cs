using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using GameServer.Data;
using GameServer.GRPC;
using GameServer.Protocol;
using GameServer.Test;
using Serilog;
using Serilog.Events;

namespace GameServer;

/// <summary>
///     Moves a player to another zone. The zone is saved as the character's last zone and the connection closed;
///     the client then fetches a new ticket and logs in again, which puts the character in that zone's shard.
/// </summary>
public static class ZoneTransfer
{
    private static readonly ILogger _logger = Log.ForContext(typeof(ZoneTransfer));
    private static readonly ConcurrentDictionary<ulong, byte> _pending = new();
    private static readonly ConcurrentDictionary<ulong, byte> _arrivals = new();

    private static readonly Dictionary<uint, uint> _transitDropshipZones = new()
    {
        [2414] = 1030, // Transit to Sertao
        [3088] = 162, // Transit to Devil's Tusk
    };

    public static void BoardTransitDropship(INetworkPlayer player, uint deployableType)
    {
        if (_transitDropshipZones.TryGetValue(deployableType, out var zoneId) && !TryStart(player, zoneId, out var refusal))
        {
            player.SendDebugChat(refusal);
        }
    }

    public static bool TryStart(INetworkPlayer player, uint zoneId, out string refusal)
    {
        refusal = Validate(player, zoneId, out var zone);
        if (refusal != null)
        {
            return false;
        }

        if (!_pending.TryAdd(player.CharacterId, 0))
        {
            refusal = "A transfer is already in progress";
            return false;
        }

        _ = TransferAsync(player, zone);
        return true;
    }

    public static bool ConsumeArrival(ulong characterId)
    {
        return _arrivals.TryRemove(characterId, out _);
    }

    private static string Validate(INetworkPlayer player, uint zoneId, out Zone zone)
    {
        zone = null;
        var character = player.CharacterEntity;

        if (character == null || player.CurrentZone == null)
        {
            return "You aren't in a zone yet";
        }

        if (!DataUtils.TryGetZone(zoneId, out zone))
        {
            return $"Zone {zoneId} isn't known";
        }

        if (!zone.IsOpenWorld)
        {
            return $"{zone.Name} is an instance and can't be travelled to";
        }

        if (zone.ID == player.CurrentZone.ID)
        {
            return $"You are already in {zone.Name}";
        }

        if (!character.Alive)
        {
            return "You can't travel while dead";
        }

        if (character.IsAttached)
        {
            return "You can't travel from a vehicle or turret";
        }

        return null;
    }

    private static async Task TransferAsync(INetworkPlayer player, Zone zone)
    {
        // No save may put the old zone back over the new one, neither while RIN takes the transfer nor on the
        // disconnect that follows, and the playtime goes with the transfer
        player.SessionSaved = true;
        var transferred = false;
        try
        {
            // RIN identifies characters by the full guid, which has the character type in its last byte
            var characterGuid = player.CharacterId + (byte)GuidService.AdditionalTypes.Character;
            var timePlayed = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - player.PlayedSince;

            if (!await GRPCService.TransferCharacterAsync(characterGuid, zone.ID, 0, timePlayed))
            {
                _logger.Error("RIN didn't save the transfer of {CharacterId:X} to zone {ZoneId}", player.CharacterId, zone.ID);
                player.SendDebugChat($"Transfer to {zone.Name} failed");
                return;
            }

            transferred = true;
            player.PlayedSince += timePlayed;

            // Friends and army aren't told about a logout that is only the relog of a zone transfer
            player.TransferringZone = true;

            _logger.Information("Transferring {CharacterId:X} to zone {ZoneId}", player.CharacterId, zone.ID);
            _arrivals[player.CharacterId] = 0;
            var close = new AeroMessages.Control.CloseConnection { ShutdownCode = 0 };
            player.NetChannels[ChannelType.Control].SendMessage(close);
        }
        catch (Exception e)
        {
            GRPCService.LogFailure(_logger, LogEventLevel.Error, e, "Couldn't transfer {CharacterId:X} to zone {ZoneId}", player.CharacterId, zone.ID);
            player.SendDebugChat($"Transfer to {zone.Name} failed");
        }
        finally
        {
            if (!transferred)
            {
                player.SessionSaved = false;
            }

            _pending.TryRemove(player.CharacterId, out _);
        }
    }
}

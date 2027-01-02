using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AeroMessages.GSS.Character.Event;
using GameServer.GRPC;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.dbcharacter;
using Serilog;
using Serilog.Events;
using Shared.Content.Progression;
using GrpcReputationResponse = GrpcGameServerAPIClient.CharacterReputationResponse;

namespace GameServer.Data;

/// <summary>
///     A character's standing with every faction, and what of it the client and RIN haven't heard of yet.
///     Only used on the thread of the player's shard.
/// </summary>
public class CharacterReputation
{
    private static readonly ILogger _logger = Log.ForContext<CharacterReputation>();

    // The last save of every character, the next load has to wait for it
    private static readonly ConcurrentDictionary<ulong, Task> _saves = new();

    private readonly ulong _characterGuid;
    private readonly Dictionary<uint, int> _standings = [];
    private readonly Dictionary<uint, double> _carry = [];
    private readonly HashSet<uint> _unsent = [];
    private readonly HashSet<uint> _unsaved = [];

    // False when RIN couldn't tell what is saved, saving would then replace it with what was earned from the start value
    private bool _persisted;

    public CharacterReputation(ulong characterGuid)
    {
        _characterGuid = characterGuid;
    }

    public static Task SavedAsync(ulong characterGuid) => _saves.GetValueOrDefault(characterGuid, Task.CompletedTask);

    public int Get(uint factionId)
    {
        return _standings.TryGetValue(factionId, out var points) ? points : SDBInterface.GetFaction(factionId)?.StartingReputation ?? 0;
    }

    /// <param name="response">The saved standings, or null when they could not be fetched</param>
    public void LoadRemote(GrpcReputationResponse response)
    {
        if (response == null)
        {
            return;
        }

        foreach (var standing in response.Standings)
        {
            if (SDBInterface.GetFaction(standing.FactionId) is { } faction)
            {
                _standings[faction.Id] = Math.Clamp(standing.Points, faction.MinReputation, faction.MaxReputation);
            }
        }

        _persisted = true;
    }

    public void Add(Faction faction, int points)
    {
        var current = Get(faction.Id);
        var next = ReputationRules.Add(current, points, faction.MinReputation, faction.MaxReputation);

        if (next == current)
        {
            return;
        }

        _standings[faction.Id] = next;
        _unsent.Add(faction.Id);
        _unsaved.Add(faction.Id);
        _logger.Debug("Reputation of {CharacterId:X16} with faction {Faction}: {Old} -> {New}", _characterGuid, faction.Id, current, next);
    }

    /// <summary>A faction's share of a change to another one, which is often less than a point.</summary>
    public void AddShare(Faction faction, float amount)
    {
        var carry = _carry.GetValueOrDefault(faction.Id);
        var whole = ReputationRules.Whole(amount, ref carry);
        _carry[faction.Id] = carry;

        if (whole != 0)
        {
            Add(faction, whole);
        }
    }

    /// <summary>Every faction, for a client that has loaded in.</summary>
    public FactionReputationUpdate BuildSnapshot()
    {
        _unsent.Clear();

        return new FactionReputationUpdate
        {
            Data = [.. SDBInterface.GetFactions().Where(f => f.Id is > 0 and <= byte.MaxValue).OrderBy(f => f.Id).Select(f => ToData(f.Id))],
            HideUiNotification = 1,
        };
    }

    /// <summary>The factions that changed since the client was last told, or null when none did.</summary>
    public FactionReputationUpdate TakeChanges()
    {
        if (_unsent.Count == 0)
        {
            return null;
        }

        var update = new FactionReputationUpdate { Data = [.. _unsent.Order().Select(ToData)], HideUiNotification = 0 };
        _unsent.Clear();
        return update;
    }

    /// <summary>Writes the changed factions to RIN.</summary>
    public void Save(INetworkPlayer player)
    {
        if (!_persisted || _unsaved.Count == 0)
        {
            return;
        }

        var standings = _unsaved.Select(id => (id, _standings[id])).ToList();
        _unsaved.Clear();

        var previous = SavedAsync(_characterGuid);
        _saves[_characterGuid] = SaveAsync(previous, standings, player);
    }

    // The message types the points as unsigned, standings below zero go out as the same four bytes
    private FactionReputationData ToData(uint factionId) => new() { FactionId = (byte)factionId, Points = unchecked((uint)Get(factionId)) };

    private async Task SaveAsync(Task previous, List<(uint FactionId, int Points)> standings, INetworkPlayer player)
    {
        // In order, so an older standing can't land on top of a newer one
        await previous;

        var saved = false;
        try
        {
            saved = await GRPCService.SaveCharacterReputationAsync(_characterGuid, standings);
            if (!saved)
            {
                _logger.Warning("RIN couldn't save the reputation of {CharacterId:X16}", _characterGuid);
            }
        }
        catch (Exception e)
        {
            GRPCService.LogFailure(_logger, LogEventLevel.Warning, e, "Could not save the reputation of {CharacterId:X16} over GRPC", _characterGuid);
        }

        if (!saved)
        {
            // Tried again with the next save, if the player is still here then
            var shard = player.AssignedShard;
            shard.Post(() => _unsaved.UnionWith(standings.Select(s => s.FactionId)));
        }
    }
}

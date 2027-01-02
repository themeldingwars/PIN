using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GameServer.GRPC;
using Serilog;
using Serilog.Events;
using Shared.Content.Achievements;
using GrpcAchievementsResponse = GrpcGameServerAPIClient.CharacterAchievementsResponse;

namespace GameServer.Data;

/// <summary>
///     The achievement progress of a character and its saving to RIN. Only used on the thread of the player's shard.
/// </summary>
public class CharacterAchievements
{
    private static readonly ILogger _logger = Log.ForContext<CharacterAchievements>();

    // The last save of every character, the next load has to wait for it
    private static readonly ConcurrentDictionary<ulong, Task> _saves = new();

    private readonly ulong _characterGuid;

    public CharacterAchievements(ulong characterGuid)
    {
        _characterGuid = characterGuid;
    }

    public AchievementProgress Progress { get; } = new();

    public KillBurstTracker KillBursts { get; } = new();

    /// <summary>False when RIN couldn't tell what is saved, then nothing gets saved over it.</summary>
    public bool Persisted { get; private set; }

    public static Task SavedAsync(ulong characterGuid) => _saves.GetValueOrDefault(characterGuid, Task.CompletedTask);

    /// <param name="response">The saved progress, or null when it could not be fetched</param>
    public void LoadRemote(GrpcAchievementsResponse response)
    {
        if (response == null)
        {
            return;
        }

        Progress.Load(response.Completed.Select(a => (a.AchievementId, a.CompletedAt)), response.Counters.Select(c => (c.Name, c.Value)));
        Persisted = true;
    }

    /// <summary>Writes what changed to RIN.</summary>
    public void Save(INetworkPlayer player)
    {
        if (!Persisted || !Progress.HasChanges)
        {
            return;
        }

        var (completed, counters) = Progress.TakeChanges();
        var previous = SavedAsync(_characterGuid);
        _saves[_characterGuid] = SaveAsync(previous, completed, counters, player);
    }

    private async Task SaveAsync(Task previous, List<(uint Id, uint Time)> completed, List<(string Counter, uint Value)> counters, INetworkPlayer player)
    {
        await previous;

        var saved = false;
        try
        {
            saved = await GRPCService.SaveCharacterAchievementsAsync(_characterGuid, completed, counters);
            if (!saved)
            {
                _logger.Warning("RIN couldn't save the achievements of {CharacterId:X16}", _characterGuid);
            }
        }
        catch (Exception e)
        {
            GRPCService.LogFailure(_logger, LogEventLevel.Warning, e, "Could not save the achievements of {CharacterId:X16} over GRPC", _characterGuid);
        }

        if (!saved)
        {
            // Tried again with the next save, if the player is still here then
            var shard = player.AssignedShard;
            shard.Post(() => Progress.PutBack(completed, counters));
        }
    }
}

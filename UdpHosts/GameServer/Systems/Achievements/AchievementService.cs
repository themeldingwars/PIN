using System;
using System.Linq;
using AeroMessages.GSS.Generic;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Turret;
using GameServer.Entities.Vehicle;
using GameServer.Protocol;
using GameServer.StaticDB;
using GameServer.Systems.CharacterLifecycle;
using GameServer.Systems.SystemEvents;
using Serilog;
using Shared.Content.Achievements;

namespace GameServer.Systems.Achievements;

/// <summary>
///     The achievements: counts towards the ones of <see cref="AchievementCatalog"/>, tells the client what is done
///     with its points, and saves the progress in batches.
/// </summary>
public class AchievementService
{
    public const ulong SaveIntervalMs = 30_000;

    private const byte _lgvClass = 1;
    private const byte _mgvClass = 5;

    // MissionStatusChanged.Status of a finished mission
    private const byte _finished = 3;

    private static readonly ILogger _logger = Log.ForContext<AchievementService>();

    private readonly IShard _shard;
    private ulong _nextSaveAt;

    public AchievementService(IShard shard, IEventBus eventBus)
    {
        _shard = shard;
        eventBus.Subscribe<CharacterDiedEvent>(OnCharacterDied);
        eventBus.Subscribe<CharacterRevivedEvent>(OnCharacterRevived);
        eventBus.Subscribe<DeployableDestroyedEvent>(OnDeployableDestroyed);
    }

    private static uint Now => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>Counts something a player did once.</summary>
    public void Count(INetworkPlayer player, string counter)
    {
        if (player?.Achievements is { } achievements && player.CharacterEntity != null)
        {
            Unlock(player, achievements.Progress.Add(counter, Now));
        }
    }

    public void OnFrameLevel(INetworkPlayer player, uint chassisId, uint level)
    {
        if (player?.Achievements is not { } achievements || player.CharacterEntity == null)
        {
            return;
        }

        Unlock(player, achievements.Progress.Raise(AchievementCatalog.FrameLevel, level, Now));
        Unlock(player, achievements.Progress.Raise(AchievementCatalog.FrameLevelOf(chassisId), level, Now));
    }

    /// <summary>Looks at the Elite ranks of all battleframes together.</summary>
    public void OnEliteRanks(INetworkPlayer player)
    {
        if (player?.Achievements is not { } achievements || player.CharacterEntity == null)
        {
            return;
        }

        var ranks = (uint)Math.Min(player.Battleframes.All.Values.Sum(frame => (long)frame.EliteLevel), uint.MaxValue);
        Unlock(player, achievements.Progress.Raise(AchievementCatalog.EliteRanks, ranks, Now));
    }

    /// <summary>A vehicle was called down, only ground vehicles count.</summary>
    public void OnVehicleCalldown(INetworkPlayer player, ushort vehicleId)
    {
        switch (SDBInterface.GetVehicleInfo(vehicleId)?.VehicleClass)
        {
            case _lgvClass:
                Count(player, AchievementCatalog.LgvCalldowns);
                break;
            case _mgvClass:
                Count(player, AchievementCatalog.MgvCalldowns);
                break;
        }
    }

    /// <summary>
    ///     Tells a client that has loaded in what is done. Battleframes that were levelled before count now.
    /// </summary>
    public void SendSnapshot(INetworkPlayer player)
    {
        // Without the saved progress this would unlock the same ones again at every login
        if (player.Achievements.Persisted)
        {
            foreach (var frame in player.Battleframes.All.Values.Where(frame => !frame.Placeholder).ToList())
            {
                OnFrameLevel(player, frame.ChassisId, frame.Level);
            }

            OnEliteRanks(player);
        }

        SendDone(player);
    }

    /// <summary>Answers the client's request for the whole list.</summary>
    public void SendAll(INetworkPlayer player)
    {
        if (player?.Achievements is not { } achievements)
        {
            return;
        }

        var data = SDBInterface.GetAchievements()
                               .OrderBy(mission => mission.Id)
                               .Select(mission => new AchievementData
                               {
                                   AchievementId = mission.Id,
                                   Completed = (byte)(achievements.Progress.Completed.ContainsKey(mission.Id) ? 1 : 0),
                               })
                               .ToArray();

        Send(player, new AeroMessages.GSS.Generic.Achievements { Data = data });
        SendDone(player);
    }

    /// <summary>Answers a question about one achievement. Progress of an unfinished one isn't sent.</summary>
    public void SendStatus(INetworkPlayer player, uint achievementId)
    {
        if (player?.Achievements?.Progress.Completed.ContainsKey(achievementId) == true)
        {
            Send(player, new MissionStatusChanged { MissionId = achievementId, Status = _finished });
        }
    }

    public void Tick(ulong currentTime)
    {
        if (currentTime < _nextSaveAt)
        {
            return;
        }

        _nextSaveAt = currentTime + SaveIntervalMs;

        foreach (var player in _shard.Clients.Values)
        {
            player.Achievements?.Save(player);
        }
    }

    private static INetworkPlayer ResolvePlayer(IEntity source)
    {
        return source switch
        {
            CharacterEntity character when character.IsPlayerControlled => character.Player,
            VehicleEntity vehicle when vehicle.IsPlayerControlled => vehicle.ControllingPlayer,
            TurretEntity turret when turret.IsPlayerControlled => turret.ControllingPlayer,
            DeployableEntity deployable => deployable.IsPlayerOwned ? deployable.Player : deployable.Owner?.Player,
            _ => null,
        };
    }

    private void OnCharacterDied(CharacterDiedEvent evt)
    {
        var victim = evt.Target;

        if (victim.IsPlayerControlled || ResolvePlayer(evt.Source) is not { Achievements: { } achievements } player)
        {
            return;
        }

        var monster = SDBInterface.GetMonster(victim.StaticInfo.CharacterTypeId);

        if (monster == null)
        {
            return;
        }

        foreach (var counter in AchievementCatalog.KillCounters(monster.FactionId, SDBInterface.GetMonsterItemTags(monster.Id)))
        {
            Count(player, counter);
        }

        // Only enemies make a burst, not friendly or neutral creatures
        if (SDBInterface.GetFaction(monster.FactionId) is { DefaultStance: < 0 } && achievements.KillBursts.Kill(_shard.CurrentTime))
        {
            Count(player, AchievementCatalog.KillBursts);
        }
    }

    private void OnCharacterRevived(CharacterRevivedEvent evt)
    {
        // There are no squads yet, so every other player counts as not in the squad
        if (evt.Target.IsPlayerControlled && evt.Reviver is CharacterEntity { IsPlayerControlled: true } reviver && reviver != evt.Target)
        {
            Count(reviver.Player, AchievementCatalog.Revives);
        }
    }

    private void OnDeployableDestroyed(DeployableDestroyedEvent evt)
    {
        if (AchievementCatalog.DeployableCounter(evt.Target.Type) is { } counter)
        {
            Count(ResolvePlayer(evt.Source), counter);
        }
    }

    private void Unlock(INetworkPlayer player, System.Collections.Generic.IReadOnlyList<uint> completed)
    {
        if (completed.Count == 0)
        {
            return;
        }

        foreach (var id in completed)
        {
            _logger.Information("{Player} completed achievement {AchievementId}", player.CharacterEntity, id);
            Send(player, new AchievementUnlocked { AchievementId = id });
        }

        SendDone(player);

        // Rare, so it doesn't wait for the next batch
        player.Achievements.Save(player);
    }

    // What the window shows as done, with the date, and the points
    private void SendDone(INetworkPlayer player)
    {
        var completed = player.Achievements.Progress.Completed.OrderBy(pair => pair.Key).ToList();

        foreach (var (id, _) in completed)
        {
            Send(player, new MissionStatusChanged { MissionId = id, Status = _finished });
        }

        Send(player, new MissionCompletionCounts
        {
            Data = [.. completed.Select(pair => new MissionCompletionCountsData { MissionId = pair.Key, Count = 1, CompletionTimeEpoch = pair.Value })],
            Type = "achievements",
        });

        var points = completed.Sum(pair => (long)(SDBInterface.GetMission(pair.Key)?.Points ?? 0));
        Send(player, new TotalAchievementPoints { Points = (uint)points });
    }

    private void Send<T>(INetworkPlayer player, T message)
        where T : class, Aero.Gen.IAero
    {
        // Generic messages go to the zone, like the chat
        player.NetChannels[ChannelType.ReliableGss].SendMessage(message, _shard.InstanceId);
    }
}

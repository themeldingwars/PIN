using System;
using System.Collections.Generic;
using System.Linq;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Event;
using GameServer.Data;
using GameServer.Enums;
using GameServer.Protocol;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.dbelitelevels;
using GameServer.Systems.Aptitude;
using Serilog;

namespace GameServer.Systems.Progression;

public class EliteService
{
    public const uint XpPerLevel = 250_000;
    public const uint XpPerLevelLinear = 50_000;
    public const uint XpPerLevelQuadratic = 200;
    public const uint LevelsPerRare = 10;
    public const uint AwardFrameMinLevel = 10;
    public const uint RevertCost = 100;
    public const uint RerollCost = 5;
    public const int AwardChoices = 6;

    private const uint _commonTableId = 113;
    private const uint _rareTableId = 114;
    private const uint _statCategory = 1;
    private const uint _itemCategory = 2;
    private const uint _rankUpEffectId = 13238;

    private static readonly ILogger _logger = Log.ForContext<EliteService>();

    private readonly IShard _shard;
    private readonly Random _rng = new();

    public EliteService(IShard shard)
    {
        _shard = shard;
    }

    public static ulong GetRankCost(uint rank)
    {
        ulong steps = rank >= 1 ? rank - 1 : 0;
        return XpPerLevel + (steps * (XpPerLevelLinear + (XpPerLevelQuadratic * steps)));
    }

    public void AddXp(INetworkPlayer player, uint chassisId, ulong xp)
    {
        if (xp == 0)
        {
            return;
        }

        var frame = player.Battleframes.GetOrAdd(chassisId);
        frame.CurrentEliteXp += xp;
        frame.LifetimeEliteXp += xp;

        var ranks = 0u;
        while (frame.CurrentEliteXp >= GetRankCost(frame.EliteLevel))
        {
            frame.CurrentEliteXp -= GetRankCost(frame.EliteLevel);
            frame.EliteLevel++;
            frame.ElitePoints++;
            ranks++;
        }

        if (ranks == 0)
        {
            player.NetChannels[ChannelType.ReliableGss].SendMessage(new EliteLevels_IncreaseXp { XP = (uint)Math.Min(frame.CurrentEliteXp, uint.MaxValue) }, player.CharacterEntity.EntityId);
            player.Battleframes.PersistElite(chassisId);
            return;
        }

        _logger.Information("{Character} reached elite rank {Rank} on frame {ChassisId}, {Points} points", player.CharacterEntity, frame.EliteLevel, chassisId, frame.ElitePoints);

        OnRankChanged(player, frame);
        ApplyRankUpEffect(player);
    }

    public void SetRank(INetworkPlayer player, uint chassisId, uint rank, ulong xp)
    {
        var frame = player.Battleframes.GetOrAdd(chassisId);
        var spent = SpentPoints(frame);
        var previous = frame.EliteLevel;

        frame.EliteLevel = rank;
        frame.CurrentEliteXp = Math.Min(xp, GetRankCost(rank) - 1);
        frame.ElitePoints = rank > spent ? rank - spent : 0;

        if (rank < previous || frame.ElitePoints == 0)
        {
            frame.AvailableUpgrades.Clear();
        }

        OnRankChanged(player, frame);

        if (rank > previous)
        {
            ApplyRankUpEffect(player);
        }
    }

    public void SetPoints(INetworkPlayer player, uint chassisId, uint points)
    {
        var frame = player.Battleframes.GetOrAdd(chassisId);
        frame.ElitePoints = points;

        if (points == 0)
        {
            frame.AvailableUpgrades.Clear();
        }
        else if (frame.AvailableUpgrades.Count == 0)
        {
            Roll(player, frame);
        }

        player.NetChannels[ChannelType.ReliableGss].SendMessage(new EliteLevels_UnusedPointsChanged { ElitePoints = points }, player.CharacterEntity.EntityId);
        SendRerollCompleted(player, frame);
        player.Battleframes.PersistElite(frame.ChassisId);
        player.Battleframes.PersistAvailableUpgrades(frame.ChassisId);
    }

    public void SelectAward(INetworkPlayer player, uint index)
    {
        var frame = CurrentFrame(player);

        if (frame == null || frame.ElitePoints == 0 || index < 1 || index > frame.AvailableUpgrades.Count)
        {
            _logger.Debug("{Character} selected elite award {Index}, which is not on offer ({Count} offered, {Points} points)", player.CharacterEntity, index, frame?.AvailableUpgrades.Count ?? 0, frame?.ElitePoints ?? 0);
            SendUpgradesChanged(player, frame, false);
            return;
        }

        var award = frame.AvailableUpgrades[(int)index - 1];

        if (!Grant(player, frame, award))
        {
            SendUpgradesChanged(player, frame, false);
            return;
        }

        frame.ElitePoints--;
        frame.AvailableUpgrades.Clear();

        if (frame.ElitePoints > 0)
        {
            Roll(player, frame);
        }

        if (award.Category == _statCategory)
        {
            player.CharacterEntity.ApplyLoadout(player.CharacterEntity.CurrentLoadout);
            player.Battleframes.PersistUpgrades(frame.ChassisId);
        }

        SendUpgradesChanged(player, frame, true);
        SendRerollCompleted(player, frame);
        player.Battleframes.PersistElite(frame.ChassisId);
        player.Battleframes.PersistAvailableUpgrades(frame.ChassisId);
    }

    public void Reroll(INetworkPlayer player)
    {
        var frame = CurrentFrame(player);

        if (frame == null || frame.ElitePoints == 0)
        {
            SendRerollCompleted(player, frame, false);
            return;
        }

        Roll(player, frame);
        SendRerollCompleted(player, frame);
        player.Battleframes.PersistAvailableUpgrades(frame.ChassisId);
    }

    public void Revert(INetworkPlayer player)
    {
        var frame = CurrentFrame(player);

        if (frame == null)
        {
            SendUpgradesChanged(player, null, false);
            return;
        }

        frame.ElitePoints += SpentPoints(frame);
        frame.PreviousUpgrades.Clear();

        if (frame.ElitePoints > 0)
        {
            Roll(player, frame);
        }

        player.CharacterEntity.ApplyLoadout(player.CharacterEntity.CurrentLoadout);
        SendUpgradesChanged(player, frame, true);
        SendRerollCompleted(player, frame);
        player.Battleframes.PersistUpgrades(frame.ChassisId);
        player.Battleframes.PersistElite(frame.ChassisId);
        player.Battleframes.PersistAvailableUpgrades(frame.ChassisId);
    }

    public void SendUpgradesChanged(INetworkPlayer player, BattleframeProgression frame, bool success)
    {
        player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new EliteLevels_UpgradesChanged
            {
                ElitePoints = frame?.ElitePoints ?? 0,
                PreviousUpgrades = ToPreviousInfo(frame),
                Success = (byte)(success ? 1 : 0),
            },
            player.CharacterEntity.EntityId);
    }

    public void SendInitAll(INetworkPlayer player, uint currentChassisId)
    {
        var frames = player.Battleframes.All.Values.Where(frame => !frame.Placeholder || frame.ChassisId == currentChassisId).ToList();

        if (frames.All(frame => frame.ChassisId != currentChassisId))
        {
            frames.Add(player.Battleframes.GetOrAdd(currentChassisId));
        }

        player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new EliteLevels_InitAllFrames
            {
                CurrentFrame_Id = currentChassisId,
                Frames = [.. frames.Select(frame => new EliteFrameInfoAll
                {
                    ChassisId_1 = frame.ChassisId,
                    ChassisId_2 = frame.ChassisId,
                    EliteRank = frame.EliteLevel,
                    EliteXP = (uint)Math.Min(frame.CurrentEliteXp, uint.MaxValue),
                    ElitePoints = frame.ElitePoints,
                    AvailableUpgrades = ToAvailableInfo(frame),
                    PreviousUpgrades = ToPreviousInfo(frame),
                })],
            },
            player.CharacterEntity.EntityId);

        player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new EliteLevels_Initialized_Info
            {
                LevelsPerRare = LevelsPerRare,
                AwardFrameMinLevel = AwardFrameMinLevel,
                RevertCost = RevertCost,
                RerollCost = RerollCost,
            },
            player.CharacterEntity.EntityId);
    }

    public void SendInitFrame(INetworkClient client, IPlayer player, uint chassisId)
    {
        var frame = player.Battleframes.GetOrAdd(chassisId);

        client.NetChannels[ChannelType.ReliableGss].SendMessage(
            new EliteLevels_InitFrame
            {
                Frame = new EliteFrameInfoSingle
                {
                    ChassisId = chassisId,
                    EliteRank = frame.EliteLevel,
                    EliteXP = (uint)Math.Min(frame.CurrentEliteXp, uint.MaxValue),
                    ElitePoints = frame.ElitePoints,
                    AvailableUpgrades = ToAvailableInfo(frame),
                    PreviousUpgrades = ToPreviousInfo(frame),
                },
            },
            player.CharacterEntity.EntityId);
    }

    private static uint SpentPoints(BattleframeProgression frame) => (uint)frame.PreviousUpgrades.Sum(upgrade => upgrade.Count);

    private static BattleframeProgression CurrentFrame(INetworkPlayer player)
    {
        var chassisId = player.CharacterEntity?.CurrentLoadout?.ChassisID ?? 0;
        return chassisId != 0 ? player.Battleframes.Get(chassisId) : null;
    }

    private static EliteAvailableUpgradeInfo[] ToAvailableInfo(BattleframeProgression frame)
    {
        return [.. (frame?.AvailableUpgrades ?? []).Select(upgrade => new EliteAvailableUpgradeInfo
        {
            UpgradeId = upgrade.UpgradeId,
            Category = upgrade.Category,
            StatValue = upgrade.StatValue,
            AdditionalInfo = upgrade.ItemSdbId.HasValue ? [upgrade.Count ?? 0, upgrade.ItemSdbId.Value] : upgrade.Count.HasValue ? [upgrade.Count.Value] : [],
            LocalizationId = upgrade.LocalizationId,
        })];
    }

    private static ElitePreviousUpgradeInfo[] ToPreviousInfo(BattleframeProgression frame)
    {
        return [.. (frame?.PreviousUpgrades ?? []).Select(upgrade => new ElitePreviousUpgradeInfo { UpgradeId = upgrade.UpgradeId, Count = upgrade.Count })];
    }

    private static BattleframeAvailableUpgrade? ToAward(BattleframeProgression frame, EliteLevelsSelectionTable selection, uint index)
    {
        if (selection.UpgradeCategory == _statCategory)
        {
            var upgrade = SDBInterface.GetEliteLevelsUpgrade(selection.UpgradeId);
            var entries = upgrade != null ? SDBInterface.GetEliteLevelsTableEntries(upgrade.TableId) : [];

            if (entries.Length == 0)
            {
                return null;
            }

            var taken = frame.PreviousUpgrades.FirstOrDefault(previous => previous.UpgradeId == upgrade.Id).Count;

            if (taken >= EliteBonuses.GetMaxLevel(upgrade))
            {
                return null;
            }

            var next = entries[Math.Min((int)taken, entries.Length - 1)];
            return new BattleframeAvailableUpgrade(index, upgrade.Id, _statCategory, next, 1, null, upgrade.NameId);
        }

        if (selection.UpgradeCategory == _itemCategory)
        {
            var item = SDBInterface.GetEliteLevelsItem(selection.UpgradeId);

            if (item == null || item.Amount == 0 || SDBInterface.GetRootItem(item.SdbId) == null)
            {
                return null;
            }

            return new BattleframeAvailableUpgrade(index, item.Id, _itemCategory, 0, item.Amount, item.SdbId, item.NameId);
        }

        return null;
    }

    private void OnRankChanged(INetworkPlayer player, BattleframeProgression frame)
    {
        if (frame.ElitePoints > 0 && frame.AvailableUpgrades.Count == 0)
        {
            Roll(player, frame);
        }

        var character = player.CharacterEntity;

        if (character.CurrentLoadout?.ChassisID == frame.ChassisId)
        {
            player.Battleframes.ApplyFrameProgression(character, frame.ChassisId);
        }

        player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new EliteLevels_IncreaseLevel
            {
                EliteXP = (uint)Math.Min(frame.CurrentEliteXp, uint.MaxValue),
                EliteRank = frame.EliteLevel,
                AvailableUpgrades = ToAvailableInfo(frame),
                ElitePoints = frame.ElitePoints,
            },
            character.EntityId);

        player.Battleframes.PersistElite(frame.ChassisId);
        player.Battleframes.PersistAvailableUpgrades(frame.ChassisId);
        _shard.Achievements.OnEliteRanks(player);
    }

    private void ApplyRankUpEffect(INetworkPlayer player)
    {
        if (SDBInterface.GetStatusEffectData(_rankUpEffectId) == null)
        {
            return;
        }

        _shard.Abilities.DoApplyEffect(_rankUpEffectId, player.CharacterEntity, new Context(_shard, player.CharacterEntity) { InitTime = _shard.CurrentTime });
    }

    private void Roll(INetworkPlayer player, BattleframeProgression frame)
    {
        var tableId = frame.EliteLevel > 0 && frame.EliteLevel % LevelsPerRare == 0 ? _rareTableId : _commonTableId;
        var candidates = SDBInterface.GetEliteLevelsSelections(tableId)
            .Where(selection => selection.Random > 0)
            .Select(selection => (selection, award: ToAward(frame, selection, 0)))
            .Where(pair => pair.award.HasValue)
            .ToList();

        var awards = new List<BattleframeAvailableUpgrade>();

        while (awards.Count < AwardChoices && candidates.Count > 0)
        {
            var total = candidates.Sum(pair => (long)pair.selection.Random);
            var roll = _rng.NextInt64(total);
            var pick = candidates.Count - 1;

            for (var i = 0; i < candidates.Count; i++)
            {
                roll -= candidates[i].selection.Random;

                if (roll < 0)
                {
                    pick = i;
                    break;
                }
            }

            awards.Add(candidates[pick].award.Value with { UpgradeIndex = (uint)awards.Count });
            candidates.RemoveAt(pick);
        }

        frame.AvailableUpgrades = awards;

        _logger.Debug("Rolled {Count} elite awards from table {TableId} for {Character} at rank {Rank}: {Awards}", awards.Count, tableId, player.CharacterEntity, frame.EliteLevel, string.Join(", ", awards.Select(award => $"{award.Category}:{award.UpgradeId}")));
    }

    private bool Grant(INetworkPlayer player, BattleframeProgression frame, BattleframeAvailableUpgrade award)
    {
        if (award.Category == _statCategory)
        {
            var taken = frame.PreviousUpgrades.FindIndex(previous => previous.UpgradeId == award.UpgradeId);

            if (taken >= 0)
            {
                frame.PreviousUpgrades[taken] = frame.PreviousUpgrades[taken] with { Count = frame.PreviousUpgrades[taken].Count + 1 };
            }
            else
            {
                frame.PreviousUpgrades.Add(new BattleframeUpgrade(award.UpgradeId, 1));
            }

            return true;
        }

        if (award.Category == _itemCategory && award.ItemSdbId is { } sdbId && SDBInterface.GetRootItem(sdbId) is { } item)
        {
            var amount = award.Count ?? 1;

            if (((ItemFlags)item.Flags).HasFlag(ItemFlags.Resource))
            {
                player.Inventory.AddResource(sdbId, amount);
            }
            else
            {
                for (var i = 0; i < amount; i++)
                {
                    player.Inventory.CreateItem(sdbId);
                }
            }

            _logger.Information("{Character} took elite award {Amount}x {SdbId}", player.CharacterEntity, amount, sdbId);
            return true;
        }

        _logger.Debug("Elite award {Category}:{UpgradeId} cannot be granted", award.Category, award.UpgradeId);
        return false;
    }

    private void SendRerollCompleted(INetworkPlayer player, BattleframeProgression frame, bool success = true)
    {
        player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new EliteLevels_RerollCompleted
            {
                AvailableUpgrades = ToAvailableInfo(frame),
                Success = (byte)(success ? 1 : 0),
            },
            player.CharacterEntity.EntityId);
    }
}

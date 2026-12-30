using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AeroMessages.Common;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities.Character;
using GameServer.Protocol;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>
///     The reward screens of Crash Down: one per objective after Oilspill is out and after the parts are in, one at the
///     end. The amounts come from a single 1.6 video at level 10, the bonus it showed on top is the player's boost.
/// </summary>
internal static class CrashDownRewards
{
    private const uint TitleObjective = 10293;      // Objective Complete
    private const uint TitleCrashDown = 206518;     // Crash Down
    private const uint TextXp = 11865;
    private const uint TextCopacabana = 417353;
    private const uint TextAccord = 415680;
    private const byte FactionAccord = 1;           // dbcharacter::Faction
    private const byte FactionCopacabana = 20;
    private const int Level = 10;                   // Normal, its subtable's level band is 10 to 10 (Challenge 13, Hardcore 49)

    // Two objective screens of the video paid 22 and 25, the range in between is a guess
    private const uint ObjectiveXp = 4_601;
    private const int ObjectiveCrystiteMin = 22;
    private const int ObjectiveCrystiteMax = 25;
    private const uint ObjectiveTable = 6883;       // dbitems::LootTable, Core Mission 03 - Completion Rewards - Subtable: Normal

    // The table's own Crystite (9 to 22 at this level) is far below the video's, so it's replaced by the video's amount.
    // PIN has no reputation yet, it's only shown.
    private const uint FinalXp = 85_033;
    private const uint FinalCrystite = 267;
    private const uint FinalTable = 6843;           // Core Mission 03 - Completion Rewards - Main Table
    private const uint ReputationCopacabana = 1_544;
    private const uint ReputationAccord = 155;

    private static uint _screens;

    public static void Objective(CrashDown mission)
    {
        foreach (var player in mission.Participants.ToList())
        {
            var crystite = (uint)mission.Random.Next(ObjectiveCrystiteMin, ObjectiveCrystiteMax + 1);
            var items = mission.Shard.Loot.GrantRewards(player, ObjectiveTable, Level);
            Send(mission, player, TitleObjective, ObjectiveXp, crystite, items, []);
        }
    }

    public static void Final(CrashDown mission)
    {
        foreach (var player in mission.Participants.ToList())
        {
            var items = mission.Shard.Loot.GrantRewards(player, FinalTable, Level, CharacterEntity.CrystiteSdbId);
            Send(mission, player, TitleCrashDown, FinalXp, FinalCrystite, items, [(FactionCopacabana, TextCopacabana, ReputationCopacabana), (FactionAccord, TextAccord, ReputationAccord)]);
        }
    }

    // The 1962 reward screen only lists the stats and the items, it ignores the message's XP and reputation. So both go
    // in as stat rows too, the way the 1.6 screen showed them.
    private static void Send(CrashDown mission, INetworkPlayer player, uint title, uint xp, uint crystite, List<RewardInfoData> items, (byte Faction, uint Text, uint Amount)[] reputations)
    {
        var character = player.CharacterEntity;
        var shownXp = mission.Shard.Progression.BoostXp(character, xp);
        mission.Shard.Progression.AwardXp(player, xp);
        if (mission.Shard.Loot.GrantReward(player, CharacterEntity.CrystiteSdbId, crystite, Level) is { } crystiteLine)
        {
            items.Add(crystiteLine);
        }

        var stats = reputations.Select(r => new StatInfo { NameId = r.Text, Type = StatInfo.StatType.NumericValue, Value = r.Amount, StringValue = string.Empty })
            .Append(new StatInfo { NameId = TextXp, Type = StatInfo.StatType.NumericValue, Value = shownXp, StringValue = string.Empty });
        var screen = new DisplayRewards
        {
            IndexId = Interlocked.Increment(ref _screens),
            TitleTextId = title,
            Stats = [.. stats],
            Rewards1 = [.. items],
            Rewards2 = [],
            ResourceTargetId = new EntityId { Backing = 0 },
            ResourceTargetType = 1,
            Experience = shownXp,
            ScreenType = 0,
            DisplayQuality = 6,
            Reputations = [.. reputations.Select(r => new ReputationInfo { FactionId = r.Faction, Amount = r.Amount })],
        };

        player.NetChannels[ChannelType.ReliableGss].SendMessage(screen, character.EntityId);
    }
}

using System.Linq;
using System.Numerics;
using System.Threading;
using AeroMessages.Common;
using AeroMessages.GSS.Character.Event;
using AeroMessages.GSS.Generic;
using GameServer.Protocol;
using ContextFlag = AeroMessages.GSS.AreaVisualData.View.ContextFlag;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>
///     Everyone on board, or the time is up: a fresh dropship takes off with the squad and the mission is over. When
///     the time runs out, those who didn't board come along too, the replay doesn't show that case.
/// </summary>
public sealed class TakeoffStage : CrashDownStage
{
    private const ushort MissionId = 495;       // clientmissions::Mission, the campaign chapter
    private const uint LinePunchIt = 20236;     // Aero: punch it, Oilspill!
    private const long SoundTakeoff = -3980828514;
    private const long SoundTakeoffSecond = -941938502;
    private const long SoundTakeoffThird = 10814;
    private const uint RewardTable = 6843;      // dbitems::LootTable, Core Mission 03 - Completion Rewards - Main Table
    private const int RewardLevel = 10;         // Normal, its subtable's level band is 10 to 10 (Challenge 13, Hardcore 49)
    private const uint TitleMissionComplete = 10292;

    private static uint _rewardScreens;

    public TakeoffStage()
        : base("takeoff")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        mission.Schedule.Clear();
        mission.Say(LinePunchIt);
        mission.Flag?.SetContextFlag(0, new ContextFlag { Id = CrashDown.WreckFlag, Value = 0 });
        mission.Sound(SoundTakeoff);
        mission.Sound(SoundTakeoffSecond, 600);
        mission.Sound(SoundTakeoffThird, 5_200);
        mission.Markers.Clear();
        mission.OutroTimer.Set(v => v.hudtimer_timerProp = null);

        mission.RemoveShip();
        mission.Entities.Remove(mission.Oilspill);
        mission.Entities.Remove(mission.Rivers);
        mission.Oilspill = mission.Rivers = null;
        mission.RemoveSlingshot();

        var takeoff = Content.Takeoff?.Position ?? Vector3.Zero;
        mission.Slingshot = EncounterDropship.Spawn(mission.Shard, CrashDown.OilspillShip, takeoff, Content.Takeoff?.Orientation ?? Quaternion.Identity, CrashDown.StateParked);
        if (mission.Slingshot != null)
        {
            // The dead stay down, they go back to the open world with everyone else
            foreach (var player in mission.Participants.Where(p => p.CharacterEntity.Alive).ToList())
            {
                if (mission.Slingshot.FreeSeats == 0)
                {
                    break;
                }

                mission.Slingshot.Board(player);
            }

            mission.Slingshot.Fly([takeoff, Content.Exit?.Position ?? takeoff + new Vector3(0, 0, 60f)], mission.Now, CrashDown.FlightStepMs, false);
        }

        SendRewards();

        mission.Later(CrashDown.FlightStepMs + 500, () =>
        {
            mission.OutroUntil = 0;
            SendObjectives();
            mission.Slingshot?.Unload(mission.Characters, null);
            mission.Finish();
            foreach (var player in mission.Participants.ToList())
            {
                InstanceTransfer.TryReturnToOpenWorld(player);
            }
        });
    }

    // The table of the 1962 SDB, rolled at the mission's level, so a level 40 player gets level 10 gear too. The rest of
    // the message is copied from the ARES mission screens of the 2016-11-15 capture. Not backed: no XP and the table's
    // own Crystite. Those ARES screens paid about eight times the same Crystite table plus around 5'000 XP, the only
    // Crash Down screen found (1.0, 2014) had no XP.
    private void SendRewards()
    {
        foreach (var player in Mission.Participants.ToList())
        {
            var screen = new DisplayRewards
            {
                IndexId = Interlocked.Increment(ref _rewardScreens),
                TitleTextId = TitleMissionComplete,
                Stats = [],
                Rewards1 = [.. Mission.Shard.Loot.GrantRewards(player, RewardTable, RewardLevel)],
                Rewards2 = [],
                ResourceTargetId = new EntityId { Backing = 0 },
                ResourceTargetType = 1,
                ScreenType = 0,
                DisplayQuality = 6,
                Reputations = [],
            };

            player.NetChannels[ChannelType.ReliableGss].SendMessage(screen, player.CharacterEntity.EntityId);
        }
    }

    // Campaign mission 495: "Travel to Harvester Island and Rescue Oilspill" done, "Return to New Eden" next
    private void SendObjectives()
    {
        Mission.SendAll(new MissionObjectiveUpdated { MissionId = MissionId, ObjectiveIdx = 1, TextObjectiveTitle = "Travel to Harvester Island and Rescue Oilspill", TextObjectiveProgress = "Travel to Harvester Island and Rescue Oilspill", Status = 2, ProgressPct = -1 });
        Mission.SendAll(new MissionObjectiveUpdated { MissionId = MissionId, ObjectiveIdx = 2, TextObjectiveTitle = "Return to New Eden", TextObjectiveProgress = "Return to New Eden", Status = 1, ProgressPct = -1 });
        Mission.Shard.Logger.Information("Crash Down done in instance {Instance}", Mission.Shard.InstanceId);
    }
}

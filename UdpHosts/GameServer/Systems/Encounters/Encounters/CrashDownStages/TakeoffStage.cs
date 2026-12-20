using System.Linq;
using System.Numerics;
using AeroMessages.GSS.Generic;
using ContextFlag = AeroMessages.GSS.AreaVisualData.View.ContextFlag;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>
///     Everyone on board, or the time is up: a fresh dropship takes off and the mission is over. Nobody sits in it, the
///     1.6 replay's dropship has no occupants and the player watches it from the viewpoint. When the time runs out,
///     those who didn't get in are moved there too, the replay doesn't show that case.
/// </summary>
public sealed class TakeoffStage : CrashDownStage
{
    private const ushort MissionId = 495;       // clientmissions::Mission, the campaign chapter
    private const uint LinePunchIt = 20236;     // Aero: punch it, Oilspill!
    private const long SoundTakeoff = -3980828514;
    private const long SoundTakeoffSecond = -941938502;
    private const long SoundTakeoffThird = 10814;

    // Aero tells Fuller that 35 is back from Blackwater. A 1.6 video has it right after the return to Copacabana,
    // nothing in the SDB points to it.
    private const uint DialogFuller = 43817;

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
        mission.Slingshot = EncounterDropship.Spawn(mission.Shard, CrashDown.OilspillShip, takeoff, Content.Takeoff?.Orientation ?? Quaternion.Identity, CrashDown.StateParked, landingPose: false);
        mission.Slingshot?.Fly([takeoff, Content.Exit?.Position ?? takeoff + new Vector3(0, 0, 60f)], mission.Now, CrashDown.FlightStepMs, false);

        // The dead stay down, they go back to the open world with everyone else
        foreach (var player in mission.Participants.Where(p => p.CharacterEntity.Alive).ToList())
        {
            mission.TakeAboard(player);
        }

        CrashDownRewards.Final(mission);

        mission.Later(CrashDown.FlightStepMs + 500, () =>
        {
            mission.OutroUntil = 0;
            SendObjectives();
            mission.Finish();
            foreach (var player in mission.Participants.ToList())
            {
                InstanceTransfer.TryReturnToOpenWorld(player, DialogFuller);
            }
        });
    }

    // Campaign mission 495: "Travel to Harvester Island and Rescue Oilspill" done, "Return to New Eden" next
    private void SendObjectives()
    {
        Mission.SendAll(new MissionObjectiveUpdated { MissionId = MissionId, ObjectiveIdx = 1, TextObjectiveTitle = "Travel to Harvester Island and Rescue Oilspill", TextObjectiveProgress = "Travel to Harvester Island and Rescue Oilspill", Status = 2, ProgressPct = -1 });
        Mission.SendAll(new MissionObjectiveUpdated { MissionId = MissionId, ObjectiveIdx = 2, TextObjectiveTitle = "Return to New Eden", TextObjectiveProgress = "Return to New Eden", Status = 1, ProgressPct = -1 });
        Mission.Shard.Logger.Information("Crash Down done in instance {Instance}", Mission.Shard.InstanceId);
    }
}

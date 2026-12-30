using System;
using System.Linq;
using System.Numerics;
using GameServer.Entities;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>
///     The charge went off: the wreck becomes Oilspill's dropship as a vehicle, Oilspill and Rivers are out and
///     someone has to meet Oilspill.
/// </summary>
public sealed class MeetStage : CrashDownStage
{
    private const uint TextMeet = 212547;       // Meet Oilspill
    private const uint LineFreed = 20197;       // Rivers: about time! ... Aero: Darkslip inbound, 10 minutes
    private const long SoundFreed = -1889593841;

    // The wrecked ship in the 1.6 replay
    private const short StateWrecked = 28672;
    private const byte EngineOff = 0;
    private const byte PathWrecked = 5;

    // The parts come once Oilspill's lines got to them, 46 s after the blast in the replay
    private const ulong RepairAfterMs = 46_000;

    private bool _met;

    public MeetStage()
        : base("meet")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        mission.Schedule.Clear();
        _met = false;
        mission.Entities.Remove(mission.Charge);
        mission.Charge = null;
        mission.RemoveWreck();
        if (mission.Slingshot is { Leaving: false })
        {
            mission.FlyOut();
        }

        mission.Ship = EncounterDropship.Spawn(mission.Shard, CrashDown.OilspillShip, Content.Ship?.Position ?? Vector3.Zero, Content.Ship?.Orientation ?? Quaternion.Identity, StateWrecked, landingPose: true);
        if (mission.Ship != null)
        {
            mission.Ship.Vehicle.SetEngine(EngineOff, PathWrecked, [128, 2, 0, 0]);

            // Not boardable before the escape, a vehicle without the interaction event isn't interactable
            mission.Ship.Vehicle.Encounter = new EncounterComponent { EncounterId = mission.EntityId, Instance = mission };
        }

        mission.Shields?.SetForceShield(CrashDown.DoorShieldSlot, CrashDown.DoorShield);
        mission.Oilspill = mission.SpawnCrew(mission.Monsters.Oilspill, Content.Oilspill);
        mission.Rivers = mission.SpawnCrew(mission.Monsters.Rivers, Content.Rivers);
        CrashDownRewards.Objective(mission);
        mission.Say(LineFreed);
        mission.Sound(CrashDown.SoundStinger);
        mission.Sound(SoundFreed, 400);

        mission.PhaseOneTimer.Set(v => v.hudtimer_timerProp = null);
        mission.PhaseOneUntil = Math.Min(mission.PhaseOneUntil, mission.Now + 2_000);
        mission.Arc.Set(v =>
        {
            v.objective_timerProp = null;
            v.activity_visibleProp = 0;
            v.obj_1_appendProp = TextMeet;
            v.obj_1_visibleProp = 1;
            v.obj_2_visibleProp = 0;
            v.obj_2_strikethruProp = 0;
            v.healthbar_1_visibleProp = 0;
            v.timer_visibleProp = 0;
        });
        mission.Markers.Set((CrashDown.MarkerObjective, TextMeet, mission.OilspillPosition));
    }

    public override void Tick()
    {
        var mission = CrashDown;
        if (!_met && mission.Characters.Any(c => Vector3.Distance(c.Position, mission.OilspillPosition) <= CrashDown.DeliverRadius))
        {
            _met = true;
            mission.Arc.Set(v => v.obj_1_strikethruProp = 1);

            // The repair can start before these are due, it sets the objectives itself then
            mission.Later(5_000, () => mission.Arc.Set(v =>
            {
                v.obj_2_counterProp = 0;
                v.obj_2_goalProp = (short)mission.PartsNeeded;
                v.obj_2_appendProp = CrashDown.TextPartsCollected;
                v.obj_2_visibleProp = 1;
            }));
            mission.Later(8_000, () => mission.Arc.Set(v =>
            {
                v.obj_1_visibleProp = 0;
                v.obj_1_strikethruProp = 0;
            }));
        }

        if (_met && mission.StageTime >= RepairAfterMs)
        {
            mission.GoTo<RepairStage>();
        }
    }

    public override bool Skip()
    {
        Mission.GoTo<RepairStage>();
        return true;
    }

    public override string Describe() => _met ? "Oilspill met" : "Oilspill waiting";
}

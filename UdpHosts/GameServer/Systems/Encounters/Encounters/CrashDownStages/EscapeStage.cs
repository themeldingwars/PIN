using System;
using System.Linq;
using System.Numerics;
using GameServer.Entities;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>
///     The Ultra Culex is down, everyone walks into Oilspill's dropship before it leaves. The 1.6 video has no
///     interaction on the ship, walking into the hold once the shield is down was enough.
/// </summary>
public sealed class EscapeStage : CrashDownStage
{
    private const uint TextEscape = 748412;     // Escape into Oilspill's Dropship
    private const uint LineBoard = 20234;       // Oilspill: that should do it! Get on board!
    private const long SoundBossDown = -1530705938;
    private const long SoundBossDownSecond = -1909897180;

    // From the ship's origin. The replay's player was 1.5 m from it in the last update before the teleport.
    private const float BoardRadius = 2f;

    private ulong _leaveAt;

    public EscapeStage()
        : base("escape")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        mission.Schedule.Clear();
        _leaveAt = mission.Now + (mission.Settings.LeaveSeconds * 1000UL);
        mission.Aboard.Clear();
        mission.Say(LineBoard);
        mission.Sound(SoundBossDown);
        mission.Sound(SoundBossDownSecond, 400);
        mission.Shields?.ClearForceShield(CrashDown.DoorShieldSlot);
        var leaveAt = _leaveAt;
        mission.OutroTimer.Set(v => v.hudtimer_timerProp = CrashDown.CountDown(leaveAt));
        mission.OutroUntil = ulong.MaxValue;
        mission.PhaseTwoTimer.Set(v => v.hudtimer_timerProp = null);
        mission.PhaseTwoUntil = Math.Min(mission.PhaseTwoUntil, mission.Now + 2_000);
        mission.Arc.Set(v =>
        {
            v.activity_visibleProp = 0;
            v.healthbar_1_visibleProp = 0;
            v.objective_timerProp = null;
            v.timer_visibleProp = 0;
            v.obj_1_strikethruProp = 1;
        });
        mission.Later(1_200, () => mission.Arc.Set(v =>
        {
            v.activity_stringProp = TextEscape;
            v.activity_visibleProp = 1;
            v.objective_timerProp = CrashDown.CountDown(leaveAt);
            v.timer_visibleProp = 1;
        }));
        mission.Later(3_000, () => mission.Arc.Set(v =>
        {
            v.obj_1_visibleProp = 0;
            v.obj_1_strikethruProp = 0;
        }));
        mission.Markers.Set((CrashDown.MarkerOilspillShip, 0, mission.Ship?.Vehicle.Position ?? Content.Ship?.Position ?? Vector3.Zero));
    }

    public override void Tick()
    {
        var mission = CrashDown;
        if ((mission.Ship?.Vehicle.Position ?? Content.Ship?.Position) is { } hold)
        {
            foreach (var player in mission.Participants.Where(p => p.CharacterEntity.Alive && Vector3.Distance(p.CharacterEntity.Position, hold) <= BoardRadius).ToList())
            {
                mission.TakeAboard(player);
            }
        }

        // The dead don't hold the ship
        var alive = mission.Characters.Where(c => c.Alive).ToList();
        if (Mission.Now >= _leaveAt || (alive.Count > 0 && alive.All(mission.Aboard.Contains)))
        {
            Mission.GoTo<TakeoffStage>();
        }
    }

    public override bool Skip()
    {
        Mission.GoTo<TakeoffStage>();
        return true;
    }

    public override string Describe() => $"leaves in {(_leaveAt > Mission.Now ? (_leaveAt - Mission.Now) / 1000 : 0)} s";
}

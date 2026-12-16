using System.Linq;
using System.Numerics;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>The squad follows the distress signal to the wreck.</summary>
public sealed class LocateStage : CrashDownStage
{
    private const uint TextLocate = 218244;     // Locate the Distress Signal
    private const uint TextDistress = 926250;   // Distress Signal
    private const uint LineSignal = 20178;      // Aero: the signal comes from the crashed dropship
    private const uint LineJammed = 20180;      // Rivers: get us out! Oilspill: the door's jammed. Aero: mining crates
    private const float SiteRadius = 15f;

    public LocateStage()
        : base("locate")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        mission.Arc.Set(v => v.activity_stringProp = TextLocate);

        // A 1.7 video shows a yellow waypoint titled Distress Signal, marker 519 of that name has no waypoint
        mission.Markers.Set((CrashDown.MarkerObjective, TextDistress, mission.WreckPosition));
        mission.Say(LineSignal, 3_000);
    }

    public override void Tick()
    {
        if (Mission.Characters.Any(c => Vector3.Distance(c.Position, CrashDown.WreckPosition) <= SiteRadius))
        {
            Mission.Say(LineJammed);
            Mission.GoTo<PickUpStage>();
        }
    }

    public override bool Skip()
    {
        Mission.GoTo<PickUpStage>();
        return true;
    }
}
